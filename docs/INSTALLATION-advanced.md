# Guía Avanzada — Backup, Runbooks, Estrés y Piloto

> Operaciones avanzadas: backup/restore, runbooks de emergencia, prueba de estrés y plan del piloto.

---

## 6. Sugerencias Adicionales

- **Auto-crear la BD** elimina incidentes 503: la instalación pasa a ser "copiar, registrar, arrancar".
- **Rotar `Admin123!`** en producción: el cambio de contraseña forzado cubre la exposición inicial.
- **Acceso de dispositivos externos:** limitar `remoteip` a IP concreta en lugar de `localsubnet`.
- **Vínculo de dispositivos por internet:** el pairing remoto exige TLS; expóngalo con reverse proxy, certificado confiable y `ForwardedHeaders:KnownProxies`, y revise `Pairing:*` y los límites de tasa. Detalle y flujo completo en `docs/REVERSE_PROXY.md`.
- **HTTPS real:** importar `.cer` en almacén raíz de confianza de cada caja.

### Windows Defender / SmartScreen

1. Desbloquear con `Unblock-File` si los binarios llegan descargados.
2. Excluir procesos específicos en Microsoft Defender (recomendado sobre exclusión de carpetas):
   ```powershell
   Add-MpPreference -ExclusionProcess "Backend.API.exe"
   Add-MpPreference -ExclusionProcess "UpdaterService.exe"
   Add-MpPreference -ExclusionProcess "nssm.exe"
   ```

---

## 7. Operación sin Conexión (Tasa BCV Manual)

Si el puesto queda sin red:

1. **Desactivar auto-sync:** `BcvSettings:AutoSyncIntervalMinutes` = `0`
2. **Ingresar tasa manualmente:**
   ```http
   POST http://localhost:5000/api/exchange-rate
   Authorization: Bearer <token-admin>
   Content-Type: application/json
   { "value": 73.25 }
   ```
3. Si la red se recupera: `POST /api/exchange-rate/sync-bcv` o reactivar auto-sync.
4. **Integridad:** la tasa del día queda como `AppliedRate` persistida; el historial nunca se recalcula.

---

## 8. Backup Automático de PostgreSQL

Tarea programada `Sistema POS - Backup PostgreSQL` (diaria 03:00):

- Volcado `custom` (`pg_dump -Fc`) con compresión máxima
- Retención de 14 días
- Credenciales desde `secrets.json` (nunca por CLI)

### Restauración (handoff 07)

Operación **destructiva**: `pg_restore` corre con `--clean --if-exists` y exige `-Force`.

```powershell
# 1) Identificar el volcado (la tarea diaria deja los .dump en C:\Backups\CommandCenter)
$backup = Get-ChildItem "C:\Backups\CommandCenter\*.dump" | Sort-Object LastWriteTime -Descending | Select-Object -First 1

# 2) Restaurar (detiene/reinicia PosBackendService y crea la base si falta)
powershell -ExecutionPolicy Bypass -File "C:\Program Files (x86)\Sistema POS Administrador\tools\restore-postgres.ps1" `
    -DumpFile $backup.FullName -Force

# 3) Verificar
Invoke-RestMethod "http://localhost:5000/health"
```

El script lee las credenciales de `BackendAPI\secrets.json` (nunca por argv), restaura en
una sola transacción (`--single-transaction`: todo o nada), verifica
`__EFMigrationsHistory` y reinicia el servicio aunque falle. En un hub congelado o una VM
de restore se puede usar `-SkipServiceControl`. Si el restore se ejecuta sobre una base en
uso, detener antes cualquier otro cliente/consola.

**Prueba de restore:** en VM limpia, instalar el hub, restaurar el volcado, verificar
`/health`, login y una venta. Registrar versión de Windows/PostgreSQL y el resultado en el
ANEXO de la sesión. La prueba real queda pendiente cuando no hay PostgreSQL disponible en
la estación de trabajo.

### 8.1 PostgreSQL local del hub (handoff 07-C)

El instalador del rol Hub puede descargar e instalar PostgreSQL 16 automáticamente.
No se empaqueta en el setup: se descarga desde
`https://get.enterprisedb.com/postgresql/postgresql-16.6-1-windows-x64.exe`
(SHA-256 `579aaf53ccf287ffafd901b992bc8b987d3f9f98af2651b2f695dc2d5eb345a6`).

- **Ubicación:** `{app}\PostgreSQL` (datadir `{app}\PostgreSQL\data`); servicio
  `postgresql-x64-16` con cuenta `NT AUTHORITY\NetworkService`; puerto 5432; base
  `CommandCenterDb`.
- **Idempotencia:** si PostgreSQL/servicio/base ya existen, el setup los reutiliza.
  La contraseña efectiva se toma de `BackendAPI\secrets.json` o de
  `postgres-install.state` (ACL SYSTEM/Administradores) y se elimina cuando
  `secrets.json` ya contiene la conexión local.
