# RFC — Multi-Provider / Multi-Branch Venezuelan Fiscal Module (`SNAT/2026/00093`)

**Status:** revised design specification (incorporates the 5 pre-approval corrections, the `IssuedTime` regex fix, the catalog tax-review gate, and pilot scope alignment). Architectural/legal review document only — no code or migrations are authorized by this file.

**Repository:** CommandCenter POS V0.1 (.NET 10 / ASP.NET Core / PostgreSQL 18 / WPF + React Web)

---

## 0. Baseline evidence & non-regression anchors

The current repository is tax-unaware: the old tax columns were deliberately removed by `Sales.Module/Migrations/20260403202008_RemoveTaxSystem_Sales.cs:13-31` (`Sales.TaxAmount`, `SaleItems.TaxAmount/TaxAmountBsS/TaxRate`) and `Inventory.Module/Migrations/20260403202003_RemoveTaxSystem_Inventory.cs:13-19` (`Products.IsVatExempt/TaxRate`). No `FiscalProfile`, `IFiscalTaxEngine`, `IGTF`, `Imprenta`, or `SNAT` implementation exists yet.

| Area that must not regress | Repository anchor | Design consequence |
|---|---|---|
| Legacy pricing and recalc | `Sales.Module/Services/SalesService.Pricing.cs:268-316`; `Sales.Module/Entities/Sale.cs:75-91` | Fiscal fields are additive snapshots; pricing math is untouched when disabled. |
| Checkout preview / rounding / change | `Sales.Module/Services/CheckoutCalculationService.cs:25-37` (tolerance `0.05 USD`, rounding threshold `0.01 USD`), `:39-65` (change validation), `:84-197` (preview), `:160-196` (remaining/change against `sale.TotalUSD/TotalBsS`), `:183-196` (response); `Sales.Module/DTOs/SaleRequestDtos.cs:50-70` (`CheckoutPreviewResponse`) | When fiscal is disabled the existing target remains `Sale.TotalUSD/TotalBsS`. When fiscal IGTF applies, payment/change validation must target `TotalToCollect = TotalFactura + IgtfTotal`; see §0.1 and §2.2.8. |
| Checkout completion / cash drawer | `Sales.Module/Services/SalesService.Checkout.Payments.cs:114-207` (remaining vs `sale.TotalUSD/TotalBsS`, target passed to `CheckoutPaymentTotals.Compute` at `:183`); `CheckoutPaymentTotals.cs:32-114` (non-cash/wallet cap vs `targetAmountBsS`); `SalesService.Checkout.Change.cs:23-43` (change vs `sale.TotalUSD`); `SalesService.Finalize.cs:84-87` (`RoundingAdjustment`) | Introduce a collection-target abstraction: equal to `Sale.Total*` when fiscal/IGTF inactive (byte-identical legacy behavior), equal to `TotalToCollect*` when fiscal + SPE + IGTF is active. Never return IGTF as change. |
| Non-fiscal receipts | `Sales.Module/Receipts/ReceiptDocument.cs:3-14` (`NonFiscalSaleReceipt`), `Sales.Module/Receipts/SaleReceiptPdfGenerator.cs:33-34`, `Backend.API/Controllers/ReceiptsController.cs:72-79` | Legacy receipt stays unchanged; fiscal PDFs are a separate generator and stored archive, never an on-demand regeneration from `Sale`. |
| Shared legacy invoice sequence | `Sales.Module/Services/InvoiceNumberGenerator.cs:6-30`, `SalesService.Finalize.cs:136-139`, `SalesService.CashAdvance.cs:147-156`, `SalesReturnService.Exchange.cs:570-572` | Do **not** reuse `factura_number_seq` or `Sale.InvoiceNumber`. Fiscal numbering gets its own branch/series sequences. |
| Checkout transaction & idempotency | `SalesService.Checkout.cs:399-436`, `:484-492`, `:738-753`, `:756-771`, `:778-784`, `:815-822` | Local sale, fiscal number, `FiscalDocuments`, and `FiscalEmissionOutbox` commit in the same PostgreSQL transaction, before any HTTP call. |
| Existing outbox | `Core/Entities/OutboxMessage.cs:9-20`; `Backend.API/Jobs/OutboxProcessorJob.cs:135-150` (7-day purge), `:160-176`, `:397-430` (only `SaleCompleted` SignalR dispatch) | Do not reuse `OutboxMessages`; use a dedicated durable `FiscalEmissionOutbox` never purged by that job. |
| Backups | `Backend.API/Services/Backup/BackupOptions.cs:14-20` (`RetentionDays = 90`) | A 90-day backup window cannot satisfy the 10-year fiscal archive; a dedicated write-once archive is mandatory. |
| Credit-sale cancellation | `SalesService.CreditReturns.cs:131-144` (no-payment guard), `:146-154` (flips `Receivable.Anulada` + `Sale.Cancelled`) | Add a fiscal guard before `:146`; fiscally invoiced sales reverse through a fiscal Credit Note, not cancellation. |
| Merchant fees vs IGTF | `SalePayment.cs:53-81`; `PaymentMethodFeeRule.cs:17-20` | Fee snapshots remain business cost; customer IGTF is a separate row/snapshot with its own rounding and reporting. |
| Config storage | `Core/Entities/SystemSetting.cs:3-7` (plain key/value) | Credentials never go there; use encrypted `IFiscalSecretStore`. |
| Schema evolution | `Backend.API/Startup/DatabaseInitializer.cs:118-140` (pending migrations then `MigrateAsync`), `:144-152` (no inline ALTER; EF migrations only) | All schema changes are additive EF migrations in the existing two contexts. |
| SQLite NoDocker tests | `CommandCenter.Tests/Builders/TestDatabaseFactory.cs:82-136` (SQLite in-memory template + `EnsureCreated()`); `SalesDbContext.cs:604,618,694,792` (provider guards); `InvoiceNumberGenerator.cs:18-29` (PostgreSQL + fallback) | PostgreSQL-only model features (`xmin`, regex CHECK `~`, `jsonb`, triggers, `UPDATE ... RETURNING`) must be provider-guarded or migration-only; SQLite keeps a simple fallback so the `NoDocker` lane is not broken. See §3.0. |
| DI / hosting | `Backend.API/Startup/ServiceCollectionExtensions.cs:19-33`, `:276-278`, `:282` | Register fiscal services in the existing composition root; only `SalesDbContext` owns fiscal persistence. |

### 0.1 Mandatory IGTF/vuelto invariant (critical correction)

The legacy checkout computes overpayment/change against the invoice total only:

- Preview: `remainingUsd/remainingBsS` (`CheckoutCalculationService.cs:160-161`), `isFullyPaid` (`:163-165`), `RoundingAdjustment` (`:166-167`), change (`CheckoutCalculationService.cs:34-65, 173-178`).
- Completion: `CheckoutPaymentTotals.Compute(resolvedPayments, sale.TotalBsS, toleranceBsS)` (`SalesService.Checkout.Payments.cs:183`), remaining balances (`:185-198`), and `RecordCheckoutCashChangeAsync` (`SalesService.Checkout.Change.cs:34-39`).

If IGTF is simply described as "charged additionally" while the checkout target remains `Sale.TotalBsS`, a $100 invoice with a $3 IGTF paid with $103 USD cash will appear as a $3 overpayment and the POS will return $3 of change — returning the tax to the customer. **That is prohibited.**

**Invariant for fiscal-enabled SPE taxpayers with IGTF enabled** (`FiscalEnabled && Classification == Spe && IgtfEnabled`):

```
TotalFactura     = Sale.TotalUSD / Sale.TotalBsS          (invoice amount; unchanged)
BaseIGTF         = portion of eligible subject tenders applied to the invoice
                   (capped at TotalFactura, excluding overpayment and change)
IgtfTotal        = sum of per-leg IGTF over BaseIGTF
TotalToCollect   = TotalFactura + IgtfTotal               (payment/change target)
Change           = totalPaid - TotalToCollect  (only when positive; IGTF is never returned)
```

- IGTF is computed on the amount applied to the invoice, never on the IGTF itself (no tax-on-tax), never on overpayment, and never on real change.
- For `$100` invoice paid with `$103` USD cash: subject base `$100`, IGTF `$3`, `TotalToCollect = $103`, paid `$103` ⇒ **change `$0`**.
- For `$100` invoice paid with `$110` USD cash: subject base `$100`, IGTF `$3`, `TotalToCollect = $103`, change `$7` (not `$10`).
- For mixed `$50` Bs.S + `$60` USD: non-subject tender reduces the invoice first; subject base `$50`, IGTF `$1.50`, `TotalToCollect = $101.50`, change `$8.50`.
- When fiscal is disabled, or `Classification != Spe`, or `IgtfEnabled == false`, `TotalToCollect == TotalFactura` and every legacy formula and test remains exactly unchanged.

Checkout integration points that must use `TotalToCollect` when the invariant is active (and `Sale.Total*` otherwise):

- `CheckoutCalculationService.CalculatePreviewAsync` (`:84-197`): compute `TotalToCollect` after resolving payments; use it for `isFullyPaid`, `RemainingBalance`, `RoundingAdjustment`, and `ChangeDue`. Keep `TotalUSD`, `TotalBsS`, `EffectiveTotalUSD` as invoice fields; add nullable, opt-in-omitted fields `FiscalIgtfTotalUSD`, `FiscalIgtfTotalBsS`, `TotalToCollectUSD`, `TotalToCollectBsS` to `CheckoutPreviewResponse` (`SaleRequestDtos.cs:50-70`) with `[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]` so the disabled JSON shape is unchanged.
- `SalesService.Checkout.Payments.cs:183-206`: pass `TotalToCollectBsS` as `targetAmountBsS` to `CheckoutPaymentTotals.Compute`, and compute `remainingBalanceUsd`, `remainingBalanceBsS`, `isUnderpaidInBothDomains` against `TotalToCollectUsd/BsS`.
- `SalesService.Checkout.Change.cs:34-39`: pass the collection-target remaining balance and `TotalToCollectUsd` as the safety-cap base so change is measured only after collecting invoice + IGTF.
- `SalesService.Finalize.cs:84-87`: keep `Sale.RoundingAdjustment` as the **invoice** rounding adjustment; when fiscal is enabled take it from `FiscalTaxResult.RoundingAdjustment` (computed against invoice totals with IGTF excluded), never as `paidBsS - invoiceBsS` containing IGTF or change.
- Credit financing (`SalesService.Checkout.cs:697-709`): financed remainder is `invoice total - amounts applied to invoice`; IGTF applies only to actual subject tender legs and is never financed into `Receivable`.
- When `FiscalEnabled == false`, none of these branches execute and no new DTO fields serialize.

### 0.2 Scope for the pilot (1 client, 1 branch) vs. schema readiness

- **Keep the complete schema from this RFC**: `TaxpayerFiscalProfiles`, `BranchFiscalConfigs` with `S01` seeded by default, branch/series-scoped fiscal numbering, and `ExternalReference = "{BranchCode}-{FiscalDocumentGuid}"`. The cost is near zero now and the schema is ready for chains later.
- **Phase 3 implementation is limited to ONE initial fiscal provider adapter** — whichever the pilot client contracts (`CgImprentaAdapter` or `TheFactoryHkaAdapter`; only the chosen one is implemented/registered) — plus `ContingencyManualProvider`, the outbox worker, and the 10-year archive.
- **Explicitly deferred beyond Phase 3 (on demand only):** `ProcertSigeceAdapter`, `UnidigitalAdapter`, the second HKA/CG adapter, and cross-branch return UI/workflow/tests. Their design and schema columns stay in this RFC, but they are not Phase 3 deliverables. `NoOpNonFiscalProvider` remains active by default.

---

## 1. Module boundaries, DI & multi-provider resolution

### 1.1 Project/namespace layout

Keep the existing modular monolith and avoid a third DbContext (only `InventoryDbContext` and `SalesDbContext` are migrated by `DatabaseInitializer.cs:43-48, 122-135`; `SalesDbContext` owns commercial sales, payments, cash, returns, and outbox tables):

```
Core/
  Fiscal/                         namespace Core.Fiscal
    Enums.cs                      TaxRegime, TaxpayerClassification, IgtfTreatment,
                                  FiscalProviderKey, FiscalDocumentKind, FiscalDocumentStatus,
                                  TaxIdType, FiscalArtifactKind
    Contracts.cs                  IFiscalTaxEngine, IFiscalDocumentProvider,
                                  IFiscalDocumentProviderFactory, IFiscalArchiveStore,
                                  IFiscalSecretStore, IFiscalCheckoutHook, IFiscalReturnHook,
                                  IFiscalCreditGuard
    Models/                       CanonicalFiscalInvoice/CreditNote/DebitNote/ContingencySubmission,
                                  TaxpayerFiscalProfile, BranchFiscalConfig, snapshots, results
    FiscalTaxEngine.cs            pure deterministic calculator (BCL only; Core.csproj:1-11 has no EF deps)
    FiscalFormatting.cs           RIF check-digit validation, DDMMAAAA, HH.MM.SS a.m./p.m. formatting

Sales.Module/
  Fiscal/
    Entities/                     EF entities for fiscal tables (SalesDbContext DbSets)
    Services/
      FiscalProfileService.cs     profile/branch config, catalog-review gate, provider resolution inputs
      FiscalCheckoutHook.cs       atomically allocates number + writes FiscalDocuments + Outbox
      FiscalReturnHook.cs         writes Credit Note/Debit Note + Outbox inside return transaction
      FiscalCreditGuard.cs        blocks CancelCreditSale when a fiscal invoice exists
      FiscalSalesBookExportService.cs  CSV/XLSX/JSON Libro de Ventas (ClosedXML at Sales.Module.csproj:8)
    Receipts/
      FiscalInvoicePdfGenerator.cs     frozen template: FACTURA, DDMMAAAA, HH.MM.SS a.m./p.m., (E),
                                       dual currency, "Contribuyente Formal" legend
      FiscalNotePdfGenerator.cs        Credit/Debit Note template + "sin derecho a crédito fiscal"
  Data/SalesDbContext.cs          new DbSets + provider-safe model config (see §3.0)

Backend.API/
  Fiscal/
    Providers/                    NoOpNonFiscalProvider; pilot-chosen CgImprentaAdapter OR
                                  TheFactoryHkaAdapter; ContingencyManualProvider;
                                  FiscalDocumentProviderFactory
    Workers/FiscalEmissionOutboxWorker.cs
    Secrets/DataProtectionFiscalSecretStore.cs
    Archive/FileSystemFiscalArchiveStore.cs
    Controllers/FiscalController.cs
```

**Why not a new `Fiscal.Module` project now:** `CommandCenter.slnx:1-11` has eight projects; `Backend.API.csproj:22-26` references `Core`, `Inventory.Module`, and `Sales.Module`; `SalesDbContext` already contains every checkout/return/outbox integration point (`SalesDbContext.cs:50-80`). Extracting a project later is mechanical; adding a third DbContext now would require changing `DatabaseInitializer.cs` and migration ordering for no immediate gain.

### 1.2 DI registration

In `Backend.API/Startup/ServiceCollectionExtensions.cs`, after the receipt service registration at line 282:

