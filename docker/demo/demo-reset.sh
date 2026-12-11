#!/bin/bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
COMPOSE_FILE="$SCRIPT_DIR/docker-compose.demo.yml"
ENV_FILE="$SCRIPT_DIR/.env.demo"

# Load env
set -a
source "$ENV_FILE"
set +a

# The demo stack requires SERVICE_KEY (${SERVICE_KEY:?} in the compose file, read by every Compose call below), and
# the Api refuses a short or shipped key. Generate one for this run when it is unset or left empty.
if [ -z "${SERVICE_KEY:-}" ]; then
    SERVICE_KEY="$(openssl rand -hex 32)"
fi
export SERVICE_KEY

echo "============================================"
echo "  Verbara Platform — Demo Reset"
echo "============================================"
echo ""

# 1. Clean up
echo "[1/10] Limpiando entorno anterior..."
docker compose -f "$COMPOSE_FILE" down -v --remove-orphans 2>/dev/null || true
echo "  OK"

# 2. Build images (if needed)
echo "[2/10] Construyendo imagenes..."
docker compose -f "$COMPOSE_FILE" build --quiet
echo "  OK"

# 3. Start Postgres
echo "[3/10] Iniciando Postgres..."
docker compose -f "$COMPOSE_FILE" up -d postgres
echo -n "  Esperando..."
until docker compose -f "$COMPOSE_FILE" exec -T postgres pg_isready -U platform -q 2>/dev/null; do
    echo -n "."
    sleep 1
done
echo " OK"

# 4. Start all services (Pro tables created by EnsureSchemaAsync during API DI registration)
echo "[4/10] Iniciando todos los servicios..."
docker compose -f "$COMPOSE_FILE" up -d
echo "  OK"

# 5. Wait for all services healthy
echo "[5/10] Esperando servicios..."
for svc in asterisk pstn-emulator platform-api web grafana; do
    echo -n "  $svc..."
    timeout=120
    elapsed=0
    while true; do
        health=$(docker compose -f "$COMPOSE_FILE" ps "$svc" --format '{{.Health}}' 2>/dev/null || echo "unknown")
        if [ "$health" = "healthy" ]; then
            echo " OK"
            break
        fi
        if [ $elapsed -ge $timeout ]; then
            echo " TIMEOUT (continuing)"
            break
        fi
        sleep 2
        elapsed=$((elapsed + 2))
    done
done

API_BASE="http://localhost:5000"

# Every Api call goes through api(): it records method, path and status, prints a call the Api refuses (any non-2xx)
# and carries on; the summary lists the refused calls and the run exits 1 when there is one. No call is swallowed.
#   api METHOD PATH TOKEN TENANT [JSON]   TOKEN and TENANT may be "" (none). Prints the response body.
SEED_LOG_DIR="$(mktemp -d)"
trap 'rm -rf "$SEED_LOG_DIR"' EXIT
CALL_LOG="$SEED_LOG_DIR/calls.tsv"
ACCOUNTS="$SEED_LOG_DIR/accounts.txt"
: > "$CALL_LOG"
: > "$ACCOUNTS"
api() {
    local method="$1" path="$2" token="$3" tenant="$4" data="${5-}"
    local body="$SEED_LOG_DIR/body" status
    local args=(-s -o "$body" -w '%{http_code}' -X "$method" "$API_BASE$path")
    [ -n "$token" ] && args+=(-H "Authorization: Bearer $token")
    [ -n "$tenant" ] && args+=(-H "X-Tenant-Id: $tenant")
    [ -n "$data" ] && args+=(-H "Content-Type: application/json" -d "$data")
    : > "$body"
    status="$(curl "${args[@]}" 2>/dev/null)" || true
    status="${status:-000}"
    printf '%s\t%s\t%s\n' "$method" "${path%%\?*}" "$status" >> "$CALL_LOG"
    case "$status" in
        2??) ;;
        *) echo "  REFUSED: $method ${path%%\?*} -> $status" >&2 ;;
    esac
    cat "$body"
}
# Number of calls METHOD PATH (query string ignored) the Api accepted so far.
accepted() {
    awk -F'\t' -v m="$1" -v p="$2" '$1 == m && $2 == p && $3 ~ /^2/ { n++ } END { print n + 0 }' "$CALL_LOG"
}
# The value of KEY in a JSON response body (empty when absent or not JSON).
json_field() {
    python3 -c "import sys,json
try: print(json.load(sys.stdin).get('$1') or '')
except Exception: print('')" 2>/dev/null || true
}

