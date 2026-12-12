# Guía de Instalación — Sistema POS CommandCenter

Guía de instalación, configuración y verificación del sistema. El mismo instalador
(`dist_installer\POS_System_Setup_v1.0.0.exe`) monta el **hub** o un **cliente desktop**
según el rol que se elija en el asistente (handoff 07).

---

## 1. Roles de instalación

| Rol | Qué instala | Requisitos |
|---|---|---|
| **Hub (PC principal)** | Backend.API + PostgreSQL + servicio Windows + firewall + TLS + tarea de backup + Desktop + Web POS | PostgreSQL 16/18 externo **o** la casilla de PostgreSQL local (descarga, requiere internet), .NET runtime (los binarios son self-contained), puerto 5432 local |
| **Cliente desktop (caja / PC secundaria)** | Solo Desktop WPF + `Configure-PosClient.ps1`; se conecta al hub y opera offline | Hub accesible; no necesita PostgreSQL local |
| **Móvil (Android)** | APK firmado (React Native + Expo); se vincula por código | Ver `MOBILE-DISTRIBUTION.md` |

El instalador pregunta el rol en la primera página. **Silencioso (`/SILENT`) instala Hub**
por defecto; para desplegar cajas sin interacción use `/ROLE=client /HUBURL=https://host:5001/`
(el instalador de cliente no copia backend, PostgreSQL ni servicio). Cambiar de rol exige
desinstalar y volver a instalar (los datos del hub viven en PostgreSQL y
`BackendAPI\secrets.json`, no se borran al desinstalar).

---

> **PostgreSQL local (handoff 07-C).** En el rol Hub, la casilla
> **“Instalar PostgreSQL local (descarga, requiere internet)”** viene marcada por
> defecto. El setup descarga PostgreSQL 16 (EDB x64), verifica SHA-256, lo instala en
> `{app}\PostgreSQL`, crea `CommandCenterDb` y deja el backend arriba. Requiere
> internet durante la instalación (~340 MB); si falla, se puede reintentar. Si prefiere
> un PostgreSQL externo, desmarque la casilla y complete host, puerto, base, usuario y
> contraseña. En rol **Cliente desktop** la opción no aparece y no se instala
> PostgreSQL, backend ni servicio. Despliegue silencioso de un Hub con PostgreSQL
> local: `/VERYSILENT /SUPPRESSMSGBOXES /ROLE=hub`. `/LOCALPG=0` desactiva la
> instalación local y usa la conexión por defecto `localhost:5432/CommandCenterDb/
> postgres` (sin contraseña); para un PostgreSQL externo con otros datos, use el
> instalador interactivo (el setup no acepta credenciales de conexión por argv).

## 2. Seguridad implementada

- **Arranque robusto fail-fast + auto-creación de BD** (`Program.cs`)
- **Seed con `MustChangePassword`**: admin semilla marcado con cambio obligatorio
- **Login con cambio obligatorio**: `403` con `requiresPasswordChange`
- **Secretos**: User Secrets en Desarrollo y `secrets.json` protegido por ACL en Producción; nunca en `appsettings` versionados.

---

## 3. Convención de configuración

Fusión (orden de precedencia):

1. `appsettings.json` — compartido, sin secretos
2. `appsettings.{Environment}.json` — overrides por entorno
3. `secrets.json` — únicamente secretos (máxima precedencia)

### Qué va en cada archivo

| Archivo | Contenido | Secretos |
|---|---|---|
| `appsettings.json` | Logging, AllowedHosts, MinimumClientVersion, ServerVersion | **Ninguno** |
| `appsettings.Production.json` | AdminSeedUsername, BusinessName | **Ninguno** |
| `secrets.json` | ConnectionStrings, AdminSeedPassword, JwtSettings.Key, Kestrel cert | **Sí** — ACL |

### Formato de `secrets.json`

```json
{
  "ConnectionStrings": {
    "DefaultConnection": "Host=localhost;Port=5432;Database=CommandCenterDb;Username=postgres;Password=<secreto>"
  },
  "SystemSettings": {
    "AdminSeedPassword": "<secreto>"
  },
  "JwtSettings": {
    "Key": "<secreto>"
  },
  "Kestrel": {
    "Certificates": {
      "Default": {
        "Password": "<secreto>"
      }
    }
  }
}
```

---

## 4. Instalación del Hub (PC principal)

1. **Prerrequisitos:** runtime .NET compatible y, si usa PostgreSQL externo,
   PostgreSQL 16/18 con usuario `postgres` y permiso `CREATEDB`. Con la casilla de
   PostgreSQL local (default) solo hace falta **internet durante el setup**.
