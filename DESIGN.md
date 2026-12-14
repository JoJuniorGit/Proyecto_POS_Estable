---
name: CommandCenter POS
description: Self-hosted dual-currency point of sale for Venezuelan retail.
colors:
  command-violet: "#6D28D9"
  command-violet-deep: "#5B21B6"
  command-violet-pressed: "#4C1D95"
  command-violet-dark: "#7C3AED"
  lavender-accent-dark: "#A78BFA"
  lavender-wash: "#EDE9FE"
  legacy-violet: "#673AB7"
  ink-slate: "#0F172A"
  slate-surface: "#1E293B"
  slate-raised: "#F1F5F9"
  cool-paper: "#F8FAFC"
  muted-slate: "#475569"
  faint-slate: "#64748B"
  border-slate: "#CBD5E1"
  border-soft: "#E2E8F0"
  ledger-green: "#16A34A"
  alert-red: "#DC2626"
  pause-amber: "#D97706"
typography:
  page-title:
    fontFamily: "Inter, -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, sans-serif"
    fontSize: "22px"
    fontWeight: 700
    lineHeight: 1.15
    letterSpacing: "-0.01em"
  section-title:
    fontFamily: "Inter, -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, sans-serif"
    fontSize: "15px"
    fontWeight: 700
    lineHeight: 1.3
  body:
    fontFamily: "Inter, -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, sans-serif"
    fontSize: "13.5px"
    fontWeight: 400
    lineHeight: 1.5
  label:
    fontFamily: "Inter, -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, sans-serif"
    fontSize: "12px"
    fontWeight: 600
    lineHeight: 1.3
  data:
    fontFamily: "Inter, -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, sans-serif"
    fontSize: "13.5px"
    fontWeight: 600
    lineHeight: 1.4
    fontFeature: "tnum"
rounded:
  control-sm: "6px"
  control: "8px"
  badge: "10px"
  card: "12px"
  lg: "16px"
  pill: "999px"
spacing:
  xs: "4px"
  sm: "8px"
  md: "12px"
  lg: "16px"
  xl: "24px"
  xxl: "32px"
components:
  button-primary:
    backgroundColor: "{colors.command-violet}"
    textColor: "#FFFFFF"
    typography: "{typography.label}"
    rounded: "{rounded.control}"
    padding: "0 16px"
    height: "40px"
  button-primary-hover:
    backgroundColor: "{colors.command-violet-deep}"
  button-primary-active:
    backgroundColor: "{colors.command-violet-pressed}"
  button-secondary:
    backgroundColor: "{colors.cool-paper}"
    textColor: "{colors.muted-slate}"
    rounded: "{rounded.control}"
    padding: "0 16px"
    height: "40px"
  input:
    backgroundColor: "#FFFFFF"
    textColor: "{colors.ink-slate}"
    rounded: "{rounded.control}"
    padding: "0 10px"
    height: "42px"
  card:
    backgroundColor: "#FFFFFF"
    rounded: "{rounded.card}"
    padding: "14px 16px"
  pill-success:
    backgroundColor: "#DCFCE7"
    textColor: "{colors.ledger-green}"
    rounded: "{rounded.pill}"
    padding: "4px 10px"
  chip-accent:
    backgroundColor: "{colors.lavender-wash}"
    textColor: "{colors.command-violet}"
    rounded: "{rounded.control-sm}"
    padding: "3px 8px"
  nav-link-active:
    backgroundColor: "{colors.command-violet}"
    textColor: "#FFFFFF"
    rounded: "{rounded.control-sm}"
    padding: "0.42rem 1rem"
---

# Design System: CommandCenter POS

## Overview

**Creative North Star: "El Libro del Mostrador"**

CommandCenter POS se ve como un libro contable abierto sobre el mostrador: papel frío, tinta pizarra y columnas de números que se alinean solas. No hay decoración compitiendo con la venta. La interfaz es un instrumento de trabajo que se lee de un vistazo bajo luz de local comercial, con el cajero de pie y el gerente revisando el mismo dato desde otra pantalla.

La densidad es de software empresarial, no de landing page: 13,5px de cuerpo, filas de 56px, encabezados de tabla de 44px y cifras en `tabular-nums`. La jerarquía se construye con posición, peso y borde —no con color—. El violeta es la única voz de acción; verde, rojo y ámbar solo hablan de dinero y estado.

