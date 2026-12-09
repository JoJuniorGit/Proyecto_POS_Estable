# CommandCenter POS — App móvil v1 (React Native + Expo)

App offline-first del handoff 06. Opera catálogo, precios, alta/edición de productos (sin costo),
ventas con pagos duales/mixtos, historial local, pairing y sincronización contra el hub.

## Requisitos

- Node.js 24+, npm.
- Expo SDK 58 (Android; iOS no se valida en v1).
- Hub (Backend.API) accesible por LAN o internet. El pairing remoto exige TLS; en LAN se permite HTTP
  (el APK habilita `usesCleartextTraffic` para desarrollo interno).

## Comandos

```bash
npm install
npm test          # 32 tests: dinero, payloads, store SQLite real, sync fake, auth offline
npm run typecheck
npm run bundle:android   # Metro bundle (evidencia de compilación JS)
npm start                # Expo dev server
```

APK/EAS (interno, sin tiendas):

```bash
npx eas-cli@latest build --platform android --profile preview
```

`app.json` ya define `android.package = com.commandcenter.pos.mobile`, `versionCode 1` y el plugin
`expo-build-properties` (cleartext para LAN). Para producción use HTTPS y considere desactivar
cleartext.

## Pairing

1. El hub muestra un QR y un código corto (8 caracteres, `ABCD-EFGH`) en el diálogo de emparejamiento.
2. En el teléfono: dirección del hub + código (o escanear el QR) + usuario/contraseña + nombre.
3. La app hace login online, reclama el código (`POST /api/Pairing/claim`), registra el dispositivo y
   guarda token/usuario/deviceId en `expo-secure-store`.
4. Luego define un PIN local (4–6 dígitos, PBKDF2-SHA256 con sal). Sin PIN no se entra.

El QR incluye `?paired=true&pair=<token>`; la app extrae la URL base y el secreto. El código es de un
solo uso y caduca (TTL del hub). Fuera de loopback el hub exige HTTPS.

## Auth offline (D14)

- Token cacheado + PIN con hash; ventana configurable, default **72 h** (`OFFLINE_AUTH_WINDOW_HOURS`).
- RBAC congelado al vincular: Admin/Gerente editan catálogo; Cajero vende/consulta; Chofer no opera.
- Bloqueo tras intentos fallidos: 5 fallos → 5 min, luego 10/20/40/60 min.
- El JWT del hub expira a las 12 h por configuración: el PIN no lo extiende. Si el token venció,
  las operaciones locales siguen, pero el sync exige “Iniciar sesión online” en la pestaña Sync.
- Dispositivo revocado: el hub responde 403; la app bloquea y pide re-vincular.

## Catálogo y productos

- Snapshot completo por páginas con checksum SHA-256 (se verifica contra el texto crudo para
  preservar la escala decimal de .NET), categorías, settings, tasa BCV y cursor.
- Búsqueda por nombre/SKU/descripción, filtro por categoría, variantes visibles, stock informativo,
  precios retail/wholesale y Bs.S con la regla de redondeo de efectivo.
- Alta/edición local con UUIDv7 y outbox. **No hay campo de costo** (el costo canónico vive en el hub).
- Cambio de precio crea una `ProductPriceVersion` nueva (append-only), nunca UPDATE in-place.
- Dedupe por SKU en el hub: un producto local puede fusionarse (`ProductMerge`); la app muestra el
  aviso y reescribe las referencias pendientes.

## Venta

- Carrito local con listas Minorista/Mayorista (mayorista desde la cantidad mínima).
- Precio manual (descuento) solo Admin/Gerente.
- Pagos múltiples: efectivo USD/Bs.S y mixto; cobertura dual y **vuelto** calculado sobre Bs.S con
  equivalente USD. Sin impresión ni número fiscal; el hub asigna número interno al aplicar.
- Snapshot de tasa y precios en la venta; el historial no se recalcula con tasas nuevas.
- La venta se guarda junto a ítems, pagos, movimientos de stock y outbox en una transacción SQLite.
- Stock local se descuenta para la UI; el hub reconcilia por movimientos y permite negativos según
  `Inventory.AllowNegativeStock`.

## Sync

- `push` en dos fases: primero `Product` (para resolver merges por SKU), luego ventas/precios/resto.
- `pull` por cursor global; los cambios propios se ignoran por `clientChangeId`.
- Idempotencia por `clientChangeId`; conflictos/rechazos quedan visibles y se pueden reintentar.
- Reintentos con backoff exponencial (30 s → 5 min) y estado visible (pendientes, errores, última
  sync, cuarentena, avisos de merge).
- La tasa y los métodos de pago activos se refrescan en cada sync online.

## Contratos

`openapi/commandcenter.openapi.json` se genera desde el backend (solo en Development). Los tipos HTTP
están en `src/api/schema.d.ts` (generados con `openapi-typescript@7.13.0`; no se editan a mano).
Regenerar:

```bash
# opción A: hub corriendo en Development
OPENAPI_URL=http://localhost:5000/openapi/v1.json npm run api:types

# opción B: generar el JSON sin PostgreSQL con dotnet-getdocument (SDK .NET 10)
# ver docs/ANEXO CXVI
npm run api:types
```

Los payloads internos de sync viajan como `JsonElement`; no son representables en OpenAPI. Están
tipados en `src/api/payloads.ts` contra `CatalogSyncPayload`, `ProductPriceVersionSyncHandler` y
`SaleSyncPayload`, y cubiertos por tests de forma.

## Límites v1

- Sin caja chica, crédito/CxC, cierres, reportes, usuarios ni settings mutables.
- Sin OCR/facturas de proveedor (el móvil recibe las versiones de precio que produce el hub).
- Sin impresión móvil, sin sync de costo, sin devoluciones avanzadas.
- iOS no se valida; el entregable es Android interno.
- E2E en hardware real queda pendiente de un teléfono físico (ver ANEXO CXVI).
