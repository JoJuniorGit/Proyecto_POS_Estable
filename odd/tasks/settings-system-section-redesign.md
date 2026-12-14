# Rediseño Enterprise — Configuración del Sistema (WPF)

Objetivo: rediseñar las cuatro tarjetas de la pestaña **Sistema y Mantenimiento** de
`Desktop.Client` (Zona Horaria, Permisos de Precio Manual, Copias de Seguridad, Reiniciar Sistema)
con lenguaje de negocio, cero solapamientos/recortes y WCAG AA/AAA, sin tocar comandos, RBAC ni backend.

Branch: `V0.15`. Delivery: work units locales, sin commit automático.
Runner: `dotnet build CommandCenter.slnx -c Release -m:1`; `dotnet test`.

## Specs

- S1. Cero jerga técnica visible por defecto: `Copias de Seguridad` + "Protege automáticamente tus
  ventas, inventario y clientes."; `Última Verificación`; `Fecha y hora` local de la tienda;
  `Automática` / `Automática (al iniciar)` / `Manual` / `Verificación semanal` / `Verificación manual`;
  `Completada` / `No completada` / `En curso`; `1,2 s` / `< 1 s` / `1 m 12 s`; días en español;
  `285 KB` / `1,4 MB`; sin `pg_dump`, `UTC`, `VET`, `CatchUpBackup`, `Succeed`, `Sunday`, `1248`, `.dump`
  en el estado por defecto.
- S2. Cabeceras con Grid explícito `*` + `Auto`; título/subtítulo con `TextWrapping="Wrap"` y margen
  derecho 16; botones `VerticalAlignment="Center"`. Sin paneles superpuestos.
- S3. Tarjeta Zona Horaria: badge 36×36; pill `✓ Guardado`; cuerpo 2 columnas `1.1*`/`1*` con gap 16,
  ambos controles 42 px; ComboBox borde `#94A3B8`, foco `#6D28D9`, texto `#0F172A`; cápsula
  `HORA LOCAL ACTUAL` 10.5 Bold `#64748B` + hora 14.5 Bold `#0F172A` con dígitos tabulares y fuente del sistema.
- S4. Tarjeta Permisos: 3 cápsulas de 44 px, radio 8, borde 1, separación 12; Administrador
  `#F8FAFC` + candado + `Siempre activo`; Supervisor/Cajero blancas, marcadas `#F5F3FF`/`#C4B5FD`,
  hover `#F8FAFC`; feedback `✓ Guardado` conservando bindings/command/AutomationId.
- S5. Tarjeta Copias: cabecera `*`/`Auto`, semáforo `● Protegido` (`#DCFCE7`/`#15803D`) o
  `● Atención requerida` (`#FEF3C7`/`#B45309`); botones `Respaldar Ahora` (36, sólido) y
  `Verificar Copia` (36, secundario). Barra KPI única de 4 celdas con divisores de 1 px;
  `ÚLTIMA COPIA`, `ÚLTIMA VERIFICACIÓN`, `PRÓXIMA COPIA`, `ESPACIO USADO` (`5 copias · 1,4 MB` +
  `Historial de 90 días`), con `TextTrimming` y ToolTip, sin recortes.
- S6. Configuración avanzada plegable (colapsada por defecto): franja resumen
  `Programación: Cada 24 horas a las 11:30 p. m. · Verificación los domingos · Conserva 90 días`
  + toggle `Configurar ▾`; panel con `Frecuencia`, `Hora programada`, `Día de verificación`,
  `Conservar por`, `Guardar Cambios`; divisoria; `Ubicación de guardado` con texto `#334155` y pista
  "Solo modificar bajo soporte técnico".
- S7. Historial en 5 columnas `FECHA Y HORA` 1.3*/150, `TIPO` 1.2*/140, `ESTADO` 1.0*/125,
  `DETALLE` 0.9*/105 derecha, `ACCIÓN` Auto/112; header 36, filas 40, separador `#F1F5F9`;
  Descargar solo con `CanDownload`, si no `—` neutro. ToolTip con nombre de archivo.