```csharp
// Backend.API/Startup/ServiceCollectionExtensions.cs (after :282)
builder.Services.AddFiscalModule(builder.Configuration);
```

`AddFiscalModule` registers:

```csharp
// Contracts & pure engine
services.AddSingleton<IFiscalTaxEngine, FiscalTaxEngine>(); // stateless
services.AddScoped<IFiscalProfileService, FiscalProfileService>();
services.AddScoped<IFiscalCheckoutHook, FiscalCheckoutHook>();
services.AddScoped<IFiscalReturnHook, FiscalReturnHook>();
services.AddScoped<IFiscalCreditGuard, FiscalCreditGuard>();
services.AddScoped<IFiscalDocumentService, FiscalDocumentService>();
services.AddScoped<IFiscalSalesBookExportService, FiscalSalesBookExportService>();

// Secrets & archive
services.AddSingleton<IFiscalSecretStore, DataProtectionFiscalSecretStore>();
services.AddSingleton<IFiscalArchiveStore, FileSystemFiscalArchiveStore>();

// Provider factory + descriptors + the ONE pilot-chosen typed HTTP client
services.AddSingleton<FiscalProviderRegistry>();
services.AddScoped<IFiscalDocumentProviderFactory, FiscalDocumentProviderFactory>();
services.AddSingleton<NoOpNonFiscalProvider>();
services.AddSingleton<ContingencyManualProvider>();
services.AddSingleton<FiscalTokenCache>(); // IMemoryCache keyed by (ProviderKey, BranchCode, BaseUrl)
// Phase 3 pilot: register only the contracted adapter (CG or HKA/421):
// services.AddHttpClient<CgImprentaAdapter>(c => c.Timeout = TimeSpan.FromSeconds(20));
//   OR services.AddHttpClient<TheFactoryHkaAdapter>(c => c.Timeout = TimeSpan.FromSeconds(20));

// Phase 3 hosted worker, registered next to existing jobs (:276-278)
services.AddHostedService<Backend.API.Fiscal.Workers.FiscalEmissionOutboxWorker>();
```

Existing hosted-job registration convention is at `ServiceCollectionExtensions.cs:276-278`; the existing `AddHttpClient` precedent is at `:189`.

### 1.3 Runtime provider resolution & white-label HKA/421

`IFiscalDocumentProviderFactory` resolves by `ProviderKey` only; no consumer sees concrete adapter types:

```csharp
public interface IFiscalDocumentProviderFactory
{
    IFiscalDocumentProvider Resolve(FiscalProviderKey providerKey);
    IReadOnlyCollection<FiscalProviderDescriptor> DescribeAll();
}

public sealed record FiscalProviderDescriptor(
    FiscalProviderKey Key,
    string DisplayName,
    FiscalProviderCapabilities Capabilities,
    FiscalProviderOptions Options); // base URL, auth path, emit path, query path, series metadata, timeouts
```

Effective provider resolution order (per branch, read from local DB):

1. `TaxpayerFiscalProfiles.FiscalEnabled == false` ⇒ **always `FiscalProviderKey.None`** → `NoOpNonFiscalProvider` (no outbox row is created at all).
2. `BranchFiscalConfigs.ProviderKey` when non-null/non-`None`, otherwise `TaxpayerFiscalProfiles.DefaultProviderKey`.
3. `FiscalEnabled == true` and resolved key is `None` or not registered in the deployed binary ⇒ configuration validation error before checkout (fail closed in config screen, never at payment time).

`TheFactoryHkaAdapter` and `Imprenta421` are designed to share **one** adapter HTTP stack configured by descriptors (base URL, provider code, display name, series metadata, credential shape). There is no `if (provider == "...")` branch anywhere outside the descriptor and adapter internals. For the pilot, only the contracted adapter is implemented; the registry contains `None`, `ContingencyManualProvider` (special local provider), and the pilot adapter.

### 1.4 Checkout/return integration seam (atomic local-first commit)

`SalesService` already accepts optional dependencies to preserve legacy direct test construction (`SalesService.cs:38-48`, `:106-122`). Add optional parameters at the end of the constructors:

```csharp
IFiscalCheckoutHook? fiscalCheckoutHook = null,
IFiscalPricingHook? fiscalPricingHook = null
```

stored as `_fiscalCheckoutHook` / `_fiscalPricingHook`. No existing constructor call breaks.

Inside `CompleteSaleCoreAsync`, still inside the existing transaction (`SalesService.Checkout.cs:484-492`, commit at `:778-784`):

1. After `RecalculateTotalAsync` (`:611`), if fiscal is enabled:
   - Resolve frozen profile/branch snapshot and BCV rate (`Sale.AppliedRateSource` must be `"Bcv"`; provenance is set at `SalesService.Checkout.cs:206-218`: `Single` ⇒ `Identity`, non-USD/VES Dual ⇒ `Manual`).
   - Run `IFiscalTaxEngine.Calculate` over items and the candidate payment legs to validate the `Formal` 0%-IVA rule, invoice totals, and `TotalToCollect`/IGTF. The payment validation target resolves to `TotalToCollect` only for `Spe` + `IgtfEnabled`; otherwise it equals invoice totals.
   - `IFiscalPricingHook` handles only `PriceIncludesTax == false` gross-up before payment validation; when disabled or all-inclusive it is a no-op.
2. After payment totals and `FinalizeCompletedSaleAsync` (`:738-753`), before `SaveChangesAsync` (`:778`):
   - `await _fiscalCheckoutHook!.OnCompletedSaleAsync(_context, sale, ct)` — if disabled or null, immediate no-op (`Task.CompletedTask`) and zero rows written.
   - If enabled: allocate the fiscal number from `FiscalNumberSequences` inside this transaction, insert `FiscalDocuments`, `FiscalDocumentLines`, and a `FiscalEmissionOutbox` row using the tracked `SalesDbContext`. No HTTP call happens here.
3. `SaveChangesAsync` + `transaction.CommitAsync` persist the sale, payments, IGTF snapshots, cash movements, stock movement, fiscal number, frozen document, and outbox atomically. Power loss before commit rolls everything back including the number increment; power loss after commit leaves the outbox row durable.

Returns use the same pattern: `SalesReturnService.Execution.cs:72-79` opens the transaction; after the return header/lines are prepared (`:437-461`), optional `IFiscalReturnHook` creates a `FiscalCreditNote` + outbox inside that transaction when enabled. Existing return/credit-note behavior at `:604-671` remains unchanged when disabled.

Legacy `Sale.InvoiceNumber`, `ReceiptsController.cs:73-79`, `SaleReceiptPdfGenerator`, and `CheckoutCalculationService` are unchanged when fiscal is disabled; the `TotalToCollect` branch in §0.1 is the only enabled-mode functional difference in checkout validation.

---

## 2. Exact C# contracts, capabilities & provider-quirk normalization

### 2.1 Enums and core value records (`Core/Fiscal`)

```csharp
namespace Core.Fiscal;

public enum TaxRegime { Exempt = 0, General16 = 1, Reduced8 = 2, Additional = 3 }
public enum TaxpayerClassification { Formal = 0, Ordinario = 1, Spe = 2 }
public enum IgtfTreatment { None = 0, Subject = 1, SpeExempt = 2 }
public enum TaxIdType { Rif = 0, Cedula = 1, Pasaporte = 2, ConsumidorFinal = 3 }

public enum FiscalProviderKey { None = 0, CgImprenta, TheFactoryHka, Imprenta421, Procert, Unidigital }
public enum FiscalDocumentKind { Invoice, CreditNote, DebitNote }
public enum FiscalDocumentOrigin { DigitalProvider, FiscalMachine, ContingencyManual }

public sealed record PrinterProvidenciaInfo(
    string? ProvidenciaNumber, DateOnly? ProvidenciaDate,
    string? ImprentaName, string? ImprentaRif);

public sealed record TaxpayerFiscalProfile(
    string RazonSocial, string Rif, string DomicilioFiscal,
    TaxpayerClassification Classification,
    bool IgtfEnabled, decimal IgtfRate,               // default 0.03; allowed only when Classification == Spe
    bool FiscalEnabled,                               // default false
    FiscalProviderKey DefaultProviderKey,
    PrinterProvidenciaInfo? Providencia,
    DateTime? CatalogTaxReviewAcknowledgedAtUtc,      // required before FiscalEnabled can become true
    int? CatalogTaxReviewAcknowledgedByUserId);

public sealed record BranchFiscalConfig(
    string BranchCode, string BranchName, string BranchAddress,
    string InvoiceSeriesPrefix, string CreditNoteSeriesPrefix, string DebitNoteSeriesPrefix,
    FiscalProviderKey ProviderKey,
    string? PhysicalContingencyFrom, string? PhysicalContingencyTo,
    string? ApiStationId);

public sealed record TaxableLineInput(
    int? ProductId, string ProductName, decimal Quantity,
    TaxRegime Regime, decimal TaxRate, bool PriceIncludesTax,
    decimal ChargedSubtotalUsd, decimal ChargedSubtotalBsS, // 4dp USD / 2dp Bs.S snapshots
    decimal DiscountUsd = 0m, decimal DiscountBsS = 0m);

public sealed record PaymentLegInput(
    int? PaymentMethodId, string? MethodName,
    decimal AmountUsd, decimal AmountBsS, decimal ExchangeRate,
    IgtfTreatment IgtfTreatment, string? ReferenceNumber);

public sealed record FiscalTaxRequest(
    TaxpayerFiscalProfile Taxpayer,
    decimal AppliedRate, string AppliedRateSource,          // must be "Bcv" for fiscal docs
    IReadOnlyList<TaxableLineInput> Lines,
    IReadOnlyList<PaymentLegInput> PaymentLegs,
    decimal ChargedTotalUsd, decimal ChargedTotalBsS,
    decimal? RoundingAdjustment = null);
```

### 2.2 `IFiscalTaxEngine` — pure deterministic contract and exact rounding rules

```csharp
public sealed record AliquotSummary(
    TaxRegime Regime, decimal TaxRate,
    decimal BaseUsd, decimal BaseBsS,
    decimal TaxUsd, decimal TaxBsS);

public sealed record IgtfLegResult(
    int PaymentLegIndex, decimal TaxableBaseUsd, decimal TaxableBaseBsS,
    decimal IgtfUsd, decimal IgtfBsS);

public sealed record FiscalTaxResult(
    IReadOnlyList<AliquotSummary> Aliquots,
    decimal TaxableBaseUsd, decimal TaxableBaseBsS,
    decimal ExemptTotalUsd, decimal ExemptTotalBsS,
    decimal IvaTotalUsd, decimal IvaTotalBsS,
    decimal TotalUsd, decimal TotalBsS,                      // invoice totals == Sale.Total*
    decimal EffectiveTotalUsd, decimal RoundingAdjustment,   // invoice rounding, IGTF/change excluded
    decimal IgtfBaseUsd, decimal IgtfBaseBsS,
    decimal IgtfTotalUsd, decimal IgtfTotalBsS,
    decimal TotalToCollectUsd, decimal TotalToCollectBsS,    // invoice + IGTF; == invoice when IGTF not applicable
    IReadOnlyList<IgtfLegResult> IgtfByLeg,
    IReadOnlyList<string> DocumentLegends);                  // e.g. "Contribuyente Formal"

public interface IFiscalTaxEngine
{
    FiscalTaxResult Calculate(FiscalTaxRequest request);
}

public static class RifValidator
{
    public static bool TryNormalizeAndValidate(string input, out string normalized);
    // Format J/V/E/P/G + 8 digits + check digit, Venezuelan modulo-11 validation
}
```

**Deterministic calculation rules (all using `decimal`, `MidpointRounding.AwayFromZero`):**

1. **Commercial line reconciliation.** Input lines are the frozen charged snapshot: USD subtotal from `SaleItem.Subtotal` (4 dp) and Bs.S subtotal from `SaleItem.SubtotalBsS` (2 dp), matching `SalesService.Pricing.cs:308-316`. With `PriceIncludesTax = true` (default gross retail price) the fiscal engine never changes the commercial total.
2. **Taxpayer classification rules (correction 2).**
   - **`TaxpayerClassification.Formal`:** the engine **forces the effective IVA rate to `0`** on every line regardless of the catalog's `TaxRegime`/`TaxRate` (for example, a `General16` product line is still processed with effective rate `0`). `Base = charged net amount`, `Tax = 0`, no taxable IVA aliquot is produced, and the result adds the document legend `"Contribuyente Formal"` (`DocumentLegends`). The catalog rows are never modified; the PDF/template prints the legend from the frozen `IssuerTaxpayerClassification` snapshot. The `(E)` marker remains driven only by configured `TaxRegime == Exempt`, not automatically by `Formal`.
   - **`TaxpayerClassification.Ordinario`:** normal IVA aliquots apply; IGTF is prohibited (same invariant as `Formal`).
   - **`TaxpayerClassification.Spe`:** normal IVA aliquots apply; IGTF applies **only** when `IgtfEnabled == true`.
   - **Defensive invariant in the engine:** if `IgtfEnabled == true` while `Classification != Spe`, the engine must produce `IgtfTotal = 0` and never collect IGTF; configuration validation rejects that state before checkout. The behavior is enforced independently at the engine, API/config service, and database (see §3.1).
3. **Pre-tax discount.** Apply itemized discount before extracting tax, never negative and never exceeding line gross:
   `netGross = Round(line.ChargedSubtotalBsS, 2) - Round(line.DiscountBsS, 2)` (and the USD counterpart, 4 dp line / 2 dp tax values).
4. **Tax-inclusive (`PriceIncludesTax = true`), after the `Formal` effective-rate override.**
   - `Exempt` (`r = 0`): `Base = netGross`, `Tax = 0`.
   - Taxable (`r > 0`): `Base = Math.Round(netGross / (1 + r), 2, AwayFromZero)`; `Tax = netGross - Base`. This makes `Base + Tax == netGross` exactly per line, with zero residue.
5. **Tax-exclusive (`PriceIncludesTax = false`).** `Base = netGross`; `Tax = Math.Round(netGross * r, 2, AwayFromZero)`; `FiscalGross = Base + Tax`. When fiscal is enabled, the pre-commit pricing hook must set the charged amount to `FiscalGross`; when disabled, the engine is never called so legacy pricing (`SalesService.Pricing.cs:268-316`) remains unchanged.
6. **Aliquot grouping.** Group lines by `(TaxRegime, TaxRate)` using the **effective** rate after the `Formal` override. `General16` default rate `0.16`, `Reduced8` default `0.08`, `Additional` uses its explicit snapshot rate, `Exempt` produces `Tax = 0` and contributes to `ExemptTotal` (source for the `(E)` marker). For `Formal`, effective rate is `0` and no IVA aliquot/tax is emitted. Sum already-rounded line bases and taxes; never recompute from aggregate totals.
7. **USD / Bs.S / effective total reconciliation.**
   - `TotalUsd` must equal `Sale.TotalUSD`; `TotalBsS` must equal `Sale.TotalBsS`.
   - `EffectiveTotalUsd = PricingCalculator.EffectiveUsdFromBsS(TotalBsS, AppliedRate, TotalUsd)` — same formula as `Sale.EffectiveTotalUSD` (`Sale.cs:136-146`) and checkout preview (`CheckoutCalculationService.cs:183-187`).
   - `RoundingAdjustment` follows the invoice target and existing threshold: when remaining invoice USD ≤ `0.01`, `PricingCalculator.RoundToDigital(invoicePaidBsS - TotalBsS)`, otherwise `0` — same as `CheckoutCalculationService.cs:25-37` and `SalesService.Finalize.cs:84-87`, with IGTF and change excluded. Any line-total rounding residue is recorded in `RoundingAdjustment` / line adjustment, never hidden inside IVA.
   - `TotalToCollectUsd = TotalUsd + IgtfTotalUsd`; `TotalToCollectBsS = TotalBsS + IgtfTotalBsS`. Without applicable IGTF they equal the invoice totals.
