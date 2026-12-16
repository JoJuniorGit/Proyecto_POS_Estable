using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.DTOs.Profitability;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Receipts;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Fase 2 (Devoluciones, Cambios y Notas de Crédito): pruebas unitarias de valoración histórica
/// inmutable, Kardex asiento doble de merma con costo histórico, custodia, CLIENTE GENERAL, plazo
/// ReturnWindowDays, notas obligatorias, comprobantes DEV-XXXXX, Rentabilidad y Cierre Diario.
/// </summary>
public sealed class SalesReturnUnitTests
{
    private const decimal Rate = 50m;
    private const int BsCashMethodId = 2;

    private sealed class ReturnHarness : IDisposable
    {
        private readonly SqliteConnection _salesConnection;
        public SalesDbContext SalesDb { get; }
        public InventoryDbContext InventoryDb { get; }
        public InventoryService InventoryService { get; }
        public StockKardexService KardexService { get; }
        public CashDrawerService Drawer { get; }
        public CustomerCreditService CreditService { get; }
        public SalesReturnService ReturnService { get; }
        public ProfitabilityService ProfitabilityService { get; }
        public DailyClosureService DailyClosureService { get; }
        public Mock<ISystemSettingsService> Settings { get; } = new();
        public Mock<IMonetaryProfileService> MonetaryProfile { get; } = new();
        private readonly Dictionary<string, string?> _settingsStore = new();

        public ReturnHarness(int returnWindowDays = 0, bool dualMode = true, bool useInMemorySales = false, ITimeZoneProvider? timeZoneProvider = null)
        {
            if (useInMemorySales)
            {
                SalesDb = TestDatabaseFactory.CreateSalesDbContext("sales_" + Guid.NewGuid().ToString("N"));
                SalesDb.Database.EnsureCreated();
                _salesConnection = new SqliteConnection("Data Source=:memory:");
            }
            else
            {
                (SalesDb, _salesConnection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
            }
            InventoryDb = TestDatabaseFactory.CreateInventoryDbContext("inv_" + Guid.NewGuid().ToString("N"));

            _settingsStore[SettingKeys.Returns.ReturnWindowDays] = returnWindowDays.ToString();
            _settingsStore[SettingKeys.CustomerCredit.AdvanceExpirationDays] = "0";
            _settingsStore[SettingKeys.AllowNegativeStock] = "False";
            _settingsStore["CompanyLegalName"] = "FARMACIA PRUEBA CA";

            Settings.Setup(s => s.GetSettingAsync(It.IsAny<string>()))
                .ReturnsAsync((string k) => _settingsStore.GetValueOrDefault(k));
            Settings.Setup(s => s.GetSettingsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IReadOnlyCollection<string> keys, CancellationToken _) =>
                    keys.Distinct().ToDictionary(k => k, k => _settingsStore.GetValueOrDefault(k)));
            Settings.Setup(s => s.SetSettingAsync(It.IsAny<string>(), It.IsAny<string>()))
                .Callback<string, string>((k, v) => _settingsStore[k] = v)
                .Returns(Task.CompletedTask);

            MonetaryProfile.Setup(m => m.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
                dualMode
                    ? new MonetaryProfileDto { Mode = MonetaryMode.Dual, PrimaryCurrencyCode = "USD", PrimaryCurrencySymbol = "$", SecondaryCurrencyCode = "VES", SecondaryCurrencySymbol = "Bs.S" }
                    : new MonetaryProfileDto { Mode = MonetaryMode.Single, PrimaryCurrencyCode = "VES", PrimaryCurrencySymbol = "Bs.S" });

            var today = TimeZoneHelper.GetVenezuelaDate();
            InventoryDb.ExchangeRateHistory.Add(new ExchangeRateHistory { Date = today, Rate = Rate, UpdatedAt = DateTime.UtcNow });
            InventoryDb.SaveChanges();

            InventoryService = new InventoryService(
                InventoryDb,
                cache: new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));
            KardexService = new StockKardexService(InventoryDb, Settings.Object);
            Drawer = new CashDrawerService(SalesDb, MonetaryProfile.Object);
            CreditService = new CustomerCreditService(SalesDb, Drawer, InventoryService, Settings.Object, MonetaryProfile.Object);

            var rateProvider = new Mock<ITodayExchangeRateProvider>();
            rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);

            ReturnService = new SalesReturnService(
                SalesDb,
                InventoryService,
                Drawer,
                CreditService,
                Settings.Object,
                MonetaryProfile.Object,
                todayRateProvider: rateProvider.Object,
                timeZoneProvider: timeZoneProvider);