2. **Ejecutar el instalador como Administrador** y elegir **Hub**. El asistente pide:
   - la casilla **“Instalar PostgreSQL local (descarga, requiere internet)”**
     (marcada por defecto) o, si la desmarca, host, puerto, base, usuario y
     contraseña de un PostgreSQL externo;
   - credenciales del administrador inicial y nombre del negocio;
   - URL del servidor de actualizaciones.
3. El instalador descarga/verifica/instala PostgreSQL local si la casilla está marcada
   (o valida el PostgreSQL externo), crea la base si falta, valida
   `Backend.API.exe --check-db`, crea/actualiza `secrets.json` con ACL, registra el
   servicio **NSSM** (`PosBackendService`), abre firewall TCP **5000/5001** y agenda:
   - backup diario **03:00** (`tools\backup-postgres.ps1`, retención 14 días);
   - monitor de salud cada 5 minutos.
4. El backend **crea la base si no existe y aplica migraciones** al arrancar (fail-fast).
5. **TLS:** el instalador genera `BackendAPI\certs\pos-https.pfx` con los SANs del equipo
   y el puerto **5001** queda operativo. Para exponer el hub a internet o usar un
   certificado confiable, siga `REVERSE_PROXY.md` (Caddy en 8443). El vínculo remoto
   (handoff 05) **exige TLS**.
6. **Arrancar/verificar:**
   ```bat
   sc query PosBackendService
   curl http://localhost:5000/health
   ```

### Upgrade del hub

1. `.\tools\backup-postgres.ps1` (o la tarea programada) y conservar el `.dump`.
2. Desinstalar/instalar o reemplazar binarios **preservando** `BackendAPI\secrets.json`,
   `appsettings.Production.json` y `certs\`.
3. El servicio reaplica migraciones al arrancar. Rollback en
   `INSTALLATION-advanced.md` §10.

---

## 5. Instalación del Cliente desktop (caja / PC secundaria)

1. Ejecutar el instalador como Administrador y elegir **Cliente desktop**. No se instala
   Backend ni servicio; solo el Desktop WPF.
2. Ingresar la **dirección del hub** (ej. `https://192.168.1.10:5001/`) y un nombre de
   dispositivo opcional (por defecto `%COMPUTERNAME%`).
3. El instalador escribe `%LocalAppData%\ProyectoPOS\client_settings.json` **en el perfil
   del usuario que inició el instalador** (se ejecuta como usuario original, no como la
   cuenta elevada), normalizando la dirección a HTTPS (HTTP 5000 → HTTPS 5001; sin puerto
   → 5001) igual que el desktop. En upgrades **preserva** un `SyncDeviceId` existente: no
   desvincula el equipo.
4. Prueba `/health` de forma informativa. Si el hub no responde, la instalación termina
   igual y el desktop arranca en **modo offline**.
5. **Despliegue silencioso de cajas:**
   `POS_System_Setup_v1.0.0.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /ROLE=client /HUBURL=https://192.168.1.10:5001/`.
   Sin `/ROLE=client` el silencioso instala Hub (compatibilidad; agregue `/LOCALPG=0`
   si el Hub usará un PostgreSQL externo en lugar del local por descarga). Sin `/HUBURL` la
   instalación termina y la dirección se configura dentro de la app. `/SUPPRESSMSGBOXES`
   es obligatorio en despliegues desatendidos: sin él, un fallo de configuración del
   cliente puede dejar una ventana esperando confirmación.
6. **Vínculo (pairing):** el código de 8 caracteres se genera en el hub (diálogo de
   emparejamiento o `GET /api/pairing/info`) y se ingresa en la app desktop; el flujo
   completo está en `REVERSE_PROXY.md` y en el ANEXO CX. En LAN el hub acepta HTTP para
   desarrollo; fuera de loopback el vínculo remoto exige HTTPS.

> El instalador corre elevado pero configura el cliente con la identidad del usuario que
> lo inició. Si el setup se lanza como SYSTEM (RMM/servicio), no hay perfil de operador:
> configure la dirección dentro de la app o instale desde la sesión del operador.

### Verificación del cliente

| # | Prueba | Esperado |
|---|---|---|
| 1 | `type %LocalAppData%\ProyectoPOS\client_settings.json` | `ServerBaseAddress` con HTTPS del hub |
| 2 | Login online | `200` y sesión normal |
| 3 | Desconectar el hub | El desktop sigue vendiendo con el store local (modo offline) |
| 4 | Reconectar | Sync push/pull sin duplicados |

---

## 6. Distribución móvil (Android)

