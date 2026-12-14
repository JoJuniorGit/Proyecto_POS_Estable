# Auditoría quirúrgica: SKU, sesión web, recibos, archiver y limpieza

Objetivo: corregir los hallazgos de auditoría sin revertir el trabajo en curso del worktree.
Branch: worktree actual (sin commit automático). Delivery: cambios locales únicamente.
Runner: `dotnet test CommandCenter.Tests/CommandCenter.Tests.csproj` (PostgreSQL real) + `npm test` / `npm run build`.

## Specs

- S1: Normalizar `SKU` con `.Trim().ToUpperInvariant()` en un único punto de entrada al crear, actualizar e importar productos. Búsquedas, quick-check y unicidad usan el mismo valor normalizado. Rechazar duplicados dentro del mismo lote de importación.
- S2: Migración PostgreSQL segura: resolver colisiones case-insensitive previas preservando el menor `Id` y sufijando el resto con `-DUP-{Id}`; normalizar `UPPER(TRIM("SKU"))`; crear índice único case-insensitive `UPPER("SKU")` y eliminar el índice case-sensitive.
- S3: Cookie web de sesión (sin `Expires` ni `MaxAge`). Cierre por inactividad razonable/configurable. Al montar el login sin sesión en `sessionStorage`, limpiar cookie residual sin desloguear otras pestañas activas.
- S4: La carpeta `Receipts/` no tiene lector en el repo. Opción A: eliminar `ReceiptPrintBackgroundService`, la cola, registros DI y llamadas; conservar `ReceiptsController` on-demand.
- S5: `StockMovementArchiverJob` reclama cada lote con `FOR UPDATE SKIP LOCKED` (o advisory lock) para que dos instancias no dupliquen `StockMovements_Archive`.
- S6: Un único helper de `factura_number_seq` compartido por ventas y devoluciones/cambios.
- S7: Limpieza: `StubReceiptRenderer` fuera del ensamblado de producción; asignación duplicada eliminada; `Logistics.Module` eliminado (proyecto, referencia, solución, evento y tests).

## Tasks

- T1: S1 + S2 — completado. `SkuNormalizer`, normalización en create/update/import/quick-check/catálogo/stock-count/supplier matching; migración `20261202230007_NormalizeProductSkuCaseInsensitive` con resolución `-DUP-{Id}`, `upper(btrim("SKU"))` e índice único filtrado. Pruebas PostgreSQL: 5/5.
- T2: S3 — completado. Cookie de sesión sin `Expires`/`MaxAge`; bootstrap sin flag limpia cookie residual, con flag restaura `/api/auth/me` para no romper multi-pestaña; timeout de inactividad configurable (`VITE_WEB_IDLE_TIMEOUT_MINUTES`, default 30 min). Pruebas backend 2/2 y frontend incluidas en 916/916.
- T3: S4 — completado (Opción A). Eliminados `ReceiptPrintBackgroundService`, `ChannelReceiptPrintQueue`, `IReceiptPrintQueue`, `NullReceiptPrintQueue`; `ReceiptsController` on-demand conservado; ACL del instalador reducida a `logs`.
- T4: S5 — completado. `ArchiveBatchAsync` con `FOR UPDATE SKIP LOCKED`; prueba de dos archivadores concurrentes 1/1.
- T5: S6 — completado. `InvoiceNumberGenerator` único; eliminadas las dos copias privadas.
- T6: S7 — completado. `StubReceiptRenderer` eliminado del ensamblado de producción; asignación duplicada eliminada; `Logistics.Module` (8 archivos), referencia, solución, evento y tests eliminados.
- T7: Verificación — build Release 0/0; suite parcial/targeted y frontend verdes (ver L3).

## Log

### L1 — pedido original (verbatim)

Ejecuta un pase quirúrgico de corrección y limpieza sobre los hallazgos de auditoría del repositorio (respetando cambios existentes en el worktree sin revertir trabajo no relacionado ni hacer commit automático).

1. [CRÍTICO] Normalización de SKU case-insensitive: normaliza `SKU` con `.Trim().ToUpperInvariant()` en una única función/punto de entrada al crear, actualizar e importar productos (`InventoryService.cs`, `InventoryService.ProductCrud.cs`, `InventoryService.Import.cs`, `ProductMappingExtensions.cs`). Valida duplicados dentro del mismo archivo/lote tras normalizar. Todas las búsquedas, quick-check y validaciones de unicidad comparan con el mismo valor normalizado. Migración EF Core segura para PostgreSQL: resolver colisiones previas conservando el menor `Id` y sufijando duplicados con `-DUP-{Id}`; `UPDATE` normalizando `UPPER(TRIM("SKU"))`; índice único case-insensitive (`UPPER("SKU")`) reemplazando el actual. Pruebas de integración con PostgreSQL real: crear `coca-2l` y escanear `coca-2l`/`COCA-2L`; rechazar `abc-1` si existe `ABC-1`; rechazar duplicados en importación por lote.