            var tzProvider = new Core.Services.TimeZoneProvider(Settings.Object);
            ProfitabilityService = new ProfitabilityService(SalesDb, tzProvider, MonetaryProfile.Object, InventoryService);
            DailyClosureService = new DailyClosureService(
                SalesDb,
                rateProvider.Object,
                Drawer,
                Settings.Object,
                MonetaryProfile.Object);
        }

        public async Task<(Product Prod, Customer RegisteredCust, User AdminUser)> SeedCatalogAndCustomerAsync(
            decimal stock = 10m,
            decimal costUsd = 6m,
            decimal priceUsd = 10m)
        {
            var prod = new Product
            {
                SKU = "SKU-" + Guid.NewGuid().ToString("N")[..5],
                Name = "Producto Unit Test",
                CostPriceUSD = costUsd,
                PriceUSD = priceUsd,
                PriceRetailUSD = priceUsd,
                PriceBsS = priceUsd * Rate,
                StockQuantity = stock,
                IsActive = true
            };
            InventoryDb.Products.Add(prod);
            await InventoryDb.SaveChangesAsync();

            var customer = new Customer
            {
                CedulaOrRif = "V-" + Random.Shared.Next(10000000, 99999999),
                Name = "Carlos Cliente",
                Phone = "04141112233",
                IsDefault = false,
                IsActive = true,
                IsCreditEnabled = true,
                CreditLimitUSD = 500m
            };
            var admin = new User
            {
                Name = "Admin Unit",
                FullName = "Admin Unit",
                Cedula = "ADM-" + Random.Shared.Next(1000, 9999),
                PasswordHash = "x",
                Role = UserRole.Admin
            };
            SalesDb.Customers.Add(customer);
            SalesDb.Users.Add(admin);
            await SalesDb.SaveChangesAsync();
            return (prod, customer, admin);
        }

        public async Task<Product> SeedFractionalProductAsync(
            UnitOfMeasureType unitOfMeasure = UnitOfMeasureType.Kg,
            decimal stock = 10m,
            decimal costUsd = 6m,
            decimal priceUsd = 10m)
        {
            int nextProductId = await InventoryDb.Products.AnyAsync()
                ? await InventoryDb.Products.MaxAsync(p => p.Id) + 1
                : 1;
            var prod = new ProductBuilder()
                .WithId(nextProductId)
                .WithSku("FRAC-" + Guid.NewGuid().ToString("N")[..5])
                .WithName("Producto por peso")
                .WithStock(stock)
                .WithCostAndMargin(costUsd, 30m)
                .WithManualRetailPrice(priceUsd)
                .AsFractional(unitOfMeasure)
                .Build();
            prod.PriceBsS = prod.PriceUSD * Rate;
            InventoryDb.Products.Add(prod);
            await InventoryDb.SaveChangesAsync();
            return prod;
        }

        public async Task<Sale> SeedCompletedSaleAsync(
            Customer customer,
            User actor,
            Product product,
            decimal qty = 3m,
            decimal deliveredQty = 3m,
            bool isCustody = false,
            DateTime? saleDateUtc = null)
        {
            decimal unitPrice = product.PriceUSD;
            decimal unitBsS = PricingCalculator.ToBsS(unitPrice, Rate);
            decimal subUsd = qty * unitPrice;
            decimal subBsS = qty * unitBsS;
            var sale = new Sale
            {
                InvoiceNumber = await SalesDb.Sales.CountAsync() + 100,
                CustomerId = customer.Id,
                CustomerName = customer.Name,
                CustomerCedula = customer.CedulaOrRif,
                CashierId = actor.Id,
                Date = saleDateUtc ?? DateTime.UtcNow,
                Status = SaleStatus.Completed,
                SaleType = SaleType.Merchandise,
                DeliveryStatus = isCustody
                    ? (deliveredQty == 0m ? SaleDeliveryStatus.PendingPickup : SaleDeliveryStatus.PartiallyDelivered)
                    : SaleDeliveryStatus.Delivered,
                AppliedRate = Rate,
                Subtotal = subUsd,
                TotalUSD = subUsd,
                SubtotalBsS = subBsS,
                TotalBsS = subBsS,
                FinalPaidAmountBsS = subBsS,
                Items =
                {
                    new SaleItem
                    {
                        ProductId = product.Id,
                        ProductName = product.Name,
                        Quantity = qty,
                        DeliveredQuantity = deliveredQty,
                        UnitPrice = unitPrice,
                        UnitPriceBsS = unitBsS,
                        Subtotal = subUsd,
                        SubtotalBsS = subBsS,
                        UnitCostUSD = product.CostPriceUSD,
                        UnitCostLocal = product.CostPriceUSD * Rate
                    }
                },
                Payments =
                {
                    new SalePayment
                    {
                        PaymentMethodId = BsCashMethodId,
                        Amount = subUsd,
                        AmountBsS = subBsS,
                        ExchangeRate = Rate,
                        CurrencyCode = "Bs.S",
                        CreatedAt = saleDateUtc ?? DateTime.UtcNow
                    }
                }
            };
            SalesDb.Sales.Add(sale);
            await SalesDb.SaveChangesAsync();
            return sale;
        }

        public void Dispose()
        {
            SalesDb.Dispose();
            InventoryDb.Dispose();
            _salesConnection.Dispose();
        }
    }

    [Fact]
    public async Task ExecuteReturn_PureCustody_RestoresPendingUnitsToSellableStock()
    {
        using var h = new ReturnHarness();
        // Stock post-venta: 10 iniciales - 3 unidades vendidas en custodia = 7.
        var (prod, cust, admin) = await h.SeedCatalogAndCustomerAsync(stock: 7m, costUsd: 6m, priceUsd: 10m);
        var sale = await h.SeedCompletedSaleAsync(cust, admin, prod, qty: 3m, deliveredQty: 0m, isCustody: true);

        var res = await h.ReturnService.ExecuteReturnAsync(sale.Id, new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
            Items =
            {
                new SalesReturnLineRequest
                {
                    OriginalOrderItemId = sale.Items.Single().Id,
                    CustodyReleasedQty = 3m
                }
            }
        }, admin.Id, admin.Id);

        var line = Assert.Single(res.Items);
        Assert.Equal(0m, line.GoodConditionQty);
        Assert.Equal(0m, line.DamagedMermaQty);
        Assert.Equal(3m, line.CustodyReleasedQty);
        Assert.Equal(1500m, res.TotalReturnedBsS);

        var updatedProd = await h.InventoryDb.Products.AsNoTracking().SingleAsync(p => p.Id == prod.Id);
        Assert.Equal(10m, updatedProd.StockQuantity);

        var custodyMovement = await h.InventoryDb.StockMovements.AsNoTracking()
            .SingleAsync(m => m.SaleId == sale.Id && m.Reason.Contains("Custodia"));
        Assert.Equal(3m, custodyMovement.QuantityChange);
        Assert.Equal(10m, custodyMovement.NewStockLevel);
        Assert.Equal(3m, (await h.SalesDb.SaleItems.AsNoTracking().SingleAsync(i => i.Id == sale.Items.Single().Id)).ReturnedFromCustodyQuantity);
    }

    [Fact]
    public async Task ExecuteReturn_MixedDeliveredAndCustody_ConsolidatesOneLineAndRestoresSellableStock()
    {
        using var h = new ReturnHarness();
        // Stock post-venta: 10 iniciales - 5 unidades vendidas = 5. Reingresan 1 buena + 2 de
        // custodia; la dañada netea 0 por asiento doble (+1 / -1) => 8.
        var (prod, cust, admin) = await h.SeedCatalogAndCustomerAsync(stock: 5m, costUsd: 6m, priceUsd: 10m);
        var sale = await h.SeedCompletedSaleAsync(cust, admin, prod, qty: 5m, deliveredQty: 2m, isCustody: true);

        var res = await h.ReturnService.ExecuteReturnAsync(sale.Id, new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            ReasonCategory = SalesReturnReasonCategory.DefectiveOrDamaged,
            Notes = "Mixta: 1 buena, 1 merma y 2 de custodia",
            Items =
            {
                new SalesReturnLineRequest
                {
                    OriginalOrderItemId = sale.Items.Single().Id,
                    GoodConditionQty = 1m,
                    DamagedMermaQty = 1m,
                    CustodyReleasedQty = 2m
                }
            }
        }, admin.Id, admin.Id);

        var line = Assert.Single(res.Items);
        Assert.Equal(1m, line.GoodConditionQty);
        Assert.Equal(1m, line.DamagedMermaQty);
        Assert.Equal(2m, line.CustodyReleasedQty);
        Assert.Equal(4m, line.TotalReturnedQty);

        var updatedProd = await h.InventoryDb.Products.AsNoTracking().SingleAsync(p => p.Id == prod.Id);
        Assert.Equal(8m, updatedProd.StockQuantity);
        var trackedItem = await h.SalesDb.SaleItems.AsNoTracking().SingleAsync(i => i.Id == sale.Items.Single().Id);
        Assert.Equal(2m, trackedItem.ReturnedFromCustodyQuantity);

        var movements = await h.InventoryDb.StockMovements.AsNoTracking()
            .Where(m => m.SaleId == sale.Id)
            .ToListAsync();
        var custodyMovement = Assert.Single(movements, m => m.Reason.Contains("Custodia"));
        Assert.Equal(2m, custodyMovement.QuantityChange);
        Assert.Equal(8m, custodyMovement.NewStockLevel);
    }

    [Fact]
    public async Task ExecuteReturn_MermaOnPureCustody_IsRejected()
    {
        using var h = new ReturnHarness();
        var (prod, cust, admin) = await h.SeedCatalogAndCustomerAsync(stock: 10m, costUsd: 6m, priceUsd: 10m);
        var sale = await h.SeedCompletedSaleAsync(cust, admin, prod, qty: 3m, deliveredQty: 0m, isCustody: true);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(sale.Id, new CreateSalesReturnRequest
            {
                ResolutionType = SalesReturnResolutionType.StoreCredit,
                ReasonCategory = SalesReturnReasonCategory.DefectiveOrDamaged,
                Notes = "Intento de merma sobre custodia",
                Items =
                {
                    new SalesReturnLineRequest
                    {
                        OriginalOrderItemId = sale.Items.Single().Id,
                        DamagedMermaQty = 1m
                    }
                }
            }, admin.Id, admin.Id));

        Assert.Contains("No aplica merma a mercancía en custodia", ex.Message);
        var updatedProd = await h.InventoryDb.Products.AsNoTracking().SingleAsync(p => p.Id == prod.Id);
        Assert.Equal(10m, updatedProd.StockQuantity);
    }

    [Fact]
    public async Task ExecuteReturn_CustodyOverPending_IsRejected()
    {
        using var h = new ReturnHarness();
        var (prod, cust, admin) = await h.SeedCatalogAndCustomerAsync(stock: 10m, costUsd: 6m, priceUsd: 10m);
        var sale = await h.SeedCompletedSaleAsync(cust, admin, prod, qty: 3m, deliveredQty: 0m, isCustody: true);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(sale.Id, new CreateSalesReturnRequest
            {
                ResolutionType = SalesReturnResolutionType.StoreCredit,
                ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
                Items =
                {
                    new SalesReturnLineRequest
                    {
                        OriginalOrderItemId = sale.Items.Single().Id,
                        CustodyReleasedQty = 4m
                    }
                }
            }, admin.Id, admin.Id));

        Assert.Contains("supera lo pendiente en custodia", ex.Message);
    }

    [Fact]
    public async Task ExecuteReturn_SplitGoodAndDamagedMerma_RecordsLinkedDoubleEntryAtHistoricalCost_AndFeedsKardexLosses()
    {
        using var h = new ReturnHarness();
        var (prod, cust, admin) = await h.SeedCatalogAndCustomerAsync(stock: 10m, costUsd: 6m, priceUsd: 10m);
        var sale = await h.SeedCompletedSaleAsync(cust, admin, prod, qty: 3m, deliveredQty: 3m);

        // Cambiar precio y costo del catálogo DESPUÉS de la venta.
        prod.CostPriceUSD = 9m;
        prod.PriceUSD = 18m;
        prod.PriceBsS = 18m * Rate;
        await h.InventoryDb.SaveChangesAsync();

        int itemId = sale.Items.Single().Id;
        var res = await h.ReturnService.ExecuteReturnAsync(sale.Id, new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            ReasonCategory = SalesReturnReasonCategory.DefectiveOrDamaged,
            Notes = "2 buenas y 1 rota",
            Items =
            {
                new SalesReturnLineRequest
                {
                    OriginalOrderItemId = itemId,
                    GoodConditionQty = 2m,
                    DamagedMermaQty = 1m
                }
            }
        }, admin.Id, admin.Id);

        Assert.Equal("DEV-00001", res.ReturnNumber);
        // Precio histórico ($10 -> 500 Bs.S c/u = 1500 Bs.S), NO el precio nuevo (18 * 50 * 3 = 2700 Bs.S).
        Assert.Equal(1500m, res.TotalReturnedBsS);
        Assert.Equal(1500m, res.CreditNoteGeneratedBsS);

        // Stock vendible = 10 + 2 = 12 (la dañada netea 0 por asiento doble +1 / -1).
        var updatedProd = await h.InventoryDb.Products.AsNoTracking().SingleAsync(p => p.Id == prod.Id);
        Assert.Equal(12m, updatedProd.StockQuantity);

        var movements = await h.InventoryDb.StockMovements.AsNoTracking()
            .Where(m => m.SalesReturnId == res.Id)
            .OrderBy(m => m.Id)
            .ToListAsync();
        Assert.Equal(3, movements.Count); // +2 buen estado, +1 entrada merma, -1 salida merma
        Assert.Equal(1, movements.Count(m => m.ReasonCode == StockMovementReason.Damage && m.QuantityChange == -1m));

        // Kardex KPI MERMAS / SALIDAS suma 1 unidad al costo histórico ($6), no al actual ($9).
        var kardexSummary = await h.KardexService.GetSummaryAsync(new StockKardexFilterDto());
        Assert.Equal(6.00m, kardexSummary.LossesValueUsd);

        // Rentabilidad: netSales = $30 - $30 = $0; COGS recupera 2*6=12 quedando 1*6=6 absorbido -> GrossProfit = -$6.
        var summary = await h.ProfitabilityService.GetSummaryAsync(new ProfitabilityFilterDto { Preset = ProfitabilityPeriodPreset.Today });
        Assert.Equal(0m, summary.Accrued.NetSales);
        Assert.Equal(6.00m, summary.Accrued.Cogs);
        Assert.Equal(-6.00m, summary.Accrued.GrossProfit);
    }

    [Fact]
    public async Task ExecuteReturn_EnforcesReturnWindow_And_MandatoryNotesForMermaOrOther()
    {
        using var h = new ReturnHarness(returnWindowDays: 3);
        var (prod, cust, admin) = await h.SeedCatalogAndCustomerAsync();
        var oldSale = await h.SeedCompletedSaleAsync(cust, admin, prod, qty: 2m, saleDateUtc: DateTime.UtcNow.AddDays(-5));

        var returnable = await h.ReturnService.GetReturnableSaleAsync(oldSale.Id);
        Assert.False(returnable.IsEligible);
        Assert.False(returnable.IsWithinReturnWindow);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            h.ReturnService.ExecuteReturnAsync(oldSale.Id, new CreateSalesReturnRequest
            {
                ResolutionType = SalesReturnResolutionType.StoreCredit,
                ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
                Items = { new SalesReturnLineRequest { OriginalOrderItemId = oldSale.Items.Single().Id, GoodConditionQty = 1m } }
            }, admin.Id, admin.Id));

        var recentSale = await h.SeedCompletedSaleAsync(cust, admin, prod, qty: 2m);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(recentSale.Id, new CreateSalesReturnRequest
            {
                ResolutionType = SalesReturnResolutionType.StoreCredit,
                ReasonCategory = SalesReturnReasonCategory.Other,
                Notes = "   ",
                Items = { new SalesReturnLineRequest { OriginalOrderItemId = recentSale.Items.Single().Id, GoodConditionQty = 1m } }
            }, admin.Id, admin.Id));
    }

    [Fact]
    public async Task ExecuteReturn_ReceiptPdf_And_DailyClosure_IncludeDevVoucherAndCreditNoteLineWithoutDrawerOutflow()
    {
        using var h = new ReturnHarness(useInMemorySales: true);
        var (prod, cust, admin) = await h.SeedCatalogAndCustomerAsync(stock: 5m, costUsd: 5m, priceUsd: 12m);
        var sale = await h.SeedCompletedSaleAsync(cust, admin, prod, qty: 2m, deliveredQty: 2m);

        var res = await h.ReturnService.ExecuteReturnAsync(sale.Id, new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = sale.Items.Single().Id, GoodConditionQty = 1m } }
        }, admin.Id, admin.Id);

        var ticket = await h.ReturnService.GetReturnTicketDataAsync(res.Id);
        Assert.NotNull(ticket);
        Assert.Equal("DEV-00001", ticket!.ReturnNumber);
        Assert.Equal(600m, ticket.CreditNoteGeneratedBsS);

        byte[] pdfBytes = SalesReturnReceiptPdfGenerator.BuildPdf(ticket, MoneyDisplayFormat.Venezuelan);
        string pdfText = Encoding.ASCII.GetString(pdfBytes);
        Assert.StartsWith("%PDF-1.4", pdfText, StringComparison.Ordinal);
        Assert.Contains("DEV-00001", pdfText, StringComparison.Ordinal);

        // Cero egresos físicos en CashTransactions por la devolución.
        Assert.Empty(await h.SalesDb.CashTransactions.AsNoTracking().Where(t => t.Type == CashTransactionType.Expense).ToListAsync());

        // Cierre Diario incluye la nota de crédito informativa.
        await h.Drawer.OpenSessionAsync(0m, Rate);
        var closure = await h.DailyClosureService.CreateClosureFromCommandAsync(
            new CreateClosureCommand(
                DateTime.UtcNow,
                admin.Id.ToString(),
                null,
                new[] { new DeclaredPaymentAmount(BsCashMethodId, sale.TotalBsS) },
                0m),
            CancellationToken.None);
        var loaded = await h.DailyClosureService.GetClosureAsync(closure.ClosureId);
        Assert.NotNull(loaded?.CustomerCreditSummary);
        Assert.Equal(600.00m, loaded!.CustomerCreditSummary!.ReturnCreditNotesLocal);
        string thermal = DailyClosureService.GenerateReceiptContent(loaded);
        Assert.Contains("Notas de Crédito Emitidas por Devolución", thermal, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteReturn_EffectiveResolutionChangedByConcurrentCxcPayment_IsRejectedBeforeMutation()
    {
        using var h = new ReturnHarness();
        var (prod, cust, admin) = await h.SeedCatalogAndCustomerAsync(stock: 10m, costUsd: 6m, priceUsd: 10m);
        var sale = await h.SeedCompletedSaleAsync(cust, admin, prod, qty: 3m, deliveredQty: 3m);
        int itemId = sale.Items.Single().Id;

        var request = new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            ReasonCategory = SalesReturnReasonCategory.DefectiveOrDamaged,
            Notes = "Devolucion aprobada antes del pago CxC",
            Items =
            {
                new SalesReturnLineRequest
                {
                    OriginalOrderItemId = itemId,
                    GoodConditionQty = 1m
                }
            }
        };

        // Lote 10 (S2): la resolucion autorizada fuera del lock era CxCDebtReductionOnly, pero al
        // entrar el impacto real ofrece credito (StoreCredit) => TOCTOU, no se ejecuta.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => h.ReturnService.ExecuteReturnAsync(
            sale.Id,
            request,
            admin.Id,
            admin.Id,
            effectiveResolution: (int)SalesReturnResolutionType.CxCDebtReductionOnly));

        Assert.Contains("resolución autorizada", ex.Message);
        Assert.Empty(await h.SalesDb.SalesReturns.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task ExecuteReturn_ExchangeCustomPricesIncoherentWithEffectiveRate_AreRejected()
    {
        using var h = new ReturnHarness();
        var (prod, cust, admin) = await h.SeedCatalogAndCustomerAsync(stock: 10m, costUsd: 6m, priceUsd: 10m);
        var sale = await h.SeedCompletedSaleAsync(cust, admin, prod, qty: 3m, deliveredQty: 3m);
        int itemId = sale.Items.Single().Id;

        var request = new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.MerchandiseExchange,
            ReasonCategory = SalesReturnReasonCategory.DefectiveOrDamaged,
            Notes = "Cambio con precio manual incoherente",
            Items =
            {
                new SalesReturnLineRequest
                {
                    OriginalOrderItemId = itemId,
                    GoodConditionQty = 1m
                }
            },
            ExchangeOrder = new ReturnExchangeOrderRequest
            {
                PriceListType = "Retail",
                Items =
                {
                    new ReturnExchangeCartItemRequest
                    {
                        ProductId = prod.Id,
                        Quantity = 1m,
                        IsCustomPrice = true,
                        CustomUnitPriceUsd = 10m,
                        // Con tasa 50 el contravalor correcto seria 500 Bs.S; 999 no es coherente.
                        CustomUnitPriceLocal = 999m
                    }
                }
            }
        };

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => h.ReturnService.ExecuteReturnAsync(
            sale.Id,
            request,
            admin.Id,
            admin.Id,
            isPriceOverrideAuthorized: true,
            effectiveResolution: (int)SalesReturnResolutionType.MerchandiseExchange));

        Assert.Contains("no coincide con la tasa", ex.Message);
        Assert.Empty(await h.SalesDb.SalesReturns.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task GetReturnableSale_ExposesIsFractionalMatchingAssociatedProduct()
    {
        using var h = new ReturnHarness();
        var (unitProd, cust, admin) = await h.SeedCatalogAndCustomerAsync(stock: 10m, costUsd: 6m, priceUsd: 10m);
        var unitSale = await h.SeedCompletedSaleAsync(cust, admin, unitProd, qty: 2m, deliveredQty: 2m);

        var fractionalProd = await h.SeedFractionalProductAsync(UnitOfMeasureType.Kg, stock: 10m, costUsd: 6m, priceUsd: 10m);
        var fractionalSale = await h.SeedCompletedSaleAsync(cust, admin, fractionalProd, qty: 1.5m, deliveredQty: 1.5m);

        var unitReturnable = await h.ReturnService.GetReturnableSaleAsync(unitSale.Id);
        var fractionalReturnable = await h.ReturnService.GetReturnableSaleAsync(fractionalSale.Id);

        var unitItem = Assert.Single(unitReturnable.Items);
        var fractionalItem = Assert.Single(fractionalReturnable.Items);
        Assert.True(unitReturnable.IsEligible);
        Assert.True(fractionalReturnable.IsEligible);
        Assert.False(unitItem.IsFractional);
        Assert.True(fractionalItem.IsFractional);
        Assert.Equal(unitProd.Id, unitItem.ProductId);
        Assert.Equal(fractionalProd.Id, fractionalItem.ProductId);
        Assert.Equal(1.5m, fractionalItem.TotalAvailableToReturnQuantity);
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(0.99995)]
    public async Task ExecuteReturn_FractionalQtyOnUnitProduct_IsRejectedBeforeRoundingAndDoesNotMutate(decimal qty)
    {
        using var h = new ReturnHarness();
        var (prod, cust, admin) = await h.SeedCatalogAndCustomerAsync(stock: 10m, costUsd: 6m, priceUsd: 10m);
        var sale = await h.SeedCompletedSaleAsync(cust, admin, prod, qty: 3m, deliveredQty: 3m);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(sale.Id, new CreateSalesReturnRequest
            {
                ResolutionType = SalesReturnResolutionType.StoreCredit,
                ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
                Items =
                {
                    new SalesReturnLineRequest
                    {
                        OriginalOrderItemId = sale.Items.Single().Id,
                        GoodConditionQty = qty
                    }
                }
            }, admin.Id, admin.Id));

        // S2: el mensaje exacto se construye con el nombre del producto y se mapea a 400 en el controlador.
        Assert.Equal($"La cantidad de '{prod.Name}' debe ser un número entero porque se vende por unidad.", ex.Message);
        Assert.Empty(await h.SalesDb.SalesReturns.AsNoTracking().ToListAsync());
        var unchangedProd = await h.InventoryDb.Products.AsNoTracking().SingleAsync(p => p.Id == prod.Id);
        Assert.Equal(10m, unchangedProd.StockQuantity);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ExecuteReturn_FractionalMermaOrCustodyQtyOnUnitProduct_IsRejected(bool fractionalMerma, bool fractionalCustody)
    {
        using var h = new ReturnHarness();
        var (prod, cust, admin) = await h.SeedCatalogAndCustomerAsync(stock: 10m, costUsd: 6m, priceUsd: 10m);
        // Venta parcialmente entregada: deja disponibilidad real tanto para merma (2) como
        // para custodia (1); así el único rechazo posible es la validación de enteros cruda.
        var sale = await h.SeedCompletedSaleAsync(cust, admin, prod, qty: 3m, deliveredQty: 2m, isCustody: true);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(sale.Id, new CreateSalesReturnRequest
            {
                ResolutionType = SalesReturnResolutionType.StoreCredit,
                ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
                Items =
                {
                    new SalesReturnLineRequest
                    {
                        OriginalOrderItemId = sale.Items.Single().Id,
                        DamagedMermaQty = fractionalMerma ? 0.5m : 0m,
                        CustodyReleasedQty = fractionalCustody ? 0.5m : 0m
                    }
                }
            }, admin.Id, admin.Id));

        Assert.Equal($"La cantidad de '{prod.Name}' debe ser un número entero porque se vende por unidad.", ex.Message);
        Assert.Empty(await h.SalesDb.SalesReturns.AsNoTracking().ToListAsync());
        var unchangedProd = await h.InventoryDb.Products.AsNoTracking().SingleAsync(p => p.Id == prod.Id);
        Assert.Equal(10m, unchangedProd.StockQuantity);
    }

    [Fact]
    public async Task ExecuteReturn_FractionalQtyOnFractionalProduct_SucceedsWithExactDecimal()
    {
        using var h = new ReturnHarness();
        var (_, cust, admin) = await h.SeedCatalogAndCustomerAsync(stock: 10m, costUsd: 6m, priceUsd: 10m);
        var fractionalProd = await h.SeedFractionalProductAsync(UnitOfMeasureType.Kg, stock: 10m, costUsd: 6m, priceUsd: 10m);
        var sale = await h.SeedCompletedSaleAsync(cust, admin, fractionalProd, qty: 3m, deliveredQty: 3m);

        var res = await h.ReturnService.ExecuteReturnAsync(sale.Id, new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
            Items =
            {
                new SalesReturnLineRequest
                {
                    OriginalOrderItemId = sale.Items.Single().Id,
                    GoodConditionQty = 0.5m
                }
            }
        }, admin.Id, admin.Id);

        var line = Assert.Single(res.Items);
        Assert.Equal(0.5m, line.GoodConditionQty);
        Assert.Equal(0m, line.DamagedMermaQty);
        Assert.Equal(0m, line.CustodyReleasedQty);
        // 0,5 de 3 unidades a $10 c/u con tasa histórica 50 => $5 = 250 Bs.S.
        Assert.Equal(5m, res.TotalReturnedUsd);
        Assert.Equal(250m, res.TotalReturnedBsS);
        Assert.Equal(250m, res.CreditNoteGeneratedBsS);

        var updatedProd = await h.InventoryDb.Products.AsNoTracking().SingleAsync(p => p.Id == fractionalProd.Id);
        Assert.Equal(10.5m, updatedProd.StockQuantity);
    }

    [Fact]
    public async Task ExecuteReturn_CreditGraceStatus_UsesStoreTimeZoneAroundMidnight()
    {
        // Arrange a fixed-offset store zone whose local date differs from the Venezuela
        // date right now (ahead when Caracas is past ~06:00, behind otherwise), so the
        // due instant below discriminates store-zone vs Venezuela grace evaluation.
        var nowUtc = DateTime.UtcNow;
        var venezuelaToday = TimeZoneHelper.GetVenezuelaDate(nowUtc);
        TimeZoneInfo? storeZone = null;
        DateOnly storeToday = default;
        foreach (var offsetHours in new[] { 14, 13, 12 })
        {
            var candidate = TimeZoneInfo.CreateCustomTimeZone(
                "Wave2Ahead" + offsetHours + Guid.NewGuid().ToString("N")[..8],
                TimeSpan.FromHours(offsetHours), "Wave2 Ahead", "Wave2 Ahead");
            var candidateToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(nowUtc, candidate));
            if (candidateToday == venezuelaToday.AddDays(1))
            {
                storeZone = candidate;
                storeToday = candidateToday;
                break;
            }
        }

        bool expectedOverdue;
        DateTime dueDateUtc;
        if (storeZone != null)
        {
            expectedOverdue = true;
            var storeMidnightUtc = TimeZoneInfo.ConvertTimeToUtc(
                new DateTime(storeToday.Year, storeToday.Month, storeToday.Day, 0, 0, 0, DateTimeKind.Unspecified), storeZone);
            dueDateUtc = storeMidnightUtc.AddHours(-1);
        }
        else
        {
            storeZone = TimeZoneInfo.CreateCustomTimeZone(
                "Wave2Behind" + Guid.NewGuid().ToString("N")[..8],
                TimeSpan.FromHours(-12), "Wave2 Behind", "Wave2 Behind");
            storeToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(nowUtc, storeZone));
            Assert.Equal(venezuelaToday.AddDays(-1), storeToday);
            expectedOverdue = false;
            var storeMidnightUtc = TimeZoneInfo.ConvertTimeToUtc(
                new DateTime(storeToday.Year, storeToday.Month, storeToday.Day, 0, 0, 0, DateTimeKind.Unspecified), storeZone);
            dueDateUtc = storeMidnightUtc.AddHours(1);
        }

        // Arrangement sanity: store-zone evaluation and Venezuela evaluation must disagree.
        Assert.Equal(expectedOverdue,
            CreditService.IsOverdueBeyondGrace(dueDateUtc, 0, storeToday, storeZone));
        Assert.Equal(!expectedOverdue,
            CreditService.IsOverdueBeyondGrace(dueDateUtc, 0, venezuelaToday));

        var tzProvider = new Mock<ITimeZoneProvider>();
        tzProvider.Setup(t => t.GetTimeZoneInfoAsync(It.IsAny<CancellationToken>())).ReturnsAsync(storeZone);
        tzProvider.Setup(t => t.GetTimeZoneIdAsync(It.IsAny<CancellationToken>())).ReturnsAsync(storeZone.Id);

        using var h = new ReturnHarness(timeZoneProvider: tzProvider.Object);
        var (prod, cust, admin) = await h.SeedCatalogAndCustomerAsync(stock: 10m, costUsd: 6m, priceUsd: 10m);
        cust.CreditGraceDays = 0;
        await h.SalesDb.SaveChangesAsync();
        var sale = await h.SeedCompletedSaleAsync(cust, admin, prod, qty: 3m, deliveredQty: 3m);

        var receivable = new Receivable
        {
            SaleId = sale.Id,
            CustomerId = cust.Id,
            OriginalUSD = 30m,
            BalanceUSD = 30m,
            OriginalBsS = 1500m,
            HistoricalRate = Rate,
            IssuedAtUtc = sale.Date,
            DueDateUtc = dueDateUtc,
            Status = ReceivableStatus.Vigente
        };
        h.SalesDb.Receivables.Add(receivable);
        await h.SalesDb.SaveChangesAsync();

        await h.ReturnService.ExecuteReturnAsync(sale.Id, new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.CxCDebtReductionOnly,
            ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
            Items =
            {
                new SalesReturnLineRequest
                {
                    OriginalOrderItemId = sale.Items.Single().Id,
                    GoodConditionQty = 1m
                }
            }
        }, admin.Id, admin.Id);

        h.SalesDb.ChangeTracker.Clear();
        var persisted = await h.SalesDb.Receivables.AsNoTracking().SingleAsync(r => r.Id == receivable.Id);
        Assert.Equal(20m, persisted.BalanceUSD);
        Assert.Equal(expectedOverdue ? ReceivableStatus.Vencida : ReceivableStatus.Parcial, persisted.Status);
    }
}
