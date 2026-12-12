# Plan maestro — Offline-first multi-dispositivo (PC ↔ móvil)

**Rama:** `V0.20-mobile-remoto`
**Fecha:** 2026-12-03
**Estado:** diseño de fases; implementación no iniciada
**Alcance:** Backend .NET, Desktop WPF, Web React (solo lo mínimo), app móvil, instalador, QA
**No incluye:** cambios de facturación/cierre (ver handoff `2026-11-30`), OCR, facturación fiscal

Punto de entrada para cualquier sesión. Leer completo antes de abrir el handoff asignado.

---

## 1. Objetivo

Cada dispositivo vinculado (PC secundaria y teléfono) opera con su propio store local: catálogo y listas de precio **completos sin internet**, alta de productos, actualización de precios por factura/lista, ventas e historial local. Al recuperar internet, cada dispositivo sincroniza contra un **hub** (la PC principal) y los cambios se propagan al resto de forma idempotente, sin pérdida de cambios y sin duplicar productos.

## 2. Decisiones cerradas

- **D1 Topología estrella.** Hub único = PC principal (Backend.API + PostgreSQL). Sin malla P2P entre teléfonos.
- **D2 Store local por dispositivo.** SQLite en PC secundaria y móvil. PostgreSQL del hub es la fuente canónica.
- **D3 Identidad de sync.** UUIDv7 en entidades sincronizables + tabla alias `id local ↔ id global` para el legado `int`.
- **D4 Outbox append-only + cursor.** Cada dispositivo encola cambios; `push` → hub aplica y asigna secuencia global → `pull` por cursor. Aplicación idempotente por UUID de cambio.
- **D5 Precios append-only.** Cada cambio crea una **versión nueva**; el puntero a la versión activa es LWW; facturas y ventas referencian la versión usada. Nunca `UPDATE` in-place de precios.
- **D6 Stock negativo permitido.** Usa `Inventory.AllowNegativeStock` (ya existe en `Core/Constants/SettingKeys.cs`). La venta se aplica una sola vez por UUID; reporte de reconciliación al sincronizar.
- **D7 Comprobantes off.** `Invoicing.Enabled` (default `false`, diseñado en handoff `2026-11-30`, sección 3.1). Sin impresión; número interno invisible; el hub lo asigna al sincronizar.
- **D8 Día de negocio.** Asignación local offline con el último corte conocido; el servidor reconcilia al sincronizar (modelo en handoff `2026-11-30`, secciones 3.2/3.3).
- **D9 Dedupe de productos en el hub por SKU normalizado.** El SKU es único **por base** (`IX_Products_SKU` filtrado, `InventoryDbContext.cs:52-55`), no entre bases. Si el SKU existe: alias + enlace de línea de factura, nunca segunda inserción.
- **D10 Pairing remoto.** El token efímero single-use actual se extiende a internet con TLS y registro/revocación por dispositivo (hoy no existe registro de dispositivos).
- **D11 Settings y tasa BCV replicados.** Setting LWW con auditoría; tasa append-only con timestamp efectivo. La venta siempre guarda su snapshot de tasa.
- **D12 Alcance de la app móvil v1.** Auth offline, catálogo/lista completa, alta de productos, precios, ventas, historial, sync y pairing, **con estos cortes:** sin caja chica, crédito, cierres ni reportes en v1.
- **D13 Stack móvil (decidida).** **React Native + Expo** (decisión del mantenedor, 2026-12-09): reutiliza React del equipo, `expo-sqlite`, cámara para códigos de barras y distribución por APK/EAS. .NET MAUI queda descartado.
- **D14 Auth offline.** Token cacheado + PIN local con hash y ventana configurable; RBAC congelado en el dispositivo; operaciones sensibles (settings, usuarios, precios masivos) exigen online. Se implementa en el handoff 06.
- **D15 Orden de commit del journal.** La secuencia del journal se asigna dentro de un `pg_advisory_xact_lock` transaccional, retenido hasta el commit; el orden de secuencia coincide con el orden de commit. Cierra el riesgo de cursor del handoff 01 (01-B).

