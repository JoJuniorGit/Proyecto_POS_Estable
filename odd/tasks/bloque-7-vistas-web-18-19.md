# Bloque 7 de vistas web: 18-configuracion-inventario y 19-configuracion-red

Objetivo: corregir la presentación de 18/19 sin cambiar contratos de negocio, handlers ni DTOs del backend.
Rama: V0.1 — Entrega: work units locales; push/PR a decisión del mantenedor — Runner: `npm --prefix Web.Frontend test`, `npm --prefix Web.Frontend run lint`, `npm --prefix Web.Frontend run build`.

## Specs

S1 — 18 inputs compactos. `Vigencia de anticipos` y `Plazo máximo` usan campos de 11rem (`w-44`) y 12rem desde 640px (`sm:w-48`). El sufijo `días` va integrado en el mismo control (`border-left`, fondo claro/oscuro), sin bordes internos duplicados. Solo se aceptan enteros `>= 0` (sin decimales, negativos ni texto). El botón de guardado queda a la derecha del campo.

S2 — 18 CTAs. `Guardar vigencia` y `Guardar plazo` quedan deshabilitados y neutros si no hay cambios válidos (valor parseable y distinto del guardado); se activan en `#7C3AED` solo con cambios reales.

S3 — 18 consistencia. Las 3 tarjetas llevan badge de ícono (`set-card-icon`) violeta claro/oscuro. El título de devoluciones dice `Plazo Máximo de Devoluciones` (sin `(Días)`). `Auto-guardado` → `Autoguardado`. El checkbox `Permitir stock negativo` usa estilo Enterprise (`#7C3AED`, caja 18px, check blanco, variantes claro/oscuro). Tarjetas y controles con `shadow-none`.

S4 — 19 textos. Cero tuteo. Con QR disponible: `Apunte con la cámara de su teléfono...`. Sin HTTPS: se oculta la invitación y se muestra `Habilite HTTPS en el servidor...`.

S5 — 19 UI/consistencia. Aviso ámbar y caja URL comparten la misma indicación de habilitar HTTPS. El estado sin HTTPS de la caja URL va en sans-serif atenuado (no `set-code` monoespaciado). Pill `Solo este equipo` cuando la IP es localhost/loopback. `Copiar URL` alineado y deshabilitado neutro si no hay URL. Sin `:` final en las etiquetas NOMBRE..., DIRECCIÓN..., URL... y Huella TLS. Columnas del grid balanceadas (1fr/1fr). `shadow-none` en las superficies de la vista.

S6 — Tests y compuerta. Tests `node:test` (SSR y helpers puros exportados) para S1-S5. Compuerta completa: suite web, lint 0/0, build web y 0 bytes `\r` en los archivos tocados. Reportar archivos tocados y resultados.

## Tasks

- T1 | S1, S2, S3 | F1 18-configuracion-inventario | delegated (W1, paralelo) | completado — focused 7/7, lint 0/0
- T2 | S4, S5 | F2 19-configuracion-red | delegated (W2, paralelo) | completado — focused 16/16, lint 0/0
- T3 | S6 | F3 compuerta, capturas y reporte | parent, tras T1-T2 | completado — suite 1389/1389, lint 0/0, build OK, 0 CR, capturas claro/oscuro verificadas

## Log

- L1 (2026-12-11, verbatim — pedido del mantenedor): "OBJETIVO GENERAL (BLOQUE 7)
Corregir vistas web: 18-configuracion-inventario y 19-configuracion-red.

1. 18-configuracion-inventario

Inputs: Vigencia de anticipos y Plazo máximo compactos (w-44 sm:w-48), sufijo integrado días (border-l, fondo claro/oscuro), sin bordes internos, solo enteros >= 0, botón de guardado a la derecha.

CTAs: Guardar vigencia y Guardar plazo deshabilitados neutros si no hay cambios válidos; activos #7C3AED solo con cambios reales.

