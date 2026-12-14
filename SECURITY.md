# Política de Seguridad

## Reportar una Vulnerabilidad

Si descubres una vulnerabilidad de seguridad en **CommandCenter POS**, por favor **no abras un issue público**.

Repórtala de forma privada mediante:

1. **GitHub Security Advisories:** Desde la pestaña **Security → Advisories → Report a vulnerability** del repositorio en GitHub.
2. En caso de no estar habilitado el formulario privado, contacta directamente al mantenedor del repositorio (`JoJuniorGit`) indicando:
   - Descripción del fallo y componente afectado (`Backend.API`, `Desktop.Client`, `Web.Frontend`, instalador o scripts).
   - Pasos mínimos para reproducirlo o prueba de concepto.
   - Impacto potencial (por ejemplo: bypass de RBAC, exposición de secretos, manipulación de precios/totales).

## Controles de Seguridad Integrados y Buenas Prácticas

El proyecto implementa los siguientes controles por defecto; evita deshabilitarlos en producción:

- **Secretos fuera del repositorio:** Las credenciales de PostgreSQL, `JwtSettings:Key`, `AdminSeedPassword` y contraseñas de certificados PFX deben vivir únicamente en `secrets.json` protegido por ACL (o User Secrets en desarrollo).
- **Cambio obligatorio de contraseña semilla:** El usuario inicial `Admin` requiere cambio obligatorio de contraseña en el primer inicio de sesión (`403 requiresPasswordChange`).
- **RBAC estricto y Zero-Trust:** Los precios, descuentos y permisos se validan en el servidor; el rol `Driver` está restringido y bloqueado en operaciones de ventas y caja.
- **TLS / HTTPS en red local:** Usa HTTPS en puerto `5001` (vía [`scripts/create-https-cert.ps1`](scripts/create-https-cert.ps1)) o terminación TLS con Caddy en puerto `8443` ([`docs/REVERSE_PROXY.md`](docs/REVERSE_PROXY.md)), manteniendo las reglas de firewall limitadas a `localsubnet`.
