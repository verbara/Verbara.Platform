# Manual SMB · 05 — Canal Email (SMTP outbound + entrada por webhook) y respuestas CSAT por IMAP

> **Audiencia:** operador con stack arriba + setup inicial completo.
> **Tiempo:** 30 minutos.
> **Pre-requisitos:**
> - Credenciales SMTP (server + puerto + usuario + password).
> - Un MDA o servicio de inbound-email que entregue cada correo entrante (MIME crudo) al webhook del canal — para recibir mail.
> - Opcional: credenciales IMAP de un buzón para las **respuestas CSAT** (encuestas de satisfacción por email) — ver §2.6.
> - O cuenta de Microsoft 365 / Gmail con OAuth si preferís ese flujo (más seguro pero requiere config en el provider).

El canal Email convierte cada correo entrante en una **conversación** en Verbara. El agente responde desde la misma UI que usa para WebChat/Voz y la respuesta sale como reply al mismo thread vía SMTP outbound. El threading se preserva con headers `In-Reply-To` y `References`.

Arquitectura:

```
   soporte@empresa.com                       Cuenta SMTP
   (MDA / inbound-email service)             noreply@empresa.com
        │                                          ▲
        │  (1) POST MIME crudo a                    │  (4) reply
        │      /api/v1/webhooks/{tenant}/email      │
        ▼                                          │
   Platform.Api Channels.Email ──────────► Mail microservice
        │  (2) parse + threading                    ▲
        ▼                                          │  (3) agente responde en UI
   Inbound pipeline ───► Queue ───► Agente ─────────┘
```

> ⚠️ **IMAP no es la entrada del canal Email.** El IMAP del servicio mail (`IMAP_*` en `.env`) es el **poller de respuestas CSAT**: lee el buzón al que llegan las respuestas `csat+<token>@CSAT_REPLY_TO_DOMAIN` de las encuestas de satisfacción y le entrega cada calificación al Api. No crea conversaciones. Ver §2.6.

## 1. Estrategia: 3 caminos posibles

| Provider | Recomendado para | Complejidad |
|---|---|---|
| **SMTP genérico** | La mayoría de los casos — funciona con cualquier proveedor (Gmail, Zoho, Yandex, server propio Postfix/Dovecot) | Baja |
| **Microsoft 365 OAuth (Graph API)** | Empresas que usan M365 corporativo y no quieren App Passwords | Media (registro de app en Entra ID) |
| **Gmail OAuth2** | Empresas en Google Workspace | Media (registro de app en GCP Console + service account o consent flow) |

> Para arrancar rápido, recomiendo **SMTP** con una cuenta dedicada (`soporte@tu-empresa.com`) y App Password. Migrar a OAuth después es un cambio de `.env` sin downtime.

## 2. Camino A — SMTP genérico (recomendado para start)

### 2.1 Crear cuenta dedicada

> 🔒 **No uses el inbox personal del operador.** Creá una cuenta exclusiva para Verbara — facilita rotación de password, auditoría, y mantiene el inbox del operador limpio.

Ejemplos:
- **Gmail:** crear cuenta nueva `soporte.verbara@gmail.com`, habilitar 2FA, generar **App Password** (Cuenta Google → Seguridad → 2FA → App Passwords → "Verbara"). El App Password es lo que ponés como `SMTP_PASSWORD`/`IMAP_PASSWORD`.
- **Microsoft 365:** crear buzón `soporte@tu-empresa.com`, generar App Password en `https://mysignins.microsoft.com/security-info` (requiere 2FA habilitado para la cuenta).
- **Zoho Mail:** crear cuenta + generar App Password en `Account → Security → App Passwords`.
- **Server propio (Postfix/Dovecot):** crear el usuario + setear su password.

### 2.2 Editar `.env.reference-smb`

```env
# SMTP outbound (envío de respuestas + notificaciones)
SMTP_HOST=smtp.gmail.com
SMTP_PORT=587
SMTP_USE_TLS=true
SMTP_USER=soporte.verbara@gmail.com
SMTP_PASSWORD={app-password-de-gmail}
SMTP_FROM=soporte.verbara@gmail.com
SMTP_FROM_NAME=Soporte ACME Corp
```