2. [ALTA] Cierre real de sesión Web en terminales compartidos: cookie de sesión (sin `Expires`/`MaxAge`). No usar `pagehide` + `sendBeacon('/api/auth/logout')` porque desloguea al recargar con F5. Agregar cierre por inactividad configurable/razonable (limpiando cookie vía `/api/auth/logout` y redirigiendo a login). Al montar `AuthContext.jsx` en login sin sesión activa en `sessionStorage`, invalidar/limpiar cookie residual vía `/api/auth/logout` (o sincronizar sesión explícitamente según el diseño multi-pestaña, documentando la decisión). Tests backend (cookie sin `Expires`/`MaxAge`) y frontend (`AuthContext`).

3. [ALTA] Carpeta `Receipts/` y `ReceiptPrintBackgroundService`: verificar en toda la solución (instalador `.iss`, scripts `.ps1`, WPF, Web) si algo lee la carpeta. Opción A por defecto si nada la lee: eliminar el background service, la cola, registros DI y llamadas, conservando `ReceiptsController` on-demand. Opción B solo si un agente externo la lee: conservar writer con limpieza por antigüedad y logging/métrica de descartes.

4. [MEDIA] Concurrencia en `StockMovementArchiverJob`: proteger cada lote con `SELECT ... FOR UPDATE SKIP LOCKED` o `pg_try_advisory_lock` para que dos instancias no dupliquen filas. Prueba de integración PostgreSQL con dos archivadores concurrentes sobre el mismo lote y cero duplicados.

5. [MEDIA] Unificar helper de `factura_number_seq` compartido por `SalesService.cs` y `SalesReturnService.Exchange.cs`; eliminar la copia.

6. [BAJA] Limpieza: mover/eliminar `StubReceiptRenderer.cs` del ensamblado de producción; eliminar asignación duplicada `_receiptPrintQueue`; eliminar `Logistics.Module`, su referencia, entrada en solución, `Core/Events/SaleDispatchedEvent.cs` y `DeliveryServiceTests` (omitir solo si el mantenedor confirma conservarlo).

Verificación obligatoria: `dotnet build CommandCenter.slnx -c Release` (0 warnings / 0 errors); suite .NET completa con PostgreSQL real; `npm test` / `npm run build`; reportar conteo exacto de pruebas en verde y líneas netas eliminadas.

### L2 — decisiones de ejecución

- La carpeta `Receipts/` no tiene lector en código, instalador, scripts, WPF ni Web; el instalador solo otorga ACL de escritura. Se elige Opción A.
- `Logistics.Module` no se registra (`AddLogisticsModule` nunca se llama) y `SaleDispatchedEvent` nunca se publica; se elimina.
- Para que EF pueda modelar la unicidad sin índices de expresión no soportados por Npgsql, el modelo mantiene un índice de búsqueda no único sobre `SKU`; la unicidad case-insensitive se crea por SQL en la migración con el índice funcional `IX_Products_SKU_Normalized` (`upper(btrim("SKU"))`, filtrado por `"IsDeleted" = false`).
- La sesión web usa una marca en `localStorage` para distinguir "otra pestaña activa" de "cookie residual": con marca se intenta `/api/auth/me`; sin marca se limpia la cookie con logout.

### L3 - verificacion observada

- `dotnet build CommandCenter.slnx -c Release`: 0 warnings / 0 errors.
- Migracion: `has-pending-model-changes` = sin cambios; `migrations list` muestra `20261202230007_NormalizeProductSkuCaseInsensitive (Pending)` en la base viva (no aplicada al servicio en ejecucion).
- Pruebas nuevas/targeted contra PostgreSQL real: 11/11 (SKU + migracion + archiver + cookie + receipts), luego 12/12 (import/claims corregidos) y 442/442 (StockCount + SupplierInvoice + SKU + Inventory + auth + archiver).
- Suite completa previa a las dos correcciones: 4.831 total, 4.829 correctas, 2 fallos; los dos fallos eran un test de import que asumia el comportamiento viejo (ahora rechazo) y un test de claims con fecha fija 2026-11-30 ya vencida. Ambos corregidos y re-ejecutados 12/12.
- Frontend: `npm test` 916/916; `npm run lint` 0/0; `npm run build` correcto.
- No se re-ejecuto la suite completa en un solo comando por indicacion del usuario; no se aplico la migracion a la base del servicio en ejecucion.