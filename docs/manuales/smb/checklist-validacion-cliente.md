# Checklist de validación — Verbara Platform SMB

> **Para qué:** documento imprimible/checkable que el implementador marca paso a paso durante la entrega al cliente.
> **Uso:** imprimí o copiá a un doc colaborativo. Marcá cada ☐ → ☑ a medida que validás.

**Cliente:** _________________________________________________

**Server:** _____________________________________ (IP pública: _______________________)

**Fecha de instalación:** _____________________   **Operador:** _____________________

---

## 1. Pre-requisitos del host

- ☐ OS: ___________ (Debian 12 / Ubuntu 22.04+ / Rocky 9 / Alma 9 / Amazon Linux 2023)
- ☐ Hardware: _____ vCPU, _____ GB RAM, _____ GB disco
- ☐ Tier elegido: ☐ SMB Lite (50 calls) / ☐ Standard (150) / ☐ Plus (300)
- ☐ Docker Engine 24+ instalado
- ☐ Docker Compose v2.20+ instalado
- ☐ Usuario operador en grupo `docker` (puede correr `docker ps` sin sudo)
- ☐ `curl`, `jq`, `openssl`, `ss` disponibles

## 2. Red y firewall

- ☐ IP pública conocida: _______________________
- ☐ IP LAN del server: _______________________
- ☐ Escenario NAT identificado: ☐ A (directa) / ☐ B (cloud NAT) / ☐ C (on-prem DMZ) / ☐ D (CGNAT)
- ☐ EXTERNAL_IP en `.env`: ☐ vacío (escenario A) / ☐ seteado a __________________

Firewall del host (`ufw status` / `firewall-cmd --list-all` / `nft list ruleset`):
- ☐ 5060/udp ABIERTO
- ☐ 5060/tcp ABIERTO
- ☐ 5061/tcp ABIERTO (TLS opt)
- ☐ 8088/tcp ABIERTO (ARI HTTP)
- ☐ 8089/tcp ABIERTO (WSS WebRTC)
- ☐ 80/tcp ABIERTO
- ☐ 443/tcp ABIERTO (TLS)
- ☐ 20000-20200/udp (o el rango ajustado al tier) ABIERTO

Router / Security Group / NSG (si aplica):
- ☐ Mismas reglas que el firewall del host
- ☐ Probe externo OK: `nc -uvz {IP-pública} 5060 < /dev/null` desde otra red devuelve "succeeded"

DNS:
- ☐ Records configurados: verbara.____________________, pbx.____________________
- ☐ Resuelven a la IP pública correcta

TLS (recomendado para producción):
- ☐ Certificado Let's Encrypt obtenido
- ☐ Cert válido (no expirado): _______________ (fecha)
- ☐ Auto-renovación configurada (`certbot.timer` activo + post-renew hook para `restart asterisk`)

## 3. Stack arriba

```bash
$ dc ps
```

Servicios `Up (healthy)`:
- ☐ `verbara-asterisk`
- ☐ `verbara-platform-api`
- ☐ `verbara-realtime`
- ☐ `verbara-redis`
- ☐ `verbara-postgres`
- ☐ `verbara-renderer`
- ☐ `verbara-mail`

Healthchecks:
- ☐ `curl http://localhost:${WEB_HTTP_PORT:-80}/health/ready` → 200 OK y ninguna entry `Unhealthy` (`Degraded` también responde 200: un motor Pro sin licencia aparece `Degraded`, p. ej. `dialer license blocked: …`)
- ☐ `curl -s http://localhost:${WEB_HTTP_PORT:-80}/health/voice | jq -r .checks.asterisk.status` → `Healthy` (la conexión AMI del Api está arriba; Asterisk ya no forma parte de `/health/ready`)
- ☐ `curl http://localhost:${WEB_HTTP_PORT:-80}/` → 200 OK (`verbara-web` y `verbara-nginx-gateway` están `Up`, sin healthcheck propio)
- ☐ `docker exec verbara-asterisk asterisk -rx 'pjsip show transports'` → UDP+TCP+WS+WSS bound

Verificación de firmas (ADR-0023, 5 imágenes signed — cosign v3+ con `--insecure-ignore-tlog`):
- ☐ `cosign verify --key docker/cosign.pub --insecure-ignore-tlog ghcr.io/verbara/platform/api:v2.44.0` → OK
- ☐ `cosign verify --key docker/cosign.pub --insecure-ignore-tlog ghcr.io/verbara/platform/realtime:v2.44.0` → OK
- ☐ `cosign verify --key docker/cosign.pub --insecure-ignore-tlog ghcr.io/verbara/platform/renderer:v2.44.0` → OK
- ☐ `cosign verify --key docker/cosign.pub --insecure-ignore-tlog ghcr.io/verbara/platform/mail:v2.44.0` → OK
- ☐ `cosign verify --key docker/cosign.pub --insecure-ignore-tlog ghcr.io/verbara/platform/web:v3.33.0-web` → OK

