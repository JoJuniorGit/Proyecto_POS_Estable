# Money Refund Wave 1 (Efectivo + Transferencia / Pago Movil)
Objective: Backend-only generalized Money Refund (resolution 3) in Core, Sales.Module, Backend.API with 4-layer audit traceability. Branch: V0.15. Delivery: no automatic commits, no new NuGet. Runners: pwsh scripts/Run-FocusedTests.ps1, pwsh scripts/Run-DotNetTestsBatched.ps1 -Configuration Release -Lane NoDocker -MaxBatchSize 1000.
Route: inline (parent following logbook; exploration delegated). Risk: item 1 (money movement persisted columns/backfill), item 2 (supervisor hash/authorization), item 3 (public DTO contracts), item 5 (migration/delivery). Independent verifier required (named high-risk items).

## Specs
S1: "PaymentMethod.AllowsRefundPayout" explicit bool, true Cash + Transferencia/Pago Movil, false Card/Tarjeta; editable in CRUD/settings; backfill in migration.
S2: "SalesReturn" payout columns RefundPayoutMethodId/Name, RefundCurrencyCode, RefundReferenceNumber, RefundedUsd, RefundedLocal, RefundRate, RefundIsPhysicalCash, RefundCashTransactionId; stamp CashShiftId in both branches; CashTransaction.ReferenceNumber.
S3: "Las ventas a credito con deuda pendiente solo permiten rebaja de deuda; no admiten devolucion de dinero." - resolution 3 rejected 400 when OpenDebtUsd > BalanceToleranceUsd, after FOR UPDATE and claim validation, before plan creation. CanRefundMoney on ReturnableSaleDto/preview.
S4: Physical cash keeps existing flow; electronic still resolves session + LockOpenSessionForWriteAsync drawer-last, skips ONLY liquidity check and physical routing, IsPhysicalCash=false, ReferenceNumber, audit [SALES_RETURN_ELECTRONIC_REFUND]. Physical drawer balances/history stay 100% IsPhysicalCash==true.
S5: Canonical hash appends refundPayoutMethodId/refundCurrencyCode/refundReferenceNumber ONLY when refundPayoutMethodId != null; non-refund hashes byte-identical. Display JSON includes new fields.
S6: Daily Closure separate ElectronicRefunds audit list (!IsPhysicalCash && Source==CreditRefund && PaymentMethodId!=null, signed negative Expense); Realized Profitability third disjoint term RefundedUsd/RefundedLocal for resolution 3; DEV PDF dynamic channel text.
S7: Net-received cap: SUM(SalesReturn.RefundedUsd) replaces linked CashTransactions term, never adds; backfill resolution-3 rows by [ReturnNumber] token excluding legacy CreditReturn.
S8: Exclusive scope Core/Sales.Module/Backend.API/migrations/tests. Do NOT edit Desktop.Client* or Web.Frontend/*. Do NOT touch historical CreditReturn tables or CancelCreditSaleAsync. No automatic commits.
S9: Label update: "Reembolso de dinero" (was hardcoded "en efectivo").

## Tasks
T1 (inline): Entities + DTOs + DbContext + seeder + migration. S1,S2,S7. done (migration 20261213195800_AddMoneyRefundPayoutColumns)
T2 (inline): SalesReturn gate/preview/execute/cash+electronic payout + validation. S3,S4,S7,S9. done
T3 (inline): Supervisor hash canonicalizer + contexts/controller/coordinator. S5. done
T4 (inline): DailyClosure ElectronicRefunds + receipts, Profitability Realized, DEV PDF. S4,S6. done
T5 (inline): Test updates + new coverage. S1-S7. done
T6 (inline+verifier): Build Release 0/0 + NoDocker gate (+Postgres if env) + report contract. S8. done (verifier PASS S1-S9; PG migration execution unverified, no TEST_POSTGRES_CONNECTION)

## Log
L1: User request Wave 1 Money Refund full brief in session prompt (key verbatim strings in Specs S3/S4/S9).
L2 (parent 2026-12-13): Explorer map received; discrepancies noted vs brief: PaymentMethod is Sales.Module/Entities/PaymentMethod.cs (not Core), CashShiftId exchange-only at Execution.cs:624-625, token claim ~186-221, management claim ~283-306. Pre-existing untracked odd/tasks/money-refund-wave2.md preserved untouched.
L3 (parent 2026-12-13): Implemented T1-T5 inline. Evidence: Release slnx build 0 warnings/0 errors; Run-DotNetTestsBatched NoDocker Release 5971 discovered, 10/10 batches PASS; focused CashRefund 37/37, DailyClosure 15/15, Lote10 12/12, ProfitabilityRealized 16/16. Independent verifier (gentle-ai-verify) PASS S1-S9 (S7 SQL logic inspected; PG execution unverified, TEST_POSTGRES_CONNECTION unset). Final test-only hash assert added post-gate, Lote10 focused re-run PASS 12/12. No commits. NOTE: concurrent Wave 2 agent edits in same tree (Desktop/Web + CreditReceivablesActionsTests + 3 new test files) preserved untouched; Wave 1 did not edit Desktop/Web.
Next: Wave 2 contracts as reported (CanRefundMoney, AllowsRefundPayout, payout request/response fields, authorizationContext refund keys, ElectronicRefunds DTO incl. aliases paymentMethodName/referenceNumber/amount).