# 6. Initialize platform via setup wizard. Since v2.6.0 the setup endpoint
# creates BOTH the host "platform" tenant (admin) AND a first operational
# "Customer" tenant (admin) in one call — Platform is administrative-only and
# cannot hold agents/queues (ADR-0027), so a Customer is mandatory. That first
# Customer is the "demo" tenant the rest of this script seeds into, and its
# admin is admin@demo.local.
echo "[6/10] Inicializando plataforma (platform + customer 'demo')..."
SETUP_BODY='{"email":"platform@admin.local","password":"PlatformAdmin2026!","displayName":"Platform Admin","platformName":"Verbara Platform","customerTenantId":"demo","customerName":"Demo Contact Center","customerAdminEmail":"admin@demo.local","customerAdminPassword":"DemoAdmin2026!","customerAdminDisplayName":"Demo Admin"}'
SETUP_RESPONSE=$(api POST /api/v1/setup "" "" "$SETUP_BODY")
MGMT_KEY=$(echo "$SETUP_RESPONSE" | json_field managementApiKey)
if [ -n "$MGMT_KEY" ]; then
    echo "  OK (management key: ${MGMT_KEY:0:20}...)"
    echo "platform@admin.local         / PlatformAdmin2026!  (Platform Admin)|platform" >> "$ACCOUNTS"
    echo "admin@demo.local             / DemoAdmin2026!      (System Admin)|demo" >> "$ACCOUNTS"
else
    echo "  FAILED (setup returned no management key)"
fi

# 7.5. Ensure platform admin user has the `platform_admin` role assigned.
# SetupEndpoints does this on first-run, but Postgres-backed demos that
# initialized before that fix landed still have an empty user_roles row for
# platform@admin.local. This block is idempotent: clones the template into a
# tenant_role (ignoring unique-constraint errors on re-run) and upserts the
# user_role assignment. Runs inside Postgres so it works even when the setup
# endpoint returned 409 Conflict.
echo "[7.5/11] Asignando platform_admin role al platform admin (idempotente)..."
docker exec -i demo-postgres-1 psql -U platform -d platform >/dev/null 2>&1 <<'SQL' || true
    -- 1. Clone platform_admin template into a tenant role (if not already present)
    INSERT INTO tenant_roles (tenant_id, role_id, name, description, source_template_id, is_default, created_at)
    SELECT 'platform', 'platform-admin-platform', 'Platform Admin',
           'Full platform administration including cross-tenant operations',
           'platform_admin', false, NOW()
    WHERE NOT EXISTS (
        SELECT 1 FROM tenant_roles
        WHERE tenant_id = 'platform' AND role_id = 'platform-admin-platform'
    );

    -- 2. Copy template's permissions into tenant_role_permissions
    INSERT INTO tenant_role_permissions (tenant_id, role_id, permission_id)
    SELECT 'platform', 'platform-admin-platform', tp.permission_id
    FROM template_permissions tp
    WHERE tp.template_id = 'platform_admin'
    ON CONFLICT DO NOTHING;

    -- 3. Assign the role to every user on the platform tenant (admins)
    INSERT INTO user_roles (tenant_id, user_id, role_id, assigned_at, assigned_by)
    SELECT 'platform', u.user_id, 'platform-admin-platform', NOW(), NULL
    FROM users u
    WHERE u.tenant_id = 'platform'
      AND NOT EXISTS (
          SELECT 1 FROM user_roles ur
          WHERE ur.tenant_id = 'platform'
            AND ur.user_id = u.user_id
            AND ur.role_id = 'platform-admin-platform'
      );
SQL
echo "  OK"

