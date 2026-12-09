# Handoff — Switch de facturación, hora de cierre y día de negocio

**Rama:** `V0.20-mobile-remoto`
**Fecha:** 2026-11-30
**Estado:** diseño cerrado; implementación pendiente
**Alcance:** Backend .NET + Desktop WPF + Web React
**No incluye:** app móvil, sincronización offline, OCR de facturas ni cambios de precio
**Plan de fases:** este trabajo es la **fase 0** de `2026-12-03-sync-00-plan-maestro.md` (offline-first PC ↔ móvil).

---

## 0. Reglas de trabajo

- Trabajar **solo** en `V0.20-mobile-remoto`. No crear otras ramas.
- No hacer push, PR ni merge sin autorización del mantenedor.
- Leer `AGENTS.md` y las guías de `docs/` antes de tocar código.
- Al cerrar: registrar el ANEXO en `docs/reporte.txt` y commit con el estilo del proyecto (`feat(8.2xx): ...`), coordinando la numeración.
- No tocar la app móvil en este work unit. Solo dejar el modelo de día de negocio reutilizable.

---

## 1. Contexto y decisiones del usuario

El sistema hoy factura con un consecutivo (`Sale.InvoiceNumber`, nullable) y cierra caja con `DailyClosure.ClosureDate` (UTC). El usuario decidió:

1. **Sin facturación fiscal.** El punto maneja su propio comprobante.
2. Agregar un **switch de facturación**, **apagado por defecto**, para Desktop y Web.
3. Cuando el switch está **apagado**, el cierre de caja debe permitir **seleccionar la hora en que se hizo el cierre**.
4. Las ventas realizadas **después** de esa hora deben contar para el **historial del día siguiente**, tanto en la lista como en la búsqueda por fecha.
5. La **hora de sincronización no importa**; importa la hora real de la venta y el corte del cierre.
6. El modelo debe quedar preparado para que la app móvil (trabajo posterior) use el mismo día de negocio.

---

## 2. Estado actual relevante

### Facturación

- `Sales.Module/Entities/Sale.cs`: `InvoiceNumber` es `int?`; `Date` es UTC.
- `Sales.Module/Services/SalesService.Checkout.cs` (~línea 640): genera `InvoiceNumber` si falta.
- El mismo archivo usa `sale.InvoiceNumber.Value` en varios puntos: descripción de caja (~706), vuelto (~777), movimiento de stock (~883), outbox (~902), respuesta idempotente (~933), log (~966), evento (~974) y retorno (~982).
- `Sales.Module/Services/SalesService.CashAdvance.cs` (~124): también genera un consecutivo para adelantos.
- `Backend.API/Controllers/ReceiptsController.cs` (~195): si no hay `InvoiceNumber`, usa `V{SaleId}`. Ya existe un fallback de presentación.
- **Advertencia:** no poner `InvoiceNumber = null` en checkout sin refactorizar todos los `.Value`; se rompe caja, stock, outbox y eventos.

### Setting pattern existente

- `Core/Entities/SystemSetting.cs`: clave/valor en base de datos.
- `Core/Constants/SettingKeys.cs`: claves centralizadas. Ya existe `Inventory.AllowNegativeStock`.
- `Backend.API/Controllers/SettingsController.cs` (~249-268): `GET/PUT /api/settings/allow-negative-stock` con `[Authorize(Roles = "Admin")]` en el PUT y `CanMutateSettings`.
- `Desktop.Client.Core/ViewModels/SettingsViewModel.cs` (~138-155): carga y toggle con ese patrón.
- `Desktop.Client/Views/SettingsView.xaml` (~916): CheckBox bindeado.
- Web: `Web.Frontend/src/pages/SettingsPage.jsx`, `settingsSections.js`, `SettingsCurrencyFormat.jsx`, `SettingsPaymentMethods.jsx` son el molde de secciones/controles.

### Cierre de caja

- **Desktop:** `Desktop.Client.Core/ViewModels/DailyClosureViewModel.cs` (~715) envía `ClosureDate = DateTime.UtcNow`; `Desktop.Client/Views/DailyClosureView.xaml` no tiene selector de fecha/hora. Usa `POST /api/dailyclosure`.
- **Web:** `Web.Frontend/src/pages/RegisterClosePage.jsx` (~172-208) llama `closeShift`; `Web.Frontend/src/services/shiftApi.js` (~52-54) hace `POST /api/shifts/close`; `Backend.API/Controllers/ShiftsController.cs` (~76-83) fija `ClosureDateUtc: DateTime.UtcNow`.
- **Backend común:**
  - `Backend.API/Controllers/DailyClosureController.cs` (~217-248): `ResolveClosureDate` permite retroceso de hasta 24 h **solo a Admin**; a no-Admin lo fuerza a `now`.
  - `Sales.Module/Services/ClosureWindowResolver.cs`: la ventana va desde el ancla (sesión abierta o último cierre) hasta la **medianoche local**, no hasta la hora seleccionada.
  - `Sales.Module/Services/DailyClosureService.cs` (~88-94 y ~279-301): `GetExpectedTotalsByPaymentMethodAsync(dateUtc)` y `ResolveClosureWindowAsync` usan ese resolver.