- **Sin internet / descarga fallida:** el setup aborta antes de copiar el backend;
  no queda un servicio instalado sin base. Reintente con conexión.
- **Puerto 5432 ocupado:** el setup lo detecta antes de descargar y pide cerrar el
  otro servicio o usar PostgreSQL externo.
- **Verificación:**
  ```powershell
  Get-Service postgresql-x64-16, PosBackendService
  & "{app}\PostgreSQL\bin\psql.exe" -h localhost -p 5432 -U postgres -d CommandCenterDb -c "SELECT 1"
  & "{app}\PostgreSQL\bin\psql.exe" -h localhost -p 5432 -U postgres -d CommandCenterDb `
      -c 'SELECT COUNT(*) FROM "__EFMigrationsHistory"'
  ```
  `Configure-PosService.ps1` deja la verificación de `SELECT 1` (`--check-db`) y el
  conteo de `__EFMigrationsHistory` en `BackendAPI\logs\installer.log`.
- **Backup/restore:** `tools\backup-postgres.ps1` y `tools\restore-postgres.ps1`
  buscan `pg_dump`/`pg_restore` en `{app}\PostgreSQL\bin` antes de las rutas
  históricas de `C:\Program Files\PostgreSQL\*`.
- **Desinstalación:** el uninstaller detiene `PosBackendService` y PostgreSQL, y deja
  el servicio PostgreSQL en arranque **manual**; **no borra** `pgdata`. El retiro
  completo es destructivo y manual:
  ```powershell
  # Backup previo obligatorio; luego, si ya no necesita los datos:
  & "{app}\PostgreSQL\uninstall-postgresql.exe" --mode unattended
  Remove-Item -LiteralPath "{app}\PostgreSQL" -Recurse -Force
  ```
  En un hub real, no borre `{app}\PostgreSQL\data` sin un backup verificado.

### Respaldo de Configuración del Sitio

| Elemento | Ruta |
|---|---|
| `secrets.json` | `BackendAPI\secrets.json` |
| Certificado HTTPS | `BackendAPI\certs` (PFX + `.cer`) |
| `client_settings.json` | Carpeta del cliente en cada caja |

---

## 9. Limitaciones Pre-Piloto

- **Impresión:** recibos como PDF (no fiscal), sin impresora térmica física
- **UpdaterService:** no incluido en instalador (firma X.509 pendiente)
- **Multi-sucursal:** sin `BranchId` (intención futura)
- **Certificado HTTPS:** autofirmado, clientes ven advertencia la primera vez

---

## 10. Plan de Actualización y Rollback

### Actualización (upgrade)

1. Respaldar (`backup-postgres.ps1`)
2. Publicar nuevo Release y copiar al puesto
3. Detener servicio (`Stop-Service "PosBackendService"`)
4. Reemplazar binarios preservando `secrets.json`
5. Iniciar servicio (ejecuta `MigrateAsync()`)
6. Verificar con `/health` y smoke `MigratedSchema`

Notas de rol (handoff 07):

- **Cliente desktop:** el instalador solo escribe `%LocalAppData%\ProyectoPOS\client_settings.json`
  (en el perfil del operador que inició el setup, vía `ExecAsOriginalUser`) y preserva
  `SyncDeviceId`; actualizar el cliente no rompe el vínculo. La versión mínima
  compatible la impone el hub con `SystemSettings.MinimumClientVersion` (HTTP 426).
  Despliegue desatendido: `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /ROLE=client
  /HUBURL=https://host:5001/`; sin `/ROLE=client` el silencioso instala Hub.
- **Móvil:** actualizar el APK no requiere re-vincular; el pairing sobrevive a la
  actualización. Ver `MOBILE-DISTRIBUTION.md`.
- **Cambio de rol:** desinstalar e instalar de nuevo; `secrets.json` y la base PostgreSQL
  se conservan. Si el hub usaba PostgreSQL local, el uninstaller detiene el servicio y
  lo deja en arranque manual, pero **no borra** `{app}\PostgreSQL\data` (§8.1).

### Rollback

- **Sin cambio de esquema:** reemplazar binarios por versión anterior
- **Esquema aditivo:** degradar binarios (base compatible hacia atrás)
- **Revertir datos:** restaurar volcado previo con `restore-postgres.ps1 -Force` (§8)

---

## 11. Matriz de Configuración por Ambiente

| Parámetro | Desarrollo | QA | Producción |
|---|---|---|---|
| `ASPNETCORE_ENVIRONMENT` | Development | Production | Production |
| `ConnectionStrings` | local dev | BD QA | secrets.json |
| `AdminSeedPassword` | User Secrets | CSPRNG por sitio | CSPRNG por sitio |
| `JwtSettings.Key` | clave dev | CSPRNG 512 bits | CSPRNG 512 bits |
| `RequireHttpsMetadata` | false | false (LAN) | true si no es LAN |
| `Idempotency:RequireCashSessionAndInvoiceStage` | false (compatibilidad) | false hasta actualizar clientes | true tras el rollout |