# 8.5. Set tenant plans (platform=Enterprise, demo=Pro). The plan alone opens the routes gated only by a plan
# feature that the seed uses (Webhooks, KnowledgeBase) and Flows; routes that also need a licence feature stay
# closed on this stack, which mounts no licence (see the closing notice).
echo "[8.5/11] Configurando planes (platform=Enterprise, demo=Pro)..."
if [ -n "$MGMT_KEY" ]; then
    api PUT /api/v1/management/tenants/platform/settings "$MGMT_KEY" "" '{"plan":"Enterprise"}' > /dev/null
    api PUT /api/v1/management/tenants/demo/settings "$MGMT_KEY" "" '{"plan":"Pro"}' > /dev/null
    if [ "$(accepted PUT /api/v1/management/tenants/demo/settings)" -eq 1 ]; then
        echo "  OK (demo=Pro opens Webhooks, KnowledgeBase, Flows)"
    else
        echo "  FAILED (demo plan not set)"
    fi
else
    echo "  SKIP (no management key)"
fi

# 8. Seed demo data via API, in the demo tenant (the /admin routes need an operational tenant).
echo "[8/10] Creando datos demo via API..."

PLATFORM_JWT=$(api POST /api/v1/auth/login "" "" '{"tenantId":"platform","email":"platform@admin.local","password":"PlatformAdmin2026!"}' | json_field accessToken)

if [ -z "$PLATFORM_JWT" ]; then
    echo "  ERROR: Could not obtain platform JWT"