- `Sales.Module/Entities/DailyClosure.cs`: guarda `ClosureDate` (UTC), totales, sesión y detalles. No tiene un campo de “día de negocio”.

### Historial y búsqueda

- `Sales.Module/Services/SalesHistoryService.cs` (~226-230): filtra por `s.Date >= startUtc && s.Date < endExclusiveUtc`, calculado como día calendario local.
- `Web.Frontend/src/pages/HistoryPage.jsx` (~53 en adelante): `startDate`/`endDate` locales; `getSalesHistory`.
- `Desktop.Client.Core/ViewModels/SalesHistoryViewModel.Filters.cs`: filtros de fecha del Desktop.
- `SaleHistoryDto`: no tiene “día de negocio”; la UI muestra `Date`.

---

## 3. Diseño requerido

### 3.1 Switch de facturación

**Clave y default**

- Nueva clave en `Core/Constants/SettingKeys.cs`, por ejemplo `Invoicing.Enabled`.
- Si la clave no existe, el valor efectivo es **false**.
- Setting en base de datos, no en `appsettings`, para que viaje en bootstrap/sync de la futura app.

**API**

- `GET /api/settings/invoicing`: devuelve `{ enabled: bool }`. Debe poder leerlo el cliente autenticado que opera caja (no exigir Admin solo para leer).
- `PUT /api/settings/invoicing`: solo Admin y `CanMutateSettings`; auditar el cambio.
- Seguir el molde de `allow-negative-stock`.

**Comportamiento**

- **OFF:**
  - No mostrar “Factura N°” en checkout, éxito, recibos, historial ni búsqueda.
  - No imprimir documento fiscal.
  - El comprobante usa un identificador **no fiscal**. Mantener un consecutivo interno para no romper checkout/caja/stock/outbox, pero etiquetarlo “Comprobante” (ver decisión 3.1.1).
  - El historial existente conserva sus facturas y números.
- **ON:** comportamiento actual.

#### 3.1.1 Decisión recomendada sobre `InvoiceNumber`

Mantener el consecutivo interno en `InvoiceNumber` y cambiar solo la **presentación**:

- No nullificar en checkout.
- La UI muestra “Comprobante” o “—”; no “Factura”.
- La impresión fiscal se desactiva.
- Si el mantenedor exige “ningún número”, abrir una tarea separada para refactorizar los `.Value` y agregar un `ReceiptCode` propio.

**UI**

- Desktop: nuevo toggle en `SettingsView.xaml` + `SettingsViewModel`, con el patrón `AllowNegativeStock`; solo Admin puede cambiarlo.
- Web: nueva sección “Ventas y Facturación” (o dentro de “Sistema”) en `settingsSections.js`/`SettingsPage.jsx`, con toggle y mensaje de estado.
- Ocultar/renombrar “Factura” en las superficies listadas arriba. Para ventas históricas, mostrar el número si existe; para ventas nuevas sin factura, “Comprobante” o “—”.

**Migración**

- Si la clave no existe, default false.
- Esto implica que una instalación existente, al actualizar, queda con facturación apagada. Es lo pedido; documentarlo en el ANEXO. Si el mantenedor prefiere que las instalaciones existentes conserven facturación hasta apagarla manualmente, sembrar `true` en la migración con una condición explícita; no hacerlo sin confirmación.

---

### 3.2 Hora de cierre

**Visibilidad**

- El selector de hora aparece **solo cuando `Invoicing.Enabled == false`**.
- Con facturación encendida, el cierre sigue usando `now` como hoy; no cambiar el comportamiento existente.

**Desktop**

- Agregar al `DailyClosureViewModel` una propiedad de fecha/hora local (`ClosureDateLocal`), default ahora.
- Agregar DatePicker + TimePicker (o un control equivalente) en `DailyClosureView.xaml`.
- Al cambiar la hora:
  - recalcular los esperados con el timestamp seleccionado;
  - validar que no sea futuro, que no tenga más de 24 h de retroceso y que no sea anterior al cierre previo;
  - mostrar el corte en el mensaje de confirmación y en el comprobante.
- Enviar `ClosureDate` en UTC.

**Web**

- Agregar `datetime-local` (o fecha + hora) en `RegisterClosePage.jsx`, visible solo con facturación off.
- Extender `buildCloseShiftPayload`/`closeShift` con `closureDate` (ISO UTC).
- Mostrar la hora elegida en la confirmación y en el Reporte Z.

