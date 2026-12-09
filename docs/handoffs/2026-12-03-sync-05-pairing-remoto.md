# Handoff 05 — Vínculo remoto de dispositivos por internet

**Rama:** `V0.20-mobile-remoto`
**Fecha:** 2026-12-03
**Sesiones:** 1
**Estado:** listo para implementar (depende del handoff 01)
**Alcance:** Backend .NET + Desktop: pairing por internet, registro y revocación de dispositivos, TLS/túnel.
**Lee primero:** plan maestro (D1, D10) y `Backend.API/Controllers/PairingController.cs`.

---

## 1. Estado actual (no romper)

- `GET /api/pairing/info`: anónimo solo desde loopback/LAN; remoto exige Admin/Manager autenticado + security stamp; sin HTTPS devuelve 503 (`PairingController.cs:60-103`).
- `POST /api/pairing/claim`: token efímero de 192 bits, TTL 10 min, single-use (`NetworkDiscoveryService.cs:51-116`); **rechaza IPs no privadas** (`PairingController.cs:132-137,161-175`).
- QR solo anuncia IPs privadas RFC1918; filtra VPN/Tailscale/WireGuard (`NetworkDiscoveryService.cs:44-49`).
- No existe registro de dispositivos ni revocación por dispositivo.

## 2. Objetivo

Permitir que una PC secundaria o un teléfono se vinculen **desde internet** con un código/sesión, sin depender de la misma LAN, manteniendo el camino LAN actual.

## 3. Diseño

### 3.1 Endpoint del hub

- El hub debe ser alcanzable por internet: elegir una de estas vías y documentarla:
  - **Túnel/VPN** (WireGuard/ZeroTier/Tailscale). Ojo: Tailscale usa `100.64/10`, que **no** pasa `IsPrivateOrLocalAddress`; si se elige, ampliar la validación de forma explícita y auditada, o mantener el claim solo para WireGuard `10.x`.
  - **Reverse proxy con TLS** en la LAN (Caddy ya tiene ejemplo en `deploy/caddy/Caddyfile.example` y `docs/REVERSE_PROXY.md`).
  - **Endpoint público** con DNS + certificado válido.
- Sin TLS no se habilita vínculo remoto (mantener 503).

### 3.2 Código de vínculo

- Código corto legible (ej. 8 caracteres) mapeado a un token seguro; TTL configurable (default 10–15 min).
- Usos: 1 por dispositivo o N configurable; default 1. Todo consumo se audita.
- El código no viaja en logs ni en la URL del QR más allá del payload efímero actual.

### 3.3 Registro de dispositivos

- Alta en `SyncDevice` (handoff 01): nombre, plataforma, `deviceId`, fingerprint, usuario que vinculó, `LastSeenAtUtc`, estado.
- `POST /api/sync/devices/{id}/revoke` (Admin) corta push/pull y borra tokens locales en el siguiente contacto.
- Endpoint de listado para Admin: dispositivos activos/revocados.
- Un dispositivo revocado no puede re-vincularse sin un código nuevo.

### 3.4 Seguridad

- Rate limiting en `claim` y `info` (por IP y por código).
- Validar `X-Forwarded-For` solo desde proxies conocidos; no confiar en headers arbitrarios.
- Mantener `must_change_password` y security stamp para accesos remotos.
- Auditar: código emitido, claim exitoso/fallido, revocación.
- El código de vínculo no otorga rol: el usuario se autentica después (o se vincula a un usuario existente según el flujo que se elija; documentar).

## 4. UI mínima

- Desktop `PairingQrDialog`: mostrar código/QR, estado de vínculo y opción de copiar endpoint.
- Admin: lista de dispositivos con revocar.
- Web: no es requisito; si se agrega, reutilizar endpoints.

## 5. Tests

- `Claim_FromPublicIp_WithoutTls_Rejected`.
- `Claim_FromPublicIp_WithTlsAndValidCode_Accepted`.
- `Claim_ExpiredToken_Rejected`.
- `Claim_SingleUse_SecondClaimRejected`.
- `Claim_RevokedDevice_Rejected`.
- `PairingInfo_Remote_RequiresAdminAndStamp`.
- `ForwardedHeaders_SpoofedByClient_StillForbidden`.
- `RateLimit_Claim_BlocksBruteForce`.

## 6. Acceptance criteria

- [ ] Un teléfono en datos móviles logra vincularse con TLS + código válido.
- [ ] La LAN sigue funcionando igual que hoy.
- [ ] Dispositivo revocado no puede sincronizar.
- [ ] Sin TLS, remoto sigue bloqueado (503).
- [ ] Auditoría de emisión/claim/revocación.
- [ ] Build 0/0, tests; ANEXO y commit.

## 7. Fuera de alcance

- Implementar el túnel/proxy (documentar, no desplegar).
- SSO/2FA.
- App móvil (handoff 06).

## 8. Checklist de cierre

- [ ] Documentar la vía de exposición elegida en `docs/INSTALLATION-advanced.md` o `docs/REVERSE_PROXY.md`.
- [ ] Probar claim desde fuera de la LAN (o simularlo con proxy).
- [ ] ANEXO + commit.
