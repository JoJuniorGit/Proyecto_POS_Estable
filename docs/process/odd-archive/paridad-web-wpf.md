# Paridad visual Web ↔ WPF (sin POS, Catálogo ni Caja)

Objetivo: alinear las vistas de `Web.Frontend` con sus equivalentes `Desktop.Client` usando el sistema enterprise WPF (`Desktop.Client/Styles/EnterpriseTableSystem.xaml`) como referencia, preservando la lógica web y sin tocar POS, Catálogo ni Caja.
Branch: `V0.15`. Delivery: work unit local; push/PR a decisión del mantenedor.
Runner: `npm test`, `npm run lint`, `npm run build` en `Web.Frontend`.

## Specs

S1. Alcance: alinear "todas las vistas de la version web con sus equivalentes de la WPF" en: Pedidos Guardados, Retiros Pendientes, Cuentas por Cobrar (pendientes + pagadas), Historial de Ventas, Rentabilidad, Salud de Inventario, Conteo Físico, Configuración (moneda, pagos, conectividad, sistema) y Tasa de Cambio. Login queda fuera del alcance: se conserva la versión previa por decisión del mantenedor.

S2. Exclusiones estrictas (textual del usuario): "no toques el POS y catalogo", "Tampoco toques cierre de caja", "no toques de ninguna manera caja". Sin cambios de código, estilos ni render en `PosPage`, `CatalogPage`, `RegisterPage`, `RegisterClosePage`, `components/register/*`, `components/pos/*`, `PosPage.css`, `CatalogPage.css`, `RegisterPage.css`, `RegisterClosePage.css`. Ningún cambio compartido puede alterar el render de esas vistas: la capa enterprise es aditiva y opt-in.

S3. Capa enterprise web nueva (`src/styles/enterprise.css` + componentes `src/components/ui/enterprise/*`) equivalente a `EnterpriseTableSystem.xaml`: badge 40×40 radius 10 `#EDE9FE` icono `#6D28D9`; título 22 bold `#0F172A`; subtítulo 13.5 `#475569`; toolbar card `#FFFFFF` borde `#CBD5E1` radius 12 padding 16,14; búsqueda/input/combo 42 px borde `#94A3B8` foco `#6D28D9` 2 px radius 8; tabla card radius 12; cabecera 44 px `#F1F5F9` 12.5 bold `#1E293B` borde inferior 1.5; filas 56 hover `#F8FAFC` seleccionada `#F5F3FF`; scrollbar fina 6 px; pie de paginación integrado `#F1F5F9` borde superior 1.5 con conteo 13 semibold `#334155` y página activa `#6D28D9`; botones primario `#6D28D9`/hover `#5B21B6`, secundario blanco borde `#94A3B8`/hover `#EDE9FE`, icono 32×32; KPI card radius 12 con accent 4 px; tabs segmentados `#F1F5F9` con activo blanco; chips/pills; estados vacíos con icono, título 15 bold y subtítulo 13.

S4. Encabezados de vista: badge + título 22 + subtítulo 13.5 + acciones a la derecha, salvo medidas propias de la vista WPF (CxC 34/19; Configuración 42/13). En móvil se apilan sin perder acciones.

S5. Estructura por vista igual a la WPF: toolbar de filtros en tarjeta, tabla en tarjeta, pie de paginación integrado, franja KPI/tabs donde la WPF la tenga, estados vacíos y de carga equivalentes.

S6. Se preserva todo el comportamiento web existente: RBAC, paginación server-side y clamp, locks de pedidos, abonos, modales, exportaciones, atajos, tema oscuro, vistas móviles, guardas de rol y tests.

S7. Verificación: `npm test` 100 %, `npm run lint` sin errores nuevos, `npm run build` OK. El diff no incluye archivos de POS, Catálogo ni Caja.

## Tasks