- S8. Acciones críticas: Grid `*`/`Auto`; aviso `#FFFBEB`/`#FDE68A`, radio 12, padding 18,16;
  badge 38 ámbar; título 15 Bold; copy humano sin "servicio Windows"; botón 38 blanco/borde ámbar/texto `#B45309`.
- S9. Conservar comandos, bindings funcionales, validaciones, RBAC Admin y backend intactos;
  `FocusVisualStyle="{x:Null}"`; texto editable `#0F172A`; cero NuGet nuevos; sin commit automático.
- S10. Pruebas: `dotnet build` 0/0 y tests de Backups, Settings, Administration, WpfDialogService +
  nuevas pruebas de formateo humano (hora local, tipos/estados, duración, días, `CanDownload`).

## Tasks

- [x] T1. [S1,S5,S6,S10] Formateador humano + row VM (`BackupDisplayFormatter`, `BackupHistoryRowViewModel`). inline.
- [x] T2. [S4,S6,S10] Propiedades de presentación y refresh por zona horaria en `SettingsViewModel`. inline.
- [x] T3. [S1-S8] Estilos enterprise y reescritura XAML de las cuatro tarjetas. inline.
- [x] T4. [S10] Pruebas unitarias nuevas; build Release y tests focales/suite. inline.

## Log

- L1: "Actúa como un Principal WPF UI/UX & MVVM Architect. Rediseña al máximo nivel visual y ergonómico
  la sección de Configuración del Sistema en Desktop.Client (Zona Horaria Global, Permisos de Precio
  Manual, Respaldos de Base de Datos y Zona de Acciones Críticas) bajo el estándar Enterprise / Alta
  Visibilidad (WCAG AA/AAA), eliminando 100% de los solapamientos y recortes tanto en ventana ancha
  como estrecha y ocultando la jerga técnica detrás de un lenguaje claro orientado al dueño del negocio."
- L2 (2026-12-06): implementado. `BackupHistory` ahora expone `BackupHistoryRowViewModel` con fecha
  local, tipo/estado en español, detalle legible y `CanDownload`; el comando de descarga sigue
  recibiendo el DTO original. La zona horaria elegida re-renderiza el historial cacheado sin refetch.
  El nombre de la zona oculta el prefijo `(UTC…)` y conserva el nombre completo en ToolTip.
- L3 (verificación): `dotnet build CommandCenter.slnx -c Release -m:1` → 0 warnings / 0 errors.
  Pruebas nuevas: 32/32. Grupo solicitado (Backups/Settings/Administration/WpfDialogService) sin
  Postgres: 186/186. Grupo ManualPrice/HoldSale/PercentageInput/Authorization/PriceList: 297/300;
  los 3 fallos son el carril PostgreSQL sin `TEST_POSTGRES_CONNECTION` (entorno), no la UI.
  La suite completa se cortó por timeout de 30 min; antes mostró 2 fallos preexistentes de Moq en
  `MutationalEndpointsIdempotencyTests` y los tests Postgres sin conexión.
- L4 (visual): render real de `SettingsView` con datos de preview a 900/1024/1440/1920 px y 96/120 DPI.
  A 1024 (mínimo real de `MainWindow`, `MinWidth=1024`) no hay solapamientos ni textos cortados en
  cabeceras, KPI, filas ni botones. A 900, fuera del mínimo soportado, la tabla cae a scroll horizontal
  (los `MinWidth` de columna pedidos suman 632 px) y el resto de tarjetas se mantiene sin recortes.
  Se corrigieron: KPI con wrap (sin ellipsis), cápsula Admin con badge en segunda línea, etiquetas
  avanzadas con wrap y controles alineados en la misma fila.
- L5 (2026-12-06): el usuario pidió commit y push de todos los cambios de la rama `V0.15`.