El sistema es plano en reposo y se define por bordes de 1px y radios contenidos: 12px en tarjetas, 8px en controles, píldoras completas para estado. El tema por defecto es oscuro (fallback de `pos-theme`); el claro es la variante diurna. En oscuro, el acento de texto sube a `#A78BFA` y las acciones sólidas usan `#A78BFA` con texto `#0F172A` (6,6:1); la estructura no cambia.

**Key Characteristics:**
- Tabla primero: la pantalla operativa arranca con datos, no con tarjetas.
- Violeta Command único para acción, navegación activa y selección.
- Cifras tabulares y formato dual Bs.S / USD en toda superficie monetaria.
- Bordes fríos, sombra casi invisible, cero gradientes decorativos.
- Interfaz en español con dos formatos numéricos globales (venezolano contable e internacional).
- Paridad visual con el cliente WPF: mismos contratos, misma lectura.

## Colors

Paleta fría de pizarra sobre papel, con un violeta profundo como única señal de acción.

### Primary
- **Command Violet** (#6D28D9): color de marca operativo. Botón primario, ítem de navegación activo, paginación activa, foco de campos y regla de selección de fila. Es el único acento permitido en superficies nuevas.
- **Command Violet Deep** (#5B21B6): hover del botón primario y de la navegación activa.
- **Command Violet Pressed** (#4C1D95): estado presionado del botón primario.
- **Command Violet Dark** (#7C3AED): violeta de firma en superficies puntuales del tema oscuro (checkout del POS, modales), donde mantiene texto blanco con contraste suficiente.
- **Lavender Accent Dark** (#A78BFA): acento de texto, foco, bordes y navegación activa sobre superficie oscura. Falla como fondo de botón con texto blanco (2,7:1); no se usa así.
- **Lavender Wash** (#EDE9FE): fondo de chips, badges de página y selección suave. Nunca se usa como color de texto.
- **Legacy Violet** (#673AB7): remanente de la capa POS anterior (`--accent-primary`). Se conserva en superficies legacy —total del resumen, botón de cobro, enlaces— pero no se introduce en pantallas nuevas.

### Neutral
- **Ink Slate** (#0F172A): texto principal en claro y fondo base en oscuro; también fondo del tooltip.
- **Slate Surface** (#1E293B): superficie de tarjetas y campos en tema oscuro.
- **Slate Raised** (#F1F5F9): encabezado de tabla, fondo de paginación y bandas de sección.
- **Cool Paper** (#F8FAFC): fondo de aplicación y de tarjetas elevadas en claro.
- **Muted Slate** (#475569): texto secundario, subtítulos y etiquetas de columna.
- **Faint Slate** (#64748B): metadatos, placeholders y texto deshabilitado.
- **Border Slate** (#CBD5E1): borde estándar de tarjetas, tablas y controles.
- **Border Soft** (#E2E8F0): separadores internos, filas y bordes de menor peso.

### Semantic
- **Ledger Green** (#16A34A): éxito, stock disponible, tasa vigente, montos cobrados.
- **Alert Red** (#DC2626): error, deuda, stock agotado, acción destructiva.
- **Pause Amber** (#D97706): advertencia, tasa desactualizada, pedido en espera.

### Named Rules
**La Regla del Único Color de Acción.** El violeta se reserva para lo que el usuario puede accionar o para el estado que acaba de elegir. Si un elemento no es botón, enlace, pestaña activa, fila seleccionada o foco, no lleva violeta.

**El Color Semántico No Decora.** Verde, rojo y ámbar solo codifican estado financiero u operativo. Nunca se usan para "dar vida" a una sección, un ícono o un encabezado.

## Typography

**Display Font:** Inter (con fallback a `-apple-system`, `Segoe UI`, Roboto)
**Body Font:** Inter (misma pila)
**Label/Mono Font:** `Consolas`, `Menlo`, monospace — solo para comprobantes, referencias y bloques de recibo.

**Character:** Una sola familia, pesos 400/600/700/800. La personalidad no viene del tipo sino del ritmo: títulos cortos, cuerpo compacto, etiquetas en mayúscula con tracking leve y columnas numéricas perfectamente alineadas. Nada de serifas, nada de itálicas decorativas.

### Hierarchy
- **Page Title** (700, 22px, 1.15, -0.01em): encabezado de página con badge de ícono a la izquierda. Variantes 24px (`is-lg`) y 19px (`is-sm`).
- **Section Title** (700, 15px): título dentro de tarjeta o banda de tabla; el subtítulo va a 11,5–13,5px en Muted Slate.
- **Body** (400, 13,5px, 1.5): texto de tabla, descripciones y formularios. En POS legacy el cuerpo sube a 14–16px.
- **Data** (600, 13,5px, `tabular-nums`): montos, cantidades, IDs y fechas. Alineación a la derecha en columnas numéricas.
- **Label** (600–700, 10,5–12px, tracking 0.03–0.04em, mayúsculas): encabezados de tabla, etiquetas KPI y campos.
- **POS Total** (800, 1,85rem, 1.2): única cifra que rompe la escala; vive en el resumen de venta y es el ancla visual del cobro.

### Named Rules
**La Regla del Número Tabulado.** Todo monto, cantidad o fecha que se repita en columna usa `font-variant-numeric: tabular-nums`. Un total que baila entre filas es un error de diseño, no un detalle.

**La Regla del Texto Real.** El proyecto declara Inter pero no embarca el archivo: en Windows el render real cae a Segoe UI. Diseñá contra la pila completa, no contra Inter como si estuviera garantizada.

## Layout

Shell fijo: sidebar de 240px y topbar de 56px; el contenido respira con 12px verticales y 20px horizontales (`0.75rem 1.25rem`). La sidebar es la única columna persistente; todo lo demás es un canvas de una sola columna que se llena de tablas y bandas.

Las pantallas operativas siguen el orden: encabezado con badge, título y acciones → banda de KPIs o toolbar → tabla con paginación integrada. El POS rompe el patrón con un grid de dos columnas (`1fr 340px`): carrito a la izquierda, resumen sticky a la derecha. En móvil el resumen deja de ser sticky y el carrito pasa a tarjetas.

Densidad: filas de tabla de 56px, encabezados de 44px, controles de 40–42px, botones compactos de 34px. El ancho de lectura no se limita porque la tabla manda; los textos de ayuda se limitan a 460px.

Breakpoints observados: 1024px (grids KPI a 2 columnas), 900px (topbar reordena pestañas, KPIs se envuelven), 768px (sidebar pasa a drawer con overlay, topbar ocupa todo el ancho), 640px (ajustes finos de POS y modales).

### Named Rules
**La Tabla Primero.** Si la pantalla lista entidades —pedidos, ventas, productos, movimientos— la tabla es el primer objeto después del encabezado. Las tarjetas resumen van arriba, nunca en lugar de la tabla.

## Elevation & Depth

Sistema plano con sombra funcional mínima. En reposo, una tarjeta se separa del fondo por borde de 1px y una sombra de 1–2px; la profundidad la construyen las capas tonales (`surface` → `surface-soft` → `surface-muted`), no el blur. El hover puede subir la sombra; el estado seleccionado se marca con una regla interior violeta de 3px, no con elevación.

Los modales son la excepción: overlay `rgba(0,0,0,0.6)` con `backdrop-filter: blur(3px)` y entrada `scaleUp` de 200ms. El éxito de venta usa overlay más denso (`0.75`) y blur de 4px.

### Shadow Vocabulary
- **Card rest** (`0 1px 2px rgba(15, 23, 42, 0.03)`): separación mínima de tarjetas enterprise.
- **Raised** (`0 4px 10px -6px rgba(15, 23, 42, 0.18)`): hover de elementos elevados y tooltips.
- **Legacy sm/md/lg** (`0 1px 2px`, `0 4px 6px -1px`, `0 10px 15px -3px`): capa anterior; se tolera en POS y páginas no migradas.
- **Modal overlay** (`rgba(0, 0, 0, 0.6)` + `blur(3px)`): separa el diálogo del contexto sin apagar la pantalla.

### Named Rules
**La Regla de lo Plano en Reposo.** Una superficie en reposo no flota. La sombra aparece solo como respuesta a hover, elevación real o modal; si una tarjeta necesita sombra para entenderse, el problema es el borde o el contraste.

## Shapes

Geometría contenida y consistente: 12px en tarjetas y bandas, 8px en controles y botones, 6px en chips, paginadores y pestañas, 10px en badges de página y contenedor de tabs, 999px en píldoras de estado y avatares. Excepción: el stadium de Configuración mide 26px de alto y usa 13px (`height / 2`). No hay esquinas a 0° ni radios intermedios inventados.

Bordes: 1px estándar, 1,2px en inputs de búsqueda y selects, 1,5px bajo encabezado de tabla y sobre paginación. La selección de fila se dibuja con `inset 3px 0 0` violeta, no con fondo saturado. Los íconos viven en badges cuadrados de 34–42px con radio 9–10px, o en círculos de 56px para estados vacíos.

### Named Rules
**La Regla 12/8.** Tarjetas a 12px, controles a 8px. Si dudás, ese es el radio; cualquier otro valor tiene que justificarse por función (píldora, badge, avatar).

## Components

### Buttons
- **Shape:** rectángulo suave (8px), altura 40px, padding 16px, texto 13,5px/600.
- **Primary:** Command Violet con texto blanco. Hover a `#5B21B6`, activo a `#4C1D95`; en oscuro, fondo `#A78BFA` con texto `#0F172A`, hover `#C4B5FD` y activo `#DDD6FE`.
- **Secondary:** superficie blanca, borde `#94A3B8`, texto `#1E293B`. Hover: fondo lavanda, borde y texto violeta.
- **Icon:** 32×32, radio 6px, mismo tratamiento que secondary.
- **Small:** 34px de alto, 12,5px de texto.
- **Legacy POS:** `.btn` con padding `0.6rem 1.25rem`, radio 6px y `:active` a `scale(0.97)`; el botón de cobro mide 52px de alto y es el control más alto de la pantalla.
- **Disabled:** fondo `#E2E8F0`, texto `#64748B`, sin sombra y sin opacidad artificial en el POS.

### Chips y Pills
- **Chip:** radio 6px, borde 1px, 11,5px/600, fondo `surface-soft`. Variantes accent (lavanda), success, warning y danger con fondo suave y borde del color semántico.
- **Pill global:** radio 999px, padding `4px 10px`, 11,5px/600. Se usa para estado de tasa, stock o conexión. El punto de estado va inline antes del texto.
- **Pill de Configuración (stadium):** en Configuración y Respaldos, `.set-page .ent-pill` y `.backup-pill` miden 26px de alto, radio 13px (`height / 2`), borde 1px, padding `0 12px`, 11,5px/700, line-height 1.2, contenido centrado y `nowrap`. Ahí no se usa 999px ni una clase one-off: las variantes semánticas se extienden en `SettingsPage.css`.

| Significado | Fondo | Borde | Texto |
| :--- | :--- | :--- | :--- |
| Éxito / completada / efectivo | `#DCFCE7` | `#BBF7D0` | `#15803D` |
| Peligro / fallida | `#FEF2F2` | `#FECACA` | `#B91C1C` |
| Advertencia / en curso | `#FEF3C7` | `#FDE68A` | `#B45309` |
| Info / USD | `#EFF6FF` | `#BFDBFE` | `#1D4ED8` |
| Acento / Bs.S | `#F5F3FF` | `#DDD6FE` | `#6D28D9` |
| Neutral / auto-save | `#F1F5F9` | `#CBD5E1` | `#64748B` |

  La variante Info (`.is-info`) es la misma píldora azul del stadium WPF para USD. En oscuro la paleta se resuelve con los tokens `--set-*` oscuros: success `#4ADE80`, danger `#F87171`, warning `#FBBF24`, info `#7DD3FC`, con fondo y borde en rgba del mismo color (8–35 %). No hardcodees los hex claros en una píldora nueva.

### Cards / Containers
- **Corner Style:** 12px (`--ent-radius-card`).
- **Background:** `#FFFFFF` en claro, `#1E293B` en oscuro.
- **Shadow Strategy:** solo card-rest; hover sube a raised cuando la tarjeta es interactiva.
- **Border:** 1px `#CBD5E1`; separadores internos `#E2E8F0`.
- **Internal Padding:** 14–20px; las bandas de toolbar usan `14px 16px`.

### Inputs / Fields
- **Style:** altura 42px, borde 1,2px `#94A3B8`, radio 8px, fondo de superficie, texto 13,5px. Búsqueda con ícono a 12px y padding izquierdo de 38px.
- **Focus:** borde a Command Violet y grosor 2px; en la capa legacy, halo de 3px `rgba(103, 58, 183, 0.15)`.
- **Disabled:** fondo `surface-soft`, borde suave, texto atenuado.
- **Compact:** 36px de alto para toolbars densas.

### Navigation
- **Sidebar:** 240px fijos, fondo `#F8F9FA` (oscuro `#0F172A`), borde derecho `#CBD5E1`. Marca en violeta con subtítulo de 0,7rem.
- **Links:** 14px/500, padding `0.42rem 1rem`, radio 6px, margen lateral de 0.5rem. Hover `#E2E8F0`; activo fondo Command Violet con texto blanco.
- **Secciones:** 0,65rem, mayúsculas, tracking 0.08em, `#64748B`.
- **Topbar:** 56px, superficie blanca, borde inferior; pestañas y acciones en pills compactas. La tasa BCV vive en una píldora lavanda a la derecha.
- **Móvil:** la sidebar se convierte en drawer con overlay y blur de 2px; el botón de menú aparece a 768px.

### Tables (signature)
- **Structure:** encabezado de 44px sobre `#F1F5F9`, borde inferior 1,5px; filas de 56px con separador 1px `#E2E8F0`; última fila sin borde.
- **Typography:** encabezado 12,5px/700 (mayúsculas opcionales con tracking 0.03em); cuerpo 13,5px; celda principal 600; metadato 12,5px/500 en `#475569`; números a la derecha con `tabular-nums`.
- **States:** hover `#F8FAFC`; seleccionada `#F5F3FF` con regla interior violeta de 3px; fila clickeable con cursor pointer.
- **Pagination:** banda integrada al pie de la tarjeta, fondo `surface-soft`, botones de 32px y botón activo violeta con texto blanco.

### POS Summary (signature)
- **Structure:** tarjeta blanca de 340px, sticky bajo la topbar; header con título y selector de lista de precios; filas etiqueta/valor; bloque de total en `#F8F9FA` con radio 10px.
- **Total:** etiqueta 0,75rem/700 con tracking 0.1em; monto principal 1,85rem/800 en Legacy Violet; equivalente USD 0,95rem/600 en Muted Slate.
- **Actions:** botón de cobro de 52px a ancho completo, seguido del botón de retención en ámbar translúcido. Ambos comparten el estado deshabilitado neutro.

### Modals
- **Overlay:** `rgba(0,0,0,0.6)` con blur 3px.
- **Container:** tarjeta de 12px, máximo 500px por defecto, `max-height: 90vh`, header centrado con borde inferior y cierre circular a la derecha.
- **Motion:** `fadeIn` 200ms en overlay, `scaleUp` 200ms en contenedor; `prefers-reduced-motion` desactiva animaciones.

## Do's and Don'ts

### Do:
- **Do** usar Command Violet (#6D28D9) para acción primaria, navegación activa y selección; en oscuro, #A78BFA para acciones sólidas con texto #0F172A, y para texto, foco y bordes.
- **Do** alinear montos a la derecha con `tabular-nums` y mantener el formato dual Bs.S / USD en la misma jerarquía visual.
- **Do** respetar 12px en tarjetas y 8px en controles; 6px solo para chips, tabs y paginadores.
- **Do** empezar las pantallas de listado con una tabla enterprise y su paginación integrada.
- **Do** usar píldoras para estado y chips para metadatos; el punto de color va antes del texto.
- **Do** mantener la copy en español y los dos formatos numéricos configurables (venezolano contable e internacional).
- **Do** dejar el reposo plano: borde de 1px y sombra card-rest como máximo.

### Don't:
- **Don't** introducir Legacy Violet (#673AB7) en pantallas nuevas; es deuda de migración, no un segundo color de marca.
- **Don't** usar verde, rojo o ámbar como decoración ni para "destacar" una sección sin significado de estado.
- **Don't** escribir montos en columnas sin `tabular-nums`.
- **Don't** poner texto blanco sobre Lavender Accent Dark (#A78BFA): rinde 2,7:1 y no pasa AA. Sobre ese violeta claro, el texto va oscuro (#0F172A).
- **Don't** poner sombras grandes o gradientes en tarjetas en reposo.
- **Don't** usar mayúsculas en párrafos; se reservan para etiquetas, encabezados de tabla y secciones de navegación.
- **Don't** inventar radios fuera de la escala (4px, 14px, 20px) ni mezclar el radio legacy de 6px en tarjetas.
- **Don't** convertir el resumen de venta en una tarjeta más: su total es el ancla de la pantalla de cobro.
