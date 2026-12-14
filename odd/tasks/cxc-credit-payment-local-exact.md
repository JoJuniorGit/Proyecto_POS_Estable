# CxC - Abono con pierna local exacta

Rama: `V0.15`. Entrega: work unit local; commit/PR a decision del mantenedor.
Alcance T1: web, backend y WPF. T2 (estilo) y T3 (regresion/gate) pertenecen a otras sesiones.

## Specs

- S1. Caso 550,00 Bs.S a tasa 938,41 sobre 18.299,00 Bs.S / $19,50: la UI muestra ABONO
  550,00 Bs.S (pierna USD 0,5861, nunca el derivado 553,66 del bruto 0,59), SALDO RESTANTE
  17.749,00 Bs.S; el payload lleva el local exacto 550,00; la DB `ReceivablePayment.AmountBsS`
  queda en 550,00m y el debito local de gaveta es exactamente 550,00m.
- S2. Suma por origen: cada pierna local aporta su monto local exacto al total Bs.S y su
  `local/tasa` sin redondear (4dp) al total USD; cada pierna USD aporta su USD exacto y su
  `usd*tasa` (2dp por pierna) al total Bs.S.
- S3. Saldo restante Bs.S = `max(0, round2(totalOpenUSD*tasa) - totalAbonoBsS)`; para el caso,
  17.749,00.
- S4. Payload simple y mixto llevan la pierna local exacta; el backend valida con tolerancia
  0,01 USD y nunca sobrescribe `AmountBsS` con `usd*tasa`.
- S5. FIFO/factura especifica, pago mixto, multimoneda y modos Single/Dual sin cambios.
- S6. Paridad WPF: misma regla por origen, local exacto enviado en el request, `AmountBsS`
  de display no reconstruido desde el USD redondeado, tests actualizados.
- S7. Pulido visual de Frente 2 (fuera de alcance).
- S8. Regresion completa y compuerta de Frente 3 (fuera de alcance).

## Tasks

- T1 | S1/S2/S3/S4/S5/S6 | Web (`creditLogic`, modal, `creditApi`), backend (request + fallback
  simple) y WPF (VM, DTO, helper 4dp): implementacion completa, sin commit.
- T2 | S7 | Frente 2: restyle visual del mismo JSX, solo clases/CSS; **IMPLEMENTADA** (sin commit).
- T3 | S8 | Frente 3: suite de regresion y compuerta completa; **IMPLEMENTADA** (sin commit).

## Log

- L1 (2026-12-10): objetivo original: que un abono capturado en moneda local viaje como pierna
  local exacta de punta a punta (UI, payload, DB y gaveta) sin reconstruirla desde el USD
  redondeado, preservando imputacion y multimoneda.

- L2 (2026-12-10): **T1 IMPLEMENTADA** (sin commit). Caso 550,00 Bs.S @ 938,41 sobre $19,50:
  pierna USD 0,5861, total local 550,00, restante local 17.749,00; request simple con
  `amountLocal`, DB `ReceivablePayment.AmountBsS` y gaveta local en 550,00. Evidencia: build
  Release 0/0; 91/91 pruebas .NET focalizadas (CreditPaymentTests, CreditReceivablesPaymentTests,
  CreditPaymentDialogUiTests, CreditWpfClientHttp, CustomerCreditWpfTests, Lote13B, dashboard);
  web 5/5 del modal y 49/49 de creditLogic/creditApi. La corrida Debug del wrapper queda bloqueada
  por la app POS en ejecucion (PIDs 10496/13308) que retiene bin/Debug; se uso Release `-NoBuild`.

- L3 (2026-12-10): **T2 IMPLEMENTADA** (sin commit). S7.1-S7.6 en `CreditPaymentModal.jsx` y
  `credit.css`: cifras unificadas con `formatPrimary`/`formatSecondary`/`formatNumberEs` y
  `tabular-nums`; chips compactos de cliente y tasa (tasa oculta en `Single`); segmented FIFO /
  factura especifica con activo blanco y violeta profundo (oscuro `#0F172A` + `#C4B5FD`), CTA
  solido solo en `Registrar Abono`; bolsillos compactos con deshabilitado neutral `slate-100/400/200`
  y `0,00` en cero; equivalencia viva anclada al monto tecleado (`resolveTypedPaymentEquivalent`,
  nunca al total mixto) y pie con `Total a aplicar` + CTA. Se corrigio el wrapper `.modal-body`
  (flex/min-height) que recortaba obligaciones. Evidencia: focused 6/6, 12/12 colaterales
  (`DualSecondaryCurrencyCreditWeb`, `creditComponents.mount`) y `npm run lint` 0/0.

- L4 (2026-12-10): **T3 IMPLEMENTADA** (sin commit). Regresion S8:
  - Web: `creditApi.test.js` 11b/11c (payload simple `amountLocal: 550` y pierna mixta de bolsillo
    con `customerCreditCurrency: VES` + `amountUSD: 0.5861`, sin 553,66); `CreditPaymentModal.test.js`
    4/7 (totales por origen 550 Bs.S / 0,5861 USD / restante 17.749,00, anti 553,66), 6 (equivalencia
    en cero → null) y 8 (SSR sin perfil: indicador `≈ $ 0,00`, nunca 0,59); `creditLogic.test.js`
    26/27 (misma regla y restante desde totales locales).
  - Backend: nuevo `RegisterCreditPayment_LocalPocketLeg_DebitsExactBsSAndPersistsExactAmountBsS`
    con bolsillo VES sembrado y `AmountUSD = 0,59` (derivado 2dp dentro de la tolerancia 0,01):
    `ReceivablePayment.AmountBsS` y `CashTransaction`/ledger de bolsillo quedan en 550,00, debito
    `-550,00` y lote restante 450,00 (nunca 553,66). El F1 existente solo cubria metodo efectivo;
    el debito de bolsillo no estaba cubierto.
  - WPF: se refuerza `LocalOriginPayment_SendsExactLocalLegAndKeepsLocalDisplays` (displays
    `550,00`/`17.749,00`, sin 553,66 y request sin `CustomerCreditCurrency`) y se agrega
    `RegisterCreditPayment_LocalLeg_SerializesExactAmountLocal` (contrato HTTP serializa
    `amountLocal: 550` junto a `amountUSD: 0.5861`).
  - Compuerta: Release `dotnet build CommandCenter.slnx -c Release -m:1` 0 warnings/0 errores;
    focused `~CreditPayment&!~Postgres` 47/47, `~CreditReceivablesPaymentTests` 21/21 y
    `~CustomerCredit&!~Postgres` 60/60 (los 3+9 tests `*Postgres*` reales quedan excluidos:
    `TEST_POSTGRES_CONNECTION` ausente); web `npm --prefix Web.Frontend test` 1142/1142;
    `npm run lint` 0/0; `npm run build` OK y `Backend.API/wwwroot/index.html` con 0 `\r`.
  - Veredictos: S1-S4 PASS (pierna local exacta punta a punta y anti reconstruccion 553,66);
    S5 PASS (FIFO/especifica, mixto, multimoneda y Single/Dual intactos en la suite completa);
    S6 PASS (paridad WPF display + request); S7 fuera de alcance T3 (T2 en L3); S8 PASS.