8. **Applied rate guard.** Fiscal documents require `AppliedRateSource == "Bcv"` and Dual USD/VES. `"Manual"` or `"Identity"` (`SalesService.Checkout.cs:206-218`) produce a configuration/validation error when fiscal is enabled.
9. **IGTF (customer tax, SPE-only, foreign-currency subject legs only — correction 1 & 2).**
   - **Gate:** applies only when `Taxpayer.Classification == TaxpayerClassification.Spe && Taxpayer.IgtfEnabled`. `Formal`/`Ordinario` ⇒ zero IGTF always (even if a stored flag were somehow true; DB CHECK prevents it).
   - **Eligible payment legs:** only those whose snapshotted `PaymentMethod.IgtfTreatment == Subject` (foreign-currency/unbanked tenders). `None` (Bs.S tenders, cash Bs.S, wallets/credit lots) and `SpeExempt` (SPE-exempt tenders) are excluded from the base.
   - **Base allocation against the invoice (fixes the vuelto bug):** determine the amount each leg applies to the invoice, capped at the invoice totals and excluding overpayment and change. Deterministic order: apply non-subject legs to the invoice first up to `TotalFactura`, then apply subject legs to the remaining invoice amount; within each group, follow persisted payment order. Each subject leg's eligible base = `min(leg Bs.S amount, remaining invoice not yet covered)`. Once the invoice total is covered, the remainder is **overpayment** and excluded; change/vuelto (`CheckoutCalculationService.cs:39-65`) is never in the base.
   - Per eligible leg: `IgtfBaseBsS = allocated leg invoice amount`; `IgtfBsS = Round(IgtfBaseBsS * IgtfRate, 2, AwayFromZero)`; `IgtfUsd = PricingCalculator.ToUSD(IgtfBsS, AppliedRate, 2)`; `IgtfBaseUsd = ToUSD(IgtfBaseBsS, AppliedRate, 4)`. Totals sum the rounded per-leg results; never compute on aggregate or on tax-inclusive-of-tax amounts.
   - `IgtfTotalBsS = sum(IgtfLegBsS)`; `IgtfTotalUsd = sum(IgtfLegUsd)`.
   - **Collection target:** `TotalToCollectBsS = TotalBsS + IgtfTotalBsS`, `TotalToCollectUsd = TotalUsd + IgtfTotalUsd`. Checkout validation and change compare payments against `TotalToCollect`, never against `Sale.Total*` alone, while IGTF is active. This guarantees `$100 + $3 IGTF` paid with `$103` produces zero change and `$110` paid produces `$7` change.
   - Persist POS-calculated IGTF per payment (`SalePayments.Igtf*`) and per document (`FiscalDocuments.PosIgtf*`); provider-confirmed server-side IGTF is stored separately (`ProviderIgtf*`) and flagged only when absolute difference `> 0.01`.
   - Never conflate IGTF with merchant `PaymentMethodFeeRule` snapshots (`SalePayment.cs:53-81`, `PaymentMethodFeeRule.cs:17-20`); those remain a business cost, and IGTF is customer-facing.

### 2.3 `FiscalProviderCapabilities`

```csharp
public sealed record FiscalProviderCapabilities(
    bool SupportsSyncControlNumber,
    bool SupportsDeferredControlNumber,
    bool SupportsXml,
    bool CalculatesIgtfServerSide,
    bool SupportsContingencyUploadApi,
    bool SupportsVoidUnpaidOnly,
    bool RequiresQueryBeforeRetry,
    bool SupportsBranchSeries);
```

Every adapter exposes one immutable capability instance. UI and reconciliation read flags, not provider names. Conservative matrix (`*` = confirm in provider sandbox before enabling; never assume true). **Phase 3 pilot implements only one of CG/HKA plus Manual Contingency; Procert/Unidigital rows are documented on-demand designs, not Phase 3 deliverables.**

| Adapter | Pilot status | SyncControl | DeferredControl | Xml | ServerIgtf | ContingencyUploadApi | VoidUnpaidOnly | QueryBeforeRetry | BranchSeries |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `NoOpNonFiscalProvider` | Phase 1 | false | false | false | false | false | false | false | false |
| `CgImprentaAdapter` | Phase 3 if contracted | true | false | false* | **true** | false* | false* | false | true |
| `TheFactoryHkaAdapter` (HKA + 421) | Phase 3 if contracted | true | false | false* | false* | false* | false* | **true** | **true** |
| `ProcertSigeceAdapter` | Deferred / on demand | true | false | false* | false* | false* | false* | false | false* |
| `UnidigitalAdapter` | Deferred / on demand | false | **true** | false* | false* | false* | false* | false | false* |
| `ContingencyManualProvider` | Phase 3 (always) | false | false | false | false | false | false | false | false |

`SupportsXml = false` until verified; `SupportsContingencyUploadApi = false` across API providers; manual provider owns Art. 7 contingency.

### 2.4 `IFiscalDocumentProvider` and normalized result union

```csharp
public interface IFiscalDocumentProvider
{
    FiscalProviderKey ProviderKey { get; }
    FiscalProviderCapabilities Capabilities { get; }

    Task<FiscalEmissionResult> EmitInvoiceAsync(CanonicalFiscalInvoice invoice, CancellationToken ct);
    Task<FiscalEmissionResult> EmitCreditNoteAsync(CanonicalFiscalCreditNote creditNote, CancellationToken ct);
    Task<FiscalEmissionResult> EmitDebitNoteAsync(CanonicalFiscalDebitNote debitNote, CancellationToken ct);
    Task<FiscalDocumentQueryResult> QueryDocumentByExternalRefAsync(
        string externalRef, string invoiceNumber, CancellationToken ct);
    Task<FiscalArtifact> DownloadFiscalArtifactAsync(
        string providerDocumentId, CancellationToken ct);
    Task<FiscalEmissionResult> SubmitContingencyDocumentAsync(
        CanonicalContingencySubmission submission, CancellationToken ct);
}

public abstract record FiscalEmissionResult
{
    public sealed record Approved(FiscalApproval Approval) : FiscalEmissionResult;
    public sealed record AlreadyExistsRecoverable(string ProviderCode, string Message) : FiscalEmissionResult;
    public sealed record PendingAsync(string ProviderOperationId, DateTime? NextPollUtc, TimeSpan? EstimatedDelay) : FiscalEmissionResult;
    public sealed record TransientFailure(string ProviderCode, string Message, TimeSpan? RetryAfter) : FiscalEmissionResult;
    public sealed record BusinessRejected(string ProviderCode, string Message,
        IReadOnlyList<FiscalFieldError>? FieldErrors = null) : FiscalEmissionResult;
}

public sealed record FiscalApproval(
    string ProviderDocumentId, string FiscalNumber,
    string? ControlNumber, string? ControlRangeFrom, string? ControlRangeTo,
    decimal? ProviderIgtfUsd, decimal? ProviderIgtfBsS,
    string RawResponseJson, string? PdfUrlOrBase64, string? XmlContent);

public abstract record FiscalDocumentQueryResult
{
    public sealed record Found(FiscalApproval Approval) : FiscalDocumentQueryResult;
    public sealed record NotFound : FiscalDocumentQueryResult;
    public sealed record Failed(string ProviderCode, string Message, bool IsTransient) : FiscalDocumentQueryResult;
}

public sealed record FiscalFieldError(string Field, string Code, string Message);
public sealed record FiscalArtifact(byte[] Content, string ContentType, string? FileName);
```

Canonical payload records are provider-agnostic; adapters map only transport payload:

```csharp
public sealed record CanonicalFiscalInvoice(
    Guid FiscalDocumentId, string ExternalReference,   // "{BranchCode}-{FiscalDocumentId}"
    string BranchCode, string Series, string FiscalNumber, long SequenceValue,
    IssuerSnapshot Issuer, BranchSnapshot Branch, BuyerSnapshot Buyer,
    DateTime IssuedAtUtc, DateTime IssuedAtLocal, string TimeZoneId,
    string IssuedDate, string IssuedTime,              // DDMMAAAA + HH.MM.SS a.m./p.m.
    decimal AppliedRate, string AppliedRateSource,     // "Bcv"
    string PrimaryCurrencyCode, string SecondaryCurrencyCode,
    IReadOnlyList<CanonicalFiscalLine> Lines,
    IReadOnlyList<AliquotSummary> TaxByAliquot,
    decimal TotalUsd, decimal TotalBsS, decimal EffectiveTotalUsd, decimal RoundingAdjustment,
    decimal IgtfBaseUsd, decimal IgtfBaseBsS, decimal IgtfTotalUsd, decimal IgtfTotalBsS,
    decimal TotalToCollectUsd, decimal TotalToCollectBsS,
    IReadOnlyList<CanonicalPaymentLeg> Payments,
    IReadOnlyList<string> DocumentLegends,
    long? LocalSaleId, int? LegacySaleInvoiceNumber);

public sealed record CanonicalFiscalCreditNote(
    Guid FiscalDocumentId, string ExternalReference, string BranchCode, string Series,
    string FiscalNumber, IssuerSnapshot Issuer, BranchSnapshot Branch, BuyerSnapshot Buyer,
    OriginalFiscalReference Original, string Reason,
    DateTime IssuedAtUtc, DateTime IssuedAtLocal, string IssuedDate, string IssuedTime,
    decimal AppliedRate, IReadOnlyList<CanonicalFiscalLine> Lines,
    IReadOnlyList<AliquotSummary> TaxByAliquot,
    decimal TotalUsd, decimal TotalBsS, long? SalesReturnId);

public sealed record CanonicalFiscalDebitNote(
    Guid FiscalDocumentId, string ExternalReference, string BranchCode, string Series,
    string FiscalNumber, IssuerSnapshot Issuer, BranchSnapshot Branch, BuyerSnapshot Buyer,
    OriginalFiscalReference Original, string Reason,
    DateTime IssuedAtUtc, DateTime IssuedAtLocal, string IssuedDate, string IssuedTime,
    decimal AppliedRate, IReadOnlyList<CanonicalFiscalLine> Lines,
    IReadOnlyList<AliquotSummary> TaxByAliquot,
    decimal TotalUsd, decimal TotalBsS);

public sealed record OriginalFiscalReference(
    string? LocalFiscalDocumentId, string BranchCode, string Series,
    string FiscalNumber, string? ControlNumber, string? ExternalReference,
    string? IssuedDate, string MetadataSource /* Local | ProviderQuery | ManualCopy */);

public sealed record CanonicalContingencySubmission(
    Guid FiscalDocumentId, string BranchCode, string ExternalReference,
    string ManualControlNumber, string ManualIssueDate /* DDMMAAAA */,
    string ManualIssueTime /* HH.MM.SS a.m./p.m. */,
    string? PhysicalBookletFrom, string? PhysicalBookletTo,
    byte[] ScannedPdf, string ScannedPdfSha256, DateTime ReportDeadlineUtc);
```

### 2.5 Adapter mappings and quirk normalization

| Adapter / mode | Auth | Idempotency / retry behavior | Quirk normalization into the union |
|---|---|---|---|
| **`NoOpNonFiscalProvider`** | None | Never called for emission while `FiscalEnabled=false`; no outbox row exists | All capabilities false. Defensive `Emit*` returns `BusinessRejected("FISCAL_DISABLED", ...)`; never fabricates approval. |
| **`CgImprentaAdapter`** *(pilot option; implement only if client contracts CG)* | JWT cached with 1 h lifetime (`FiscalTokenCache` refresh before expiry/reactive on 401) | Unique `numeroFactura`; retry receives HTTP `409` | `409` → `AlreadyExistsRecoverable`; coordinator runs `QueryDocumentByExternalRefAsync` to recover Control Number/PDF; if found → Approved/`Emitted`; if cleanly NotFound → resubmit same ref/number. `CalculatesIgtfServerSide = true`: persist POS IGTF and provider IGTF separately; `IgtfDiscrepancyFlag` only when `abs(Pos - Provider) > 0.01`, with reason `"IGTF_PROVIDER_DISCREPANCY"`. |
| **`TheFactoryHkaAdapter`** *(pilot option; HKA + 421 descriptors; implement only if client contracts HKA/421)* | JWT cached 12 h | No guaranteed server-side idempotency | `RequiresQueryBeforeRetry = true`; `SupportsBranchSeries = true` (series passed in payload). After any timeout/unknown outcome, worker must call `QueryDocumentByExternalRefAsync` (`EstadoDocumento`) **before** re-sending: Found → Approved (no resend); NotFound → resend same `ExternalReference`/`FiscalNumber`; Failed(transient) → `RetryScheduled`/`ReconciliationRequired`. `Imprenta421` uses the same adapter class with its own options descriptor. |
| **`ProcertSigeceAdapter`** *(deferred, on demand)* | JWT | Native `systemReferen` idempotency from `ExternalReference` | **Never trust HTTP status alone**: parse `DetalleErrorFacturas` in HTTP 200/203 bodies. Non-empty detail errors → `BusinessRejected` with itemized `FiscalFieldError`s; clean 200/203 → Approved. Replay with same `systemReferen` returns existing/success. |
| **`UnidigitalAdapter`** *(deferred, on demand)* | SHA-512 password digest login → JWT cached 8 h | `SystemReference` uniqueness from `ExternalReference` | Emission returns `PendingAsync` → `SubmittedAwaitingControlNumber`; background polling checks status (1–5 min deferred numbering), transitions to `Emitted` or `ReconciliationRequired`/`RetryScheduled`. |
| **`ContingencyManualProvider`** *(Phase 3, always)* | None (local workflow) | Not selected by `ProviderKey`; invoked only from contingency mode/UI | Captures pre-printed manual control number, `DDMMAAAA` date, `HH.MM.SS a.m./p.m.` time, physical booklet range, scanned PDF upload (SHA-256 archived), and next-day reporting deadline (Art. 7). `Emit*` returns `BusinessRejected("USE_CONTINGENCY_MANUAL")`; `SubmitContingencyDocumentAsync` records `ContingencyPendingUpload → ContingencyReported`. |

**Time formatting:** computed once at document creation from Venezuela local time (`TimeZoneProvider` / `TimeZoneHelper.GetVenezuelaTimeZone` pattern at `SalesReturnService.cs:226-236`), stored in `FiscalDocuments.IssuedDate`/`IssuedTime`, never recomputed from UTC for reprints. Exact time pattern: `HH.MM.SS a.m./p.m.` with meridiem, e.g. `03.45.12 p.m.`.