(Los `IMAP_*` son del poller de respuestas CSAT — §2.6 — no de este paso.)

Tabla de servers comunes:

| Provider | SMTP host | SMTP port | IMAP host | IMAP port |
|---|---|---|---|---|
| Gmail / Google Workspace | `smtp.gmail.com` | 587 (STARTTLS) | `imap.gmail.com` | 993 (TLS) |
| Microsoft 365 / Outlook.com | `smtp.office365.com` | 587 (STARTTLS) | `outlook.office365.com` | 993 (TLS) |
| Zoho Mail | `smtp.zoho.com` | 587 (STARTTLS) | `imap.zoho.com` | 993 (TLS) |
| Yandex | `smtp.yandex.com` | 465 (SSL) | `imap.yandex.com` | 993 (TLS) |
| Postfix/Dovecot propio | `mail.tu-dominio.com` | 587 | `mail.tu-dominio.com` | 993 |

### 2.3 Reiniciar el servicio mail para aplicar

```bash
$ cd /opt/verbara/platform
$ alias dc='docker compose -f docker/docker-compose.reference-smb.yml --env-file docker/.env.reference-smb'
$ dc restart mail
$ dc logs -f mail
```

Buscar en los logs:
```
info: Verbara.Platform.Mail.SmtpClient[0]
      SMTP client initialized for smtp.gmail.com:587 (TLS=true)
```

Con `IMAP_ENABLED=false` (el default) el servicio mail también registra `IMAP inbound poller disabled (Imap:Enabled=false)` — es lo esperado si no usás CSAT por email (§2.6).

### 2.3b Entregar el correo entrante al webhook

El canal recibe cada correo como **MIME crudo** por HTTP: `POST http://{server-ip}/api/v1/webhooks/{tenant}/email` (a través del gateway; `{tenant}` es tu tenant Customer, ej. `mi-empresa`). Configurá el MDA del buzón `soporte@` (Postfix `pipe` + `curl --data-binary @-`, o el "inbound parse"/forward-to-HTTP de tu proveedor de email) para que entregue ahí cada mensaje. El webhook responde 404 mientras el canal Email no esté habilitado para ese tenant (paso 2.4). Tamaño máximo por mensaje: 1 MB.

### 2.4 Habilitar el canal Email en el admin UI

1. `/admin/channels` → row `Email` → **Habilitar**.
2. Modal:
   - **Display name:** `Email Soporte`
   - **From address:** `soporte.verbara@gmail.com` (debe matchear `SMTP_FROM`)
   - **From name:** `Soporte ACME Corp`
   - **Inbox account:** `soporte.verbara@gmail.com`
   - **Default queue:** `Atención General`
   - **Threading mode:** `In-Reply-To` (default — recomendado)
3. **Guardar**.

### 2.4b Quién recibe los emails — membership ejecutivo

Cuando un email entrante aterriza en una queue, Verbara selecciona el agente desde el **pool ejecutivo** de `queue_memberships`. Desde Phase B de ADR-0026, esta tabla es la fuente de verdad ejecutiva para TODOS los canales — voz **y** digital, incluido Email. Reglas:

- El agente debe ser miembro de la queue (row presente en `queue_memberships`).
- `IsExcluded` debe ser `false`.
- `AllowedChannels` debe ser `NULL` (todos los canales) o contener `"Email"` (case-insensitive).
- El agente debe estar disponible (presencia: `Available` + capacity disponible).

Si querés que un agente reciba **sólo** Email (y nada de voz/chat), editá su membership en `/admin/agents/{agentId}/queues` y dejá `Allowed channels = Email`. El badge "Digital only" confirma que ese agente no va a recibir llamadas (Asterisk no lo timbrará en `queue_members`). Un agente con `AllowedChannels=NULL` recibe todos los canales que la queue acepta — comportamiento "all-channels".

> 💡 La **Default queue** del paso 2.4 decide **a qué queue** entra el email. La membership decide **qué agente dentro de esa queue** lo atiende. Son dos capas independientes — si el email entra a la queue pero no se ofrece a ningún agente, revisá las memberships antes que el routing.

