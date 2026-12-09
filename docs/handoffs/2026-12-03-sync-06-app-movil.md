# Handoff 06 — App móvil v1

**Rama:** `V0.20-mobile-remoto`
**Fecha:** 2026-12-03
**Sesiones:** 3–4
**Estado:** listo para implementar (D13 decidida: React Native + Expo); depende de 02, 03 y 05
**Alcance:** app móvil offline-first: catálogo/lista completa, alta de productos, precios, ventas, historial, sync y pairing.
**Lee primero:** plan maestro, handoffs 01–03 y 05.

---

## 1. Stack decidido (D13)

**React Native + Expo** (decisión del mantenedor, 2026-12-09):

- `expo-sqlite` para el store local; `expo-camera`/scanner para códigos de barras.
- Distribución interna por APK/EAS Build; sin tiendas públicas en v1.
- TypeScript en el repo; contratos generados desde OpenAPI (no DTOs a mano).
- .NET MAUI y Flutter quedan descartados.

## 2. Alcance v1 (cerrado)

Incluye:

- Vinculación por código (handoff 05) y login con auth offline (D14).
- Catálogo completo local: búsqueda, categorías, variantes, stock informativo, precios retail/wholesale.
- Listas de precio completas sin internet (snapshot + deltas del handoff 02).
- Alta/edición de producto offline (UUID local + dedupe por SKU al sincronizar).
- Costo: el snapshot no expone costo y no hay sync de costo; la app móvil **no debe permitir editar costo offline** (misma limitación que 04-C/ANEXO CXV).
- Actualización de precios por factura de proveedor o lista (versión nueva, nunca mutación in-place).
- Venta offline: carrito, métodos de pago soportados por el POS (efectivo USD/BsS y mixto con vuelto), descuentos permitidos por rol, snapshot de tasa, historial local.
- Historial y búsqueda por día de negocio.
- Estado de sync: pendientes, errores, última sincronización, reintentar.
- Sin impresión de comprobantes (facturación off por default).

No incluye (v1): caja chica, crédito/CxC, cierres de caja, reportes, gestión de usuarios, settings globales, devoluciones avanzadas, impresión Bluetooth.

## 3. Arquitectura

- Store local SQLite con el esquema del handoff 04 (compartir definición/contratos, no código entre stacks; documentar el contrato).
- Cliente de sync según handoff 01: outbox, cursor, reintentos con backoff, idempotencia por UUID.
- Auth offline (D14): token cacheado, PIN local con hash, ventana configurable (default 72 h), RBAC congelado, bloqueo tras intentos fallidos, revocación remota en el siguiente contacto. Operaciones sensibles exigen online.
- Contratos: consumir OpenAPI del backend y generar cliente; no duplicar DTOs a mano. Si el backend no expone OpenAPI, agregarlo como tarea previa.
- Navegación mínima: Vincular → Login → Catálogo → Venta → Historial → Sync.
- Modo avión/red intermitente: toda operación de venta debe completar localmente sin esperar al hub.

## 4. Sesiones sugeridas

1. **Base:** proyecto, navegación, pairing, auth offline, store SQLite, snapshot/deltas de catálogo.
2. **Catálogo:** búsqueda, detalle, precios completos, alta/edición offline.
3. **Venta:** carrito, pagos duales/mixto, vuelto, outbox, historial local.
4. **Sync/QA:** reintentos, conflictos/merge visibles, pruebas en dispositivo, actualización del mapa de paridad.

## 5. Tests

- Unitarios de store, repositorios, cálculo de venta/vuelto (reutilizar reglas y casos del escritorio).
- Integración contra fake sync server (push/pull/idempotencia).
- E2E en dispositivo/emulador: vincular, snapshot, vender offline, reconectar, ver historial.
- Regresión de paridad: cada fila del mapa `docs/mapa-paridad-pc-movil.md` con evidencia móvil.
- Auth offline: PIN correcto/incorrecto, ventana vencida, revocación.

## 6. Acceptance criteria

- [ ] App instalada en un teléfono real, vinculada por internet.
- [ ] Catálogo y listas completas visibles en modo avión.
- [ ] Alta de producto y cambio de precio offline; sync sin duplicados ni pérdida.
- [ ] Venta offline completa (pago mixto y vuelto) y aparece una sola vez en historial.
- [ ] Reintentos tras cortes de red sin duplicar.
- [ ] Mapa de paridad actualizado con evidencia móvil.
- [ ] Build y tests del stack elegido; ANEXO y commits por sesión.

## 7. Fuera de alcance / futuro

- Impresión móvil, cierres, reportes, crédito, caja chica.
- Sync de costo de producto (misma limitación que 04-C).
- Push notifications.
- iOS si el mantenedor solo necesita Android (decidir y documentar).

## 8. Checklist de cierre

- [ ] Stack decidido y documentado.
- [ ] Probar en hardware real (no solo emulador).
- [ ] Evidencia de modo avión y reconexión.
- [ ] ANEXO + commits en `V0.20-mobile-remoto`; no push/PR sin autorización.