## 3. Modelo de sync (resumen)

1. **Primer vínculo:** snapshot completo (catálogo, precios, settings, tasa, clientes).
2. **Después:** push del outbox → hub valida/aplica → secuencia global → pull de cambios > cursor.
3. **Reintentos:** idempotentes por UUID; el cliente puede reintentar sin duplicar.
4. **Conflictos:** producto = registro LWW con auditoría; precio = versiones (no hay conflicto destructivo); venta = append-only (no hay conflicto).
5. **Stock:** se replican **movimientos**, no cantidades absolutas. El stock local se deriva; al sincronizar se reconcilia.
6. **Borrados:** lógicos (`IsDeleted`) replicados; nada se borra físicamente.

## 4. Fases, handoffs y dependencias

| # | Handoff | Sesiones | Depende de | Entrega |
|---|---------|----------|------------|---------|
| 0 | `2026-11-30-switch-facturacion-cierre-hora-historial.md` | 1–2 | — | `BusinessDay`, switch de facturación, hora de cierre |
| 01 | `2026-12-03-sync-01-nucleo.md` | 2 | 0 | Identidad, outbox, protocolo, settings |
| 01-B | `2026-12-09-sync-01b-cursor-commit-order.md` | 1 | 01 | Secuencia = orden de commit; riesgo de cursor cerrado (completado) |
| 02 | `2026-12-03-sync-02-catalogo-precios.md` | 2 | 01 | Snapshot/deltas, precios versionados, dedupe, tasa |
| 03 | `2026-12-03-sync-03-ventas-historial.md` | 2 | 01, 02, 0 | Ventas offline, historial, negativos, numeración |
| 04-A | `2026-12-03-sync-04-desktop-offline.md` (sección 04-A) | 2 | 02, 03 | Store SQLite, catálogo y estado de sync (completado) |
| 04-B | `2026-12-09-sync-04b-desktop-ventas-offline.md` | 2 | 03, 04-A | Venta local + outbox real (completado) |
| 04-C | `2026-12-09-sync-04c-desktop-catalogo-offline.md` | 1–2 | 04-B | Catálogo/precios/facturas offline (completado, ANEXO CXV) |
| 05 | `2026-12-03-sync-05-pairing-remoto.md` | 1 | 01 | Vínculo por internet + registro/revocación |
| 06 | `2026-12-03-sync-06-app-movil.md` | 3–4 | 02, 03, 05, D13 (decidida) | App móvil v1 (React Native + Expo) |
| 06-B | `2026-12-09-sync-06b-precio-autenticidad.md` | 1–2 | 06 | Validación server-side del precio offline (completado, ANEXO CXVIII) |
| 06-C | `2026-12-09-sync-06c-precio-vigencia.md` | 1 | 06-B | Acotar versión de precio por vigencia (completado, ANEXO CXIX) |
| 06-D | `2026-12-09-sync-06d-occurredat-cota-inferior.md` | 1 | 06-C | Cota inferior de `occurredAt` y días cerrados (completado, ANEXO CXX) |
| 06-E | `2026-12-12-sync-06e-mobile-escaneo-precios.md` | 2–3 | 06, 04-C, 06-B/C | Escaneo de facturas y listas Excel en móvil; aplicar el mayor (siguiente) |
| 07 | `2026-12-03-sync-07-instalador.md` | 2 | 05, 06 | Instalador hub/desktop, distribución móvil, backup |
| 07-B | `2026-12-09-sync-07b-release-instalador.md` | 1–2 | 07 | Firma, wwwroot, fixes de instalador y release (completado técnico; firma/VM pendientes) |
| 07-C | `2026-12-12-sync-07c-instalador-postgres-descarga.md` | 1–2 | 07-B | PostgreSQL local por descarga en Hub, checkbox Hub-only (siguiente) |
| 08 | `2026-12-03-sync-08-qa-e2e.md` | 2 | 03, 04, 06, 06-D, 06-E, 07-C | E2E multi-dispositivo + gate de release (BLOCKED G1/G2/G4-release/G5; G3 test lane 4883/4883; G4 APK debug local 92 MB; restore real/RTO y hardware blocked; ver `docs/qa/2026-12-09-gate-08-e2e.md`) |
| — | `docs/mapa-paridad-pc-movil.md` | continua | 06 | Matriz viva de paridad PC ↔ móvil |