Consistencia: Badges de ícono en las 3 tarjetas (violeta claro/oscuro), eliminar (Días) del título de devoluciones, cambiar Auto-guardado a Autoguardado, checkbox Permitir stock negativo estilo Enterprise, shadow-none.

2. 19-configuracion-red

Textos: Cero tuteo. Si hay QR: "Apunte con la cámara de su teléfono...". Si no hay HTTPS: ocultar invitación y mostrar "Habilite HTTPS en el servidor...".

UI/Consistencia: Coherencia entre aviso ámbar y caja URL; estado sin HTTPS en sans-serif atenuado; pill Solo este equipo si IP es localhost. Botón Copiar URL alineado y deshabilitado neutro si no hay URL; quitar : final en etiquetas (NOMBRE..., DIRECCIÓN..., URL...); balancear columnas; shadow-none.

3. Delegación Final

Despachar subagentes en paralelo para implementar las correcciones (código y ajuste de tests/fixtures si aplica).

Ejecutar compuerta (test, lint y build con 0 bytes \r) y reportar archivos tocados."
- L2 (2026-12-11): mapa. 18 = `components/settings/SettingsInventoryRules.jsx` (+ CSS propia nueva y test): inputs `type=number` full-width, títulos 2/3 sin badge, `Auto-guardado`, checkbox nativo, CTA siempre `btn-primary`. 19 = `pages/SettingsPairing.jsx` + bloque de emparejamiento en `pages/SettingsPage.css` + `SettingsPairing.test.js`: tuteo en la invitación, invitación visible sin HTTPS, mensajes ámbar/caja URL divergentes, estado monoespaciado, sin pill de localhost, botón URL primario, etiquetas con `:`, grid 0.95fr/1.05fr y sombra en el marco QR. Superficies disjuntas: W1 no toca `SettingsPage.css`; W2 no toca archivos de 18.
- L3 (2026-12-11): T1/T2 despachados en paralelo con superficies disjuntas. Test-first: RED observado por cada writer antes de implementar.
- L4 (2026-12-11): T1/T2 completados. W1: `SettingsInventoryRules.jsx/.css/.test.js` con grupos de 11rem/12rem y sufijo `días` (border-left, fondo `--set-soft`, input sin borde ni radio propio), inputs text + `inputMode="numeric"` saneados a dígitos, helpers `parseDays`/`sanitizeDaysInput`/`isDaysDirty`, saved-vs-draft para `Guardar vigencia`/`Guardar plazo` (neutros deshabilitados, `#7C3AED` solo con cambio real), badges `Package`/`CalendarClock`/`RotateCcw`, `Autoguardado`, título de devoluciones sin `(Días)` y checkbox Enterprise `set-inv-checkbox`. Evidencia: focused 7/7, lint 0/0. W2: `SettingsPairing.jsx/.test.js` + bloque de emparejamiento de `SettingsPage.css` con invitación formal condicionada al QR, línea `Habilite HTTPS en el servidor` sin HTTPS, aviso ámbar y URL coherentes, estado URL sans-serif atenuado, helper `isLoopbackAddress` + pill `Solo este equipo`, `Copiar URL` con `set-copy-btn--inactive` neutro, etiquetas sin `:`, grid 1fr/1fr y marco QR sin sombra. Evidencia: focused 16/16, lint 0/0.
- L5 (2026-12-11): T3 completado. Compuerta: focused 23/23, suite web 1389/1389 (3/3 lotes), lint 0 warnings/0 errores (396 archivos), build Vite OK (2254 módulos, 1.03 s). 0 bytes CR y sin BOM en los 7 archivos del bloque. Capturas 18/19 en claro y oscuro en `%TEMP%\bloque7-vistas-light|dark` verificadas visualmente: 18 tres badges violeta, campos compactos con `días`, CTAs neutros, checkbox Enterprise; 19 sin tuteo, aviso/URL coherentes, estado sans-serif, pill `Solo este equipo`, `Copiar URL` neutro y columnas balanceadas. El build regeneró `Backend.API/wwwroot` (bundle versionado).