else
    T=demo

    # Supervisor (setup already created the demo admin, admin@demo.local)
    if [ -n "$(api POST /api/v1/admin/users "$PLATFORM_JWT" "$T" '{"email":"supervisor@demo.local","displayName":"Demo Supervisor","role":"Supervisor","password":"DemoSupervisor2026!"}' | json_field id)" ]; then
        echo "supervisor@demo.local        / DemoSupervisor2026! (Supervisor)|demo" >> "$ACCOUNTS"
    fi

    # 6 agent users, each with its agent: the agent names the id the Api returned for its user.
    for agent in \
        'maria.garcia@demo.local|Maria Garcia|2001|demo2001|sales' \
        'carlos.lopez@demo.local|Carlos Lopez|2002|demo2002|sales' \
        'ana.martinez@demo.local|Ana Martinez|2003|demo2003|sales' \
        'pedro.ruiz@demo.local|Pedro Ruiz|3001|demo3001|support' \
        'lucia.fernandez@demo.local|Lucia Fernandez|3002|demo3002|support' \
        'demo.agent@demo.local|Demo Agent|3003|demo3003|support'
    do
        IFS='|' read -r email name ext sippwd skill <<< "$agent"
        uid=$(api POST /api/v1/admin/users "$PLATFORM_JWT" "$T" "{\"email\":\"$email\",\"displayName\":\"$name\",\"role\":\"Agent\",\"password\":\"DemoAgent2026!\"}" | json_field id)
        if [ -z "$uid" ]; then
            echo "  SKIP agent $email (its user was not created)" >&2
            continue
        fi
        aid=$(api POST /api/v1/admin/agents "$PLATFORM_JWT" "$T" "{\"userId\":\"$uid\",\"displayName\":\"$name\",\"extension\":\"$ext\",\"sipPassword\":\"$sippwd\"}" | json_field agentId)
        if [ -n "$aid" ]; then
            printf '%-28s / DemoAgent2026!      (Agent — ext %s, %s)|demo\n' "$email" "$ext" "$skill" >> "$ACCOUNTS"
        fi
    done

    api POST /api/v1/admin/queues "$PLATFORM_JWT" "$T" '{"name":"Sales","isActive":true}' > /dev/null
    api POST /api/v1/admin/queues "$PLATFORM_JWT" "$T" '{"name":"Support","isActive":true}' > /dev/null
    api POST /api/v1/admin/bots "$PLATFORM_JWT" "$T" '{"name":"Demo Bot","confidenceThreshold":0.7,"maxTurns":20,"isActive":true}' > /dev/null
    api PUT /api/v1/admin/channels/webchat "$PLATFORM_JWT" "$T" '{"isActive":true,"credentials":{}}' > /dev/null
    api POST /api/v1/admin/teams "$PLATFORM_JWT" "$T" '{"name":"Sales Team"}' > /dev/null
    api POST /api/v1/admin/teams "$PLATFORM_JWT" "$T" '{"name":"Support Team"}' > /dev/null

    for contact in \
        'Juan|Perez|Acme Corp|enterprise|es' \
        'Laura|Gomez|TechStart|startup|es' \
        'Roberto|Silva|GlobalTrade|enterprise|pt' \
        'Carmen|Torres|MediSalud|healthcare|es' \
        'Miguel|Diaz|EduPlus|education|es'
    do
        IFS='|' read -r fn ln company segment lang <<< "$contact"
        api POST /api/v1/contacts "$PLATFORM_JWT" "$T" "{\"firstName\":\"$fn\",\"lastName\":\"$ln\",\"company\":\"$company\",\"segment\":\"$segment\",\"preferredLanguage\":\"$lang\"}" > /dev/null
    done

    api POST /api/v1/admin/canned-responses "$PLATFORM_JWT" "$T" '{"shortcut":"/saludo","title":"Saludo inicial","body":"Gracias por comunicarse con nosotros. En que puedo ayudarle?","category":"general"}' > /dev/null
    api POST /api/v1/admin/canned-responses "$PLATFORM_JWT" "$T" '{"shortcut":"/espera","title":"Solicitar espera","body":"Un momento mientras verifico la informacion. Podria esperar?","category":"general"}' > /dev/null
    api POST /api/v1/admin/canned-responses "$PLATFORM_JWT" "$T" '{"shortcut":"/transfer","title":"Transferencia","body":"Voy a transferirlo con un especialista. Un momento por favor.","category":"general"}' > /dev/null
    api POST /api/v1/admin/canned-responses "$PLATFORM_JWT" "$T" '{"shortcut":"/cierre","title":"Cierre","body":"Hay algo mas en que pueda ayudarle? Gracias por contactarnos.","category":"general"}' > /dev/null
    api POST /api/v1/admin/canned-responses "$PLATFORM_JWT" "$T" '{"shortcut":"/escalar","title":"Escalacion","body":"Voy a escalar su caso a un supervisor para una mejor solucion.","category":"support"}' > /dev/null

    # Webhook subscription (valid types: conversation.assigned, conversation.message, conversation.state_changed, agent.state_changed, campaign.*)
    api POST /api/v1/webhooks/subscriptions "$PLATFORM_JWT" "$T" '{"name":"Demo Events","endpointUrl":"https://webhook.example.com/demo","eventTypes":["conversation.assigned","conversation.message","agent.state_changed"]}' > /dev/null
    api POST /api/v1/admin/surveys "$PLATFORM_JWT" "$T" '{"name":"Satisfaccion del cliente","type":"Csat","questions":[{"text":"Como calificaria el servicio recibido?","type":"Scale"}],"isActive":true}' > /dev/null
    api POST /api/v1/admin/articles "$PLATFORM_JWT" "$T" '{"title":"Horarios de atencion","content":"Nuestro horario es de lunes a viernes 8:00-18:00. Sabados 9:00-13:00.","tags":["horarios","general"],"isPublished":true,"language":"es"}' > /dev/null

    echo "  OK ($(accepted POST /api/v1/admin/users) users, $(accepted POST /api/v1/admin/agents) agents," \
        "$(accepted POST /api/v1/admin/queues) queues, $(accepted POST /api/v1/admin/bots) bots," \
        "$(accepted PUT /api/v1/admin/channels/webchat) webchat channels, $(accepted POST /api/v1/admin/teams) teams," \
        "$(accepted POST /api/v1/contacts) contacts, $(accepted POST /api/v1/admin/canned-responses) canned responses," \
        "$(accepted POST /api/v1/webhooks/subscriptions) webhooks, $(accepted POST /api/v1/admin/surveys) surveys," \
        "$(accepted POST /api/v1/admin/articles) articles)"
fi