## 5. Protocolo de sesión

1. Leer este documento y el handoff asignado completos.
2. `git status` limpio en `V0.20-mobile-remoto`; no crear otras ramas.
3. Implementar **solo** el alcance del handoff; no adelantar fases.
4. Build/tests indicados en el handoff; registrar fallos ambientales, no ocultarlos.
5. ANEXO en `docs/reporte.txt` y commit `feat(8.2xx): ...` (coordinar numeración).
6. Actualizar `docs/mapa-paridad-pc-movil.md` si la fase toca funcionalidad comparable PC ↔ móvil.
7. Reportar archivos, tests, evidencia y riesgos. **No push/PR/merge sin autorización.**

## 6. Definición de done global

- [ ] Dos PCs + un teléfono operan offline con catálogo y listas de precio completos.
- [ ] Cambios concurrentes de precio se conservan como versiones; ninguno se pierde.
- [ ] Ventas offline aparecen una sola vez en historial; stock negativo reconciliado.
- [ ] SKU duplicado entre dispositivos se fusiona sin duplicar producto.
- [ ] Pairing por internet con revocación por dispositivo.
- [ ] Instalador reproducible + backup/restore probado.
- [ ] E2E del handoff 08 en verde y mapa de paridad sin gaps injustificados.

## 7. Riesgos

- **Producto LWW** puede pisar campos no-precio; la auditoría es obligatoria.
- **Stock negativo** puede ocultar sobreventa; el reporte de reconciliación es parte del entregable.
- **Auth offline** amplía la superficie si se roba el dispositivo; PIN + ventana + revocación.
- **Hub = punto único de fallo**; backup diario y restore probado antes de producción.
- **Cursor de pull (resuelto en 01-B):** la secuencia del journal se asigna dentro del advisory lock y el orden coincide con el commit. Es un invariante a no romper.
- **App móvil** es el entregable más grande; el stack ya está decidido (React Native + Expo), el riesgo es el tamaño, no la decisión.
- **Vigencia de precio offline (06-C, resuelto):** se valida la última versión efectiva al `occurredAt`, versión futura rechazada y precio autenticado.
- **Cota inferior de `occurredAt` (06-D, resuelto):** el hub rechaza una venta anterior al
  inicio del día abierto (corte del último cierre) menos 5 min de skew, antes de precio y
  stock. El último cierre se selecciona por `BusinessDay` → `ClosureDate` → `Id` (fix de
  revisión: antes por `Id`, un cierre retroactivo podía reabrir un día más nuevo). Una venta
  legítima de un día cerrado queda rechazada por diseño: si el negocio la necesita, exige un
  flujo de ajuste autorizado. Detalle en ANEXO CXX.

## 8. Referencias

- Handoff base: `docs/handoffs/2026-11-30-switch-facturacion-cierre-hora-historial.md`
- Guías: `docs/coding-guidelines-core.md`, `-backend.md`, `-wpf.md`, `-web.md`, `-qa.md`
- Instalación/proxy: `docs/INSTALLATION.md`, `docs/INSTALLATION-advanced.md`, `docs/REVERSE_PROXY.md`
- Mapa de paridad: `docs/mapa-paridad-pc-movil.md`
- Fix de cursor: `docs/handoffs/2026-12-09-sync-01b-cursor-commit-order.md`
- Desktop ventas offline: `docs/handoffs/2026-12-09-sync-04b-desktop-ventas-offline.md`
- Desktop catálogo offline: `docs/handoffs/2026-12-09-sync-04c-desktop-catalogo-offline.md`