## 4. Setup inicial (Admin + Tenant + Agente + Queue)

> **Nota:** `POST /api/v1/setup` crea en **una sola llamada** el tenant `platform` + Platform Admin **y** el primer tenant `Customer` (p. ej. `mi-empresa`) + Customer Admin (ADR-0028). Quedan **dos tenants y dos admins** desde el minuto cero. La config operacional (queues/agentes/canales) vive **dentro del Customer** — los endpoints operacionales contra `X-Tenant-Id: platform` devuelven **HTTP 409** por diseño (ADR-0027).

- ☐ `POST /api/v1/setup` (o wizard) ejecutado: crea `platform` + primer `Customer` + ambos admins en una sola llamada
- ☐ **Platform Admin** — Email: _______________________ Password guardada en password manager
- ☐ **Customer Admin** — Email: _______________________ Password guardada en password manager
- ☐ `managementApiKey` guardada en password manager
- ☐ Login al Web UI exitoso (Customer Admin), llega a `/admin`
- ☐ Primer Customer tenant (ya existe tras el setup): ID = _______________________
- ☐ Primera queue creada (dentro del Customer): nombre = _______________________
- ☐ Primer agente creado (dentro del Customer): userId = ____________ email = ____________
- ☐ Agente puede loguearse en `/agent`

### 4b. Membership ejecutiva (prerequisito de los round-trips de canal)

> **Por qué:** `queue_memberships` es la fuente de verdad ejecutiva del routing para **todos** los canales (voz + digital, ADR-0026 A+B). Un agente recibe conversaciones de un canal **sólo si** tiene una membership no-excluida en la queue objetivo cuyo `AllowedChannels` sea **NULL** (= todos los canales) o **contenga** el canal bajo prueba. Strings canónicos en PascalCase: `Voice`, `WebChat`, `Email`, `WhatsApp`, `Sms`. El wizard ya crea la membership default-all-channels; verificá antes de cada round-trip.

- ☐ Agente es miembro de la queue objetivo con el canal bajo prueba en `AllowedChannels` (o `NULL`)
- ☐ Verificado vía editor `/admin/agents/{agentId}/queues` (chips por canal + badge "Voice → Asterisk" / "Digital only") o `GET /api/v1/admin/agents/{id}/queue-memberships`

## 5. Canal WebChat

- ☐ Canal habilitado en `/admin/channels`
- ☐ `allowedOrigins` incluye el sitio del cliente: ___________________________________
- ☐ Snippet HTML embebido en sitio de prueba (URL: ____________________________________)
- ☐ Burbuja aparece bottom-right
- ☐ Round-trip: visitante → mensaje → queue → agente acepta → agente responde → visitante recibe ✓

## 6. Canal Email

- ☐ Camino elegido: ☐ SMTP / ☐ MS Graph OAuth / ☐ Gmail OAuth2
- ☐ MDA del buzón entregando al webhook `/api/v1/webhooks/{tenant}/email`
- ☐ Credenciales guardadas en password manager
- ☐ `dc logs mail` muestra `SMTP client initialized`
- ☐ (Opcional, CSAT por email) `IMAP_ENABLED=true` + `csat+…@CSAT_REPLY_TO_DOMAIN` llega al buzón IMAP; `dc logs mail` muestra `IMAP mailbox drained: tenant=…`
- ☐ Canal habilitado en `/admin/channels`
- ☐ Inbound round-trip: mail externo → webhook → conversación en `/agent/queue` ✓
- ☐ Outbound round-trip: agente responde → llega al inbox externo con `Re:` + threading correcto ✓

## 7. Canal Voz/SIP

> **Alcance V1 (ver manual [06](06-canal-voz-sip.md) §0):** la voz entrante llega **hasta la cola** y hace ring al endpoint SIP del agente (teléfono de escritorio / Zoiper / Linphone). El **softphone en el browser** (responder + audio + saliente desde la pestaña) es **Fase 3** — esos ítems están marcados 🔜 y no bloquean la firma de V1.

Realtime (pre-requisito):
- ☐ `module show like res_config_pgsql` → **`Running`** (sin esto Asterisk no ve trunks/colas)

Trunk (`POST /api/v1/admin/trunks`, autenticado como admin del tenant **Customer**, no `platform`):
- ☐ Proveedor: ☐ Twilio Elastic / ☐ ____________________
- ☐ DID provisionado: _______________________
- ☐ Modo auth: ☐ IP-ACL (`matchHost` = rango del carrier) / ☐ registración (`registrationUri`+`authUsername`)
- ☐ Trunk creado y visible: `pjsip show endpoint t-{id}` (context `from-trunk`)
- ☐ Si IP-ACL: `pjsip show identifies` muestra `ipauth-t-{id}` con el Match correcto
- ☐ Si registración: `pjsip show registrations` muestra `Registered`
- ☐ `pjsip show transports` lista los transports (udp/tcp)

