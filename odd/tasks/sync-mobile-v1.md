# Mobile v1 (React Native + Expo) — offline-first POS

**Objective:** implementar la app móvil v1 del handoff 06 (pairing/login offline, catálogo y listas completas sin internet, alta/edición de producto sin costo, ventas offline con pagos duales/mixto, historial y sync) en `Mobile.Client/`, sin tocar el instalador (07) ni el backend salvo el contrato OpenAPI.
**Branch:** `V0.20-mobile-remoto`. **Delivery:** work-unit commits; sin push/PR/merge. **Runners:** `dotnet build/test` (backend), `npm test`/`tsc`/`expo export` (mobile).

## Specs

- **S1 (alcance).** Implementar la app móvil v1: pairing/login offline, catálogo y listas completas sin internet, alta/edición de producto (SIN costo offline), ventas offline con pagos duales/mixto, historial y sync. Cita: "Implementá la app móvil v1 con React Native + Expo: pairing/login offline, catálogo y listas completas sin internet, alta/edición de producto (SIN costo offline), ventas offline con pagos duales/mixto, historial y sync."
- **S2 (stack).** React Native + Expo con TypeScript; `expo-sqlite` como store local; `expo-camera` para códigos de barras; contratos generados desde OpenAPI, no DTOs HTTP a mano. Distribución interna Android (APK/EAS); iOS no se valida en v1.
- **S3 (pairing).** Vincular por QR (payload `{base}/?paired=true&pair={token}`) o por URL manual + código corto, con `POST /api/pairing/claim` (deviceName, platform, fingerprint, cédula, password, code/token) y `POST /api/auth/login`; guardar `deviceId`, token, usuario y rol. TLS obligatorio fuera de LAN; no romper el pairing LAN existente.
- **S4 (auth offline, D14).** Token cacheado + PIN local con hash y ventana configurable default 72 h; RBAC congelado; bloqueo tras intentos fallidos; operaciones sensibles (settings/usuarios/precios masivos) exigen online. Una sesión/token vencido se resuelve online; el PIN no prolonga el JWT.
- **S5 (catálogo).** Snapshot completo local (productos activos/inactivos no borrados, categorías/jerarquía, variantes/padre-hijo, stock informativo, precios retail/wholesale/versión activa, settings y tasa BCV) con páginas, checksum y cursor. Búsqueda por nombre/SKU/código, filtro por categoría, visibilidad de stock y precios sin internet.
- **S6 (producto offline).** Alta/edición local con UUIDv7 y outbox `Product`/`ProductPriceVersion`; dedupe por SKU normalizado al sincronizar (merge visible). El formulario **no** expone costo. Precios retail/wholesale y márgenes; cambio de precio = versión nueva append-only, nunca UPDATE in-place.
- **S7 (venta offline).** Carrito local con listas retail/wholesale, descuento por precio manual solo Admin/Manager, snapshot de tasa y de precio; pagos múltiples USD/Bs.S (mixto), cobertura dual y vuelto; sin impresión ni número fiscal; venta completa aunque el hub no responda.
- **S8 (historial).** Historial local por día de negocio (búsqueda por texto y día), estados pendiente/confirmada/cuarentena, sin duplicados durante reintentos; corrección de día de negocio del hub aplicada al historial.
- **S9 (sync).** Outbox append-only idempotente por `clientChangeId`, push por fases (Product primero), pull por cursor, reintentos con backoff, resultado por ítem (`applied|duplicate|conflict|rejected`), estado visible (pendientes, errores, última sync, reintentar) y dispositivo revocado/sesión vencida manejados.
- **S10 (contratos).** Generar tipos desde `openapi/commandcenter.openapi.json` con `openapi-typescript`; los payloads internos de `JsonElement` (Product, ProductPriceVersion, Sale) se documentan y tipan contra los handlers del backend, cubiertos por tests de forma.
- **S11 (reglas financieras).** Solo `decimal` (Decimal.js) para dinero; redondeo AwayFromZero digital 2, techo Bs.S canónico, reglas cash Bs.S (entero/5/10) con never-round-down, tasa > 0, vuelto = exceso en Bs.S; historial no se recalcula con tasa nueva.
- **S12 (RBAC).** Cashier vende/consulta; Admin/Manager crean/editan producto y precios. Driver no opera la app. El rol se congela al vincular y se refresca al re-login online.
- **S13 (evidencia).** Tests unitarios del stack móvil (dominio, store SQLite real, sync contra fake hub, auth), `tsc --noEmit`, bundle `expo export`, build backend 0/0 y suite sin regresiones nuevas; E2E en hardware real queda como paso manual documentado si no hay dispositivo.
- **S14 (docs).** ANEXO en `docs/reporte.txt`, mapa de paridad actualizado con evidencia, README de la app (pairing, TLS, APK, límites), commits en `V0.20-mobile-remoto`.
- **S15 (límites).** No tocar 07 (instalador) ni el backend salvo metadatos del contrato OpenAPI. Cita: "No toques 07 (instalador) ni el backend salvo el contrato OpenAPI." No push/PR/merge sin autorización.
- **S16 (fuera de alcance v1).** Caja chica, crédito/CxC, cierres, reportes, usuarios, settings mutables, devoluciones avanzadas, impresión, sync de costo, OCR/facturas de proveedor.