### Secretos del entorno de desarrollo

`Backend.API/appsettings.Development.json` no debe almacenar credenciales. En Desarrollo, ASP.NET Core carga User Secrets automáticamente mediante el `UserSecretsId` del proyecto:

```powershell
dotnet user-secrets list --project Backend.API/Backend.API.csproj
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "Host=localhost;Database=CommandCenterDb;Username=postgres;Password=<secreto>" --project Backend.API/Backend.API.csproj
dotnet user-secrets set "SystemSettings:AdminSeedPassword" "<secreto aleatorio>" --project Backend.API/Backend.API.csproj
```

El almacén es local al perfil de Windows y no se publica ni se versiona. El secreto de seed solo se usa al crear una instalación nueva; cambiarlo no rota automáticamente la contraseña de un administrador que ya existe. Para Producción, conservar `secrets.json` protegido por ACL o usar el almacén seguro del sitio. El desktop usa HTTPS y pinning TOFU por host privado; para Web/móviles, el certificado debe ser confiable para el navegador o instalarse mediante el procedimiento del sitio.

### Rollout de claves de idempotencia

Las versiones actuales de WPF y Web envían `Idempotency-Key` para apertura/cierre de caja y staging de facturas proveedor. El servidor registra temporalmente las solicitudes sin clave para identificar clientes legacy, pero las acepta mientras `Idempotency:RequireCashSessionAndInvoiceStage` sea `false`. Después de actualizar toda la flota, establecerlo en `true` en `BackendAPI/secrets.json`; a partir de ahí los requests sin clave reciben `400`.

---

## 12. Checklist de Instalación por Cliente

1. PostgreSQL 16/18 instalado con usuario `postgres` y `CREATEDB` (solo en el hub),
   **o** la casilla **“Instalar PostgreSQL local (descarga, requiere internet)”** del
   instalador Hub (default; requiere internet durante el setup)
2. Puertos 5000/5001 abiertos en firewall (solo en el hub)
3. Ejecutar instalador como Administrador y elegir el rol **Hub** o **Cliente desktop**
4. Verificar servicio NSSM, firewall, `secrets.json` con ACL, certificado, backup (hub)
5. Probar `GET /health` y smoke `MigratedSchema` (hub)
6. Verificar el certificado HTTPS y su confianza en desktop y navegador/móviles; la primera conexión desktop a un certificado local queda fijada con DPAPI.
7. Cambio obligatorio de contraseña del admin
8. Cliente desktop: `client_settings.json` con la dirección HTTPS y pairing por código
9. Móvil: APK firmado instalado y vinculado (`MOBILE-DISTRIBUTION.md`)

---

## 13. Runbooks Operativos

### 13.1 Servicio backend caído
1. `Get-Service "PosBackendService"` → si `Stopped`, `Start-Service`
2. Revisar `logs\crash.log` y `logs\start.log`
3. Validar `secrets.json` y que PostgreSQL esté arriba

### 13.2 Certificado HTTPS inválido
1. `Configure-PosService.ps1` regenera el PFX
2. Verificar que `secrets.json` casa con el PFX
3. Reiniciar servicio

### 13.3 Tasa BCV no disponible
1. Fijar `AutoSyncIntervalMinutes` ≤ 0
2. Registrar tasa manual: `POST /api/exchange-rate { "value": <tasa> }`

### 13.4 Stock inconsistente
1. Revisar `StockMovements` y historial de venta
2. Ajustar manualmente con permiso Admin (`AdjustStock`)

### 13.5 Restore / rollback
- Restore: §8.1 (`pg_restore --clean --if-exists --no-owner`)
- Rollback: §10 (binarios previos o restore del volcado)

### 13.6 Backup fallando
1. Verificar tarea programada y ejecutar `backup-postgres.ps1` manualmente
2. Comprobar espacio en disco y credenciales

---

## 14. Plan del Piloto Controlado

### Alcance
- **Versión congelada:** V0.15 en UNA sucursal
- **Duración:** 1-2 semanas
- **SLOs:** RPO ≤ 24h, RTO ≤ 4h, checkout sin duplicados

### Registro Diario

| Día | Ventas | Cierres | Errores | Latencia | Backup OK | Intervenciones |
|-----|--------|---------|---------|----------|-----------|----------------|
|     |        |         |         |          |           |                |

### Criterios de Aceptación (M6)

- [ ] Cero incidentes críticos y cero pérdida de datos
- [ ] Operación dentro de los SLOs
- [ ] Backup diario OK y al menos un restore de validación
- [ ] Sin duplicados de venta/abono bajo reintentos
- [ ] Aceptación formal del cliente
