# Product

<!-- impeccable:product-schema 1 -->

## Platform

web

## Users

Dos usuarios primarios, con igual peso: el **cajero** y el **gerente/administrador**.

- El cajero trabaja de pie en el mostrador, con teclado y escáner, durante turnos completos. Su trabajo es cobrar rápido y cerrar su turno con la caja cuadrada, sin errores de monto ni de vuelto.
- El gerente/administrador supervisa inventario, precios, sesiones de caja, cierre diario, usuarios y tasa BCV desde la misma aplicación. Su trabajo es controlar el negocio con datos confiables.

Usuarios secundarios confirmados por el dominio: el rol `Driver` (entregas y retiros, bloqueado de ventas y caja) y el operador self-hosted (dueño técnico o soporte) que instala y mantiene el sistema en Windows con PostgreSQL.

## Product Purpose

CommandCenter POS es un punto de venta open-source y self-hosted para comercios de tienda única en Venezuela que operan en dos monedas (USD y Bs.S). Existe para que el negocio cobre, controle caja e inventario y cierre el día con exactitud financiera, con varias cajas y dispositivos móviles operando sobre la misma verdad. El éxito significa montos correctos al centavo, historial de ventas inmutable, caja cuadrada y stock confiable.

## Positioning

El mecanismo que define el producto es el **motor multimoneda con tasa congelada por venta**: cada transacción conserva el snapshot de la tasa BCV con la que se cobró, y el historial jamás se recalcula con la tasa del día. Un POS que solo convierte al vuelo no puede copiar eso sin rehacer su modelo de datos.

A eso se suma el modelo de entrega: el comercio instala y opera su propio sistema (backend central, cliente WPF para la caja principal, cliente web para cajas secundarias, tablets y teléfonos). No hay servicio hospedado ni suscripción.

## Operating Context

- Comercio de tienda única; una o varias cajas en la misma red local, más tablets y teléfonos.
- Caja principal en WPF (atajos de teclado POS, TLS pinning, actualización automática); cajas secundarias y móviles en web.
- Atajos POS compartidos: `F1` cobrar, `F2` enfocar buscador, `F3` cambiar cliente, `F4` poner en espera, `F5` sincronizar tasa BCV, `F6` precio manual / avance de efectivo, `F7` alternar lista de precios, `F8` limpiar venta; `ESC` cierra el modal superior; `+` / `-` / `Supr` ajustan cantidad o eliminan el ítem. Con un modal abierto se bloquean los atajos globales, y `+` / `-` / `Supr` se suprimen mientras se escribe en un input.
- Tasa BCV automática cada 2 horas o manual (admin / F5) cuando el comercio opera sin internet.
- Cobro mixto USD/Bs.S, vuelto multimoneda, caja chica, avances de efectivo, arqueo y cierre diario por turnos.
- Inventario: catálogo y variantes, conteos físicos, ajustes, kardex, importación/exportación y facturas de proveedor con OCR.
- Crédito a clientes, cuentas por cobrar, entregas y retiros.
- Despliegue Windows: PostgreSQL, NSSM, Inno Setup, respaldos diarios y monitor de salud.
- Interfaz en español, con dos formatos numéricos gobernados globalmente: venezolano contable (`172.786,94`) e internacional (`172,786.94`).
- Impresión de recibos y documentos operativos; escáner de cámara en móviles requiere HTTPS.

## Capabilities and Constraints

- Stack: ASP.NET Core 10, EF Core + Npgsql, PostgreSQL 16/18; WPF (.NET 10); React 19 + Vite 8.
- Dinero solo `decimal`; nunca `float`/`double`. El historial conserva el snapshot de tasa de cada transacción.
- RBAC: `Admin`, `Manager`, `Cashier`, `Driver`; `Driver` bloqueado en ventas y caja.
- Autenticación JWT, cambio obligatorio de contraseña semilla, bloqueo por intentos fallidos y secretos fuera del repositorio.
- Validación de precio y descuento en el servidor (zero-trust); SignalR para tasa de cambio y ventas en espera.
- Operación LAN-first; tolerante a conectividad intermitente mediante sincronización manual de tasa.
- Licencia MIT; el proyecto se distribuye como código abierto self-hosted.

## Brand Commitments

- Nombre: **CommandCenter POS**.
- Open source bajo licencia MIT.
- Interfaz en español para el mercado venezolano.
- Activos existentes: iconos de aplicación (`app.ico`, `app.png`, `icon_256.png`) y favicon web. No hay manual de marca ni testimonios.

## Evidence on Hand

- Implementación completa en el repositorio: `Backend.API`, `Sales.Module`, `Inventory.Module`, `Desktop.Client`, `Web.Frontend`, `UpdaterService` e instalador.
- Documentación: `README.md`, `architecture-*.md`, `docs/` (instalación, despliegue, proxy inverso, runbooks), `AGENTS.md` y `docs/reporte.txt` (auditoría técnica).
- Pruebas automatizadas: suite .NET (691 pruebas reportadas en la auditoría 8.7), suite web (75) y pruebas E2E con Playwright/FlaUI.
- Activos visuales: solo iconos de aplicación y favicon; no hay capturas de producto, casos de estudio, testimonios ni clientes públicos.
- No hay precios, planes ni material de marketing; no fabricarlos.

## Product Principles

1. **Exactitud financiera intocable:** decimal, redondeo explícito y snapshots inmutables. El historial jamás se recalcula con la tasa de hoy.
2. **Seguridad por defecto:** RBAC estricto y validación de precio y descuento en el servidor. El cliente nunca es autoridad financiera.
3. **Velocidad sin error:** cada flujo de venta se juzga por la rapidez del cajero en el mostrador, pero nunca a costa de un monto o un vuelto incorrecto.
4. **Un solo usuario manda por flujo:** el cajero manda en la venta, el gerente manda en el control. El mismo sistema sirve a ambos sin degradar a ninguno.
5. **Una sola verdad compartida:** WPF y web comparten contratos y comportamiento; cambia el dispositivo, no la regla.
6. **Autonomía del operador:** self-hosted, open-source y respaldos propios; el negocio es dueño de sus datos y su despliegue.