## Tasks

- [x] T1 Contrato OpenAPI (metadatos pairing/payment methods) + scaffold Expo + tipos generados. (S2, S10, S15)
- [x] T2 Store SQLite: esquema, driver Expo/Node, snapshot, lecturas de catálogo, outbox/meta, apply de pull. (S5, S8, S9)
- [x] T3 Dominio: dinero/redondeo, día de negocio, draft de venta, payloads Product/Price/Sale, checksum, UUIDv7. (S6, S7, S11)
- [x] T4 Auth offline: pairing/claim/login, PIN PBKDF2, ventana, bloqueo, RBAC congelado. (S3, S4, S12)
- [x] T5 Sync engine: snapshot + checksum, push por fases, pull/cursor, backoff, merge, revocación. (S9)
- [x] T6 Pantallas: pairing, PIN, catálogo/detalle/editor, scanner, venta/pagos/vuelto, historial, sync. (S1, S5, S6, S7, S8, S9)
- [x] T7 Tests: dominio, store SQLite, sync fake, auth, payloads. (S13)
- [x] T8 Docs: README móvil, ANEXO CXVI, mapa de paridad. (S14)

## Log

### L1 — Pedido original (verbatim)

Leé completos docs/handoffs/2026-12-03-sync-00-plan-maestro.md y docs/handoffs/2026-12-03-sync-06-app-movil.md (06). Implementá la app móvil v1 con React Native + Expo: pairing/login offline, catálogo y listas completas sin internet, alta/edición de producto (SIN costo offline), ventas offline con pagos duales/mixto, historial y sync. No toques 07 (instalador) ni el backend salvo el contrato OpenAPI. Seguí AGENTS.md: build/tests del stack, ANEXO en docs/reporte.txt y commit en V0.20-mobile-remoto. No push/PR/merge sin autorización. Reportá archivos, tests, evidencia y riesgos.

### Decisiones

- El backend ya expone OpenAPI en Development; se agregaron solo `[ProducesResponseType]` a `PairingController` (info/claim) y `PaymentMethodsController` (active/get) para que el contrato incluya las respuestas que el móvil consume. No se modificó lógica ni rutas.
- `openapi/commandcenter.openapi.json` se generó con `dotnet-getdocument` sin PostgreSQL (el generador omite la inicialización de BD) y `src/api/schema.d.ts` con `openapi-typescript@7.13.0`.
- Los payloads de sync viajan como `JsonElement`; no son generables desde OpenAPI. Se tipan en `src/api/payloads.ts` contra los handlers (`CatalogSyncPayload`, `ProductPriceVersionSyncHandler`, `SaleSyncPayload`) y se cubren con tests de forma.
- Navegación sin router externo: shell con estado (Vincular → PIN/Login → Catálogo/Venta/Historial/Sync) para minimizar dependencias; el template de Expo no impone Expo Router al no usarse.
- Store local espeja el esquema/contrato del desktop 04-A/B/C (mismas tablas y semántica de decimales TEXT), sin compartir código entre stacks.
- La app móvil usa la tasa BCV del snapshot y el último día de negocio confirmado; sin cierre local usa fecha de Venezuela (UTC-4).
- El checksum del snapshot se verifica con `lossless-json` sobre el texto crudo de la respuesta para preservar la escala decimal .NET; `JSON.parse` solo alimenta el modelo.
- El JWT del hub expira a las 12 h por configuración; la ventana offline del PIN (72 h) no extiende el token. Tras expirar, el sync exige re-login online. Documentado como riesgo.

### L2 — Evidencia de cierre (2026-12-09)

- Commits en `V0.20-mobile-remoto`: `e98c8bac` (contrato OpenAPI), `e440f31b` (app móvil), `93ddb1a5` (tests) y el commit de documentación de este cierre.
- `dotnet build CommandCenter.slnx -c Release`: 0 errores / 0 advertencias (SDK 10.0.404).
- `dotnet test CommandCenter.Tests -c Release`: 4797/4864; los 67 fallos son del carril PostgreSQL real sin `TEST_POSTGRES_CONNECTION` (misma línea base de 04-C). Sin fallos nuevos.
- `npm test` en `Mobile.Client`: 32/32. `npm run typecheck`: 0 errores. `expo export --platform android`: 689 módulos, bundle 2 MB.
- Checksum móvil validado contra un valor generado por `Core.Common.SyncSnapshotChecksum.Compute` (fixture decimal scale 2; test `snapshot checksum matches .NET SyncSnapshotChecksum`).
- OpenAPI generado sin PostgreSQL con `dotnet-getdocument` (el generador solo construye el host); `openapi-typescript@7.13.0` produjo `src/api/schema.d.ts`.
- Pendiente manual: E2E en teléfono real, modo avión físico, pairing por internet con TLS real y APK/EAS firmado. No se tocó 07 ni lógica del backend.
