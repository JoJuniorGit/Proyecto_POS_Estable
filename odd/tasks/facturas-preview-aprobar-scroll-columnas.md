# Facturas de proveedor (Desktop): columnas de preview, scroll y Aprobar todos

Objective: en la vista de Facturas de Proveedores del Desktop, quitar las columnas Código proveedor y Estado (reubicando las acciones Crear Producto/Actualizar), corregir el scroll vertical cuando hay muchas líneas y hacer funcional el checkbox maestro APROBAR en la vista previa OCR/manual.
Branch: V0.20-mobile-remoto (base ac4bdd49)
Delivery strategy: ask-on-risk
Test runner: C:\Users\Amadeo\.dotnet\dotnet.exe test (Release, -p:NuGetAudit=false)

## Specs

S1. Quitar del DataGrid las columnas "CÓDIGO PROVEEDOR" y "ESTADO" sin perder las acciones "Actualizar" (vínculo) y "Crear Producto" (línea nueva staged), que se reubican en la celda Producto con los mismos comandos/AutomationProperties. Actualizar tooltips que mencionen la columna Estado/Código proveedor.

S2. Scroll vertical: cuando hay muchas líneas, el DataGrid debe ocupar la fila estrella (`Grid.Row="2"`) debajo de la leyenda OCR (`Grid.Row="1"`), no superponerse con ella ni quedar en fila Auto; el scrollbar vertical debe funcionar.

S3. Checkbox maestro APROBAR: en la vista previa OCR/manual (IsOcrSource y StagedInvoice null) debe habilitarse con líneas y marcar/desmarcar todas las líneas (tri-estado); en la vista staged conserva el comportamiento existente (solo líneas resolubles CanApprove). Las aprobaciones marcadas en la vista previa se conservan al preparar la factura para las líneas que el staging resuelve (CanApprove), sin aprobar automáticamente las líneas nuevas sin resolver.

S4. "Preparar factura para revisión": documentar/responder que valida las líneas editadas, resuelve o crea el proveedor desde RIF/nombre editables y crea el borrador staged en el hub/local-first para revisión; no confirma ni actualiza costos/stock hasta "Confirmar y Procesar Factura".

S5. Tests-first de S3 (preview master approval + preservación al stage) y regresión de la suite de facturas; build Release 0/0; desplegar Desktop.Client localmente si es posible; ANEXO CXXXIII y commit local sin push (sin tocar Mobile.Client/APK).

## Tasks

- T1 | S3 | inline | DONE: `SupplierInvoiceViewModel`: modo preview (`IsOcrSource && StagedInvoice is null`) cuenta todas las líneas para el maestro; staged conserva solo `CanApprove`; notificaciones de `HasApprovableLines`/`AreAllApprovableLinesApproved` en `RefreshCommandStates`; `ApplyPreviewApprovals` conserva las aprobaciones de preview sobre líneas resolubles al stagear; 2 tests nuevos | commit: 8.240
- T2 | S1, S2 | inline | DONE: `SupplierInvoiceView.xaml`: eliminadas columnas CÓDIGO PROVEEDOR y ESTADO; botones Actualizar/Crear Producto reubicados en la celda PRODUCTO (mismos comandos/AutomationProperties); DataGrid movido a `Grid.Row="2"` debajo de la leyenda OCR; tooltips actualizados; XML válido | commit: 8.240
- T3 | S4, S5 | inline | DONE: build Release 0/0; focal SupplierInvoice|CreateInvoiceProduct 383 OK / 4 fallos PG baseline; full 4921 OK / 67 PG baseline; Desktop single-file publicado y copiado a la instalación con backup prev4 (hash verificado); ANEXO CXXXIII; commit local | commit: 8.240

## Log

L1. Pedido del mantenedor (verbatim): "vale, quita lo del codigo de proveedor y estado, cuando hay muchos productos no me deja scrollear hacia abajo, dale utilidad a donde dice \"APROBAR\" haciendo que al marcar el cuadro se seleccionen todos, que se supone que hace \"preparar factura para revisión?\""
L2. Diagnóstico: DataGrid declarado en Grid.Row="1" igual que la leyenda OCR dentro de un Grid con fila 1 Auto y fila 2 estrella; al crecer las líneas queda sin viewport acotado y no scrollea. En preview OCR todas las líneas tienen ResolvedProductId null → CanApprove false → HasApprovableLines false y el maestro no hace nada (además faltaban notificaciones al cargar líneas). Estado contiene los botones Actualizar/Crear Producto esenciales, por eso se reubican en Producto en vez de eliminarse.
L3. RED/GREEN: `SupplierInvoiceApprovalPreviewTests` 2 fallos iniciales (maestro no seleccionaba preview; aprobaciones no sobrevivían al stage) → GREEN 3/3 con test existente de maestro staged. Build Release 0/0. Focal `SupplierInvoice|CreateInvoiceProduct` 383 OK / 4 PG baseline; full 4921 OK / 67 fallos (4988; +2 tests).
L4. Deploy Desktop: publish single-file win-x64 self-contained; instalado en `C:\Program Files (x86)\Sistema POS Administrador\DesktopClient\Desktop.Client.exe` con backup `Desktop.Client.prev4.exe`; hash nuevo E9925BA060DD993240924A6EC745857DAC3F6EC7D0BD875AABC5F1C7D0ECECDF; appsettings.json/logs preservados. Si el Desktop estaba abierto, conserva el binario previo hasta reiniciarlo.
L5. "Preparar factura para revisión" valida líneas editadas, resuelve/crea el proveedor desde RIF/nombre editables y crea el borrador staged en el hub/local-first para revisión; no actualiza costos/stock hasta "Confirmar y Procesar Factura". No se tocó Mobile.Client/APK ni el backend.
L6. Commits locales (sin push): 72f3ccc3 (feat(8.240) código+tests+feature doc) y commit de docs con ANEXO CXXXIII en docs/reporte.txt referenciando 72f3ccc3.