### 2.5 Probar round-trip

**Enviar correo entrante** desde una cuenta personal:

```
To:      soporte.verbara@gmail.com
From:    tu-cuenta-personal@gmail.com
Subject: Prueba de canal email Verbara
Body:    Hola, esto es un mensaje de prueba para validar el canal.
```

Esperar a que el MDA lo entregue al webhook (§2.3b). Validar:

> **Importante (ADR-0027):** canales/colas/agentes/conversaciones viven en el **Customer**, no en `platform`. Usá el token del **Customer Admin** (login del paso 2 del setup inicial) y `X-Tenant-Id: mi-empresa`. Si pegás contra `X-Tenant-Id: platform`, recibís **HTTP 409** — el tenant `platform` es administrativo y no maneja recursos operacionales por diseño.

```bash
$ TOKEN={el-accessToken-del-Customer-Admin}     # del login del setup inicial
$ curl -sS -H "Authorization: Bearer $TOKEN" -H "X-Tenant-Id: mi-empresa" \
    "http://{server-ip}/api/v1/conversations?channelType=Email&limit=5" | jq '.[0]'

{
  "id": "conv_01HX...",
  "channelType": "Email",
  "state": "Queued",
  "subject": "Prueba de canal email Verbara",
  "contact": { "email": "tu-cuenta-personal@gmail.com" }
}
```

En la UI: como `agente1` → `/agent/queue` → la conversación aparece. **Aceptarla** → escribir respuesta `"Hola, esto es la respuesta del agente"` → **Enviar**.

Revisar el inbox de `tu-cuenta-personal@gmail.com`:
```
From:    soporte.verbara@gmail.com (Soporte ACME Corp)
Subject: Re: Prueba de canal email Verbara
Body:    Hola, esto es la respuesta del agente
```

✅ Round-trip OK.

### 2.6 Respuestas CSAT por email (poller IMAP — opcional)

Las encuestas de satisfacción (CSAT) por email salen con `Reply-To: csat+<token>@CSAT_REPLY_TO_DOMAIN`. El **poller IMAP del servicio mail** lee el buzón que recibe esas respuestas, verifica `<token>` con `CSAT_REPLY_TOKEN_SECRET` (el mismo secreto con el que el Api lo firmó) y le entrega la calificación al Api en su puerto interno (`http://platform-api:5001`, el único en el que responden las rutas de servicio; autorizado con `SERVICE_KEY`). Necesita la licencia Pro que habilita CSAT; sin ella el Api responde 402 y la respuesta no se registra.

1. Elegí un dominio (o subdominio) para las respuestas y hacé que **`csat+<cualquier-cosa>@` ese dominio llegue a un buzón** (plus-addressing o catch-all). Si no llegan al buzón, nunca se capturan.
2. Editá `.env.reference-smb`:

```env
IMAP_ENABLED=true
CSAT_REPLY_TO_DOMAIN=csat.tu-empresa.com
# IMAP_TENANT_ID=                  # el tenant Customer de esas respuestas; sin definir = CUSTOMER_TENANT_ID
IMAP_HOST=imap.gmail.com
IMAP_PORT=993
IMAP_USE_TLS=true
IMAP_USER=csat@tu-empresa.com
IMAP_PASSWORD={app-password-del-buzon}
```

> ⚠️ Con `IMAP_ENABLED=true`, el servicio mail **no arranca** si falta `IMAP_HOST`, `IMAP_USER`, `IMAP_PASSWORD` o el tenant (`IMAP_TENANT_ID` o `CUSTOMER_TENANT_ID`), y nombra el que falta en su log. Mientras no arranca tampoco sale ningún email (SMTP ni Graph): completalos o volvé a `IMAP_ENABLED=false`.

3. Recrear mail y Api (`CSAT_REPLY_TO_DOMAIN` lo lee el Api): `dc up -d mail platform-api`.
4. En los logs del mail, cada pasada del poller registra:

```
IMAP mailbox drained: tenant=mi-empresa processed=0
```

`IMAP poll failed: tenant=… host=…` → host/puerto/credenciales mal, o el proveedor bloquea IMAP.