| ID | Specs | Ruta | Estado | Evidencia |
| --- | --- | --- | --- | --- |
| T1 | S3 | inline | hecho | `src/styles/enterprise.css`, `components/ui/enterprise/EnterprisePageHeader.jsx`, `EnterprisePagination.jsx`, `index.css`; 6 tests |
| T2 | S1,S4,S5 | delegado | revertido | `LoginPage.jsx/.css` restaurados a `da9e06d` por decisión del mantenedor (se prefiere la versión anterior) |
| T3 | S1,S4,S5 | delegado | hecho | `PendingOrdersPage.jsx/.css`, `components/pending/*` (header, toolbar, tabla 44/60, footer, empty) |
| T4 | S1,S4,S5 | delegado | hecho | `PendingPickupsPage.jsx/.css` (KPI strip con conteos de servidor, tabs de estado, orden server-side, tabla 7 columnas, footer, empty) |
| T5 | S1,S4,S5 | delegado | hecho | `CreditReceivablesPage.jsx`, `components/credit/*` (header 34/19 + tabs inline, KPI strip con total local, tabla TOTAL+progreso, footer) |
| T6 | S1,S4,S5 | delegado | hecho | `HistoryPage.jsx/.css` (Fecha/Hora, Ver, footer con total monetario del período, empty) |
| T7 | S1,S4,S5 | delegado | hecho | `ProfitabilityPage.jsx/.css` (badge circular, KPI tintados, grid 4, tablas, alertas) |
| T8 | S1,S4,S5 | delegado | hecho | `InventoryHealthPage.jsx/.css` (filtros, ejecutivo 2×2 + distribución, tabs, footer global) |
| T9 | S1,S4,S5 | delegado | hecho | `StockCountPage.jsx/.css` (toolbar/tabla de sesiones, items con ACTUALIZADO, review 4 KPI) |
| T10 | S1,S4,S5 | delegado | hecho | `SettingsPage.jsx/.css`, `SettingsCurrencyFormat.jsx`, `SettingsPairing.jsx`, `SettingsPaymentMethods.jsx`, `components/settings/*` (rail 248, cards 12, tablas, ORDEN) |
| T11 | S1,S4,S5 | inline | hecho | `ExchangeRatePage.jsx/.css` (header, tasa 32, campo 42, historial, footer) |
| T12 | S2,S7 | inline | hecho | 852/852 tests; lint 0/0; build OK; auditoría de diff sin POS/Catálogo/Caja |

## Log

L1 (2026-11-29): Pedido del usuario, textual: "necesito alinear todas las vistas de la version web con sus equivalentes de la WPF excepto por el POS y catalogo, no toques el POS y catalogo." Corrección posterior, textual: "Tampoco toques cierre de caja" y "no toques de ninguna manera caja".

L2: Análisis de brechas delegado a 3 exploradores read-only sobre 12 pares WPF→Web. Hallazgos clave: la web no tiene primitivas enterprise (usa `.card`, `.cart-table`, `Pagination` como tarjeta separada, tokens `#673AB7`/`#6366F1` en vez de `#6D28D9`); faltan badges de encabezado, franjas KPI, tabs integrados, pies de paginación integrados y estados vacíos jerarquizados en la mayoría de las vistas; la lógica web (locks, abonos, exportaciones, móvil) debe conservarse. Decisión: capa `ent-*` aditiva y opt-in para no alterar POS/Catálogo/Caja.

L3: T1 hecho. `enterprise.css` + `EnterprisePageHeader` + `EnterprisePagination`. 6 tests SSR.

L4: T11 hecho (referencia). Tasa de Cambio: header enterprise, pill Modo Híbrido, acción Volver al POS, banners ámbar, tarjeta de tasa + formulario en dos columnas con campo enmarcado 42, historial enterprise con pie. Tests 12/12.