Ruteo DID → cola (`POST /api/v1/admin/did-routes`):
- ☐ `did_route` creado: DID (como llega en el INVITE, ej. `18005551234`) → `queueId`
- ☐ `GET /admin/did-routes/by-did/{did}` lo devuelve

Endpoint SIP del agente (`PUT /api/v1/admin/agents/{id}` con `extension`+`sipPassword`):
- ☐ Agente con `extension` + `sipPassword` seteados → `pjsip show endpoint {tenant}-agent-…`
- ☐ Agente en la cola (membership con canal `Voice`) y en estado `Disponible`
- ☐ Teléfono SIP del agente **registrado**: `pjsip show contacts | grep agent`

Test inbound (golden path — ✅ V1):
- ☐ Llamada al DID → `docker logs platform-api | grep STASIS` muestra `… (tenant …, DID …) → queue '…'`
- ☐ `asterisk -rx 'queue show'` muestra la llamada en la cola
- ☐ El teléfono SIP del agente suena → atiende → audio bidireccional (validar voz en ambas direcciones)
- ☐ Hangup limpio
- ☐ CDR aparece en `/admin/analytics/calls`

Usuario AMI (manual [06](06-canal-voz-sip.md) §0.1):
- ☐ Log de arranque del Api sin `[LIVE] Status refused`: tras reiniciar el API, `docker logs verbara-platform-api 2>&1 | grep 'Status refused'` no devuelve nada (si aparece, al usuario AMI le falta `write` con `system`, `call` o `reporting`)

Test transferencia (dos agentes):
- ☐ Una transferencia entre dos agentes completa: un cliente llama al DID y lo atiende el agente A; el agente A hace una **transferencia ciega** al agente B desde la consola (control de llamada); el teléfono o softphone del agente B suena, B atiende y el cliente queda hablando con B con audio en ambas direcciones. A **no** queda libre: en esta versión la conversación sigue siendo de A hasta que el cliente cuelga. Lo esperado es que A siga Ocupado, con la llamada en su carga, desde la transferencia hasta el cuelgue; que B siga figurando `Disponible` mientras habla, sin la llamada en su carga; que el CDR de la llamada nombre a A; y que, si B intenta transferir la llamada, la API le responda `403` (`not-owner`). No es un fallo: que la conversación pase al agente que atiende llega en una versión posterior. Si la transferencia falla o el cliente queda colgado, revisá que el usuario AMI tenga `write` con `call` (manual 06 §0.1)

Test concurrencia mínima (5 calls):
- ☐ 5 llamadas simultáneas al DID (SIPp o 5 teléfonos) → 5 entran a la cola
- ☐ 5 agentes distintos atienden (5 teléfonos SIP registrados)
- ☐ 5 audios independientes (sin solapamiento)

🔜 **Fase 3 (no bloquea V1):**
- ☐ Agente responde la llamada **desde el browser** (softphone WebRTC) con audio
- ☐ Marcación **saliente** desde el browser → caller-ID = el DID configurado
- ☐ WebRTC tras NAT estricto vía Coturn/TURN

## 8. Performance basal

- ☐ `docker stats --no-stream` → ningún container > 80 % CPU sostenido en idle
- ☐ Memoria de cada container < 80 % del limit
- ☐ Login al Web < 1s
- ☐ Carga inicial de `/agent/queue` < 2s
- ☐ Postgres conexiones < 50 en idle (`select count(*) from pg_stat_activity`)

## 9. Operación

- ☐ Backup automático configurado (cron a `scripts/backup-pg.sh`)
- ☐ Carpeta de backups con espacio suficiente (90+ días retention)
- ☐ Plan de monitoring: ☐ Uptime Robot externo / ☐ Prometheus interno / ☐ ____________________
- ☐ Logs rotación validada (`logging:` aplicado a cada container)

## 10. Documentación entregada al cliente

- ☐ URLs del Web (admin + agent)
- ☐ Credenciales del admin user (en gestor de password compartido)
- ☐ Lista de usuarios creados + sus roles
- ☐ Trunks SIP + DIDs provisionados
- ☐ Plan de upgrade / changelog
- ☐ Canal de soporte / SLA acordado

---

## Firma del operador

**Operador:** _________________________________________

**Firma:** ____________________________________________

**Fecha:** ___________________________________________

## Firma del cliente (recepción del deploy)

**Persona responsable:** _________________________________________

**Cargo:** ____________________________________________

**Firma:** ____________________________________________

**Fecha:** ___________________________________________

---

> Este documento debe quedar archivado por **ambas partes** durante al menos la vida del contrato + el periodo de retención legal aplicable.