## 3. Camino B — Microsoft 365 OAuth (Graph API)

Si tu cliente usa M365 corporativo y prefiere OAuth sobre App Password (más seguro, auditable, revocable individualmente):

### 3.1 Registrar app en Microsoft Entra ID

1. Login a `https://entra.microsoft.com/` con cuenta admin del tenant.
2. **App registrations → New registration**:
   - Name: `Verbara Platform`
   - Supported account types: `Accounts in this organizational directory only`
   - Redirect URI: dejar vacío por ahora
3. Copiar:
   - **Application (client) ID** → `MS_CLIENT_ID` en `.env`
   - **Directory (tenant) ID** → `MS_TENANT_ID` en `.env`
4. **Certificates & secrets → New client secret** → copiar el value → guardarlo en password manager (sólo se muestra una vez).
5. **API permissions → Add → Microsoft Graph → Application permissions**:
   - `Mail.Send` (enviar mail como app)
   - `Mail.ReadWrite.All` (leer y marcar como leído los mails del buzón configurado)
6. **Grant admin consent** para el tenant (botón verde arriba de la lista de permisos).

### 3.2 Editar `.env.reference-smb`

```env
# Microsoft Graph OAuth
MS_CLIENT_ID={tu-application-id}
MS_TENANT_ID={tu-directory-tenant-id}
MS_CLIENT_SECRET={el-secret-del-step-3.1.4}
MS_MAIL_USER=soporte@tu-empresa.com    # buzón M365 desde el cual mandar/leer

# Dejar SMTP vacío — Graph reemplaza el envío SMTP
# SMTP_HOST=
```

> El mail microservice detecta automáticamente que `MS_CLIENT_ID` está seteado y prefiere Graph sobre SMTP. El poller de respuestas CSAT (§2.6) sigue usando IMAP. No es necesario un flag explícito.

### 3.3 Reiniciar mail

```bash
$ dc restart mail
$ dc logs -f mail | grep -i graph
info: Verbara.Platform.Mail.GraphMailClient[0]
      Microsoft Graph client initialized for tenant {tenantId}, mail user soporte@tu-empresa.com
```

Resto del flujo es idéntico al Camino A (habilitar canal + probar round-trip).

## 4. Camino C — Gmail OAuth2

Más complejo que SMTP+App Password porque Google requiere:
1. Crear proyecto en GCP Console.
2. Habilitar Gmail API.
3. Crear Service Account con domain-wide delegation (sólo Google Workspace, NO funciona con cuentas gratis @gmail.com).
4. Autorizar los scopes `https://mail.google.com/` en Admin Console del workspace.
5. Descargar el JSON de la service account y mountarlo en el container `mail`.

Para el detalle paso a paso ver `docs/specs/email-oauth-google.md` (en este repo). Recomendamos **NO usar este flujo en SMB** — el camino A con App Password es ~20× más simple y la seguridad es comparable.

## 5. Configurar threading + auto-acknowledge (avanzado)

### 5.1 Modos de threading

| Modo | Cómo funciona | Cuándo usar |
|---|---|---|
| `In-Reply-To` | Match por header `In-Reply-To` o `References` del correo entrante con el `Message-ID` de la respuesta saliente | **Default — recomendado** |
| `SubjectMatch` | Match por subject normalizado (sin `Re:`/`Fwd:`/etc.) | Cuando el cliente rompe headers (ej. clientes web viejos) |
| `Per-Email` | Cada email entrante = nueva conversación (sin agrupar) | Casos donde cada email es un ticket nuevo |

Cambiar (config de canal = recurso operacional → Customer tenant + Customer Admin token; usa **PUT**, no PATCH):
```bash
$ curl -sS -X PUT http://{server-ip}/api/v1/admin/channels/email \
    -H "Authorization: Bearer $TOKEN" -H "X-Tenant-Id: mi-empresa" \
    -H "Content-Type: application/json" \
    -d '{"threadingMode": "SubjectMatch"}'
```

### 5.2 Auto-acknowledge (responder automático "recibimos tu mensaje")