### 2.6 `IFiscalArchiveStore` and `IFiscalSecretStore`

```csharp
public enum FiscalArtifactKind { FrozenJson, ProviderPdf, ProviderXml, RawResponse, ContingencyScan }

public sealed record FiscalArchiveWrite(
    Guid FiscalDocumentId, string BranchCode, string ExternalReference,
    string FrozenJson, byte[]? ProviderPdf, byte[]? ProviderXml,
    byte[]? RawResponse, byte[]? ContingencyScan);

public sealed record FiscalArchiveEntry(
    Guid Id, Guid FiscalDocumentId, FiscalArtifactKind Kind,
    string RelativePath, string Sha256, long SizeBytes, DateTime CreatedAtUtc);

public interface IFiscalArchiveStore
{
    Task<IReadOnlyList<FiscalArchiveEntry>> PersistAsync(FiscalArchiveWrite write, CancellationToken ct = default);
    Task<FiscalArchiveEntry?> GetAsync(Guid fiscalDocumentId, FiscalArtifactKind kind, CancellationToken ct = default);
    Task<Stream> OpenReadAsync(Guid archiveEntryId, CancellationToken ct = default);
    Task<bool> VerifyChecksumAsync(Guid archiveEntryId, CancellationToken ct = default);
}

public sealed record FiscalSecretValue(FiscalProviderKey ProviderKey, string BranchCode, string PlaintextJson);

public interface IFiscalSecretStore
{
    Task<FiscalSecretValue?> GetAsync(FiscalProviderKey providerKey, string branchCode, CancellationToken ct = default);
    Task SetAsync(FiscalProviderKey providerKey, string branchCode, string plaintextJson, CancellationToken ct = default);
    Task RemoveAsync(FiscalProviderKey providerKey, string branchCode, CancellationToken ct = default);
}
```

**Archive behavior:** write-once files under `Fiscal:ArchiveRoot\{BranchCode}\{yyyy}\{FiscalDocumentId}\{kind}-{sequence}.{ext}` using `FileMode.CreateNew`, marked read-only, with SHA-256 of each artifact and of the frozen canonical JSON manifest stored in `FiscalArchiveEntries`; PostgreSQL `BEFORE UPDATE OR DELETE` triggers reject mutation/deletion on archive rows. Frozen JSON is written from the same canonical payload bytes sent to the provider. Retention is 10 years and is **not** managed by `BackupHistoryJournal.ApplyRetention` (`BackupOptions.cs:18` is 90 days) nor by `OutboxProcessorJob.PurgeProcessedMessagesAsync` (`OutboxProcessorJob.cs:135-150` deletes only `OutboxMessages` after 7 days).

**Secret behavior:** uses ASP.NET Core `IDataProtectionProvider` with purpose `"CommandCenterPOS.FiscalSecrets.v1"` (machine-scoped key ring protected with DPAPI/ACL, consistent with `secrets.json` bootstrap at `Backend.API/Program.cs:31-48`). `SetAsync` serializes provider-specific credentials JSON (CG: user/password/base URL; HKA/421: user/password/base URL/series metadata; future Procert/Unidigital shapes documented in adapters; Manual: optional operator note) and stores only ciphertext, key id, algorithm, and checksum in `FiscalProviderCredentials`. Scoped by `(ProviderKey, BranchCode)`; never in `SystemSetting` (`SystemSetting.cs:3-7`); API is write-only and returns only `configured: true`.

---

## 3. PostgreSQL 18 / EF Core schema (multi-branch ready) & additive migrations

### 3.0 Provider compatibility rule for SQLite `NoDocker` tests (correction 3)

`NoDocker` tests build SQLite in-memory contexts with `EnsureCreated()` (`CommandCenter.Tests/Builders/TestDatabaseFactory.cs:82-136`, e.g. `:98`, `:101`, `:128`). Adding PostgreSQL-only model constructs without guards breaks them. The following is a **hard implementation rule**:

- Any PostgreSQL-only feature in `SalesDbContext.OnModelCreating` / `InventoryDbContext.OnModelCreating` — `xmin` with `HasColumnType("xid")`, sequences, `NULLS NOT DISTINCT`, CHECK constraints using PostgreSQL regex operator `~`, and `jsonb` column types — must be inside a provider check using the existing repository pattern:
  - `if (Database.ProviderName != "Microsoft.EntityFrameworkCore.Sqlite") { ... }` (as in `SalesDbContext.cs:604,618,694,792`), or `if (Database.IsNpgsql()) { ... }`.
  - On SQLite, `jsonb` properties map to a plain SQLite-compatible text column (no `HasColumnType("jsonb")`); regex checks are omitted or replaced by a provider-neutral simple check plus application validation; SQLite tests don't need DB-level regex.
  - Note `ServiceCollectionExtensions.cs:25,33` throws `PendingModelChangesWarning` via `ConfigureWarnings`; the EF model snapshot must match the Npgsql model exactly. A conditional model keyed by provider is already the established pattern (`SalesDbContext.cs:604-685`).
- **Triggers (`BEFORE UPDATE OR DELETE` PL/pgSQL) and PostgreSQL regex CHECK constraints live only in SQL migrations** (`migrationBuilder.Sql(...)` in `Sales.Module/Migrations`) and are never expressed in provider-neutral `EnsureCreated` paths; SQLite `EnsureCreated` does not execute migrations. SQLite tests validate app-level guards and normal behavior; immutability triggers are verified in the PostgreSQL integration lane.
- **`FiscalNumberSequences` allocation** must be encapsulated in a helper, e.g. `FiscalNumberAllocator.AllocateNextAsync(SalesDbContext context, string branchCode, string kind, string series, CancellationToken ct)`:
  - PostgreSQL (`context.Database.IsNpgsql()`): transactional `UPDATE ... SET "NextValue" = "NextValue" + 1 WHERE ... RETURNING "NextValue" - 1;` inside the caller's sale/return transaction (gap-safe rollback).
  - Non-Npgsql fallback (SQLite/InMemory tests), mirroring `InvoiceNumberGenerator.cs:18-29`: read the sequence row (or max current `FiscalNumber` for that branch/series), return next, increment tracked entity within the same transaction/SaveChanges; no `RETURNING` raw SQL.
- **`FiscalEmissionOutbox` partial unique index** filter `WHERE "Status" IN ('Pending','Leased')` is standard SQL supported by both SQLite and PostgreSQL; still include a `SalesDbContext` SQLite `EnsureCreated` smoke test. If a dialect issue appears, guard that index to PostgreSQL and enforce single-active-attempt in app code for SQLite tests only (never weaken PostgreSQL uniqueness).
- Raw SQL in services must follow existing `if (_context.Database.IsNpgsql())` pattern (`SalesService.Checkout.cs:499,577`; `InvoiceNumberGenerator.cs:18`).

Schema identifiers follow existing repository style: PascalCase quoted table/column names (raw SQL `OutboxProcessorJob.cs:163,234`), `xmin` concurrency for mutable rows (`SalesDbContext.cs:640-685`), filtered indexes (`SalesDbContext.cs:343-346`).

### 3.1 Split RIF vs. branch configuration