**Backend**

- `Sales.Module/DTOs/ShiftDtos.cs`: agregar `ClosureDate` (DateTime?) a `CloseShiftRequest`.
- `Backend.API/Controllers/ShiftsController.cs`: usar `request.ClosureDate ?? DateTime.UtcNow`; validar y autorizar.
- `Backend.API/Controllers/DailyClosureController.cs`: `CreateClosureRequest.ClosureDate` ya existe; permitir la hora seleccionada cuando facturación esté off.
- `ResolveClosureDate`:
  - Hoy solo Admin puede retroceder; no-Admin usa `now`. El requisito pide que el cierre permita elegir la hora; permitir al usuario que cierra (Admin/Manager/Cashier según el flujo actual) cuando facturación esté off, con validación y auditoría. Si el mantenedor prefiere Admin-only, documentarlo.
  - Validar: no futuro (±5 min), no más de 24 h de retroceso, no anterior al cierre previo.
  - Auditar la hora elegida.
- `ClosureWindowResolver.Resolve`:
  - Debe aceptar el **cutoff seleccionado** y devolver `[anchor, cutoff)` en vez de `[anchor, medianoche)`.
  - El `anchor` sigue siendo la sesión abierta o el último cierre.
  - Si no hay cutoff (facturación on o cliente viejo), conservar el comportamiento actual (medianoche).
- `DailyClosureService.GetExpectedTotalsByPaymentMethodAsync` y `ResolveClosureWindowAsync`:
  - Aceptar el timestamp de cutoff, no solo una fecha.
  - Usar el mismo cutoff para esperados y para persistir el cierre.
- `DailyClosure`:
  - Agregar `BusinessDay` (date) para saber qué día de negocio se cerró, separado de `ClosureDate` (timestamp).
  - Mostrar ambos en el reporte cuando difieran.

**Casos borde**

- Cierre a las 20:00 registrado a las 22:00: `ClosureDate` = 20:00; el Z Report muestra 20:00; las ventas de 20:01 en adelante no entran en ese cierre.
- Cierre después de medianoche: `ClosureDate` y `BusinessDay` pueden tener fechas calendario distintas. Persistir ambos.
- Cierre con facturación on: ignorar cualquier cutoff custom y usar `now`.
- No permitir dos cierres para el mismo día de negocio.

---

### 3.3 Día de negocio e historial

**Concepto**

- El día de negocio es el intervalo entre cierres.
- Un cierre con cutoff `C` cierra el día abierto:
  - ventas con `Date < C` → día cerrado;
  - ventas con `Date >= C` → día siguiente.
- La hora de sincronización no participa.

**Campo**

- Agregar `Sale.BusinessDay` (`DateOnly` o `DateTime` date, local).
- Agregar índice `(BusinessDay, Date)`.
- Agregar `BusinessDay` a `SaleHistoryDto` y a `DailyClosure`.
- Migración + backfill.

**Asignación**

- Crear un `BusinessDayResolver` compartido en backend:
  - `ResolveCurrentOpenDay(latestClosure)`: día después del último cierre; si no hay cierres, fecha local de la venta.
  - `ResolveBusinessDay(saleDate, closures)`: para consultas/reconciliación.
- Al crear una venta:
  - `BusinessDay` = día abierto actual.
- Al crear un cierre con cutoff `C`:
  - En la misma transacción, reasignar al día siguiente las ventas del día abierto con `Date >= C`.
  - Las ventas `< C` quedan en el día que se cierra.
  - No tocar días ya cerrados.
- La app móvil futura enviará `OccurredAt`; el servidor asignará `BusinessDay`. No confiar en el reloj del teléfono.

**Historial y búsqueda**

- `SalesHistoryService.GetSalesHistoryAsync`:
  - Filtrar por `s.BusinessDay` entre `startDate` y `endDate` (fechas locales), no por `s.Date`.
  - Mantener el orden por `Date` descendente o por `BusinessDay` + `Date`; documentar.
  - La búsqueda por texto (cliente, cajero, factura) no cambia.
  - La búsqueda por fecha usa `BusinessDay`.
- `SaleHistoryDto`:
  - Agregar `BusinessDay`.
  - La UI muestra la fecha de ocurrencia y, si difiere, el día de negocio.
- UI:
  - Desktop `SalesHistoryViewModel.Filters.cs` y Web `HistoryPage.jsx`: el rango de fechas se interpreta como días de negocio.
  - El default “hoy” debería ser el día de negocio abierto actual, no `new Date()` del navegador. Si no se puede obtener del servidor, usar la fecha local y documentar.
  - Etiquetar el filtro como “Día de negocio” o agregar ayuda contextual.

**Backfill**