```bash
$ curl -sS -X PUT http://{server-ip}/api/v1/admin/channels/email \
    -H "Authorization: Bearer $TOKEN" -H "X-Tenant-Id: mi-empresa" \
    -H "Content-Type: application/json" \
    -d '{
      "autoAck": true,
      "autoAckSubject": "Recibimos tu mensaje",
      "autoAckBody": "Hola, recibimos tu mensaje y te responderemos pronto. Ticket #{conversationId}."
    }'
```

El placeholder `{conversationId}` se sustituye con el ID corto de la conversación.

## 6. Catch-all y direcciones múltiples

Si tu cliente usa varias direcciones (`soporte@`, `ventas@`, `cobros@` — todos al mismo buzón con regla MX catch-all), el routing por canal se resuelve vía configuración (`InboundRoutingOptions.ChannelQueueMapping`) o, para reglas más finas por To-address, vía un Flow de routing en `/admin/flows`.

<!-- TODO(NEEDS-VERIFICATION): no existe un endpoint REST `POST /api/v1/admin/routing/inbound`
     ni `/dialer/inbound-routes`. El routing channel→queue es config-based
     (InboundRoutingOptions.ChannelQueueMapping) o vía Flows (/admin/flows).
     Documentar el flujo exacto de routing por To-address una vez confirmado el
     mecanismo soportado (config en .env vs. nodo de Flow). NO inventar curl. -->

Mientras tanto, la **Default queue** del canal (paso 2.4) recibe todos los emails entrantes. Si necesitás que `ventas@` y `cobros@` vayan a queues distintas, abrí un caso de configuración con el equipo de plataforma o usá un Flow en `/admin/flows`.

## 7. Troubleshooting

### Síntoma: el mail entrante no aparece en la queue

```bash
# 1. Verificar que el MDA entrega al webhook (§2.3b): el log del gateway muestra el POST
$ dc logs --tail 100 nginx-gateway | grep 'webhooks/.*/email'
# 404 → el canal Email no está habilitado para ese tenant (o el tenant del path es otro)
# 413 → el mensaje supera 1 MB
# Ninguna línea → el MDA no está llamando al webhook (revisá su configuración)

# 2. Verificar que llegan al pipeline
$ dc logs --tail 100 platform-api | grep -i email
info: Verbara.Platform.Channels.Email[0]
      Created conversation conv_01HX... from email msg-id <abc@gmail.com>

# 3. Si llega a la queue pero NO se ofrece a ningún agente → revisar el membership-gate.
#    Un agente recibe emails de esa queue SÓLO si tiene un row en queue_memberships
#    (IsExcluded=false) con AllowedChannels = NULL o que contenga "Email".
$ curl -sS -H "Authorization: Bearer $TOKEN" -H "X-Tenant-Id: mi-empresa" \
    "http://{server-ip}/api/v1/admin/agents/agente1/queue-memberships" | jq
# Si AllowedChannels excluye "Email" (ej. ['WebChat']) → editá en
# /admin/agents/{agentId}/queues y agregá el chip "Email" (o dejá NULL = all-channels).
```

### Síntoma: el mail de respuesta no sale

```bash
$ dc logs --tail 50 mail | grep -i smtp
info: Verbara.Platform.Mail.SmtpClient[0]
      Sent message to recipient@gmail.com (msg-id <def@verbara>)

# Si dice "SMTP timeout" → puerto SMTP bloqueado por firewall del HOSTER (residential ISPs
# bloquean 25 outbound — pero 587 STARTTLS suele estar abierto)
# Si dice "Authentication required" → SMTP_PASSWORD wrong

# Forzar un test envío:
$ docker exec verbara-mail dotnet Verbara.Platform.Mail.Cli.dll \
    send-test --to recipient@gmail.com
```

### Síntoma: threading roto (cada reply abre conversación nueva)

Causa típica: el cliente web del usuario remoto reescribe `In-Reply-To`. Cambiar a `SubjectMatch` (ver §5.1) suele resolverlo.

## Próximo paso

→ [06-canal-voz-sip.md](06-canal-voz-sip.md) — el manual más extenso. Configurar el canal de voz con trunk SIP, WebRTC para agentes, y validación de audio bidireccional.