**`TaxpayerFiscalProfiles`** (RIF-level, identical across the company's branches; single row per local installation, created on first configuration save — not seeded with invalid placeholder data):

| Column | Type | Constraints |
|---|---|---|
| `Id` | `integer` | PK, `CHECK ("Id" = 1)` |
| `RazonSocial` | `varchar(200)` | NOT NULL |
| `Rif` | `varchar(20)` | NOT NULL; format + check digit validated in app (`RifValidator`); PostgreSQL `CHECK ("Rif" ~ '^[JVEPG]-?[0-9]{8}-?[0-9]$')` (provider-guarded per §3.0) |
| `DomicilioFiscal` | `varchar(300)` | NOT NULL |
| `TaxpayerClassification` | `varchar(16)` | NOT NULL, `CHECK IN ('Formal','Ordinario','Spe')` — string value matches `TaxpayerClassification.Spe` under EF `HasConversion<string>()`; see §7 note 1 |
| `IgtfEnabled` | `boolean` | NOT NULL DEFAULT `false` |
| `IgtfRate` | `numeric(5,4)` | NOT NULL DEFAULT `0.0300` |
| `FiscalEnabled` | `boolean` | NOT NULL DEFAULT `false` — **the `FiscalProfile.Enabled` default-off switch** |
| `DefaultProviderKey` | `varchar(32)` | NOT NULL DEFAULT `'None'`, `CHECK IN ('None','CgImprenta','TheFactoryHka','Imprenta421','Procert','Unidigital')` |
| `PrinterProvidenciaNumber` | `varchar(60)` | NULL |
| `PrinterProvidenciaDate` | `date` | NULL |
| `PrinterName` | `varchar(200)` | NULL |
| `PrinterRif` | `varchar(20)` | NULL |
| `CatalogTaxReviewAcknowledgedAtUtc` | `timestamptz` | NULL — **required non-null before `FiscalEnabled = true`** |
| `CatalogTaxReviewAcknowledgedByUserId` | `integer` | NULL — admin user id |
| `CreatedAtUtc` / `UpdatedAtUtc` | `timestamptz` | NOT NULL |
| `xmin` | `xid` | EF concurrency token on Npgsql (`SalesDbContext.cs:640-685` pattern) |

**Table CHECKs (PostgreSQL, provider-guarded per §3.0):**

```sql
ALTER TABLE "TaxpayerFiscalProfiles"
  ADD CONSTRAINT "CK_TaxpayerFiscalProfiles_IgtfRequiresSpe"
  CHECK (NOT ("IgtfEnabled" = true AND "TaxpayerClassification" <> 'Spe'));

ALTER TABLE "TaxpayerFiscalProfiles"
  ADD CONSTRAINT "CK_TaxpayerFiscalProfiles_EnableRequiresCatalogReview"
  CHECK (NOT ("FiscalEnabled" = true
              AND ("CatalogTaxReviewAcknowledgedAtUtc" IS NULL
                   OR "CatalogTaxReviewAcknowledgedByUserId" IS NULL)));
```

The same invariant is enforced in `FiscalProfileService` save validation and defensively in `IFiscalTaxEngine` (§2.2.2/§2.2.9). Changing `TaxpayerClassification` away from `SPE` while `IgtfEnabled = true` is rejected; admin must disable IGTF first.

**`BranchFiscalConfigs`** (per local installation/branch; migration seeds the single default row `S01`):

| Column | Type | Constraints |
|---|---|---|
| `Id` | `integer` | PK |
| `BranchCode` | `varchar(12)` | NOT NULL, UNIQUE (`UX_BranchFiscalConfigs_BranchCode`), `CHECK ("BranchCode" ~ '^[A-Z0-9]{2,8}$')` (PG-guarded per §3.0; app validation otherwise) |
| `BranchName` | `varchar(150)` | NOT NULL (seed `"Sede Principal"` editable) |
| `BranchAddress` | `varchar(300)` | NOT NULL (seed placeholder editable before enabling fiscal) |
| `InvoiceSeriesPrefix` | `varchar(12)` | NOT NULL, UNIQUE (seed `S01`) |
| `CreditNoteSeriesPrefix` | `varchar(12)` | NOT NULL, UNIQUE (seed `S01-NC`) |
| `DebitNoteSeriesPrefix` | `varchar(12)` | NOT NULL, UNIQUE (seed `S01-ND`) |
| `ProviderKey` | `varchar(32)` | NULL, same CHECK list; effective provider falls back to `DefaultProviderKey` |
| `PhysicalContingencyFrom` | `varchar(30)` | NULL |
| `PhysicalContingencyTo` | `varchar(30)` | NULL |
| `ApiStationId` | `varchar(60)` | NULL (branch-scoped station metadata) |
| `IsActive` | `boolean` | NOT NULL DEFAULT `true` |
| `CreatedAtUtc` / `UpdatedAtUtc` | `timestamptz` | NOT NULL |
| `xmin` | `xid` | concurrency token (Npgsql only) |

Migration seed: `BranchFiscalConfigs` receives `Id = 1`, `BranchCode = 'S01'`, series prefixes `S01` / `S01-NC` / `S01-ND`, `ProviderKey = 'None'`, `IsActive = true`. `TaxpayerFiscalProfiles` is created/configured by the admin (RIF, Razón Social, Domicilio, classification, provider); `FiscalEnabled` and `IgtfEnabled` default `false`.

**`FiscalNumberSequences`** (gap-safe local sequence tracking, replaces `factura_number_seq` for fiscal docs):

| Column | Type | Constraints |
|---|---|---|
| `BranchCode` | `varchar(12)` | FK → `BranchFiscalConfigs(BranchCode)` ON DELETE RESTRICT |
| `DocumentKind` | `varchar(16)` | `CHECK IN ('Invoice','CreditNote','DebitNote')` |
| `SeriesPrefix` | `varchar(12)` | NOT NULL |
| `NextValue` | `integer` | NOT NULL DEFAULT `1`, `CHECK ("NextValue" >= 1)` |
| `UpdatedAtUtc` | `timestamptz` | NOT NULL |
| PK | `(BranchCode, DocumentKind, SeriesPrefix)` | |

PostgreSQL allocation SQL runs inside the sale/return transaction:

```sql
UPDATE "FiscalNumberSequences"
SET "NextValue" = "NextValue" + 1, "UpdatedAtUtc" = now()
WHERE "BranchCode" = @branch AND "DocumentKind" = @kind AND "SeriesPrefix" = @series
RETURNING "NextValue" - 1;
```

A rollback reverts the increment: no gap (unlike the internal, non-fiscal `factura_number_seq`, which is a PostgreSQL sequence and can skip values on rollback). A committed number is never reused even if provider emission later permanently fails; the document row records the consumed number and terminal status. SQLite fallback is specified in §3.0.

### 3.2 Additive columns on existing entities (zero break when disabled)

| Table / context | New columns | Default / nullability | Evidence / reason |
|---|---|---|---|
| `Products` (Inventory.Module migration) | `TaxRegime varchar(16)`, `TaxRate numeric(5,4)`, `PriceIncludesTax boolean` | NOT NULL DEFAULT `'General16'`, `0.1600`, `true` | Columns were removed by `20260403202003_RemoveTaxSystem_Inventory.cs:13-19`; `Product.cs:28-55` prices remain gross shelf prices; default gross-inclusive keeps charged totals unchanged. **Operational gate:** this seed marks the entire historical catalog `General16`; before enabling `FiscalEnabled = true` the administrator must review exempt products `(E)` (see §3.1/§5.0). |
| `PaymentMethods` (Sales.Module) | `IgtfTreatment varchar(16)` | NOT NULL DEFAULT `'None'`; `CHECK IN ('None','Subject','SpeExempt')` | Seeded `Cash`/`Card` remain identical (`SalesDbContext.cs:687-691`); no IGTF by default. |
| `Customers` (Sales.Module) | `TaxIdType varchar(16)` | NOT NULL DEFAULT `'Cedula'`; `CHECK IN ('Rif','Cedula','Pasaporte','ConsumidorFinal')` | Existing `CedulaOrRif varchar(20)` (`Customer.cs:18-20`) stays; optional guarded additive backfill: `^[JVEPG]-` → `Rif`, default markers (`V-00000000`, `Consumidor Final`, `Cliente General` at `SalesReturnService.Execution.cs:425-426`, `SalesService.Checkout.cs:593,634`) → `ConsumidorFinal`, else `Cedula`. |
| `SaleItems` (Sales.Module) | `TaxRegime varchar(16) NULL`, `TaxRate numeric(5,4) NULL`, `PriceIncludesTax boolean NULL`, `TaxBaseUsd numeric(18,4) NULL`, `TaxBaseBsS numeric(18,2) NULL`, `TaxAmountUsd numeric(18,4) NULL`, `TaxAmountBsS numeric(18,2) NULL` | All NULL for historical/unfiscal rows | Snapshot frozen only when fiscal enabled; existing `SaleItem.cs:23-49` fields untouched. |
| `SalePayments` (Sales.Module) | `IgtfTreatmentSnapshot varchar(16) NULL`, `IgtfRate numeric(5,4) NULL`, `IgtfBaseUsd numeric(18,4) NULL`, `IgtfBaseBsS numeric(18,2) NULL`, `IgtfAmountUsd numeric(18,4) NULL`, `IgtfAmountBsS numeric(18,2) NULL` | All NULL | Separate from fee snapshot columns at `SalePayment.cs:53-81`; existing payments untouched. |
| `ReceivablePayments` (Sales.Module, credit installments) | Same nullable IGTF snapshot columns as `SalePayments` | All NULL | `ReceivablePayment.cs:22-50`; additive only. |

Legacy `factura_number_seq` (`SalesDbContext.cs:696-698`) and `Sale.InvoiceNumber` (`Sale.cs:49-53`) remain untouched. `factura_number_seq` is an internal, **non-fiscal** consecutive that may exhibit gaps after PostgreSQL transaction rollbacks (sequences are non-transactional); gapless fiscal numbering is exclusively assigned via `FiscalNumberSequences` (§3.1).

### 3.3 New fiscal tables (all in `SalesDbContext`)

No FK to `Products` (cross-context; matches `SalesDbContext.cs:313-317`); product identity is frozen in snapshots. All tables use `xmin` concurrency on Npgsql where mutable. PostgreSQL-only types/constraints follow §3.0.

**`FiscalDocuments`** (global fiscal envelope):

| Column | Type | Constraints |
|---|---|---|
| `Id` | `uuid` | PK (`FiscalDocumentGuid`) |
| `SaleId` | `integer` | NULL for contingency/manual-only; FK → `Sales(Id)` ON DELETE RESTRICT |
| `SalesReturnId` | `integer` | NULL; FK → `SalesReturns(Id)` ON DELETE RESTRICT |
| `BranchCode` | `varchar(12)` | NOT NULL, FK → `BranchFiscalConfigs(BranchCode)` ON DELETE RESTRICT |
| `Series` | `varchar(12)` | NOT NULL |
| `FiscalNumber` | `varchar(32)` | NOT NULL (e.g. `S01-00000001`) |
| `SequenceValue` | `integer` | NOT NULL |
| `DocumentType` | `varchar(16)` | NOT NULL, `CHECK IN ('Invoice','CreditNote','DebitNote')` |
| `DocumentOrigin` | `varchar(24)` | NOT NULL DEFAULT `'DigitalProvider'`, `CHECK IN ('DigitalProvider','FiscalMachine','ContingencyManual')` |
| `ExternalReference` | `varchar(80)` | NOT NULL, **UNIQUE** (`UX_FiscalDocuments_ExternalReference`), format `"{BranchCode}-{FiscalDocumentGuid}"` |
| `ProviderKey` | `varchar(32)` | NOT NULL, provider CHECK list |
| `Status` | `varchar(32)` | NOT NULL, `CHECK IN ('PendingEmission','SubmittedAwaitingControlNumber','Emitted','RetryScheduled','ReconciliationRequired','BusinessRejected','ContingencyPendingUpload','ContingencyReported')` |
| `ControlNumber` | `varchar(32)` | NULL |
| `ControlRangeFrom` / `ControlRangeTo` | `varchar(32)` | NULL |
| `ProviderDocumentId` | `varchar(100)` | NULL |
| `IssuedAtUtc` | `timestamptz` | NOT NULL |
| `IssuedAtLocal` | `timestamp` | NOT NULL (Venezuela wall clock) |
| `IssuedDate` | `char(8)` | NOT NULL, `CHECK ("IssuedDate" ~ '^[0-9]{8}$')` (`DDMMAAAA`, PG-guarded) |
| `IssuedTime` | `varchar(15)` | NOT NULL, `CHECK ("IssuedTime" ~ '^[0-9]{2}\.[0-9]{2}\.[0-9]{2} (a\.m\.|p\.m\.)$')` (`HH.MM.SS a.m./p.m.`, PG-guarded; dots escaped) |
| `TimeZoneId` | `varchar(64)` | NOT NULL DEFAULT `'America/Caracas'` |
| `IssuerRif`, `IssuerRazonSocial`, `IssuerDomicilioFiscal`, `IssuerTaxpayerClassification` | `varchar(...)` | NOT NULL frozen issuer snapshot (`Formal` drives the "Contribuyente Formal" legend) |
| `IssuerProvidenciaNumber`, `IssuerProvidenciaDate`, `IssuerPrinterName`, `IssuerPrinterRif` | `varchar/date` | NULL frozen provider/Imprenta metadata |
| `BranchName`, `BranchAddress` | `varchar(150/300)` | NOT NULL frozen branch snapshot |
| `BuyerName`, `BuyerTaxId`, `BuyerTaxIdType`, `BuyerAddress` | `varchar(...)` | NULL/frozen buyer snapshot |
| `AppliedRate` | `numeric(18,4)` | NOT NULL |
| `AppliedRateSource` | `varchar(16)` | NOT NULL, `CHECK ("AppliedRateSource" = 'Bcv')` |
| `PrimaryCurrencyCode` / `SecondaryCurrencyCode` | `varchar(3)` | NOT NULL (`USD` / `VES`) |
| `TotalUsd` | `numeric(18,2)` | NOT NULL (invoice total, excludes IGTF) |
| `TotalBsS` | `numeric(18,2)` | NOT NULL |
| `EffectiveTotalUsd` | `numeric(18,4)` | NOT NULL |
| `RoundingAdjustment` | `numeric(18,2)` | NOT NULL DEFAULT `0` (invoice rounding only) |
| `TaxableBaseUsd/BsS`, `ExemptTotalUsd/BsS`, `IvaTotalUsd/BsS` | `numeric(18,4/18,2)` | NOT NULL DEFAULT `0` |
| `PosIgtfBaseUsd/BsS`, `PosIgtfUsd/BsS` | `numeric` | NOT NULL DEFAULT `0` |
| `ProviderIgtfUsd/BsS` | `numeric` | NULL (filled when provider returns or calculates server-side) |
| `IgtfDiscrepancyFlag` | `boolean` | NOT NULL DEFAULT `false` |
| `IgtfDiscrepancyReason` | `varchar(200)` | NULL |
| `ProviderResponseCode` | `varchar(60)` | NULL |
| `ProviderResponseMessage` | `text` | NULL |
| `LastErrorCode` / `LastErrorMessage` | `varchar(60)/text` | NULL |
| `SubmittedAtUtc`, `EmittedAtUtc`, `RejectedAtUtc`, `ContingencyReportedAtUtc` | `timestamptz` | NULL |
| `CreatedAtUtc` / `UpdatedAtUtc` | `timestamptz` | NOT NULL |
| `xmin` | `xid` | concurrency token (Npgsql only) |

Indexes:
- `UX_FiscalDocuments_ExternalReference (ExternalReference)` UNIQUE.
- `UX_FiscalDocuments_BranchSeriesFiscalNumber (BranchCode, Series, FiscalNumber)` UNIQUE.
- `UX_FiscalDocuments_SaleInvoice (BranchCode, SaleId)` UNIQUE **filtered** `WHERE "DocumentType" = 'Invoice' AND "SaleId" IS NOT NULL`.
- `UX_FiscalDocuments_BranchProviderControl (BranchCode, ProviderKey, ControlNumber)` UNIQUE filtered `WHERE "ControlNumber" IS NOT NULL`.
- `IX_FiscalDocuments_Status_CreatedAt (Status, CreatedAtUtc)` for admin queue/reconciliation.
- `IX_FiscalDocuments_SaleId (SaleId)`; `IX_FiscalDocuments_BranchIssuedDate (BranchCode, IssuedDate)` for Libro de Ventas.

**`FiscalDocumentLines`**:

| Column | Type | Constraints |
|---|---|---|
| `Id` | `bigint` | PK identity |
| `FiscalDocumentId` | `uuid` | NOT NULL, FK → `FiscalDocuments(Id)` ON DELETE RESTRICT |
| `LineNumber` | `integer` | NOT NULL |
| `SaleItemId` | `integer` | NULL (local reference; no FK to keep snapshot independent) |
| `ProductId` | `integer` | NULL (no cross-context FK) |
| `ProductName` | `varchar(200)` | NOT NULL |
| `Quantity` | `numeric(18,3)` | NOT NULL |
| `TaxRegime` | `varchar(16)` | NOT NULL |
| `TaxRate` | `numeric(5,4)` | NOT NULL (**effective** rate after Formal override is 0) |
| `PriceIncludesTax` | `boolean` | NOT NULL |
| `UnitPriceUsd` / `UnitPriceBsS` | `numeric(18,4)` | NOT NULL |
| `GrossSubtotalUsd` / `GrossSubtotalBsS` | `numeric(18,4/18,2)` | NOT NULL |
| `DiscountUsd` / `DiscountBsS` | `numeric(18,4/18,2)` | NOT NULL DEFAULT `0` |
| `TaxBaseUsd` / `TaxBaseBsS` | `numeric(18,4/18,2)` | NOT NULL |
| `TaxAmountUsd` / `TaxAmountBsS` | `numeric(18,4/18,2)` | NOT NULL |
| `IsExempt` | `boolean` | NOT NULL (drives `(E)` marker; configured `Exempt` only) |
| `RoundingAdjustmentBsS` | `numeric(18,2)` | NOT NULL DEFAULT `0` |

Unique `UX_FiscalDocumentLines_Doc_Line (FiscalDocumentId, LineNumber)`; index `(FiscalDocumentId)`.

**`FiscalCreditNotes`** (1:1 detail for `DocumentType='CreditNote'`; local-sale flow implemented in Phase 2; cross-branch resolution schema-reserved and deferred beyond Phase 3):

| Column | Type | Constraints |
|---|---|---|
| `FiscalDocumentId` | `uuid` | PK, FK → `FiscalDocuments(Id)` ON DELETE RESTRICT |
| `OriginalFiscalDocumentId` | `uuid` | NULL, FK → `FiscalDocuments(Id)` ON DELETE RESTRICT (NULL for cross-branch original) |
| `OriginalBranchCode` | `varchar(12)` | NOT NULL |
| `OriginalSeries` | `varchar(12)` | NOT NULL |
| `OriginalFiscalNumber` | `varchar(32)` | NOT NULL |
| `OriginalControlNumber` | `varchar(32)` | NULL |
| `OriginalExternalReference` | `varchar(80)` | NULL (for future cross-branch provider query) |
| `OriginalIssuedDate` | `char(8)` | NULL (`DDMMAAAA`) |
| `SalesReturnId` | `integer` | NULL, FK → `SalesReturns(Id)` ON DELETE RESTRICT |
| `Reason` | `varchar(500)` | NOT NULL |
| `MetadataResolutionSource` | `varchar(24)` | NOT NULL DEFAULT `'Local'`, `CHECK IN ('Local','ProviderQuery','ManualCopy')` |
| `ReturnedAmountUsd` / `ReturnedAmountBsS` | `numeric(18,4/18,2)` | NOT NULL |
| `CreatedAtUtc` | `timestamptz` | NOT NULL |

Unique filtered `UX_FiscalCreditNotes_SalesReturn (SalesReturnId)` `WHERE "SalesReturnId" IS NOT NULL`; check `(OriginalFiscalDocumentId IS NOT NULL OR OriginalExternalReference IS NOT NULL)`.

**`FiscalDebitNotes`**: same structure with `FiscalDocumentId` PK/FK, `OriginalFiscalDocumentId` nullable FK, `OriginalBranchCode/Series/FiscalNumber/ControlNumber/ExternalReference/IssuedDate`, `Reason`, `DebitAmountUsd/BsS`, `CreatedAtUtc`; append-only.

**`FiscalEmissionOutbox`** (durable retry/backoff/dead-letter; separate from `Core/Entities/OutboxMessage`; corrected audit/requeue index):

| Column | Type | Constraints |
|---|---|---|
| `Id` | `uuid` | PK |
| `FiscalDocumentId` | `uuid` | NOT NULL, FK → `FiscalDocuments(Id)` ON DELETE RESTRICT |
| `Operation` | `varchar(32)` | NOT NULL, `CHECK IN ('EmitInvoice','EmitCreditNote','EmitDebitNote','QueryStatus','DownloadArtifact','SubmitContingency')` |
| `ProviderKey` | `varchar(32)` | NOT NULL |
| `ExternalReference` | `varchar(80)` | NOT NULL (same value on every attempt/requeue) |
| `RequeueOfOutboxId` | `uuid` | NULL, self-FK → `FiscalEmissionOutbox(Id)` ON DELETE RESTRICT (audit link to prior DeadLetter attempt) |
| `PayloadJson` | `jsonb` (Npgsql) / text (SQLite) | NOT NULL (frozen canonical payload; provider-guarded type per §3.0) |
| `Status` | `varchar(24)` | NOT NULL DEFAULT `'Pending'`, `CHECK IN ('Pending','Leased','Completed','DeadLetter','Cancelled')` |
| `AttemptCount` | `integer` | NOT NULL DEFAULT `0` |
| `NextAttemptUtc` | `timestamptz` | NOT NULL — **no `DEFAULT now()` in provider-neutral model**; assign `DateTime.UtcNow` from C# on insert (same pattern as `OutboxMessage.cs:14,19` / `SalesService.Finalize.cs:175-176`); if a DB default is kept, it is `IsNpgsql()`-guarded or `CURRENT_TIMESTAMP`; see §7 note 2 |
| `LeasedUntilUtc` | `timestamptz` | NULL |
| `LeaseOwner` | `varchar(100)` | NULL |
| `LastErrorCode` / `LastErrorMessage` | `varchar(60)/text` | NULL |
| `CreatedAtUtc`, `CompletedAtUtc`, `UpdatedAtUtc` | `timestamptz` | `UpdatedAtUtc` NOT NULL |

Indexes:
- **Partial unique active-attempt index (correction 4):**

```sql
CREATE UNIQUE INDEX "UX_FiscalEmissionOutbox_Active"
ON "FiscalEmissionOutbox" ("FiscalDocumentId", "Operation", "ExternalReference")
WHERE "Status" IN ('Pending', 'Leased');
```

  This allows a `BusinessRejected` requeue to insert a **new clean Pending row** while retaining every `DeadLetter`/`Completed`/`Cancelled` row as audit history. Never update a dead-letter row in place to hide the previous error. Retries of an active attempt still update the same `Pending`/`Leased` row, preserving one active row per document/operation/reference.
- `IX_FiscalEmissionOutbox_Due (NextAttemptUtc)` filtered `WHERE "Status" = 'Pending'`.
- `IX_FiscalEmissionOutbox_Lease (LeasedUntilUtc)` filtered `WHERE "Status" = 'Leased'`.
- `IX_FiscalEmissionOutbox_FiscalDocumentId (FiscalDocumentId)`; `IX_FiscalEmissionOutbox_RequeueOf (RequeueOfOutboxId)`.

Claiming reuses the proven PostgreSQL pattern from `OutboxProcessorJob.cs:212-289` (`FOR UPDATE SKIP LOCKED`, lease staleness `90s`, attempt increment on stale claim) but on this table exclusively. No 7-day purge exists for it.

**`FiscalContingencyRecords`** (manual booklet Art. 7 workflow, branch-tagged; Phase 3):

| Column | Type | Constraints |
|---|---|---|
| `Id` | `uuid` | PK |
| `BranchCode` | `varchar(12)` | NOT NULL, FK → `BranchFiscalConfigs(BranchCode)` ON DELETE RESTRICT |
| `FiscalDocumentId` | `uuid` | NOT NULL UNIQUE, FK → `FiscalDocuments(Id)` ON DELETE RESTRICT (`DocumentOrigin='ContingencyManual'`) |
| `ManualControlNumber` | `varchar(32)` | NOT NULL |
| `ManualIssueDate` | `char(8)` | NOT NULL, `CHECK ("ManualIssueDate" ~ '^[0-9]{8}$')` (PG-guarded) |
| `ManualIssueTime` | `varchar(15)` | NOT NULL, `CHECK ("ManualIssueTime" ~ '^[0-9]{2}\.[0-9]{2}\.[0-9]{2} (a\.m\.|p\.m\.)$')` (PG-guarded; dots escaped) |
| `PhysicalBookletFrom` / `PhysicalBookletTo` | `varchar(30)` | NULL |
| `ScannedPdfArchiveEntryId` | `uuid` | NULL, FK → `FiscalArchiveEntries(Id)` ON DELETE RESTRICT |
| `ReportDeadlineUtc` | `timestamptz` | NOT NULL (next business day after issuing) |
| `SubmissionStatus` | `varchar(24)` | NOT NULL, `CHECK IN ('PendingUpload','Uploaded','Reported','Overdue')` |
| `ReportedAtUtc` | `timestamptz` | NULL |
| `AttemptCount` | `integer` | NOT NULL DEFAULT `0` |
| `LastErrorMessage` | `text` | NULL |
| `CreatedAtUtc` / `UpdatedAtUtc` | `timestamptz` | NOT NULL |
| unique | `(BranchCode, ManualControlNumber)` | prevents duplicate manual control capture under same RIF/branch |

**`FiscalProviderCredentials`** (encrypted credentials; isolated from `SystemSetting`):

| Column | Type | Constraints |
|---|---|---|
| `Id` | `bigint` | PK identity |
| `ProviderKey` | `varchar(32)` | NOT NULL |
| `BranchCode` | `varchar(12)` | NOT NULL |
| `Ciphertext` | `bytea` | NOT NULL |
| `KeyId` | `varchar(100)` | NOT NULL |
| `Algorithm` | `varchar(40)` | NOT NULL DEFAULT `'AspNetDataProtection.v1'` |
| `PayloadVersion` | `integer` | NOT NULL DEFAULT `1` |
| `CreatedAtUtc` / `UpdatedAtUtc` | `timestamptz` | NOT NULL |
| unique | `(ProviderKey, BranchCode)` | |

**`FiscalArchiveEntries`** (write-once metadata for 10-year archive):

| Column | Type | Constraints |
|---|---|---|
| `Id` | `uuid` | PK |
| `FiscalDocumentId` | `uuid` | NOT NULL, FK → `FiscalDocuments(Id)` ON DELETE RESTRICT |
| `Kind` | `varchar(24)` | NOT NULL, `CHECK IN ('FrozenJson','ProviderPdf','ProviderXml','RawResponse','ContingencyScan')` |
| `Sequence` | `integer` | NOT NULL DEFAULT `1` |
| `RelativePath` | `varchar(500)` | NOT NULL |
| `Sha256` | `char(64)` | NOT NULL, `CHECK ("Sha256" ~ '^[0-9a-f]{64}$')` (PG-guarded) |
| `SizeBytes` | `bigint` | NOT NULL |
| `ContentType` | `varchar(80)` | NOT NULL |
| `CreatedAtUtc` | `timestamptz` | NOT NULL |
| unique | `(FiscalDocumentId, Kind, Sequence)` | |

### 3.4 PostgreSQL append-only / immutability rules

Created through EF migration raw SQL (no inline convergence ALTERs, respecting `DatabaseInitializer.cs:144-152`), guarded idempotently with `CREATE OR REPLACE FUNCTION` / `DROP TRIGGER IF EXISTS`; **PostgreSQL only — never placed in provider-neutral `OnModelCreating`/SQLite `EnsureCreated`** (§3.0):

- **`FiscalDocumentLines`, `FiscalCreditNotes`, `FiscalDebitNotes`, `FiscalArchiveEntries`:** `BEFORE UPDATE OR DELETE` trigger raises exception (`errcode '55000'`) — strictly append-only/write-once.
- **`FiscalDocuments`:**
  - `BEFORE DELETE` always rejects.
  - `BEFORE UPDATE` rejects any change to frozen columns (identity, branch/series/number, `ExternalReference`, timestamps, issuer/branch/buyer snapshots, rate, totals, tax totals, POS IGTF, `IssuedDate`/`IssuedTime`). Only lifecycle columns may change: `Status`, `ControlNumber`, `ControlRangeFrom`, `ControlRangeTo`, `ProviderDocumentId`, `ProviderIgtfUsd/BsS`, `IgtfDiscrepancyFlag`, `IgtfDiscrepancyReason`, `ProviderResponseCode/Message`, `LastErrorCode/Message`, `SubmittedAtUtc`, `EmittedAtUtc`, `RejectedAtUtc`, `ContingencyReportedAtUtc`, `UpdatedAtUtc`.
  - Once `Status = 'Emitted'`, the update trigger rejects any further change (terminal; later corrections require a Credit/Debit Note document).
- **`FiscalContingencyRecords` / `FiscalEmissionOutbox`:** mutable only in workflow columns; `BEFORE DELETE` rejected (retention is 10 years, not worker purge).
- **`FiscalNumberSequences`:** update only by numeric increment; `BEFORE DELETE` rejected.
- Existing workers cannot touch these tables: `OutboxProcessorJob.PurgeProcessedMessagesAsync` targets `"OutboxMessages"` only (`OutboxProcessorJob.cs:149-176`), and `BackupHistoryJournal` retention applies to backup files (`BackupOptions.cs:18`).

### 3.5 Credit-cancel guard & cross-branch returns

**Guard in `CancelCreditSaleAsync`** (`SalesService.CreditReturns.cs`):
- Existing no-payment guard is at lines 131-144; status flip at lines 146-154 (`receivable.Status = Anulada`, `sale.Status = Cancelled`, `RestockCreditSaleItemsAsync`).
- Add optional `IFiscalCreditGuard? _fiscalCreditGuard` following the optional-dependency pattern (`SalesService.cs:38-48`, `:106-122`).
- **Immediately after line 144 and before line 146**, inside the same `ReadCommitted` transaction and after the existing advisory locks at `:100-112`:

```csharp
if (_fiscalCreditGuard is not null &&
    await _fiscalCreditGuard.HasFiscalInvoiceAsync(sale.Id, cancellationToken))
{
    throw new InvalidOperationException(
        $"La venta a crédito #{saleId} ya tiene factura fiscal emitida o en emisión; " +
        "registre una devolución con nota de crédito fiscal en lugar de anularla.");
}
```

- `HasFiscalInvoiceAsync` queries `FiscalDocuments` for `(BranchCode, SaleId, DocumentType = Invoice)` inside the caller's `_context`/transaction. When fiscal is disabled (or guard null), no fiscal rows exist and every legacy cancellation follows the old path. UI routes the domain error to `SalesReturnService`.
- For fiscally invoiced sales, `SalesReturnService.Execution.cs` performs its existing return/refund/wallet logic (`:604-671`), and `IFiscalReturnHook` inserts `FiscalCreditNotes` + `FiscalDocuments(DocumentType='CreditNote')` + outbox in the same transaction (`:72-79`, `:594` SaveChanges). The legacy `NC-DEV-...` receipt number at `:616,660` remains a commercial credit reference, **not** a fiscal credit note number.

**Cross-branch returns (schema-reserved, implementation deferred beyond Phase 3):**
- Original branch's invoice prints `ExternalReference` (`{BranchCode}-{FiscalDocumentGuid}`) and fiscal number on the fiscal PDF.
- If the original `Sale`/`FiscalDocuments` row is in another branch (not present locally), `FiscalCreditNotes.OriginalFiscalDocumentId` stays `NULL` and snapshots `OriginalBranchCode/Series/FiscalNumber/ControlNumber/ExternalReference/IssuedDate` are mandatory.
- Future resolution: `QueryDocumentByExternalRefAsync(externalRef, invoiceNumber)` snapshots metadata (`ProviderQuery`), or admin `ManualCopy` while offline. Credit note emission uses the supplied original reference and local credit-note series; no cross-database access. **For the pilot (1 client, 1 branch) this workflow/UI/tests are explicitly out of Phase 2 and Phase 3**; only the schema columns remain ready.

---

## 4. End-to-end state machine, multi-branch consolidation & failure playbook

### 4.1 `FiscalDocuments.Status` state machine

| From | Event / result | To | Side effects |
|---|---|---|---|
| — (checkout/return tx) | Sale/return committed, fiscal enabled | `PendingEmission` | Insert doc + lines + `FiscalEmissionOutbox(Pending)`, allocate `FiscalNumber`, freeze snapshots; no HTTP. |
| `PendingEmission` | Outbox leased; `Approved` | `Emitted` | Persist control number/range, provider doc id, provider IGTF, timestamps; archive frozen JSON + PDF (+ XML); mark archive manifest; outbox `Completed`; doc immutable from here. |
| `PendingEmission` | `PendingAsync` (Unidigital, deferred design) | `SubmittedAwaitingControlNumber` | Store `ProviderOperationId`, schedule polling operation (`QueryStatus` at `NextPollUtc`). |
| `PendingEmission` | `AlreadyExistsRecoverable` (CG 409) | `ReconciliationRequired` | Persist provider code; schedule `QueryStatus`; recover via `QueryDocumentByExternalRefAsync`. |
| `PendingEmission` | `TransientFailure` | `RetryScheduled` | Outbox attempt++, exponential backoff (`min(2^attempt seconds, 1h)`), same `ExternalReference`/`FiscalNumber`; worker claim transitions `RetryScheduled → PendingEmission`. |
| `PendingEmission` / in-flight | `BusinessRejected` | `BusinessRejected` | Outbox row `DeadLetter`; admin queue entry; does not mutate `Sales`, `SalePayments`, cash sessions/closures. |
| Any in-flight state (`PendingEmission`, `SubmittedAwaitingControlNumber`, `RetryScheduled`) | Timeout/unknown outcome, especially HKA/421 | `ReconciliationRequired` | Record error; schedule `QueryStatus`; **never blind-resend** while `RequiresQueryBeforeRetry`. |
| `ReconciliationRequired` | Query `Found` | `Emitted` | Recover control/PDF/provider IGTF and archive. |
| `ReconciliationRequired` | Query `NotFound` (clean) | `PendingEmission` | Resubmit same `ExternalReference` + `FiscalNumber`. |
| `ReconciliationRequired` | Query transient/ambiguous | `RetryScheduled` | Backoff and re-query; after `MaxAttempts` (config, default 12) keep `ReconciliationRequired`, outbox `DeadLetter`, alert admin; not `BusinessRejected`. |
| `SubmittedAwaitingControlNumber` | Poll `Approved` | `Emitted` | Store deferred control number and artifacts. |
| `SubmittedAwaitingControlNumber` | Poll `PendingAsync` | `SubmittedAwaitingControlNumber` | Reschedule poll (1–5 min expected). |
| `SubmittedAwaitingControlNumber` | Poll `BusinessRejected` | `BusinessRejected` | Admin queue. |
| `PendingEmission` (never sent or reconciled `NotFound`) | Cashier explicitly switches to pre-printed contingency booklet | `ContingencyPendingUpload` | Requires provider never accepted; store manual control number/date/time, booklet range, scan archive; cancel the active Pending outbox operation (set `Cancelled`) so worker cannot later double-emit. If outcome is `ReconciliationRequired` (unknown), contingency is blocked until query proves `NotFound`. |
| `ContingencyPendingUpload` | Scan uploaded + next-day report recorded/accepted | `ContingencyReported` | Persist deadline/reported timestamp; archive scan; immutable. |
| `BusinessRejected` | Admin fixes config/payload and explicitly requeues (provider never approved) | `PendingEmission` | **Insert a NEW `FiscalEmissionOutbox` row** (`Pending`, `AttemptCount=0`, `RequeueOfOutboxId` = previous DeadLetter row id) reusing exact same `FiscalDocumentId`, `Operation`, `ExternalReference`, `FiscalNumber`. Prior dead-letter row is retained as history. Admin action audited; cash totals untouched. |

State enforcement: application guard + PostgreSQL trigger/check ensuring `Status='Emitted'` cannot leave `Emitted`; `FiscalDocuments` content immutable per §3.4. Partial unique index ensures at most one `Pending`/`Leased` outbox row for `(FiscalDocumentId, Operation, ExternalReference)`.

### 4.2 Failure playbook

1. **Internet drop / power outage mid-checkout**
   - Checkout is local PostgreSQL only: sale, stock, cash movement, fiscal number, frozen document, and outbox commit atomically in one transaction (`SalesService.Checkout.cs:778-784`; `FinalizeCompletedSale.cs:65-93,136-179` analog). No provider HTTP runs inside `CompleteSaleCoreAsync`; the hook runs before `SaveChangesAsync` (`:778`).
   - Power fails **before** commit: transaction rolls back, sequence increment rolls back ⇒ no sale, no fiscal document, no number gap.
   - Power fails **after** commit: outbox row survives; worker on next boot leases it and emits using the **exact same** `ExternalReference` and `FiscalNumber`. No new invoice number is allocated on retry.
   - Offline contingency: UI uses `ContingencyManualProvider` flow; creates `ContingencyPendingUpload` with manual control number, `DDMMAAAA`, `HH.MM.SS a.m./p.m.`, scanned PDF, and next-day deadline. Automatic outbox operation is cancelled only when never sent (`PendingEmission`); if send was attempted (`ReconciliationRequired`), contingency is blocked until query proves no provider document. Other branches have independent local DB/API instances; no shared lock or remote call in checkout.

2. **Provider HTTP timeout after provider issued control number**
   - Worker commits `ReconciliationRequired` + schedules `QueryStatus`; never resends blindly when `Capabilities.RequiresQueryBeforeRetry`.
   - `TheFactoryHkaAdapter`: calls `QueryDocumentByExternalRefAsync(externalRef, fiscalNumber)` (`EstadoDocumento`) first; Found ⇒ `Emitted` without resend; NotFound ⇒ resend same payload/reference; transient query failure ⇒ backoff requery.
   - `CgImprentaAdapter`: if resend returns HTTP `409`, map to `AlreadyExistsRecoverable`; query by `externalRef`/`invoiceNumber`; recover control number/PDF; if found emit `Emitted`; no duplicate invoice number. Persist provider IGTF alongside POS IGTF and flag discrepancy `> 0.01` (`ProviderIgtf*` vs `PosIgtf*`).
   - Procert (`systemReferen`) and Unidigital (`SystemReference`, deferred polling) are documented for on-demand implementation; not in pilot Phase 3.

3. **Provider `200/203` partial rejection (Procert, deferred) or `4xx` payload rejection**
   - Procert adapter must parse `DetalleErrorFacturas` even when HTTP status is 200/203; non-empty errors → `BusinessRejected` with field-level details; never treat 200/203 alone as success.
   - `4xx` validation rejection from any adapter → `BusinessRejected`; outbox dead-letter; admin queue surfaces message/field errors.
   - Sale is already committed and cash-drawer totals derive from `Sales`/`SalePayments`/`CashTransactions` (e.g., `CheckoutCalculationService.cs:155-196`, `SalesService.Finalize.cs:65-93`), never from `FiscalDocuments.Status`; rejected emission cannot change drawer totals. Fix config and explicit requeue (new outbox row, same number/reference) if provider never approved, or process fiscal adjustment; never mutate cash history.

4. **Foreign-currency credit installments (`ReceivablePayment`) and refunds with IGTF**
   - Credit sale invoice is emitted once at sale completion for the full sale; the financed remainder is not a payment leg and carries no IGTF until collected.
   - Each subsequent `ReceivablePayment` collection (`ReceivablePayment.cs:15-50`) is not a new invoice. If fiscal is enabled and the installment tender method has `IgtfTreatment=Subject`, run the same leg-level IGTF calculation (SPE-only, capped by the installment amount, excluding Bs.S/SPE-exempt tenders); persist `IgtfTreatmentSnapshot`, `IgtfRate`, `IgtfBaseUsd/BsS`, `IgtfAmountUsd/BsS` on `ReceivablePayment`; IGTF is collected in addition to principal and does not reduce `Receivable.BalanceUSD`. Reported separately in Libro de Ventas / IGTF report.
   - Refunds via `SalesReturnService` (`RefundPayoutMethodId`, `RefundedUsd/RefundedLocal`, `RefundIsPhysicalCash` at `SalesReturn.cs:77-104`): principal refund never silently includes prior IGTF; IVA reversal goes on `FiscalCreditNote` lines by aliquot; IGTF is payment-level and not part of IVA reversal unless a separate policy flag/scenario explicitly records it (store `IgtfRefundAmount` only when legally applicable). If the refund payout itself uses a subject foreign-currency tender, its own IGTF snapshot is recorded on the payout leg. Never conflate with merchant fee snapshots (`SalePayment.cs:53-81`).

5. **`Formal` / `Ordinario` taxpayer guardrails**
   - `Formal`: no IVA discrimination/charge (effective rate 0%) and document legend `"Contribuyente Formal"`; no IGTF. `Ordinario`: IVA applies normally; no IGTF.
   - Any configuration attempt to enable IGTF for non-SPE is rejected by `FiscalProfileService` and PostgreSQL check constraint; engine defensively yields zero IGTF.

6. **Multi-branch `Libro de Ventas` export**
   - Per-branch endpoint `GET /api/fiscal/books/sales?branchCode=&from=&to=&format=csv|xlsx|json` (Admin/Manager) reads only immutable `FiscalDocuments` + `FiscalDocumentLines` + notes; deterministic artifact tagged with `BranchCode` and `Series`.
   - Schema v1 (`"schemaVersion":"fiscal.sales-book.v1"`), one row per document summary with columns:
     `BranchCode`, `Series`, `DocumentType` (`Invoice|CreditNote|DebitNote`), `DocumentOrigin` (`DigitalProvider|FiscalMachine|ContingencyManual`), `FiscalNumber`, `ExternalReference`, `ControlNumber`, `IssueDate` (`DDMMAAAA`), `IssueTime` (`HH.MM.SS a.m./p.m.`), `IssuedAtUtc`, `ProviderKey`, `Status`, `BuyerName`, `BuyerTaxId`, `BuyerTaxIdType`, `AppliedRate`, `TotalUsd`, `TotalBsS`, `ExemptBaseUsd`, `ExemptBaseBsS`, `TaxableBaseGeneral16Usd/BsS`, `IvaGeneral16Usd/BsS`, `TaxableBaseReduced8Usd/BsS`, `IvaReduced8Usd/BsS`, `TaxableBaseAdditionalUsd/BsS`, `IvaAdditionalUsd/BsS`, `IvaTotalUsd/BsS`, `IgtfBaseUsd/BsS`, `IgtfUsd/BsS`, `OriginalBranchCode`, `OriginalSeries`, `OriginalFiscalNumber`.
   - Notes are separate rows with typed credit/debit semantics, not netted into invoice rows. Machine vs digital vs contingency are separated by `DocumentOrigin` and `ProviderKey`; totals per origin in footer/JSON summary.
   - Deterministic ordering: `BranchCode ASC, IssuedDate ASC, Series ASC, FiscalNumber ASC, DocumentType`. Consolidation at RIF level is pure append/merge of per-branch exports by the company; key `(BranchCode, Series, FiscalNumber, ExternalReference)` is globally unique (`ExternalReference` includes BranchCode + UUID; human number scoped by BranchCode + Series), so two local DBs both starting at `Sale.Id = 1` cannot collide. No cross-store DB joins or central service required. Existing ClosedXML dependency (`Sales.Module.csproj:8`) and export patterns (`ProfitabilityExportService` DI registration at `ServiceCollectionExtensions.cs:89`) are reused.

---

## 5. Phased implementation & verification plan

All phases keep `TaxpayerFiscalProfiles.FiscalEnabled = false` by default and provider selection `None`. Existing test suites must stay green after every phase; they were not executed during this design revision.

### 5.0 Operational gate before enabling `FiscalEnabled = true`

- The `Products` migration seeds `TaxRegime = 'General16'`, `TaxRate = 0.1600`, `PriceIncludesTax = true` on **every existing catalog row** (including items that should be exempt `(E)`), because tax columns were dropped earlier (`20260403202003_RemoveTaxSystem_Inventory.cs:13-19`).
- Therefore `FiscalProfileService` must refuse to set `FiscalEnabled = true` unless the admin has explicitly acknowledged catalog review:
  - `CatalogTaxReviewAcknowledgedAtUtc` and `CatalogTaxReviewAcknowledgedByUserId` non-null on `TaxpayerFiscalProfiles`, set by an explicit admin action (`POST /api/fiscal/profile/acknowledge-catalog-review`) that displays the count/list of products currently defaulted to `General16` and requires confirmation that exempt products are marked `TaxRegime=Exempt`.
  - Enabling fiscal without acknowledgment is rejected with `ProblemDetails`; audit log records the acknowledgment.
  - The release/install runbook repeats this gate before any production enablement.
- Mention this rule in the migration documentation and in the admin UI checklist.

### Phase 1 — Additive foundation (no provider I/O)

**Scope**
- Inventory.Module migration: `Products.TaxRegime`, `TaxRate`, `PriceIncludesTax` (defaults in §3.2).
- Sales.Module migration: additive columns on `PaymentMethods`, `Customers`, `SaleItems`, `SalePayments`, `ReceivablePayments`; new tables `TaxpayerFiscalProfiles`, `BranchFiscalConfigs` (seeded `S01`), `FiscalNumberSequences`, `FiscalDocuments`, `FiscalDocumentLines`, `FiscalEmissionOutbox` (partial unique active index, `RequeueOfOutboxId`), `FiscalProviderCredentials`, `FiscalArchiveEntries` (schema only); PostgreSQL triggers/check constraints in migration SQL, provider-safe model config per §3.0.
- `Core.Fiscal` contracts + `IFiscalTaxEngine`/`FiscalTaxEngine` (Formal 0%-IVA + legend, SPE-only IGTF + `TotalToCollect`, §0.1/§2.2); `IFiscalDocumentProviderFactory`; `NoOpNonFiscalProvider`; `IFiscalSecretStore` + `DataProtectionFiscalSecretStore`; `FiscalProviderRegistry`; `FiscalCheckoutHook` (no-op when disabled; allocates number + inserts doc/lines/outbox + enqueues when enabled); optional hook parameters in `SalesService` constructors; admin API for profile/branch config, credentials (write-only), catalog-review acknowledgment gate; capability/status DTOs only.
- Checkout integration for IGTF/Formal when enabled: `TotalToCollect` target plumbing in `CheckoutCalculationService` (additive omitted-when-null fields), `SalesService.Checkout.Payments.cs`, `SalesService.Checkout.Change.cs`, `Finalize.cs`, `SalesService.Checkout.cs`; no changes execute when disabled.

**Verification (Phase 1)**
- Golden-file unit tests (`CommandCenter.Tests/Unit/Fiscal/`, fixtures `CommandCenter.Tests/Fixtures/Fiscal/`):
  - `FiscalTaxEngineGoldenTests.Calculate_General16_GrossPrice_ExtractsIva_MatchesGoldenJson`
  - `FiscalTaxEngineGoldenTests.Calculate_Exempt_Reduced8_Additional_GroupsAliquots_MatchesGoldenJson`
  - `FiscalTaxEngineGoldenTests.Calculate_PriceExcludesTax_AddsTax_ReconcilesChargedTotal`
  - `FiscalTaxEngineGoldenTests.Calculate_ItemizedDiscounts_AppliedBeforeTax`
  - `FiscalTaxEngineGoldenTests.Calculate_FormalTaxpayer_ForcesZeroIva_AndEmitsContribuyenteFormalLegend`
  - `FiscalTaxEngineGoldenTests.Calculate_FormalOrOrdinarioWithIgtfEnabled_CollectsZeroIgtf`
  - `FiscalTaxEngineGoldenTests.Calculate_Spe_IgtfOnlyOnSubjectLegs_ExcludesBsS_Spe_Overpayment_AndChange`
  - `FiscalTaxEngineGoldenTests.Calculate_Spe_MixedTender_NonSubjectReducesInvoiceFirst_BeforeSubjectIgtf`
  - `FiscalTaxEngineGoldenTests.Calculate_Spe_TotalToCollect_AndChange_NeverReturnsIgtf` (explicit `$100` invoice + `$103` paid ⇒ `$0` change; `$110` paid ⇒ `$7` change)
  - `FiscalTaxEngineGoldenTests.Calculate_RoundingAdjustment_InvoiceOnly_AndEffectiveTotalUsd_MatchCheckoutFormula`
  - `FiscalTaxEngineGoldenTests.AppliedRateSource_NotBcv_ThrowsConfigurationError`
  - `RifValidatorTests.Validate_AcceptsValidCheckDigit_RejectsBadCheckDigit`
  - `FiscalDocumentProviderFactoryTests.DisabledProfile_ResolvesNoOpNonFiscalProvider`
  - `FiscalDocumentProviderFactoryTests.ProviderKeys_ResolveDescriptorMetadata_NoOpCapabilitiesAllFalse`
  - `FiscalDisabledRegressionTests.CompleteSale_WritesNoFiscalRows_AndLegacyTotalsAndJsonUnchanged`
  - `CheckoutFiscalIgtfTests.PreviewAndCompletion_Paid103ForInvoice100PlusIgtf_NoChange`
  - `FiscalProfileServiceTests.EnablingFiscal_WithoutCatalogTaxReviewAck_Rejected`
  - `FiscalProfileServiceTests.EnablingIgtf_NonSpe_Rejected`
  - `DataProtectionFiscalSecretStoreTests.RoundTrip_IsolatedPerProviderAndBranch_NoPlaintextInSystemSetting`
- Multi-branch collision (unit + PostgreSQL):
  - `FiscalSequenceTests.TwoBranchesSameLocalSaleId_ProduceDistinctBranchSeriesNumbersAndExternalRefs`
  - `FiscalSchemaPostgresTests.Migrations_ApplyAdditively_ExistingRowsAndDisabledDefaultsPreserved`
  - `FiscalSchemaPostgresTests.UniqueIndexes_ExternalReference_BranchSeriesNumber_Enforced`
  - `FiscalNumberSequencePostgresTests.TransactionRollback_DoesNotConsumeNumber`
  - `FiscalNumberSequencePostgresTests.ParallelTransactions_SameBranchSeries_AllocateUniqueSequentialNumbers`
  - `FiscalSchemaPostgresTests.Triggers_RejectDeleteAndContentMutation_FiscalDocumentsAndLines`
  - `FiscalSchemaPostgresTests.CheckConstraints_RejectIgtfEnabledForFormalOrOrdinario_AndValidateIssuedTimeRegex` (regex exact `^[0-9]{2}\.[0-9]{2}\.[0-9]{2} (a\.m\.|p\.m\.)$`; rejects `03.45.12` without meridiem, invalid dots/characters)
  - `FiscalOutboxPostgresTests.PartialUniqueIndex_AllowsDeadLetterHistory_AndSingleActiveAttempt`
  - `FiscalOutboxPostgresTests.RequeueBusinessRejected_InsertsNewPendingRow_KeepsDeadLetterHistory`
  - `FiscalSecretPostgresTests.UniqueProviderBranch_AndCiphertextStorage`
  - `SalesDbContextSqliteEnsureCreatedTests.FiscalModel_EnsureCreated_WithoutPostgresOnlySyntax` + `FiscalNumberSequenceSqliteTests.Rollback_DoesNotConsumeNumber` (NoDocker SQLite fallback)
  - plus existing `NoDocker` (`6,698`) and `Postgres` (`171`) lanes unchanged.

### Phase 2 — Fiscal notes, PDF templates & Libro de Ventas

**Scope**
- `FiscalCreditNotes` & `FiscalDebitNotes` tables + PostgreSQL triggers; `IFiscalCreditGuard` integration at `SalesService.CreditReturns.cs` between lines 144 and 146; `IFiscalReturnHook` inside `SalesReturnService.Execution.cs` transaction for **local-branch** returns against fiscally invoiced local sales; schema supports cross-branch columns but workflow/UI/tests are deferred beyond Phase 3.
- `FiscalInvoicePdfGenerator` / `FiscalNotePdfGenerator`: `FACTURA`, `DDMMAAAA`, `HH.MM.SS a.m./p.m.`, `(E)` on exempt lines, `"Contribuyente Formal"` legend when issuer classification is Formal, dual currency per line (USD + Bs.S matching effective Bs.S rules at `SaleReceiptPdfGenerator.cs:62-64` / `PricingCalculator.cs:112-120`), copies carry `"sin derecho a crédito fiscal"`. PDF generated once from frozen canonical JSON and stored/archived; on-demand endpoint streams archived bytes, never regenerates from mutable `Sale` rows (contrast `ReceiptsController.cs:73-79`).
- `FiscalSalesBookExportService` (CSV/XLSX/JSON schema v1, branch/series tagged, machine vs digital separation, notes, exempt totals, aliquot bases, IVA, IGTF) + controller endpoints.
- Web/WPF UI: capability/status-driven display; no provider-name branches; no cross-branch-return UI.

**Verification (Phase 2)**
- PDF golden tests: `FiscalInvoicePdfGoldenTests.Render_ContainsFactura_Ddmmaaaa_HorarioMeridiano_ExemptMarker_DualCurrency`; `...FormalTaxpayer_ContainsContribuyenteFormalLegend_AndNoIvaColumns`; `...Copy_ContainsSinDerechoACreditoFiscal`; `FiscalDocumentPdfTests.HistoricalReprint_UsesArchivedBytes_NotMutableSaleRows`.
- Notes/guard tests: `CreditCancelGuardTests.FiscallyInvoicedSale_CancelThrows_ReceivableRemainsOpen`; `...FiscalDisabledSale_CancelLegacyPathUnchanged`; `FiscalCreditNoteTests.Return_EnqueuesCreditNote_WithOriginalReferenceAndAliquotReversal`.
- Export/consolidation golden tests: `FiscalSalesBookExportGoldenTests.Csv_Xlsx_Json_MatchSchemaV1GoldenFiles`; `...SeparatesFiscalMachine_Digital_Contingency_AndNotes`; `MultiBranchConsolidationTests.TwoBranchExports_SameLocalIdsAndFiscalNumbers_DoNotCollide_TotalsReconcile`; `...DeterministicOrderAndIdempotentReexport`.
- PostgreSQL integration: `FiscalNotesPostgresTests.AppendOnlyAndFkRestrict`; `FiscalCreditGuardPostgresTests.CancelRacesWithFiscalCheckout_UnderAdvisoryLock`; `FiscalSalesBookPostgresTests.DateBranchSeriesRange_IndexedAndCorrect`.
- Legacy gates remain green; web tests if UI changes (`npm --prefix Web.Frontend test`).

### Phase 3 — One pilot adapter (CG **or** HKA/421) + contingency + worker + 10-year archive

**Scope (aligned with 1 client / 1 branch)**
- Implement **exactly one** initial HTTP adapter chosen by the pilot contract: `CgImprentaAdapter` OR `TheFactoryHkaAdapter` (the HKA adapter covers `Imprenta421` via descriptor metadata if the pilot contracts 421). Do **not** implement both unless the pilot actually contracts both.
- `ContingencyManualProvider` + contingency PDF upload UI/queue.
- `FiscalEmissionOutboxWorker` (durable lease/reclaim/backoff/dead-letter/requeue, new row on requeue, same `ExternalReference` + `FiscalNumber`), `FileSystemFiscalArchiveStore` (write-once, SHA-256, 10 years).
- **Explicitly out of Phase 3:** `ProcertSigeceAdapter`, `UnidigitalAdapter`, the non-contracted HKA/CG adapter, cross-branch return UI/workflow/tests (schema remains).

**Verification (Phase 3)**
- Provider HTTP mock tests for the **contracted adapter only** (custom `HttpMessageHandler`; no live provider network):
  - If pilot = CG:
    - `CgImprentaAdapterTests.Emit_Http409_MapsToAlreadyExistsRecoverable_ThenQueryRecoversControlNumberAndPdf`
    - `CgImprentaAdapterTests.Auth_JwtOneHour_RefreshesOnExpiryOr401`
    - `CgImprentaAdapterTests.ServerIgtf_PersistsPosAndProvider_FlagsOnlyDiscrepancyGreaterThan001`
  - If pilot = HKA/421:
    - `TheFactoryHkaAdapterTests.Timeout_QueriesEstadoDocumentoBeforeAnyResend_FoundNoSecondEmit`
    - `TheFactoryHkaAdapterTests.Timeout_QueryNotFound_ResendsSameExternalReferenceAndFiscalNumber`
    - `TheFactoryHkaAdapterTests.Imprenta421Descriptor_UsesSharedStackWithConfiguredSeriesMetadata` (only if pilot contracts 421)
- Worker/archive/contingency tests:
  - `FiscalEmissionOutboxWorkerTests.Crash_StaleLeaseReclaimed_ReusesExactExternalReferenceAndNumber`
  - `FiscalEmissionOutboxWorkerTests.TransientFailure_Backoff_ThenDeadLetter_NoCashTotalsMutation`
  - `FiscalEmissionOutboxWorkerTests.OfflineLocalCommit_EmitsAfterProviderReturns`
  - `FiscalEmissionOutboxWorkerTests.BusinessRejected_AdminRequeueCreatesNewOutboxRow_SameReferenceAndFiscalNumber`
  - `FiscalArchiveStoreTests.WriteOnce_FilesAndDbRows_RejectMutationAndDelete_ChecksumVerifies`
  - `FiscalArchiveStoreTests.RetentionBeyond7DayOutboxPurgeAnd90DayBackupRetention`
  - `ContingencyManualProviderTests.ValidatesDdmmaaaaAndMeridiemTime_PersistsScanAndNextDayDeadline`
  - `FiscalContingencyQueueTests.ContingencyPendingUpload_To_ContingencyReported_AndBlocksLaterAutoEmit`
- PostgreSQL integration:
  - `FiscalOutboxPostgresTests.ForUpdateSkipLocked_TwoWorkersClaimSingleRow`
  - `FiscalOutboxPostgresTests.OutboxRows_NotTouchedByOutboxProcessorPurge`
  - `FiscalOutboxPostgresTests.ReconciliationRequired_QueryFlow_FoundNotFoundTransient`
  - `FiscalArchivePostgresTests.FiscalDocumentDelete_BlockedByRestrictAndTriggers`
  - `FiscalSchemaPostgresTests.MigrationPendingModelChanges_NoDrift`
- Final gates (when implementation runs): `dotnet build CommandCenter.slnx -c Release` (0 errors/0 warnings), `pwsh scripts/Run-DotNetTestsBatched.ps1 -Configuration Release -Lane NoDocker -MaxBatchSize 1000`, `-Lane Postgres` (if applicable), and `npm --prefix Web.Frontend test` when UI changes. None executed in this design revision.

### On-demand backlog (explicitly deferred beyond Phase 3)

Not required for the 1-client / 1-branch pilot; implement only when a client solicits them:

- `ProcertSigeceAdapter` + tests: `ProcertSigeceAdapterTests.Http200Or203WithDetalleErrorFacturas_MapsToBusinessRejected_WithFieldErrors`; `ProcertSigeceAdapterTests.SystemReferenReplay_ApprovedWithoutDuplicate`.
- `UnidigitalAdapter` + deferred polling tests: `UnidigitalAdapterTests.Emit_ReturnsPendingAsync_ThenPollApprovesControlNumber`; `UnidigitalAdapterTests.Login_Sha512_JwtEightHours_AndSystemReferenceUniqueness`.
- Cross-branch credit note resolution (UI + provider query + manual copy) and tests: `CrossBranchReturnTests.MetadataResolvedViaQuerySnapshot_AndManualCopy`; `FiscalCreditNoteTests.CrossBranchReturn_RequiresOriginalReferenceSnapshots`.

---

## 6. Change log against the initial RFC (approval checklist)

1. **IGTF vs. vuelto (critical):** added §0.1 and updated §1.4, §2.2.8/9, §2.2 contract outputs, §4.2. Checkout preview/completion/change/rounding now target `TotalToCollect = TotalFactura + IgtfTotal` only when `FiscalEnabled && Classification == Spe && IgtfEnabled`; IGTF is computed on invoice-applied eligible base, excludes overpayment/change, never tax-on-tax; disabled behavior and JSON shape remain unchanged.
2. **Formal taxpayer + SPE IGTF invariant:** added Formal 0%-IVA rule + `"Contribuyente Formal"` legend in the tax engine/PDF; IGTF requires `Classification == SPE && IgtfEnabled`; PostgreSQL CHECK `CK_TaxpayerFiscalProfiles_IgtfRequiresSpe`; service + engine defensive guards; tests added.
3. **SQLite NoDocker compatibility:** added §3.0 requiring provider guards (`IsNpgsql()` / `Sqlite` exclusion per `SalesDbContext.cs:604,618,694,792`) for regex CHECKs, `jsonb`, `xmin`, sequences, triggers (migration-only PG SQL), and SQLite fallback for `FiscalNumberSequences` mirroring `InvoiceNumberGenerator.cs:18-29`; SQLite `EnsureCreated` smoke tests added.
4. **Outbox requeue vs. unique index:** replaced the total unique index with partial unique `UX_FiscalEmissionOutbox_Active ... WHERE "Status" IN ('Pending','Leased')`; requeue inserts a new outbox row linked by `RequeueOfOutboxId` and retains `DeadLetter` history; tests added.
5. **Pilot scope alignment:** full schema retained (`TaxpayerFiscalProfiles`, `BranchFiscalConfigs` seeded `S01`, branch/series scoping); Phase 3 limited to one pilot-chosen adapter (CG or HKA/421) + `ContingencyManualProvider` + worker + archive; Procert/Unidigital/cross-branch UI/tests moved to explicit on-demand backlog. Added §0.2.
6. **Minor fix:** `IssuedTime`/`ManualIssueTime` regex complete and escaped: `^[0-9]{2}\.[0-9]{2}\.[0-9]{2} (a\.m\.|p\.m\.)$`.
7. **Operational gate:** added catalog exempt-products review acknowledgment (`CatalogTaxReviewAcknowledgedAtUtc/ByUserId`) required before enabling `FiscalEnabled = true`, because the migration seeds `General16` on the historical catalog; documented in §3.1, §3.2, §5.0 and Phase 1/2/3 verification.

---

### Explicit non-changes & open verification items
- This file is a design specification; no source code, migration, or test was changed.
- `Sale.InvoiceNumber`, `factura_number_seq`, `NonFiscalSaleReceipt`, legacy pricing/checkout math, and cash-drawer formulas remain behaviorally untouched when `FiscalEnabled = false`.
- Provider capability flags marked `*` in §2.3 must be verified against the contracted provider's sandbox/documentation before enabling; legal/tax constants and the `Formal`/`SPE` wording should be confirmed by the company's tax advisor before production fiscal emission.

---

## 7. Notas operativas pre-Fase 1 (micro-detalles anotados antes de arrancar)

Estas notas no reescriben el diseño; fijan tres tropiezos concretos al cablear Fase 1 (enero–marzo 2027).

### 7.1 Casing `Spe` vs. `SPE` en EF Core

- En §2.1 el enum C# es `TaxpayerClassification.Spe`. En el repositorio, `HasConversion<string>()` persiste el **nombre del miembro enum** (`SalesDbContext.cs:355`: `RoundingRuleCashBs.HasConversion<string>()`). Si `TaxpayerClassification` se mapea igual, EF escribirá `"Spe"`; un `CHECK` con `'SPE'` rechazaría la fila en PostgreSQL.
- **Decisión:** estandarizar el valor persistido y el `CHECK` en `'Spe'` (ya corregido en §3.1: `CHECK IN ('Formal','Ordinario','Spe')` y `CK_TaxpayerFiscalProfiles_IgtfRequiresSpe ... <> 'Spe'`). El texto legal/visible en PDF/UI sigue mostrando `SPE`/`Sujeto Pasivo Especial`.
- Si por requisito externo se necesitara persistir literal `"SPE"`, definir un `ValueConverter<TaxpayerClassification, string>` explícito (`Spe => "SPE"`) en `OnModelCreating` en lugar de depender de `HasConversion<string>()`; nunca mezclar ambos criterios.

### 7.2 `DEFAULT now()` en `FiscalEmissionOutbox.NextAttemptUtc`

- `now()` es sintaxis PostgreSQL; SQLite (`EnsureCreated()` en NoDocker, `TestDatabaseFactory.cs:82-136`) no la reconoce y rompería el modelo. La regla §3.0 aplica también a defaults de columna, no solo a tipos y constraints.
- **Decisión:** eliminar `DEFAULT now()` de `NextAttemptUtc` en §3.3 y asignar `DateTime.UtcNow` desde C# al insertar la fila de outbox (mismo patrón que `Core/Entities/OutboxMessage.cs:14,19` y `SalesService.Finalize.cs:175-176`). Si se desea default en base de datos, aplicarlo solo tras `IsNpgsql()`/`ProviderName != Sqlite` o usar `CURRENT_TIMESTAMP` (portable). El `now()` del `UPDATE ... RETURNING` de `FiscalNumberSequences` (§3.1) es SQL crudo ejecutado únicamente en la rama `IsNpgsql()` y es correcto.

### 7.3 Contabilización del IGTF en `DailyClosureService` y `ProfitabilityService`

- Escenario SPE: venta de `$100` cobrada con `$103` (`$100` factura + `$3` IGTF). La gaveta recibe `$103` (el esperado por método de pago debe reflejarlo), pero los `$3` son **pasivo fiscal**, no ingreso ni sobrante de caja. El ingreso de la venta es `Sale.TotalUSD`/`Sale.TotalBsS` (`$100`), con IGTF fuera de la base de IVA/ingreso.
- **`DailyClosureService`:** hoy arma el esperado por método sumando `SalePayments.AmountBsS`/`Amount` (`DailyClosureService.cs:149-195`) y el ledger (`:331-377`), y compara declarado vs. esperado (`:1537-1551`). Al cablear Fase 1, el snapshot de IGTF por pago (`SalePayments.IgtfAmount*`) debe mantenerse separado del principal: el esperado físico de caja incluye el cobro total por método (para que `$103` declarados no generen diferencia), pero el reporte de cierre debe mostrar `IgtfTotalUsd/BsS` como línea de pasivo fiscal separada y calcular ingreso/sobrante sobre `Sale.Total*`, no sobre pagos totales. No usar `sum(SalePayments) - sum(Sale.Total*)` como "sobrante".
- **`ProfitabilityService`:** debe seguir leyendo ingreso neto desde `Sale.TotalUSD/TotalBsS`/`SaleItem` (`ProfitabilityService.Accrued.cs:195-228`, `ProfitabilityService.Breakdown.cs:218-250`) y costos/fees sin incluir IGTF (`ProfitabilityService.Accrued.cs:579-611` lee pagos solo para fees/comisiones; no sumar IGTF como revenue ni como fee). Exponer `IgtfTotal` en un campo/línea separada del reporte para conciliar caja contra pasivo sin contaminar revenue/margen.
- **Pruebas Fase 1 sugeridas:** `DailyClosureFiscalTests.Close_SpeSale100PlusIgtf3_ExpectedCashMatchesDrawer103_ReportsIgtfLiabilitySeparately_NoFalseOverage` y `ProfitabilityFiscalTests.AccruedRevenue_UsesSaleTotalUsd100_ReportsIgtf3Separately`. Con `FiscalEnabled=false`, ambos servicios mantienen exactamente su comportamiento actual.