# 9.5. Seed billing data via Management API (requires mgmt key, not JWT)
echo "[9.5/11] Configurando billing..."
if [ -n "$MGMT_KEY" ]; then
    # A rate reads usageType, unitPrice and includedQuantity; usageType is one of the Api's usage types.
    RATE_CARD='{"name":"Standard 2026","currency":"USD","effectiveFrom":"2026-01-01T00:00:00Z","isDefault":true,"rates":[{"usageType":"VoiceInbound","unitPrice":0.02,"includedQuantity":1000},{"usageType":"VoiceOutbound","unitPrice":0.03,"includedQuantity":500},{"usageType":"WhatsAppOutbound","unitPrice":0.005,"includedQuantity":5000},{"usageType":"AgentLoginHour","unitPrice":25.00,"includedQuantity":5}]}'
    api POST "/api/v1/management/rate-cards?tenantId=demo" "$MGMT_KEY" "" "$RATE_CARD" > /dev/null
    api PUT /api/v1/management/tenants/demo/quota "$MGMT_KEY" "" '{"maxConcurrentChannels":20,"maxActiveCampaigns":5,"maxMonthlyVoiceMinutes":10000,"maxMonthlyMessages":50000,"maxStorageBytes":5368709120,"maxActiveAgents":10}' > /dev/null
    echo "  OK ($(accepted POST /api/v1/management/rate-cards) rate cards, $(accepted PUT /api/v1/management/tenants/demo/quota) quotas)"
else
    echo "  SKIP (no management key)"
fi

# 9. Load Asterisk Realtime seed + historical data (Pro-owned Postgres tables)
echo "[9/10] Cargando datos Asterisk + historicos..."
docker compose -f "$COMPOSE_FILE" exec -T postgres \
    psql -U platform -d platform -f /demo-sql/010_demo_asterisk_seed.sql -q
docker compose -f "$COMPOSE_FILE" exec -T postgres \
    psql -U platform -d platform -f /demo-sql/020_demo_historical_data.sql -q
echo "  OK"

# 10. Warmup + Summary
echo "[10/10] Verificando..."
if [ -n "$(api POST /api/v1/auth/login "" "" '{"tenantId":"demo","email":"admin@demo.local","password":"DemoAdmin2026!"}' | json_field accessToken)" ]; then
    echo "  Login: OK"
else
    echo "  Login: FAILED"
fi
API_STATUS=$(api GET /health "" "")
echo "  API: ${API_STATUS:0:50}"
echo ""
echo "============================================"
echo "  Demo Ready!"
echo "============================================"
echo ""
echo "  Platform Web:  http://localhost"
echo "  Platform API:  http://localhost:5000"
echo "  Grafana:       http://localhost:3000"
echo "  Prometheus:    http://localhost:9090"
echo ""
echo "  Platform Admin (host tenant: platform):"
grep '|platform$' "$ACCOUNTS" | sed 's/|platform$//; s/^/    /' || true
if [ -n "$MGMT_KEY" ]; then
echo "    Management API Key:          $MGMT_KEY"
fi
echo ""
echo "  Demo Tenant (customer, child of platform):"
grep '|demo$' "$ACCOUNTS" | sed 's/|demo$//; s/^/    /' || true
echo ""
echo "  IVR Espanol: marcar 200 desde softphone"
echo "  PSTN Test:   marcar 1001-1010"
echo "  Grafana:     admin / demo (o acceso anonimo)"
echo ""

# Every Api call and the ones refused, then the licence mode. Exit 1 when the Api refused any call.
TOTAL=$(wc -l < "$CALL_LOG" | tr -d ' ')
REFUSED=$(awk -F'\t' '$3 !~ /^2/' "$CALL_LOG" | wc -l | tr -d ' ')
echo "  Api calls: $TOTAL, refused: $REFUSED"
awk -F'\t' '$3 !~ /^2/ { printf "    %s %s -> %s\n", $1, $2, $3 }' "$CALL_LOG"
echo ""

# The Api's features whose routes need a licence (RequireLicenseFeature in src/Verbara.Platform.Api/Endpoints;
# scripts/tests/test_demo_reset_seed.py keeps this list equal to them).
LICENCE_GATED="AdvancedTypification AgentAssist Analytics CallAnalytics CsatRunner Dialer Realtime Routing TypificationAi"
echo "  Modo comunidad: este stack no monta licencia. Las secciones de la consola que requieren una"
echo "  funcion con licencia ($LICENCE_GATED) muestran el dialogo de actualizacion."

if [ "$REFUSED" -gt 0 ]; then
    exit 1
fi