L5: T2/T3/T6 hechos. Login 420/16 con badge 52, etiquetas visibles, inputs 44 y teclado numérico accesible; sin servidor/QR (la web no tiene esa capa). Pedidos Guardados con header/toolbar/tabla 44/60/footer/empty, ojo "Ver productos" y avatar; locks/abonos intactos. Historial con toolbar card, columnas Fecha/Hora y Acciones Ver, footer con conteo de período (monetario requiere contrato backend) y empty. 43/43 tests enfocados.

L6: T4/T5/T9 hechos. Retiros con KPI strip 4 celdas, tabla de 7 columnas con avance, footer y empty; filtros/orden server-side quedan como brecha documentada. CxC con header 34/19 + tabs inline, KPI strip, tabla TOTAL con progreso y footer; modales y texto de anulación preservados. Conteo Físico con toolbar/tabla de sesiones, items con ACTUALIZADO y review de 4 KPI. 77/77 tests enfocados.

L7: T7/T8/T10 hechos. Rentabilidad con badge circular, KPI tintados, grid 4 columnas y tablas enterprise; Salud de Inventario con filtros, ejecutivo 2×2 + distribución, tabs y footer global; Configuración con rail 248, cards 12 y tablas enterprise, ORDEN con reordenamiento por `displayOrder`. Se documentan como fuera de alcance las secciones WPF que requieren backend nuevo (políticas de redondeo, stock negativo, zona horaria, servidor) y el rename de métodos. 39/39 tests enfocados.

L8: Ajustes tras smoke visual con Playwright (login claro/oscuro, pending, history, credit, pickups, stock-count, profitability, inventory-health, settings, exchange y verificación de POS/Catálogo/Caja sin cambios): (a) títulos del TopBar completados para pending/pickups/credit/health/stock-count; (b) los estados vacíos ya no se muestran junto al alerta de error en pending, pickups, historial, CxC, conteo y salud; (c) fix del hueco superior en los toolbars de Historial y Salud (flex wrap con línea fantasma) usando nowrap en desktop; (d) errores de red "Failed to fetch" traducidos vía `utils/userFacingError.js` en CxC, conteo, rentabilidad y salud; (e) `itemLabel` del historial corregido a "ventas". Tests 852/852; lint 0/0; build OK.

L9: Verificación final y cierre. `npm test` 852/852; `npm run lint` 0 warnings/0 errors; `npm run build` OK (el bundle regenerado en `Backend.API/wwwroot` no se incluye en el work unit; se restauró a HEAD); auditoría de diff sin archivos de POS, Catálogo, Caja ni Cierre Diario. Brechas funcionales documentadas: filtros/orden de Retiros, total monetario de período en Historial, secciones de Configuración dependientes de backend, keypad de Login sin test automatizado (no hay DOM testing en el runner).

L10: T4 ampliado para cerrar la brecha funcional: filtros de estado (Todas/No retirado/Parcial) y orden (Mas reciente/Mas antiguo/Mas unidades pendientes) server-side usando status/sort ya soportados por pendingPickupApi, con reset a pagina 1, conteos desde 
otPickedCount/partialCount y accion Limpiar filtros. Tests 15/15 enfocados; suite completa 852/852; lint 0/0; smoke visual OK.

L11 (2026-11-29): Correcciones pedidas por el mantenedor. (a) Login web revertido a la versión previa (archivos de \da9e06d\): se descarta la tarjeta enterprise con teclado numérico y se conserva el diseño oscuro original. (b) Se cierran las dos brechas que no requerían backend, con la semántica exacta de la WPF: Historial muestra el total monetario del período sumando las ventas visibles de la página (\FinalPaidAmountBsS\ + \EffectiveTotalUSD\), igual que \SalesHistoryViewModel\; CxC muestra el total local de Cartera abierta proyectando el total USD del conjunto filtrado a la \	odayRate\ que ya expone el servidor (misma proyección que \BalanceTodayBsS\), sin inventar tasa. Evidencia: 54/54 tests enfocados; lint 0/0; smoke visual de Historial, CxC y Login revertido.
