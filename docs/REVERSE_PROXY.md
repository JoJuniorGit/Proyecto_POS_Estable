# Reverse proxy TLS (Caddy) — CommandCenter POS

Caddy termina TLS en **8443** y reenvía a Kestrel en **127.0.0.1:5000**. El backend deja de escuchar en la LAN; los clientes usan `https://<host>:8443/`.

## Quick path

1. Genere el certificado del sitio:
   ```powershell
   pwsh scripts/create-https-cert.ps1 -Subject "CN=<nombre-del-equipo>"
   ```
2. Exporte el PFX a PEM para Caddy:
   ```powershell
   $env:HTTPS_CERT_PASSWORD = "<password-del-pfx>"
   pwsh scripts/export-https-pem.ps1
   ```
3. Genere y valide el Caddyfile:
   ```powershell
   pwsh scripts/setup-caddy-proxy.ps1 -CaddyExe "C:\Tools\caddy\caddy.exe"
   ```
   Agregue `-InstallService` si NSSM está disponible.
4. Configure el backend y reinicie el servicio:
   ```text
   ReverseProxy__Enabled=true
   ReverseProxy__HttpsPort=8443
   Ports__Https=8443
   ```
   En `secrets.json` o como variables de entorno del servicio. El backend queda en `127.0.0.1:5000`.
5. Apunte los clientes a `https://<host>:8443/`.

## Verification

```powershell
curl.exe -k https://localhost:8443/api/health
curl.exe http://127.0.0.1:5000/api/health
```

- El primer comando debe devolver `Healthy`.
- El segundo solo funciona en el servidor (loopback); desde otra máquina debe fallar.
- Abra el POS Web y verifique que SignalR conecta (tasa/autorizaciones) a través del proxy.
- Pruebe pairing remoto: debe seguir exigiendo autenticación y no tratar la conexión como loopback.

## Certificate trust

- **Recomendado:** certificado emitido por una CA interna o pública; navegadores y móviles confían sin instalar nada.
- Si usa el certificado autofirmado del sitio, importe el `.cer` en el almacén raíz de confianza de cada dispositivo (Windows) y como perfil/CA en móviles.
- El desktop mantiene el pin DPAPI por host. Si el certificado es autofirmado y se regenera, hay que actualizar el pin; con un certificado CA-confiable el pin no se bloquea por `SslPolicyErrors.None`.

## Vínculo remoto de dispositivos por internet (handoff 05)

El pairing dejó de ser solo LAN: un teléfono o una PC secundaria puede vincularse desde
internet **solo con TLS**. Sin TLS, `POST /api/pairing/claim` responde 503 aunque el código sea
válido. La vía soportada es la de esta guía: **reverse proxy con TLS y certificado confiable**
(Caddy en 8443 o un endpoint público con DNS + certificado); la LAN sigue funcionando igual.

1. Exponga el hub con Caddy/DNS público siguiendo el quick path de arriba.
2. Configure el endpoint que se anuncia en el QR (y que el operador puede copiar):
   ```text
   Pairing__PublicEndpoint=https://pos.midominio.com:8443
   Pairing__CodeTtlMinutes=10
   Pairing__MaxUses=1
   Pairing__MaxFailedAttempts=5
   RateLimiting__PairingClaimPerMinute=10
   RateLimiting__PairingInfoPerMinute=30
   ```
   `Pairing__PublicEndpoint` es opcional: sin él, el QR anuncia la IP LAN y el vínculo remoto
   manual usa la URL HTTPS de la LAN.
3. En el hub, abra el diálogo de emparejamiento (o `GET /api/pairing/info`): muestra el QR y un
   **código de 8 caracteres** (`ABCD-EFGH`) con vencimiento. El código resuelve al mismo secreto
   efímero; `MaxUses` permite N altas con el mismo código (default 1).
4. En el dispositivo remoto: `POST /api/pairing/claim` con
   `{ code, deviceName, platform, fingerprint, cedula, password }`. El código autoriza solo el
   alta del dispositivo; el rol proviene de las credenciales del usuario (`must_change_password`
   se rechaza igual que en el login). La respuesta trae `deviceId`.
5. El dispositivo inicia sesión normal (`POST /api/auth/login`) y usa `deviceId` en
   `/api/sync/push|pull|snapshot`.
6. Un Admin ve los dispositivos activos/revocados y puede revocarlos (`GET /api/sync/devices`,
   `POST /api/sync/devices/{id}/revoke`). Un dispositivo revocado recibe 403; el Desktop borra su
   `SyncDeviceId` local en el siguiente contacto y no vuelve a sincronizar sin un código nuevo.

Notas:

- **Túnel/VPN:** WireGuard/ZeroTier con direcciones `10.x` funcionan detrás del proxy TLS (o con
  el HTTPS del hub), no como sustituto de TLS. Tailscale usa `100.64.0.0/10`, que el claim
  clasifica como IP pública; se admite igual que cualquier pública **con TLS** y se rechaza sin
  TLS (503). No se amplió `IsPrivateOrLocalAddress` para CGNAT.
- Confíe solo en los proxies reales: `ForwardedHeaders:KnownProxies`/`KnownNetworks`. Un cliente
  que falsifica `X-Forwarded-For` conserva su IP real y el claim sin TLS sigue en 503.
- No publique el puerto 5000. El claim está limitado por IP y por código (bloqueo tras
  `Pairing:MaxFailedAttempts`); emisión, claim y revocación quedan en `logs/security-audit.log`
  sin registrar token, código ni contraseña.

## Network and security notes

- Caddy debe estar en el mismo host que Kestrel o en un host confiable. Si está en otro host, agregue su IP a `ForwardedHeaders:KnownProxies`.
- No publique el puerto 5000 en el firewall cuando `ReverseProxy:Enabled=true`.
- Caddy reenvía `X-Forwarded-For` y `X-Forwarded-Proto`; el backend los procesa antes de autenticación y rate limiting.
- Si el proxy se expone fuera de la LAN, agregue autenticación de borde, límites de tasa y TLS con un certificado público válido para el nombre DNS.
- Para activar SRE-10 después del rollout, use `Idempotency:RequireCashSessionAndInvoiceStage=true`; consulte `docs/INSTALLATION-advanced.md`.