El APK firmado se compila con EAS Build o `expo prebuild` + Gradle; el keystore y las
credenciales **nunca** se versionan. Procedimiento completo (build, firma, versionCode,
versión mínima de servidor, instalación/actualización y permisos) en
[`MOBILE-DISTRIBUTION.md`](MOBILE-DISTRIBUTION.md).

---

## 7. Puertos, firewall y TLS

| Puerto | Uso | Exposición |
|---|---|---|
| 5000 | HTTP API + Web POS + SignalR | LAN (`localsubnet`) |
| 5001 | HTTPS API (cámara/escáner, pairing LAN) | LAN (`localsubnet`) |
| 5432 | PostgreSQL | Solo local en el hub; no exponer |
| 8443 | Caddy reverse proxy TLS (opcional) | Internet/LAN según sitio |

- Firewall: el instalador crea dos reglas idempotentes, `Sistema POS - Backend API (TCP 5000)` y
  `Sistema POS - Backend API (TCP 5001)` (la regla combinada legacy se elimina).
- Reverse proxy, certificados y `Pairing__*`: `REVERSE_PROXY.md` (no duplicar aquí).

---

## 8. Backup y restore

- **Backup automático:** tarea `Sistema POS - Backup PostgreSQL` (diaria 03:00), volcado
  `pg_dump -Fc` con retención de 14 días. Manual:
  ```powershell
  powershell -ExecutionPolicy Bypass -File "%ProgramFiles(x86)%\Sistema POS Administrador\tools\backup-postgres.ps1"
  ```
- **Restore:** operación destructiva, exige `-Force`:
  ```powershell
  powershell -ExecutionPolicy Bypass -File "C:\Program Files (x86)\Sistema POS Administrador\tools\restore-postgres.ps1" `
    -DumpFile "C:\Backups\CommandCenter\CommandCenterDb_YYYYMMDD_HHMMSS.dump" -Force
  ```
  El script detiene/reinicia `PosBackendService`, crea la base si falta, restaura en una
  sola transacción y verifica `__EFMigrationsHistory`. Detalle, retención y rollback en
  `INSTALLATION-advanced.md` §8 y §10.

---

## 9. Checklist de verificación

| # | Prueba | Esperado |
|---|---|---|
| 1 | `curl http://localhost:5000/health` | `200` con `"database":"Connected"` |
| 2 | `curl "http://localhost:5000/api/products?page=1&pageSize=5"` | `200` con items |
| 3 | `curl http://localhost:5000/api/PaymentMethods/active` | `200` con Cash/Card |
| 4 | Login con admin semilla | `403` con `requiresPasswordChange` |
| 5 | Cambio de contraseña + nuevo login | `200` y acceso normal |
| 6 | `BackendAPI/logs/start.log` | "Database Connection successful" |
| 7 | Cliente desktop vinculado + venta | Aparece una sola vez tras sync |

### Paridad instalador ↔ backend

| Regla | Instalador | Backend |
|---|---|---|
| Longitud mínima | `>= 4` | `>= 4` |
| Composición | 1 letra + 1 número | 1 letra + 1 número |
| Blacklist de comunes | no validada | sí (28 entradas) |

---

## 10. Troubleshooting

| Síntoma | Acción |
|---|---|
| Servicio no arranca | `BackendAPI\logs\start.log`, `crash.log`, `installer.log`; verificar `secrets.json` y PostgreSQL |
| `--check-db` falla (código 3) | Corregir host/puerto/credenciales o arrancar PostgreSQL; reinstalar |
| Cliente no conecta | Verificar `client_settings.json`, firewall 5001 y que el certificado sea confiable (pin TOFU en `REVERSE_PROXY.md`) |
| HTTP 426 `ClientVersionObsolete` | Actualizar desktop/móvil: el hub exige `SystemSettings.MinimumClientVersion` |
| Backup falla | Ejecutar `backup-postgres.ps1` manualmente; revisar espacio, ruta de `pg_dump` y credenciales |
| Restore falla | El volcado no se aplicó (transacción única); revisar conexiones abiertas y `pg_restore` |

---

## Archivos relacionados

- `INSTALLATION-advanced.md` — backup/restore, runbooks, estrés y piloto
- `MOBILE-DISTRIBUTION.md` — APK/EAS firmado, keystore y actualización móvil
- `REVERSE_PROXY.md` — TLS con Caddy, certificados y pairing remoto
- `monitor-health.ps1` / `docs/LAUNCH_GUIDE.md` — monitoreo (Prometheus, Grafana, UptimeRobot)
- `architecture-core.md` — arquitectura general del sistema