- Opción conservadora (recomendada): `BusinessDay` = fecha local de `Sale.Date` para filas existentes. Preserva el historial actual; las ventas nuevas usan el resolver.
- Opción exacta: recalcular con los cierres históricos. Más costoso; solo si el mantenedor lo pide.
- Documentar la opción elegida en el ANEXO.

---

## 4. Orden de implementación sugerido

1. **Setting + endpoints + tests** (`Invoicing.Enabled`, default false).
2. **UI del switch** en Desktop y Web; ocultar/renombrar facturación.
3. **`BusinessDay` en `Sale` y `DailyClosure` + resolver + migración/backfill.**
4. **Hora de cierre backend**: request, validación, `ClosureWindowResolver`, expected totals.
5. **UI de hora de cierre** en Desktop y Web.
6. **Historial/búsqueda por `BusinessDay`**.
7. **Tests de integración/E2E, build, ANEXO.**

No mezclar el work unit con la app móvil ni con OCR.

---

## 5. Acceptance criteria

- [ ] `Invoicing.Enabled` existe, default false, GET/PUT funcionan; PUT solo Admin; cambio auditado.
- [ ] Desktop y Web ocultan “Factura” cuando está off; ventas históricas intactas.
- [ ] Checkout y adelantos no generan número fiscal cuando off (se mantiene comprobante interno según 3.1.1).
- [ ] Desktop y Web permiten seleccionar la hora del cierre solo con facturación off.
- [ ] La hora seleccionada se persiste en `DailyClosure.ClosureDate` y se muestra en el Reporte Z.
- [ ] La ventana del cierre termina en la hora seleccionada; los esperados coinciden.
- [ ] Ventas antes del cutoff pertenecen al día cerrado; las posteriores al siguiente.
- [ ] Historial y búsqueda por fecha usan `BusinessDay`; la venta aparece en el día correcto.
- [ ] Cierres con facturación on no cambian su comportamiento.
- [ ] Build 0/0, tests .NET/Web, lint.

---

## 6. Tests y comandos

**Build/tests**

```powershell
dotnet build CommandCenter.slnx -c Release
dotnet test
cd Web.Frontend
npm test
npm run lint
```

Nota: la suite .NET tiene fallos ambientales del carril PostgreSQL real cuando `TEST_POSTGRES_CONNECTION` no está configurado. Documentarlos; no ocultarlos.

**Tests nuevos sugeridos**

- `InvoicingSettingsTests`: default false, GET/PUT, permisos.
- `CheckoutWithoutInvoicingTests`: checkout off, receipt fallback, historial.
- `ClosureCutoffTests`: cierre a las 20:00, ventas 19:59/20:01, expected totals, Z report.
- `BusinessDayAssignmentTests`: venta antes/después del cutoff; día abierto; reasignación al cerrar.
- `HistoryDateSearchTests`: filtro D vs D+1, búsqueda por texto, paginación.
- `ClosureBackdateTests`: validaciones de futuro/24 h/cierre previo.
- Migración/backfill: filas existentes conservan su día.

**E2E mínimo**

1. Facturación off.
2. Cierre a las 20:00.
3. Venta 20:01.
4. Historial del día siguiente la muestra; el historial del día cerrado no.

---

## 7. Riesgos y decisiones abiertas

- **Nullificar `InvoiceNumber`** rompe checkout/caja/stock/outbox. Usar la decisión 3.1.1.
- **Permiso para elegir hora:** el requisito sugiere que el usuario que cierra pueda; hoy el backend solo permite backdate a Admin. Confirmar con el mantenedor si se relaja para Cashier/Manager o se deja Admin-only.
- **Cierre después de medianoche:** `ClosureDate` y `BusinessDay` pueden diferir; persistir ambos y probarlo.
- **Default false en instalaciones existentes:** apaga facturación al actualizar. Es lo pedido; documentar el impacto.
- **Backfill histórico:** fecha local vs recálculo por cierres. La opción conservadora preserva el historial actual.
- **Día de negocio en la app móvil:** no implementar sync aquí; solo dejar el campo/resolver reutilizable.
- **No tocar** `docs/reporte.txt` hasta el ANEXO final.

---

## 8. Checklist de cierre

- [ ] `git checkout V0.20-mobile-remoto` y `git status` limpio antes de empezar.
- [ ] Leer este documento completo y las guías de `docs/`.
- [ ] Implementar en el orden de la sección 4.
- [ ] Ejecutar build/tests/lint y registrar evidencia.
- [ ] Registrar ANEXO en `docs/reporte.txt` con alcance, evidencia y commits.
- [ ] Commit(s) en `V0.20-mobile-remoto`; no push/PR sin autorización.
- [ ] Reportar archivos tocados, tests, fallos ambientales y decisiones abiertas.
