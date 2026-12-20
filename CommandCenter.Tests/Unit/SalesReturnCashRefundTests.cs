using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using CommandCenter.Tests.TestHelpers;
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Events;
using Core.Helpers;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Exceptions;
using Sales.Module.Receipts;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Step 2 Wave 1 (S1-S3): cash refund for verified CxC overpayment inside the general returns
/// engine, at parity with legacy SalesService.CreditReturns (debt first, refund only the excess
/// effectively paid, frozen last-payment rate, physical drawer out under lock).
/// </summary>
public sealed class SalesReturnCashRefundTests
{
    private const decimal Rate = 50m;
    // SalesDbContext HasData: Id 1 = "Cash" (IsCash, Currency Bs.S); Id 2 = "Card" (non-cash).
    private const int BsCashMethodId = 1;

    private sealed class CashRefundHarness : IDisposable
    {
        private readonly SqliteConnection _salesConnection;

        public SalesDbContext SalesDb { get; }
        public InventoryDbContext InventoryDb { get; }
        public CashDrawerService Drawer { get; }
        public SalesReturnService ReturnService { get; }
        public Mock<ISystemSettingsService> Settings { get; } = new();
        public Mock<IMonetaryProfileService> MonetaryProfile { get; } = new();
        private readonly Dictionary<string, string?> _settingsStore = new();

        public CashRefundHarness()
        {
            (SalesDb, _salesConnection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
            InventoryDb = TestDatabaseFactory.CreateInventoryDbContext("cxcr_" + Guid.NewGuid().ToString("N"));
            InventoryDb.Database.EnsureCreated();

            _settingsStore[SettingKeys.Returns.ReturnWindowDays] = "0";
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
                new MonetaryProfileDto { Mode = MonetaryMode.Dual, PrimaryCurrencyCode = "USD", PrimaryCurrencySymbol = "$", SecondaryCurrencyCode = "VES", SecondaryCurrencySymbol = "Bs.S" });

            var today = TimeZoneHelper.GetVenezuelaDate();
            InventoryDb.ExchangeRateHistory.Add(new ExchangeRateHistory { Date = today, Rate = Rate, UpdatedAt = DateTime.UtcNow });
            InventoryDb.SaveChanges();

            var inventoryService = new InventoryService(
                InventoryDb,
                cache: new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));
            Drawer = new CashDrawerService(SalesDb, MonetaryProfile.Object);
            var creditService = new CustomerCreditService(SalesDb, Drawer, inventoryService, Settings.Object, MonetaryProfile.Object);

            var rateProvider = new Mock<ITodayExchangeRateProvider>();
            rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);

            ReturnService = new SalesReturnService(
                SalesDb,
                inventoryService,
                Drawer,
                creditService,
                Settings.Object,
                MonetaryProfile.Object,
                todayRateProvider: rateProvider.Object);
        }

        // Sale of 3 x $10 (rate 50) fully on credit; $20 already paid via a CxC allocation at the
        // frozen rate through the Bs.S cash method, leaving $10 of open debt.
        public async Task<(Product Prod, Customer Cust, User Admin, User Cashier, User Other, Sale Sale, Receivable Receivable)> SeedCxcAsync(decimal paidUsd = 20m, decimal balanceUsd = 10m)
        {
            var prod = new Product
            {
                SKU = "SKU-" + Guid.NewGuid().ToString("N")[..5],
                Name = "Producto CxC Reembolso",
                CostPriceUSD = 6m,
                PriceUSD = 10m,
                PriceRetailUSD = 10m,
                PriceBsS = 10m * Rate,
                StockQuantity = 10m,
                IsActive = true
            };
            InventoryDb.Products.Add(prod);
            await InventoryDb.SaveChangesAsync();

            var customer = new Customer
            {
                CedulaOrRif = "V-" + Random.Shared.Next(10000000, 99999999),
                Name = "Carlos Cliente CxC",
                Phone = "04141112233",
                IsCreditEnabled = true,
                CreditLimitUSD = 500m
            };
            User MakeUser(string name, UserRole role) => new()
            {
                Name = name,
                FullName = name,
                Cedula = name.ToUpperInvariant() + "-" + Random.Shared.Next(1000, 9999),
                PasswordHash = "x",
                Role = role
            };
            var admin = MakeUser("Admin CxC", UserRole.Admin);
            var cashier = MakeUser("Cajero CxC", UserRole.Cashier);
            var other = MakeUser("Otro Cajero", UserRole.Cashier);
            SalesDb.Customers.Add(customer);
            SalesDb.Users.AddRange(admin, cashier, other);
            await SalesDb.SaveChangesAsync();

            var sale = new Sale
            {
                InvoiceNumber = await SalesDb.Sales.CountAsync() + 100,
                CustomerId = customer.Id,
                CustomerName = customer.Name,
                CustomerCedula = customer.CedulaOrRif,
                CashierId = admin.Id,
                Date = DateTime.UtcNow,
                Status = SaleStatus.Completed,
                SaleType = SaleType.Merchandise,
                DeliveryStatus = SaleDeliveryStatus.Delivered,
                AppliedRate = Rate,
                Subtotal = 30m,
                TotalUSD = 30m,
                SubtotalBsS = 1500m,
                TotalBsS = 1500m,
                FinalPaidAmountBsS = 0m,
                Items =
                {
                    new SaleItem
                    {
                        ProductId = prod.Id,
                        ProductName = prod.Name,
                        Quantity = 3m,
                        DeliveredQuantity = 3m,
                        UnitPrice = 10m,
                        UnitPriceBsS = 500m,
                        Subtotal = 30m,
                        SubtotalBsS = 1500m,
                        UnitCostUSD = 6m,
                        UnitCostLocal = 300m
                    }
                }
            };
            SalesDb.Sales.Add(sale);
            await SalesDb.SaveChangesAsync();

            var receivable = new Receivable
            {
                SaleId = sale.Id,
                CustomerId = customer.Id,
                OriginalUSD = 30m,
                BalanceUSD = balanceUsd,
                OriginalBsS = 1500m,
                HistoricalRate = Rate,
                IssuedAtUtc = DateTime.UtcNow.AddDays(-2),
                DueDateUtc = DateTime.UtcNow.AddDays(28),
                Status = ReceivableStatus.Parcial
            };
            SalesDb.Receivables.Add(receivable);
            await SalesDb.SaveChangesAsync();

            if (paidUsd > 0m)
            {
                var payment = new ReceivablePayment
                {
                    CustomerId = customer.Id,
                    AmountUSD = paidUsd,
                    AmountBsS = paidUsd * Rate,
                    PaymentRate = Rate,
                    PaymentMethodId = BsCashMethodId,
                    ReceivedAtUtc = DateTime.UtcNow.AddDays(-1),
                    ReceivedByUserId = admin.Id,
                    IsVoided = false
                };
                SalesDb.ReceivablePayments.Add(payment);
                await SalesDb.SaveChangesAsync();
                SalesDb.CreditPaymentAllocations.Add(new CreditPaymentAllocation
                {
                    ReceivablePaymentId = payment.Id,
                    ReceivableId = receivable.Id,
                    AmountUSD = paidUsd,
                    AmountBsS = paidUsd * Rate,
                    FxDifferenceBsS = 0m
                });
                await SalesDb.SaveChangesAsync();
            }

            return (prod, customer, admin, cashier, other, sale, receivable);
        }

        public async Task<CashDrawerSessionResponseDto> OpenDrawerWithBsSAsync(decimal openingLocal)
            => await Drawer.OpenSessionAsync(openingLocal, Rate);

        public void Dispose()
        {
            SalesDb.Dispose();
            InventoryDb.Dispose();
            _salesConnection.Dispose();
        }
    }

    private static CreateSalesReturnRequest DebtOnlyRequest(Sale sale, decimal qty, string? idempotencyKey = null) => new()
    {
        ResolutionType = SalesReturnResolutionType.CxCDebtReductionOnly,
        ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
        IdempotencyKey = idempotencyKey,
        Items =
        {
            new SalesReturnLineRequest
            {
                OriginalOrderItemId = sale.Items.Single().Id,
                GoodConditionQty = qty
            }
        }
    };

    private static async Task AddCxCPaymentAsync(
        CashRefundHarness h, Customer customer, Receivable receivable, int receivedByUserId,
        decimal amountUsd, decimal rate, int paymentMethodId, DateTime receivedAtUtc, bool voided = false)
    {
        var payment = new ReceivablePayment
        {
            CustomerId = customer.Id,
            AmountUSD = amountUsd,
            AmountBsS = amountUsd * rate,
            PaymentRate = rate,
            PaymentMethodId = paymentMethodId,
            ReceivedAtUtc = receivedAtUtc,
            ReceivedByUserId = receivedByUserId,
            IsVoided = voided,
            VoidedAtUtc = voided ? receivedAtUtc : null
        };
        h.SalesDb.ReceivablePayments.Add(payment);
        await h.SalesDb.SaveChangesAsync();
        h.SalesDb.CreditPaymentAllocations.Add(new CreditPaymentAllocation
        {
            ReceivablePaymentId = payment.Id,
            ReceivableId = receivable.Id,
            AmountUSD = amountUsd,
            AmountBsS = amountUsd * rate,
            FxDifferenceBsS = 0m
        });
        await h.SalesDb.SaveChangesAsync();
    }

    private static async Task AddInitialSalePaymentAsync(
        CashRefundHarness h, Sale sale, decimal amountUsd, decimal amountBsS, decimal rate, int paymentMethodId,
        DateTime? createdAtUtc = null)
    {
        h.SalesDb.SalePayments.Add(new SalePayment
        {
            SaleId = sale.Id,
            PaymentMethodId = paymentMethodId,
            Amount = amountUsd,
            AmountBsS = amountBsS,
            ExchangeRate = rate,
            CreatedAt = createdAtUtc ?? DateTime.UtcNow.AddMinutes(-5)
        });
        await h.SalesDb.SaveChangesAsync();
    }

    private static async Task AddCashPaymentMethodAsync(CashRefundHarness h, int id, string name, string currency)
    {
        h.SalesDb.PaymentMethods.Add(new PaymentMethod
        {
            Id = id,
            Name = name,
            IsCash = true,
            IsActive = true,
            DisplayOrder = id,
            Currency = currency
        });
        await h.SalesDb.SaveChangesAsync();
    }

    private static async Task AddElectronicPaymentMethodAsync(
        CashRefundHarness h, int id, string name, string currency,
        bool allowsRefundPayout = true, bool requiresReference = true, bool isActive = true,
        bool allowForChange = true, bool allowForRefund = true)
    {
        h.SalesDb.PaymentMethods.Add(new PaymentMethod
        {
            Id = id,
            Name = name,
            IsCash = false,
            AllowsRefundPayout = allowsRefundPayout,
            AllowForChange = allowForChange,
            AllowForRefund = allowForRefund,
            RequiresReference = requiresReference,
            IsActive = isActive,
            DisplayOrder = id,
            Currency = currency
        });
        await h.SalesDb.SaveChangesAsync();
    }

    private static void SetSingleProfile(CashRefundHarness h, string primaryCode)
    {
        h.MonetaryProfile.Setup(m => m.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            new MonetaryProfileDto
            {
                Mode = MonetaryMode.Single,
                PrimaryCurrencyCode = primaryCode,
                PrimaryCurrencySymbol = primaryCode,
                SecondaryCurrencyCode = primaryCode,
                SecondaryCurrencySymbol = primaryCode,
                IsConfigured = true
            });
    }

    private static void SetDualProfile(CashRefundHarness h, string secondaryCode)
    {
        h.MonetaryProfile.Setup(m => m.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            new MonetaryProfileDto
            {
                Mode = MonetaryMode.Dual,
                PrimaryCurrencyCode = "USD",
                PrimaryCurrencySymbol = "$",
                SecondaryCurrencyCode = secondaryCode,
                SecondaryCurrencySymbol = secondaryCode,
                IsConfigured = true
            });
    }

    private static async Task<decimal> GetStockAsync(CashRefundHarness h, int productId)
    {
        h.InventoryDb.ChangeTracker.Clear();
        return (await h.InventoryDb.Products.AsNoTracking().SingleAsync(p => p.Id == productId)).StockQuantity;
    }

    private static CreateSalesReturnRequest CashRefundRequest(
        Sale sale, decimal qty, string? idempotencyKey = null,
        int? refundPayoutMethodId = null, string? refundReferenceNumber = null) => new()
    {
        ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
        ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
        RefundPayoutMethodId = refundPayoutMethodId,
        RefundReferenceNumber = refundReferenceNumber,
        IdempotencyKey = idempotencyKey,
        Items =
        {
            new SalesReturnLineRequest
            {
                OriginalOrderItemId = sale.Items.Single().Id,
                GoodConditionQty = qty
            }
        }
    };

    [Fact]
    public async Task Preview_CashRefundCxCExcess_ShowsDebtReductionAndEligibleCashRefund()
    {
        using var h = new CashRefundHarness();
        var (_, _, _, _, _, sale, _) = await h.SeedCxcAsync();

        var preview = await h.ReturnService.PreviewReturnAsync(sale.Id, new PreviewSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
            Items =
            {
                new SalesReturnLineRequest
                {
                    OriginalOrderItemId = sale.Items.Single().Id,
                    GoodConditionQty = 2m
                }
            }
        });

        // Money Refund Wave 1: with $10 open debt BEFORE the return, money refund is not
        // eligible; the preview still shows the debt-reduction impact of the return.
        Assert.Equal(20m, preview.TotalReturnedUsd);
        Assert.Equal(10m, preview.CxcDebtReducedUsd);
        Assert.Equal(0m, preview.OpenDebtAfterUsd);
        Assert.Equal(10m, preview.OpenDebtBeforeUsd);
        Assert.False(preview.CanRefundMoney);
        Assert.Equal(0m, preview.EligibleCashRefundUsd);
        Assert.Equal(0m, preview.EligibleCashRefundBsS);
        Assert.Equal(0m, preview.RefundedUsd);
    }

    [Fact]
    public async Task Preview_CashRefundOnFullyPaidSale_ShowsEligibleRefundAndCanRefundMoney()
    {
        using var h = new CashRefundHarness();
        var (_, _, _, _, _, sale, _) = await h.SeedCxcAsync(paidUsd: 30m, balanceUsd: 0m);

        var preview = await h.ReturnService.PreviewReturnAsync(sale.Id, new PreviewSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
            Items =
            {
                new SalesReturnLineRequest
                {
                    OriginalOrderItemId = sale.Items.Single().Id,
                    GoodConditionQty = 2m
                }
            }
        });

        Assert.Equal(20m, preview.TotalReturnedUsd);
        Assert.Equal(0m, preview.CxcDebtReducedUsd);
        Assert.True(preview.CanRefundMoney);
        Assert.Equal(20m, preview.EligibleCashRefundUsd);
        Assert.Equal(1000m, preview.EligibleCashRefundBsS);
        Assert.Equal(20m, preview.RefundedUsd);
        Assert.Equal(1000m, preview.RefundedLocal);
    }

    [Fact]
    public async Task Preview_CashRefundCappedAtVerifiedReceived_ShowsOnlyNetPaid()
    {
        using var h = new CashRefundHarness();
        var (_, _, _, _, _, sale, _) = await h.SeedCxcAsync(paidUsd: 5m, balanceUsd: 0m);

        var preview = await h.ReturnService.PreviewReturnAsync(sale.Id, new PreviewSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
            Items =
            {
                new SalesReturnLineRequest
                {
                    OriginalOrderItemId = sale.Items.Single().Id,
                    GoodConditionQty = 2m
                }
            }
        });

        Assert.True(preview.CanRefundMoney);
        Assert.Equal(5m, preview.EligibleCashRefundUsd);
        Assert.Equal(250m, preview.EligibleCashRefundBsS);
    }

    [Fact]
    public async Task Execute_CashRefundCxCExcess_CreatesPhysicalCashOutAndReducesDebtAndDrawer()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync(paidUsd: 30m, balanceUsd: 0m);
        var session = await h.OpenDrawerWithBsSAsync(2000m);
        Assert.Equal(2000m, await h.Drawer.GetPhysicalBalanceAsync(session.Id, PettyCashCurrency.BsS));

        var res = await h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 2m), admin.Id, admin.Id);

        Assert.Equal(SalesReturnResolutionType.CxCDebtReductionWithCashRefund, res.ResolutionType);
        Assert.Equal("Reembolso de dinero", res.ResolutionLabel);
        Assert.Equal(0m, res.CxcDebtReducedUsd);
        Assert.Equal(0m, res.OpenDebtAfterUsd);
        Assert.Equal(20m, res.CashRefundedUsd);
        Assert.Equal(1000m, res.CashRefundedBsS);
        Assert.Equal(20m, res.RefundedUsd);
        Assert.Equal(1000m, res.RefundedLocal);
        Assert.Equal(BsCashMethodId, res.RefundPayoutMethodId);
        Assert.Equal("Bs.S", res.RefundCurrencyCode);
        Assert.True(res.RefundIsPhysicalCash);
        Assert.Equal(Rate, res.CashRefundRate);
        Assert.NotNull(res.CashTransactionId);

        var cashTx = await h.SalesDb.CashTransactions.AsNoTracking()
            .SingleAsync(t => t.Id == res.CashTransactionId!.Value);
        Assert.Equal(CashTransactionType.Expense, cashTx.Type);
        Assert.Equal(CashTransactionSource.CreditRefund, cashTx.Source);
        Assert.True(cashTx.IsPhysicalCash);
        Assert.Equal(20m, cashTx.AmountUsd);
        Assert.Equal(1000m, cashTx.AmountLocal);
        Assert.Equal(Rate, cashTx.ExchangeRate);
        Assert.Equal(BsCashMethodId, cashTx.PaymentMethodId);
        Assert.Equal("Bs.S", cashTx.CurrencyCode);
        Assert.Equal(sale.Id, cashTx.SaleId);
        Assert.Contains(res.ReturnNumber, cashTx.Description, StringComparison.Ordinal);

        var persistedReturn = await h.SalesDb.SalesReturns.AsNoTracking().SingleAsync(r => r.Id == res.Id);
        Assert.Equal(session.Id, persistedReturn.CashShiftId);
        Assert.Equal(res.CashTransactionId, persistedReturn.RefundCashTransactionId);
        Assert.Equal(20m, persistedReturn.RefundedUsd);
        Assert.Equal(1000m, persistedReturn.RefundedLocal);
        Assert.Equal(Rate, persistedReturn.RefundRate);
        Assert.True(persistedReturn.RefundIsPhysicalCash);
        Assert.Equal(BsCashMethodId, persistedReturn.RefundPayoutMethodId);
        Assert.False(string.IsNullOrWhiteSpace(persistedReturn.RefundPayoutMethodName));

        Assert.Equal(1000m, await h.Drawer.GetPhysicalBalanceAsync(session.Id, PettyCashCurrency.BsS));

        var receivableAfter = await h.SalesDb.Receivables.AsNoTracking().SingleAsync(r => r.SaleId == sale.Id);
        Assert.Equal(0m, receivableAfter.BalanceUSD);

        var ticket = await h.ReturnService.GetReturnTicketDataAsync(res.Id);
        Assert.NotNull(ticket);
        Assert.Equal(0m, ticket!.CxcDebtReducedUsd);
        Assert.Equal(20m, ticket.CashRefundedUsd);
        Assert.Equal(1000m, ticket.CashRefundedBsS);
        Assert.True(ticket.RefundIsPhysicalCash);

        string pdfText = Encoding.ASCII.GetString(SalesReturnReceiptPdfGenerator.BuildPdf(ticket, MoneyDisplayFormat.Venezuelan));
        Assert.Contains("REEMBOLSO DE DINERO", pdfText, StringComparison.Ordinal);
        Assert.Contains("Efectivo - egreso fisico de caja", pdfText, StringComparison.Ordinal);
        Assert.Contains("1.000,00", pdfText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Execute_CashRefundCappedAtVerifiedReceived_RefundsOnlyNetPaidExcess()
    {
        using var h = new CashRefundHarness();
        // Fully settled sale (no open debt) but only $5 was actually received: the net cap rules.
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync(paidUsd: 5m, balanceUsd: 0m);
        var session = await h.OpenDrawerWithBsSAsync(2000m);

        var res = await h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 2m), admin.Id, admin.Id);

        Assert.Equal(5m, res.CashRefundedUsd);
        Assert.Equal(250m, res.CashRefundedBsS);
        Assert.Equal(1750m, await h.Drawer.GetPhysicalBalanceAsync(session.Id, PettyCashCurrency.BsS));
    }

    [Fact]
    public async Task Execute_CashRefundByCashierWithoutSupervisorToken_IsRejected()
    {
        using var h = new CashRefundHarness();
        var (_, _, _, cashier, _, sale, _) = await h.SeedCxcAsync(paidUsd: 30m, balanceUsd: 0m);
        await h.OpenDrawerWithBsSAsync(2000m);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 2m), cashier.Id, authorizedByUserId: null));

        Assert.False(await h.SalesDb.SalesReturns.AsNoTracking().AnyAsync());
        Assert.False(await h.SalesDb.CashTransactions.AsNoTracking().AnyAsync(t => t.Source == CashTransactionSource.CreditRefund));
        var receivableAfter = await h.SalesDb.Receivables.AsNoTracking().SingleAsync(r => r.SaleId == sale.Id);
        Assert.Equal(0m, receivableAfter.BalanceUSD);
    }

    [Fact]
    public async Task Execute_CashRefundByCashierWithValidSupervisorToken_Succeeds()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, cashier, _, sale, _) = await h.SeedCxcAsync(paidUsd: 30m, balanceUsd: 0m);
        await h.OpenDrawerWithBsSAsync(2000m);

        Func<CancellationToken, Task<ConsumeAuthorizationResult>> consume = _ =>
            Task.FromResult(new ConsumeAuthorizationResult(
                ConsumeAuthorizationOutcome.Consumed,
                AuthorizedByUserId: admin.Id));

        var res = await h.ReturnService.ExecuteReturnAsync(
            sale.Id, CashRefundRequest(sale, 2m), cashier.Id, authorizedByUserId: null,
            claimContext: null, isPriceOverrideAuthorized: false,
            cancellationToken: default, effectiveResolution: (int)SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
            consumeAuthorization: consume);

        Assert.Equal(20m, res.CashRefundedUsd);
        Assert.Equal(admin.Id, res.AuthorizedByUserId);
    }

    [Fact]
    public async Task Execute_CashRefundWithClosedDrawer_IsRejected()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync(paidUsd: 30m, balanceUsd: 0m);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 2m), admin.Id, admin.Id));
        Assert.Contains("sesión de caja", ex.Message, StringComparison.OrdinalIgnoreCase);

        Assert.False(await h.SalesDb.SalesReturns.AsNoTracking().AnyAsync());
        var receivableAfter = await h.SalesDb.Receivables.AsNoTracking().SingleAsync(r => r.SaleId == sale.Id);
        Assert.Equal(0m, receivableAfter.BalanceUSD);
    }

    [Fact]
    public async Task Execute_CashRefundWithInsufficientPhysicalCash_IsRejectedAndRollsBack()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync(paidUsd: 30m, balanceUsd: 0m);
        await h.OpenDrawerWithBsSAsync(100m);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 2m), admin.Id, admin.Id));
        Assert.Contains("insuficiente", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("isponible", ex.Message, StringComparison.OrdinalIgnoreCase);

        Assert.False(await h.SalesDb.SalesReturns.AsNoTracking().AnyAsync());
        Assert.False(await h.SalesDb.CashTransactions.AsNoTracking().AnyAsync(t => t.Source == CashTransactionSource.CreditRefund));
        var receivableAfter = await h.SalesDb.Receivables.AsNoTracking().SingleAsync(r => r.SaleId == sale.Id);
        Assert.Equal(0m, receivableAfter.BalanceUSD);
        // Stock rollback is not asserted here: this harness keeps inventory in a separate InMemory
        // store (shared-connection enroll only applies on the real PG database; see PG-gated test).
    }

    [Fact]
    public async Task Execute_CashRefundClaimHeldByAnotherUser_IsRejected()
    {
        using var h = new CashRefundHarness();
        var (_, cust, admin, _, other, sale, _) = await h.SeedCxcAsync();
        await h.OpenDrawerWithBsSAsync(2000m);

        var now = DateTime.UtcNow;
        h.SalesDb.ManagementClaims.Add(new ManagementClaim
        {
            ResourceType = ClaimResourceTypes.CreditCustomer,
            ResourceId = cust.Id,
            ClaimToken = Guid.NewGuid(),
            SessionId = "other-terminal-session",
            ClaimedByUserId = other.Id,
            ClaimedByUserName = other.Name,
            ClaimedByTerminal = "T-OTHER",
            ClaimAction = "Management",
            ClaimedAtUtc = now,
            LastHeartbeatAtUtc = now,
            ExpiresAtUtc = now.AddMinutes(10)
        });
        await h.SalesDb.SaveChangesAsync();

        await Assert.ThrowsAsync<ResourceLockedException>(() =>
            h.ReturnService.ExecuteReturnAsync(
                sale.Id, CashRefundRequest(sale, 2m), admin.Id, admin.Id,
                claimContext: new ClaimExecutionContext { ActingUserId = admin.Id }));

        Assert.False(await h.SalesDb.SalesReturns.AsNoTracking().AnyAsync());
        Assert.False(await h.SalesDb.CashTransactions.AsNoTracking().AnyAsync(t => t.Source == CashTransactionSource.CreditRefund));
    }

    [Fact]
    public async Task Execute_CashRefundIdempotentReplay_DoesNotDoubleCashOut()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync(paidUsd: 30m, balanceUsd: 0m);
        var session = await h.OpenDrawerWithBsSAsync(2000m);
        string key = "cash-refund-replay-1";

        var first = await h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 2m, key), admin.Id, admin.Id);
        var second = await h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 2m, key), admin.Id, admin.Id);

        Assert.False(first.IsReplay);
        Assert.True(second.IsReplay);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(20m, second.CashRefundedUsd);
        Assert.Equal(20m, second.RefundedUsd);
        Assert.Equal(1, await h.SalesDb.CashTransactions.AsNoTracking().CountAsync(t => t.Source == CashTransactionSource.CreditRefund));
        Assert.Equal(1000m, await h.Drawer.GetPhysicalBalanceAsync(session.Id, PettyCashCurrency.BsS));
    }

    [Fact]
    public async Task Execute_CashRefundWithoutExcess_IsRejected()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync();
        await h.OpenDrawerWithBsSAsync(2000m);

        // Returning 1 unit ($10) exactly settles the $10 balance: with open debt BEFORE the
        // return, resolution 3 is refused outright by the Wave 1 gate (no silent downgrade).
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 1m), admin.Id, admin.Id));
        Assert.Equal(
            "Las ventas a crédito con deuda pendiente solo permiten rebaja de deuda; no admiten devolución de dinero.",
            ex.Message);

        Assert.False(await h.SalesDb.SalesReturns.AsNoTracking().AnyAsync());
    }

    [Fact]
    public async Task Execute_CashRefundOnFullyPaidSaleWithoutReceivedMoney_IsRejectedAsNoExcess()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync(paidUsd: 0m, balanceUsd: 0m);
        await h.OpenDrawerWithBsSAsync(2000m);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 1m), admin.Id, admin.Id));
        Assert.Contains("excedente", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(await h.SalesDb.SalesReturns.AsNoTracking().AnyAsync());
    }

    [Fact]
    public async Task Execute_DebtReductionOnlyOnOverpaidCxC_StillRejected()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync();
        await h.OpenDrawerWithBsSAsync(2000m);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(sale.Id, new CreateSalesReturnRequest
            {
                ResolutionType = SalesReturnResolutionType.CxCDebtReductionOnly,
                ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
                Items =
                {
                    new SalesReturnLineRequest
                    {
                        OriginalOrderItemId = sale.Items.Single().Id,
                        GoodConditionQty = 2m
                    }
                }
            }, admin.Id, admin.Id));
        Assert.Equal("Existe crédito disponible para el cliente: debe elegir 'Saldo a Favor' o 'Cambio por Mercancía'.", ex.Message);

        Assert.False(await h.SalesDb.CashTransactions.AsNoTracking().AnyAsync(t => t.Source == CashTransactionSource.CreditRefund));
    }

    // ---- Step 2 Wave 2 ported legacy edges (S4) ----

    [Fact]
    public async Task Execute_DebtReductionOnlyPartial_ReducesBalanceRestocksAndTouchesNoCash()
    {
        using var h = new CashRefundHarness();
        var (prod, _, admin, _, _, sale, receivable) = await h.SeedCxcAsync(paidUsd: 0m, balanceUsd: 30m);

        var res = await h.ReturnService.ExecuteReturnAsync(sale.Id, DebtOnlyRequest(sale, 1m), admin.Id, admin.Id);

        Assert.Equal(10m, res.CxcDebtReducedUsd);
        Assert.Equal(20m, res.OpenDebtAfterUsd);
        Assert.Equal(0m, res.CashRefundedUsd);
        Assert.Null(res.CashTransactionId);
        Assert.Equal(20m, (await h.SalesDb.Receivables.AsNoTracking().SingleAsync(r => r.Id == receivable.Id)).BalanceUSD);
        Assert.Equal(11m, await GetStockAsync(h, prod.Id));
        Assert.False(await h.SalesDb.CashTransactions.AsNoTracking().AnyAsync(t => t.Source == CashTransactionSource.CreditRefund));
    }

    [Fact]
    public async Task Execute_DebtReductionOnlyFullWithoutPayments_SettlesDebtWithoutCash()
    {
        using var h = new CashRefundHarness();
        var (prod, _, admin, _, _, sale, receivable) = await h.SeedCxcAsync(paidUsd: 0m, balanceUsd: 30m);

        var res = await h.ReturnService.ExecuteReturnAsync(sale.Id, DebtOnlyRequest(sale, 3m), admin.Id, admin.Id);

        Assert.Equal(30m, res.CxcDebtReducedUsd);
        Assert.Equal(0m, res.OpenDebtAfterUsd);
        Assert.Equal(0m, res.CashRefundedUsd);
        Assert.Null(res.CashTransactionId);
        var receivableAfter = await h.SalesDb.Receivables.AsNoTracking().SingleAsync(r => r.Id == receivable.Id);
        Assert.Equal(0m, receivableAfter.BalanceUSD);
        Assert.Equal(ReceivableStatus.Anulada, receivableAfter.Status);
        Assert.Equal(SaleStatus.Completed, (await h.SalesDb.Sales.AsNoTracking().SingleAsync(s => s.Id == sale.Id)).Status);
        Assert.Equal(13m, await GetStockAsync(h, prod.Id));
    }

    [Fact]
    public async Task Execute_CashRefund_UsesFrozenRateOfLatestReceivedPayment()
    {
        using var h = new CashRefundHarness();
        var (_, cust, admin, _, _, sale, receivable) = await h.SeedCxcAsync(paidUsd: 0m, balanceUsd: 30m);
        await AddCxCPaymentAsync(h, cust, receivable, admin.Id, 10m, 55m, BsCashMethodId, DateTime.UtcNow.AddDays(-2));
        await AddCxCPaymentAsync(h, cust, receivable, admin.Id, 10m, 60m, BsCashMethodId, DateTime.UtcNow.AddDays(-1));
        receivable.BalanceUSD = 0m;
        await h.SalesDb.SaveChangesAsync();
        await h.OpenDrawerWithBsSAsync(2000m);

        var res = await h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 2m), admin.Id, admin.Id);

        Assert.Equal(16.6667m, res.CashRefundedUsd);
        Assert.Equal(1000m, res.CashRefundedBsS);
        Assert.Equal(60m, res.CashRefundRate);
        Assert.Equal(SaleStatus.Completed, (await h.SalesDb.Sales.AsNoTracking().SingleAsync(s => s.Id == sale.Id)).Status);
        var cashTx = await h.SalesDb.CashTransactions.AsNoTracking().SingleAsync(t => t.Id == res.CashTransactionId!.Value);
        Assert.Equal(60m, cashTx.ExchangeRate);
        Assert.Equal(1000m, cashTx.AmountLocal);
    }

    [Fact]
    public async Task Execute_CashRefundMixedSale_InitialPaymentRefundedViaPhysicalLocalCashAtSalePaymentRate()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, receivable) = await h.SeedCxcAsync(paidUsd: 0m, balanceUsd: 30m);
        // Mixed sale: $20 down payment by Card (method 2, non-cash), $10 financed.
        await AddInitialSalePaymentAsync(h, sale, 20m, 1000m, Rate, paymentMethodId: 2);
        receivable.OriginalUSD = 10m;
        receivable.BalanceUSD = 0m;
        receivable.OriginalBsS = 500m;
        await h.SalesDb.SaveChangesAsync();
        await h.OpenDrawerWithBsSAsync(2000m);

        var res = await h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 3m), admin.Id, admin.Id);

        Assert.Equal(20m, res.CashRefundedUsd);
        Assert.Equal(1000m, res.CashRefundedBsS);
        Assert.Equal(Rate, res.CashRefundRate);
        var cashTx = await h.SalesDb.CashTransactions.AsNoTracking().SingleAsync(t => t.Id == res.CashTransactionId!.Value);
        Assert.Equal(BsCashMethodId, cashTx.PaymentMethodId);
        Assert.Equal("Bs.S", cashTx.CurrencyCode);
        Assert.True(cashTx.IsPhysicalCash);
        Assert.Equal(0m, (await h.SalesDb.Receivables.AsNoTracking().SingleAsync(r => r.Id == receivable.Id)).BalanceUSD);
    }

    [Fact]
    public async Task Execute_CashRefundOnSettledSale_ExcludesVoidedPaymentsFromNetReceivedCap()
    {
        using var h = new CashRefundHarness();
        var (_, cust, admin, _, _, sale, receivable) = await h.SeedCxcAsync(paidUsd: 0m, balanceUsd: 30m);
        // Valid $15 received plus a voided $15 allocation that must not count toward the cap;
        // the receivable is fully settled (balance $0) so the Wave 1 money-refund gate passes.
        await AddCxCPaymentAsync(h, cust, receivable, admin.Id, 15m, Rate, BsCashMethodId, DateTime.UtcNow.AddDays(-1));
        await AddCxCPaymentAsync(h, cust, receivable, admin.Id, 15m, Rate, BsCashMethodId, DateTime.UtcNow.AddHours(-1), voided: true);
        receivable.BalanceUSD = 0m;
        receivable.Status = ReceivableStatus.Pagada;
        await h.SalesDb.SaveChangesAsync();
        await h.OpenDrawerWithBsSAsync(2000m);

        // Returning 2 units ($20 excess) can only refund the $15 effectively received.
        var preview = await h.ReturnService.PreviewReturnAsync(sale.Id, new PreviewSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = sale.Items.Single().Id, GoodConditionQty = 2m } }
        });
        Assert.True(preview.CanRefundMoney);
        Assert.Equal(15m, preview.EligibleCashRefundUsd);
        Assert.Equal(750m, preview.EligibleCashRefundBsS);

        var res = await h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 2m), admin.Id, admin.Id);
        Assert.Equal(15m, res.CashRefundedUsd);
        Assert.Equal(750m, res.CashRefundedBsS);
        Assert.Equal(0m, res.OpenDebtAfterUsd);
    }

    [Fact]
    public async Task Preview_ValuesLinesFromEffectiveBase_NotCanonicalUsd()
    {
        using var h = new CashRefundHarness();

        async Task<(int SaleId, int ItemId)> SeedEffectiveSaleAsync(decimal unitPriceUsd, decimal subtotalBsS)
        {
            var (_, _, _, _, _, sale, receivable) = await h.SeedCxcAsync(paidUsd: 0m, balanceUsd: 30m);
            var item = sale.Items.Single();
            item.Quantity = 1m;
            item.DeliveredQuantity = 1m;
            item.UnitPrice = unitPriceUsd;
            item.UnitPriceBsS = subtotalBsS;
            item.Subtotal = unitPriceUsd;
            item.SubtotalBsS = subtotalBsS;
            sale.Subtotal = unitPriceUsd;
            sale.TotalUSD = Math.Round(unitPriceUsd, 2, MidpointRounding.AwayFromZero);
            sale.TotalBsS = subtotalBsS;
            sale.SubtotalBsS = subtotalBsS;
            receivable.OriginalUSD = PricingCalculator.ToUSD(subtotalBsS, Rate, 4);
            receivable.BalanceUSD = receivable.OriginalUSD;
            receivable.OriginalBsS = subtotalBsS;
            await h.SalesDb.SaveChangesAsync();
            return (sale.Id, item.Id);
        }

        var (exactSaleId, exactItemId) = await SeedEffectiveSaleAsync(0.813m, 40.65m);
        var (stepSaleId, stepItemId) = await SeedEffectiveSaleAsync(0.81m, 45.00m);

        var exactPreview = await h.ReturnService.PreviewReturnAsync(exactSaleId, new PreviewSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.CxCDebtReductionOnly,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = exactItemId, GoodConditionQty = 1m } }
        });
        var stepPreview = await h.ReturnService.PreviewReturnAsync(stepSaleId, new PreviewSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.CxCDebtReductionOnly,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = stepItemId, GoodConditionQty = 1m } }
        });

        Assert.Equal(PricingCalculator.ToUSD(40.65m, Rate, 4), exactPreview.TotalReturnedUsd);
        Assert.Equal(0.8130m, exactPreview.TotalReturnedUsd);
        Assert.Equal(0.9000m, stepPreview.TotalReturnedUsd);
    }

    [Fact]
    public async Task Execute_CashRefundDualCop_NonCashLastPayment_RoutesToCopCashMethod()
    {
        using var h = new CashRefundHarness();
        SetDualProfile(h, "COP");
        await AddCashPaymentMethodAsync(h, 3, "Efectivo COP", "COP");
        var (_, _, admin, _, _, sale, receivable) = await h.SeedCxcAsync(paidUsd: 0m, balanceUsd: 30m);
        await AddInitialSalePaymentAsync(h, sale, 20m, 1000m, Rate, paymentMethodId: 2);
        receivable.OriginalUSD = 10m;
        receivable.BalanceUSD = 0m;
        receivable.OriginalBsS = 500m;
        await h.SalesDb.SaveChangesAsync();
        await h.OpenDrawerWithBsSAsync(2000m);

        var res = await h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 3m), admin.Id, admin.Id);

        Assert.Equal(20m, res.CashRefundedUsd);
        Assert.Equal(1000m, res.CashRefundedBsS);
        var cashTx = await h.SalesDb.CashTransactions.AsNoTracking().SingleAsync(t => t.Id == res.CashTransactionId!.Value);
        Assert.Equal(CashTransactionSource.CreditRefund, cashTx.Source);
        Assert.Equal(3, cashTx.PaymentMethodId);
        Assert.Equal("COP", cashTx.CurrencyCode);
        Assert.Equal(1000m, cashTx.AmountLocal);
        Assert.Equal(20m, cashTx.AmountUsd);
    }

    [Fact]
    public async Task Execute_CashRefundDualCop_UsdCashLastPayment_SnapshotsUsdCurrency()
    {
        using var h = new CashRefundHarness();
        SetDualProfile(h, "COP");
        await AddCashPaymentMethodAsync(h, 4, "Efectivo USD", "USD");
        var (_, cust, admin, _, _, sale, receivable) = await h.SeedCxcAsync(paidUsd: 0m, balanceUsd: 30m);
        await AddCxCPaymentAsync(h, cust, receivable, admin.Id, 20m, Rate, paymentMethodId: 4, DateTime.UtcNow.AddDays(-1));
        receivable.BalanceUSD = 0m;
        await h.SalesDb.SaveChangesAsync();
        await h.Drawer.OpenSessionAsync(2000m, Rate, openingBalanceUsd: 100m);

        var res = await h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 2m), admin.Id, admin.Id);

        Assert.Equal(20m, res.CashRefundedUsd);
        Assert.Equal(1000m, res.CashRefundedBsS);
        var cashTx = await h.SalesDb.CashTransactions.AsNoTracking().SingleAsync(t => t.Id == res.CashTransactionId!.Value);
        Assert.Equal(CashTransactionSource.CreditRefund, cashTx.Source);
        Assert.Equal(4, cashTx.PaymentMethodId);
        Assert.Equal("USD", cashTx.CurrencyCode);
        Assert.Equal(20m, cashTx.AmountUsd);
        Assert.Equal(1000m, cashTx.AmountLocal);
    }

    [Fact]
    public async Task Execute_CashRefundDualCopWithoutCopCashMethod_FailsClosedNamingCop()
    {
        using var h = new CashRefundHarness();
        SetDualProfile(h, "COP");
        var (_, _, admin, _, _, sale, receivable) = await h.SeedCxcAsync(paidUsd: 0m, balanceUsd: 30m);
        await AddInitialSalePaymentAsync(h, sale, 20m, 1000m, Rate, paymentMethodId: 2);
        receivable.OriginalUSD = 10m;
        receivable.BalanceUSD = 0m;
        receivable.OriginalBsS = 500m;
        await h.SalesDb.SaveChangesAsync();
        await h.OpenDrawerWithBsSAsync(2000m);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 3m), admin.Id, admin.Id));

        Assert.Contains("COP", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Bs.S", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("isponible", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(await h.SalesDb.SalesReturns.AsNoTracking().AnyAsync());
        Assert.False(await h.SalesDb.CashTransactions.AsNoTracking().AnyAsync(t => t.Source == CashTransactionSource.CreditRefund));
        Assert.Equal(0m, (await h.SalesDb.Receivables.AsNoTracking().SingleAsync(r => r.Id == receivable.Id)).BalanceUSD);
    }

    [Fact]
    public async Task Execute_CashRefundDualCop_WhenCopDrawerCannotCoverRefund_MessageNamesCop()
    {
        using var h = new CashRefundHarness();
        SetDualProfile(h, "COP");
        await AddCashPaymentMethodAsync(h, 3, "Efectivo COP", "COP");
        var (_, _, admin, _, _, sale, receivable) = await h.SeedCxcAsync(paidUsd: 0m, balanceUsd: 30m);
        await AddInitialSalePaymentAsync(h, sale, 20m, 1000m, Rate, paymentMethodId: 2);
        receivable.OriginalUSD = 10m;
        receivable.BalanceUSD = 0m;
        receivable.OriginalBsS = 500m;
        await h.SalesDb.SaveChangesAsync();
        await h.OpenDrawerWithBsSAsync(100m);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 3m), admin.Id, admin.Id));

        Assert.Contains("COP", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Bs.S", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("isponible", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(await h.SalesDb.SalesReturns.AsNoTracking().AnyAsync());
        Assert.False(await h.SalesDb.CashTransactions.AsNoTracking().AnyAsync(t => t.Source == CashTransactionSource.CreditRefund));
    }

    [Fact]
    public async Task Execute_ReturnValidation_OverCumulativeForeignItemAndInvalidLinesRejected()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync(paidUsd: 0m, balanceUsd: 30m);
        var (_, _, _, _, _, otherSale, _) = await h.SeedCxcAsync(paidUsd: 0m, balanceUsd: 30m);

        var first = await h.ReturnService.ExecuteReturnAsync(sale.Id, DebtOnlyRequest(sale, 1m), admin.Id, admin.Id);
        Assert.Equal(10m, first.CxcDebtReducedUsd);

        // 1 already returned + 3 requested > 3 sold.
        var overCumulative = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(sale.Id, DebtOnlyRequest(sale, 3m), admin.Id, admin.Id));
        Assert.Contains("cantidad devuelta", overCumulative.Message, StringComparison.OrdinalIgnoreCase);

        // Foreign line: item of another sale.
        var foreignRequest = new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.CxCDebtReductionOnly,
            ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = otherSale.Items.Single().Id, GoodConditionQty = 1m } }
        };
        var foreignEx = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(sale.Id, foreignRequest, admin.Id, admin.Id));
        Assert.Contains("no pertenece", foreignEx.Message, StringComparison.OrdinalIgnoreCase);

        // Invalid lines: zero quantity, duplicated line, empty detail.
        await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(sale.Id, DebtOnlyRequest(sale, 0m), admin.Id, admin.Id));

        var duplicateRequest = new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.CxCDebtReductionOnly,
            ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
            Items =
            {
                new SalesReturnLineRequest { OriginalOrderItemId = sale.Items.Single().Id, GoodConditionQty = 1m },
                new SalesReturnLineRequest { OriginalOrderItemId = sale.Items.Single().Id, GoodConditionQty = 1m }
            }
        };
        await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(sale.Id, duplicateRequest, admin.Id, admin.Id));

        var emptyRequest = new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.CxCDebtReductionOnly,
            ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError
        };
        await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(sale.Id, emptyRequest, admin.Id, admin.Id));

        Assert.Equal(1, await h.SalesDb.SalesReturns.AsNoTracking().CountAsync(r => r.OriginalOrderId == sale.Id));
    }

    [Fact]
    public async Task Execute_CashRefundIdempotentReplayAcrossDifferentSale_IsRejected()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync(paidUsd: 30m, balanceUsd: 0m);
        var (_, _, _, _, _, otherSale, _) = await h.SeedCxcAsync(paidUsd: 30m, balanceUsd: 0m);
        await h.OpenDrawerWithBsSAsync(2000m);
        string key = "cash-refund-cross-sale-1";

        var first = await h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 2m, key), admin.Id, admin.Id);
        Assert.False(first.IsReplay);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            h.ReturnService.ExecuteReturnAsync(otherSale.Id, CashRefundRequest(otherSale, 2m, key), admin.Id, admin.Id));
        Assert.Contains("idempotencia", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, await h.SalesDb.SalesReturns.AsNoTracking().CountAsync());
        Assert.Equal(1, await h.SalesDb.CashTransactions.AsNoTracking().CountAsync(t => t.Source == CashTransactionSource.CreditRefund));
    }

    [Fact]
    public async Task CancelCreditSale_AfterDebtReductionReturn_IsBlocked()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync(paidUsd: 0m, balanceUsd: 30m);

        await h.ReturnService.ExecuteReturnAsync(sale.Id, DebtOnlyRequest(sale, 1m), admin.Id, admin.Id);

        var inventoryService = new InventoryService(
            h.InventoryDb,
            cache: new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));
        var salesService = new SalesService(
            h.SalesDb,
            inventoryService,
            Mock.Of<IDomainEventDispatcher>(),
            h.Drawer,
            h.Settings.Object,
            creditService: new CreditService(h.SalesDb),
            monetaryProfileService: h.MonetaryProfile.Object);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            salesService.CancelCreditSaleAsync(sale.Id, "Anulación tras devolución", actingUserId: admin.Id));
        Assert.Contains("devoluciones", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(SaleStatus.Completed, (await h.SalesDb.Sales.AsNoTracking().SingleAsync(s => s.Id == sale.Id)).Status);
    }

    [Fact]
    public async Task Execute_CashRefundMixedSale_NetsDailyClosureExpectedTotalsByPaymentMethod()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, receivable) = await h.SeedCxcAsync(paidUsd: 0m, balanceUsd: 30m);
        // Shift order mirrors production: open drawer first, then collect payments inside the
        // session window (the closure expected-totals window anchors at session opening).
        await h.OpenDrawerWithBsSAsync(2000m);
        await AddInitialSalePaymentAsync(h, sale, 20m, 1000m, Rate, paymentMethodId: BsCashMethodId, createdAtUtc: DateTime.UtcNow);
        receivable.OriginalUSD = 10m;
        receivable.BalanceUSD = 0m;
        receivable.OriginalBsS = 500m;
        await h.SalesDb.SaveChangesAsync();

        var (_, _, _, _, _, otherSale, _) = await h.SeedCxcAsync(paidUsd: 0m, balanceUsd: 30m);
        await AddInitialSalePaymentAsync(h, otherSale, 10m, 500m, Rate, paymentMethodId: 2, createdAtUtc: DateTime.UtcNow);

        var closureService = DailyClosureTestHelper.CreateService(h.SalesDb);
        var before = await closureService.GetExpectedTotalsByPaymentMethodAsync(DateTime.UtcNow);
        Assert.Equal(1000m, before.Single(t => t.PaymentMethodId == BsCashMethodId).ExpectedAmountBsS);
        Assert.Equal(500m, before.Single(t => t.PaymentMethodId == 2).ExpectedAmountBsS);
        var res = await h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 3m), admin.Id, admin.Id);
        Assert.Equal(20m, res.CashRefundedUsd);
        Assert.Equal(1000m, res.CashRefundedBsS);

        var after = await closureService.GetExpectedTotalsByPaymentMethodAsync(DateTime.UtcNow);
        Assert.Equal(0m, after.Single(t => t.PaymentMethodId == BsCashMethodId).ExpectedAmountBsS);
        Assert.Equal(500m, after.Single(t => t.PaymentMethodId == 2).ExpectedAmountBsS);
    }

    [Fact]
    public async Task Execute_CashRefundOnSaleWithoutReceivable_RefundsNetInitialPayment()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, receivable) = await h.SeedCxcAsync(paidUsd: 0m, balanceUsd: 30m);
        await AddInitialSalePaymentAsync(h, sale, 20m, 1000m, Rate, paymentMethodId: BsCashMethodId);
        h.SalesDb.Receivables.Remove(receivable);
        await h.SalesDb.SaveChangesAsync();
        await h.OpenDrawerWithBsSAsync(2000m);

        var res = await h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 2m), admin.Id, admin.Id);

        Assert.Equal(20m, res.CashRefundedUsd);
        Assert.Equal(1000m, res.CashRefundedBsS);
        var cashTx = await h.SalesDb.CashTransactions.AsNoTracking().SingleAsync(t => t.Id == res.CashTransactionId!.Value);
        Assert.Equal(CashTransactionSource.CreditRefund, cashTx.Source);
        Assert.Equal(BsCashMethodId, cashTx.PaymentMethodId);
    }

    // S4/S5 durable probe: a historical pre-unification cash refund (legacy engine
    // cash-out row) already consumed the whole net-received amount, so the unified
    // engine must reject a second cash refund instead of paying twice.
    [Fact]
    public async Task Execute_SecondCashRefundAfterLegacyEngineRefund_NetCapExhausted_RejectsWithoutDoublePay()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync(paidUsd: 20m, balanceUsd: 0m); // received $20, settled, 3 x $10
        var session = await h.OpenDrawerWithBsSAsync(2000m);
        // Historical pre-unification refund already paid the full $20 net received.
        h.SalesDb.CashTransactions.Add(new CashTransaction
        {
            SessionId = session.Id, Type = CashTransactionType.Expense,
            Source = CashTransactionSource.CreditRefund, AmountUsd = 20m,
            ExchangeRate = Rate, AmountLocal = 1000m, IsPhysicalCash = true,
            Description = $"Reembolso devolución [{sale.InvoiceNumber}] venta N° {sale.InvoiceNumber}",
            TransactionTime = DateTime.UtcNow, SaleId = sale.Id,
            PaymentMethodId = BsCashMethodId, CurrencyCode = "Bs.S"
        });
        await h.SalesDb.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 2m), admin.Id, admin.Id));
        Assert.Contains("excedente", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(await h.SalesDb.SalesReturns.AsNoTracking().AnyAsync());
        Assert.Equal(1, await h.SalesDb.CashTransactions.AsNoTracking()
            .CountAsync(t => t.Source == CashTransactionSource.CreditRefund));
        Assert.Equal(0m, (await h.SalesDb.Receivables.AsNoTracking().SingleAsync(r => r.SaleId == sale.Id)).BalanceUSD);
    }

    // ---- Money Refund Wave 1: strict OpenDebtUsd == 0 gate (cash and electronic) ----

    private const int ElectronicMethodId = 90;

    [Fact]
    public async Task Execute_MoneyRefundWithOpenDebt_ElectronicAlsoRejectedWithGateMessage()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync(); // $10 open debt
        await AddElectronicPaymentMethodAsync(h, ElectronicMethodId, "Transferencia / Pago Móvil", "Bs.S");
        await h.OpenDrawerWithBsSAsync(2000m);

        var returnable = await h.ReturnService.GetReturnableSaleAsync(sale.Id);
        Assert.Equal(10m, returnable.OpenDebtUsd);
        Assert.False(returnable.CanRefundMoney);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(
                sale.Id,
                CashRefundRequest(sale, 2m, refundPayoutMethodId: ElectronicMethodId, refundReferenceNumber: "REF-1"),
                admin.Id, admin.Id));
        Assert.Equal(
            "Las ventas a crédito con deuda pendiente solo permiten rebaja de deuda; no admiten devolución de dinero.",
            ex.Message);
        Assert.False(await h.SalesDb.SalesReturns.AsNoTracking().AnyAsync());
        Assert.False(await h.SalesDb.CashTransactions.AsNoTracking().AnyAsync(t => t.Source == CashTransactionSource.CreditRefund));
    }

    [Fact]
    public async Task Execute_ElectronicRefund_SkipsLiquidityStampsPayoutAndAppearsInDailyClosureAudit()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync(paidUsd: 30m, balanceUsd: 0m);
        await AddElectronicPaymentMethodAsync(h, ElectronicMethodId, "Transferencia / Pago Móvil", "Bs.S");
        // Drawer holds only Bs.S 100: a physical payout of Bs.S 1000 would fail liquidity,
        // the electronic channel must skip that check (but still take the session lock).
        var session = await h.OpenDrawerWithBsSAsync(100m);

        var res = await h.ReturnService.ExecuteReturnAsync(
            sale.Id,
            CashRefundRequest(sale, 2m, refundPayoutMethodId: ElectronicMethodId, refundReferenceNumber: "  REF-900  "),
            admin.Id, admin.Id);

        Assert.Equal(20m, res.RefundedUsd);
        Assert.Equal(1000m, res.RefundedLocal);
        Assert.Equal(ElectronicMethodId, res.RefundPayoutMethodId);
        Assert.Equal("Transferencia / Pago Móvil", res.RefundPayoutMethodName);
        Assert.Equal("Bs.S", res.RefundCurrencyCode);
        Assert.Equal("REF-900", res.RefundReferenceNumber);
        Assert.False(res.RefundIsPhysicalCash);
        Assert.Equal(admin.Id, res.AuthorizedByUserId);

        var cashTx = await h.SalesDb.CashTransactions.AsNoTracking()
            .SingleAsync(t => t.Id == res.CashTransactionId!.Value);
        Assert.Equal(CashTransactionType.Expense, cashTx.Type);
        Assert.Equal(CashTransactionSource.CreditRefund, cashTx.Source);
        Assert.False(cashTx.IsPhysicalCash);
        Assert.Equal("REF-900", cashTx.ReferenceNumber);
        Assert.Equal(ElectronicMethodId, cashTx.PaymentMethodId);
        Assert.Contains($"[{res.ReturnNumber}]", cashTx.Description, StringComparison.Ordinal);
        Assert.Contains("Ref: REF-900", cashTx.Description, StringComparison.Ordinal);

        var persistedReturn = await h.SalesDb.SalesReturns.AsNoTracking().SingleAsync(r => r.Id == res.Id);
        Assert.Equal(session.Id, persistedReturn.CashShiftId);
        Assert.Equal(cashTx.Id, persistedReturn.RefundCashTransactionId);
        Assert.Equal(20m, persistedReturn.RefundedUsd);
        Assert.False(persistedReturn.RefundIsPhysicalCash);

        // Physical drawer ledger stays untouched by the electronic payout.
        Assert.Equal(100m, await h.Drawer.GetPhysicalBalanceAsync(session.Id, PettyCashCurrency.BsS));

        var closureTotals = await DailyClosureTestHelper.CreateService(h.SalesDb)
            .GetExpectedTotalsByPaymentMethodAsync(DateTime.UtcNow);
        // Strict Payments vs Refunds separation: the electronic refund never nets the method row
        // negative; incoming-only expected stays 0 and the payout is reported separately.
        Assert.Equal(0m, closureTotals.Single(t => t.PaymentMethodId == ElectronicMethodId).ExpectedAmountBsS);
        Assert.Equal(0m, closureTotals.Single(t => t.PaymentMethodId == BsCashMethodId).ExpectedAmountBsS);

        // DEV PDF renders the electronic channel + reference.
        var ticket = await h.ReturnService.GetReturnTicketDataAsync(res.Id);
        Assert.NotNull(ticket);
        Assert.False(ticket!.RefundIsPhysicalCash);
        string pdfText = DecodePdfText(SalesReturnReceiptPdfGenerator.BuildPdf(ticket, MoneyDisplayFormat.Venezuelan));
        Assert.Contains("Pago electrónico · sin egreso físico de caja", pdfText, StringComparison.Ordinal);
        Assert.Contains("Ref: REF-900", pdfText, StringComparison.Ordinal);

        // Daily Closure exposes the dedicated ElectronicRefunds audit surface. The closure is
        // seeded persisted (the SQLite harness cannot run the PG drawer rollover) and read
        // back through GetClosureAsync, which rebuilds the audit window from the closure date.
        var closureEntity = new DailyClosure
        {
            ClosureDate = DateTime.UtcNow,
            UserId = admin.Id.ToString(),
            ExchangeRate = Rate,
            TotalExpectedBsS = 0m,
            TotalActualBsS = 100m,
            TotalDifferenceBsS = 100m,
            Details =
            {
                new ClosureDetail
                {
                    PaymentMethodId = BsCashMethodId,
                    PaymentMethodName = "Cash",
                    ExpectedAmountBsS = 0m,
                    ActualAmountBsS = 100m,
                    DifferenceBsS = 100m
                }
            }
        };
        h.SalesDb.DailyClosures.Add(closureEntity);
        await h.SalesDb.SaveChangesAsync();
        var closureService = DailyClosureTestHelper.CreateService(h.SalesDb);
        var loaded = await closureService.GetClosureAsync(closureEntity.Id);

        var electronicRefund = Assert.Single(loaded!.ElectronicRefunds!);
        Assert.Equal(res.ReturnNumber, electronicRefund.ReturnNumber);
        Assert.Equal(sale.Id, electronicRefund.SaleId);
        Assert.Equal("Transferencia / Pago Móvil", electronicRefund.RefundPayoutMethodName);
        Assert.Equal("Bs.S", electronicRefund.RefundCurrencyCode);
        Assert.Equal("REF-900", electronicRefund.RefundReferenceNumber);
        // Wave 2 alias bindings resolve to the same snapshot.
        Assert.Equal("Transferencia / Pago Móvil", electronicRefund.PaymentMethodName);
        Assert.Equal("REF-900", electronicRefund.ReferenceNumber);
        Assert.Equal(1000m, electronicRefund.Amount);
        Assert.Equal(20m, electronicRefund.RefundedUsd);
        Assert.Equal(1000m, electronicRefund.RefundedLocal);
        Assert.Equal(admin.Name, electronicRefund.CashierName);
        Assert.Equal(admin.Name, electronicRefund.AuthorizedByUserName);

        string receiptText = DailyClosureService.GenerateReceiptContent(loaded);
        Assert.Contains("DEVOLUCIONES ELECTRÓNICAS", receiptText, StringComparison.Ordinal);
        Assert.Contains("Ref: REF-900", receiptText, StringComparison.Ordinal);
    }

    // DEV PDF Minor #4: an electronic payout whose method is not a transfer (e.g. Zelle) must
    // keep its own method name and the neutral channel label, never a hardcoded transfer label.
    [Fact]
    public void DevPdf_ElectronicRefundWithZelleMethod_RendersMethodNameAndNeutralChannel()
    {
        var ticket = new SalesReturnTicketDto
        {
            ReturnId = 77,
            ReturnNumber = "DEV-00077",
            OriginalOrderId = 11,
            CreatedAtUtc = DateTime.UtcNow,
            CashierName = "Cajero Uno",
            CustomerName = "Ana Pérez",
            CustomerCedula = "V-12345678",
            ResolutionLabel = "Reembolso de dinero",
            ReasonLabel = "Error de compra",
            TotalReturnedBsS = 1000m,
            TotalReturnedUsd = 20m,
            RefundedLocal = 1000m,
            RefundedUsd = 20m,
            RefundIsPhysicalCash = false,
            RefundPayoutMethodName = "Zelle",
            RefundCurrencyCode = "USD",
            RefundReferenceNumber = "ZELLE-900"
        };

        string pdfText = DecodePdfText(SalesReturnReceiptPdfGenerator.BuildPdf(ticket, MoneyDisplayFormat.Venezuelan));

        Assert.Contains("REEMBOLSO DE DINERO (Zelle)", pdfText, StringComparison.Ordinal);
        Assert.Contains("Pago electrónico · sin egreso físico de caja", pdfText, StringComparison.Ordinal);
        Assert.Contains("Ref: ZELLE-900", pdfText, StringComparison.Ordinal);
        Assert.DoesNotContain("Transferencia / Pago Movil", pdfText, StringComparison.Ordinal);
    }

    // The hand-rolled PDF writer encodes WinAnsi accents as octal escapes (\363 = ó); decode
    // them (and the \( \) \\ literal escapes) so assertions can read the rendered text.
    private static string DecodePdfText(byte[] pdfBytes)
    {
        string raw = Encoding.ASCII.GetString(pdfBytes);
        var decoded = new System.Text.StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '\\' && i + 1 < raw.Length)
            {
                char next = raw[i + 1];
                if (next is >= '0' and <= '7' && i + 3 < raw.Length
                    && raw[i + 2] is >= '0' and <= '7' && raw[i + 3] is >= '0' and <= '7')
                {
                    decoded.Append((char)Convert.ToInt32(raw.Substring(i + 1, 3), 8));
                    i += 3;
                    continue;
                }

                if (next is '(' or ')' or '\\')
                {
                    decoded.Append(next);
                    i++;
                    continue;
                }
            }

            decoded.Append(raw[i]);
        }

        return decoded.ToString();
    }

    [Fact]
    public async Task Execute_ElectronicRefund_WithoutRequiredReference_IsRejected()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync(paidUsd: 30m, balanceUsd: 0m);
        await AddElectronicPaymentMethodAsync(h, ElectronicMethodId, "Transferencia / Pago Móvil", "Bs.S");
        await h.OpenDrawerWithBsSAsync(2000m);

        var missing = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(
                sale.Id,
                CashRefundRequest(sale, 1m, refundPayoutMethodId: ElectronicMethodId),
                admin.Id, admin.Id));
        Assert.Contains("requiere un número de referencia", missing.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Transferencia / Pago Móvil", missing.Message, StringComparison.Ordinal);

        var blank = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(
                sale.Id,
                CashRefundRequest(sale, 1m, refundPayoutMethodId: ElectronicMethodId, refundReferenceNumber: "   "),
                admin.Id, admin.Id));
        Assert.Contains("requiere un número de referencia", blank.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Transferencia / Pago Móvil", blank.Message, StringComparison.Ordinal);

        Assert.False(await h.SalesDb.SalesReturns.AsNoTracking().AnyAsync());
        Assert.False(await h.SalesDb.CashTransactions.AsNoTracking().AnyAsync(t => t.Source == CashTransactionSource.CreditRefund));
    }

    [Fact]
    public async Task Execute_MoneyRefund_WithDisallowedInactiveOrWrongCurrencyMethod_IsRejected()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync(paidUsd: 30m, balanceUsd: 0m);
        await AddElectronicPaymentMethodAsync(h, 91, "Transferencia Inactiva", "Bs.S", isActive: false);
        await AddElectronicPaymentMethodAsync(h, 92, "Transferencia EUR", "EUR", requiresReference: false);
        await h.OpenDrawerWithBsSAsync(2000m);

        // Card (seeded Id 2) has AllowsRefundPayout = false and AllowForRefund = false:
        // the new configurable flag is evaluated first (S17), so it reports its own message.
        var card = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(
                sale.Id,
                CashRefundRequest(sale, 1m, refundPayoutMethodId: 2, refundReferenceNumber: "REF-1"),
                admin.Id, admin.Id));
        Assert.Equal("El método de pago 'Card' no está habilitado para devoluciones o reembolsos.", card.Message);

        var inactive = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(
                sale.Id,
                CashRefundRequest(sale, 1m, refundPayoutMethodId: 91, refundReferenceNumber: "REF-1"),
                admin.Id, admin.Id));
        Assert.Contains("no admite reembolso de dinero", inactive.Message, StringComparison.OrdinalIgnoreCase);

        // EUR is outside the active Dual USD/VES profile.
        var wrongCurrency = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(
                sale.Id,
                CashRefundRequest(sale, 1m, refundPayoutMethodId: 92),
                admin.Id, admin.Id));
        Assert.Contains("perfil monetario", wrongCurrency.Message, StringComparison.OrdinalIgnoreCase);

        var missing = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(
                sale.Id,
                CashRefundRequest(sale, 1m, refundPayoutMethodId: 999),
                admin.Id, admin.Id));
        Assert.Contains("no existe", missing.Message, StringComparison.OrdinalIgnoreCase);

        Assert.False(await h.SalesDb.SalesReturns.AsNoTracking().AnyAsync());
    }

    [Fact]
    public async Task Execute_MoneyRefund_WithAllowForRefundFalse_IsRejectedWithExactMessage()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync(paidUsd: 30m, balanceUsd: 0m);
        await AddElectronicPaymentMethodAsync(h, 94, "Biopago", "Bs.S", allowForRefund: false);
        await h.OpenDrawerWithBsSAsync(2000m);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(
                sale.Id,
                CashRefundRequest(sale, 2m, refundPayoutMethodId: 94, refundReferenceNumber: "REF-1"),
                admin.Id, admin.Id));

        Assert.Equal("El método de pago 'Biopago' no está habilitado para devoluciones o reembolsos.", ex.Message);
        Assert.False(await h.SalesDb.SalesReturns.AsNoTracking().AnyAsync());
        Assert.False(await h.SalesDb.CashTransactions.AsNoTracking().AnyAsync(t => t.Source == CashTransactionSource.CreditRefund));
    }

    [Fact]
    public async Task Execute_MoneyRefund_WithBothRefundGuardsFalse_ReportsTheNewFlagMessageFirst()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync(paidUsd: 30m, balanceUsd: 0m);
        await AddElectronicPaymentMethodAsync(
            h, 95, "Punto Tarjeta", "Bs.S", allowsRefundPayout: false, allowForRefund: false);
        await h.OpenDrawerWithBsSAsync(2000m);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(
                sale.Id,
                CashRefundRequest(sale, 2m, refundPayoutMethodId: 95, refundReferenceNumber: "REF-1"),
                admin.Id, admin.Id));

        Assert.Equal("El método de pago 'Punto Tarjeta' no está habilitado para devoluciones o reembolsos.", ex.Message);
        Assert.DoesNotContain("no admite reembolso", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(await h.SalesDb.SalesReturns.AsNoTracking().AnyAsync());
    }

    [Fact]
    public async Task Execute_LegacyPhysicalRefundRoute_WithAllowForRefundFalse_IsRejected()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync(paidUsd: 30m, balanceUsd: 0m);
        var cashMethod = await h.SalesDb.PaymentMethods.SingleAsync(m => m.Id == BsCashMethodId);
        cashMethod.AllowForRefund = false;
        await h.SalesDb.SaveChangesAsync();
        await h.OpenDrawerWithBsSAsync(2000m);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(
                sale.Id,
                CashRefundRequest(sale, 2m),
                admin.Id, admin.Id));

        Assert.Equal("El método de pago 'Cash' no está habilitado para devoluciones o reembolsos.", ex.Message);
        Assert.False(await h.SalesDb.SalesReturns.AsNoTracking().AnyAsync());
    }

    [Fact]
    public async Task Execute_ExplicitPhysicalPayoutMethod_StillEnforcesLiquidity()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync(paidUsd: 30m, balanceUsd: 0m);
        await h.OpenDrawerWithBsSAsync(100m);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            h.ReturnService.ExecuteReturnAsync(
                sale.Id,
                CashRefundRequest(sale, 2m, refundPayoutMethodId: BsCashMethodId),
                admin.Id, admin.Id));
        Assert.Contains("insuficiente", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("isponible", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(await h.SalesDb.SalesReturns.AsNoTracking().AnyAsync());
    }

    [Fact]
    public async Task Execute_ElectronicRefund_SingleUsdProfile_PaysUsdPayoutPartialReturn()
    {
        using var h = new CashRefundHarness();
        SetSingleProfile(h, "USD");
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync(paidUsd: 30m, balanceUsd: 0m);
        await AddElectronicPaymentMethodAsync(h, 93, "Transferencia USD", "USD", requiresReference: false);
        await h.Drawer.OpenSessionAsync(2000m, Rate, openingBalanceUsd: 100m);

        var preview = await h.ReturnService.PreviewReturnAsync(sale.Id, new PreviewSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
            RefundPayoutMethodId = 93,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = sale.Items.Single().Id, GoodConditionQty = 1m } }
        });
        Assert.True(preview.CanRefundMoney);
        Assert.Equal("USD", preview.RefundCurrencyCode);
        Assert.False(preview.RefundIsPhysicalCash);
        Assert.Equal(10m, preview.RefundedUsd);
        Assert.Equal(500m, preview.RefundedLocal);

        var res = await h.ReturnService.ExecuteReturnAsync(
            sale.Id,
            CashRefundRequest(sale, 1m, refundPayoutMethodId: 93),
            admin.Id, admin.Id);

        Assert.Equal(10m, res.RefundedUsd);
        Assert.Equal(500m, res.RefundedLocal);
        Assert.Equal("USD", res.RefundCurrencyCode);
        Assert.False(res.RefundIsPhysicalCash);
        var cashTx = await h.SalesDb.CashTransactions.AsNoTracking()
            .SingleAsync(t => t.Id == res.CashTransactionId!.Value);
        Assert.Equal("USD", cashTx.CurrencyCode);
        Assert.False(cashTx.IsPhysicalCash);
        Assert.Null(cashTx.ReferenceNumber);
    }

    [Fact]
    public async Task Execute_SecondElectronicRefund_NetCapUsesRefundedUsdWithoutDoubleCounting()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync(paidUsd: 20m, balanceUsd: 0m);
        await AddElectronicPaymentMethodAsync(h, ElectronicMethodId, "Transferencia / Pago Móvil", "Bs.S");
        var session = await h.OpenDrawerWithBsSAsync(100m);

        var first = await h.ReturnService.ExecuteReturnAsync(
            sale.Id,
            CashRefundRequest(sale, 1m, refundPayoutMethodId: ElectronicMethodId, refundReferenceNumber: "REF-A"),
            admin.Id, admin.Id);
        Assert.Equal(10m, first.RefundedUsd);

        // Net received $20 minus the linked RefundedUsd $10 leaves $10: a second payout of
        // $10 succeeds only if the cap REPLACES (never adds) the linked drawer term.
        var second = await h.ReturnService.ExecuteReturnAsync(
            sale.Id,
            CashRefundRequest(sale, 1m, refundPayoutMethodId: ElectronicMethodId, refundReferenceNumber: "REF-B"),
            admin.Id, admin.Id);
        Assert.Equal(10m, second.RefundedUsd);

        var exhausted = await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(
                sale.Id,
                CashRefundRequest(sale, 1m, refundPayoutMethodId: ElectronicMethodId, refundReferenceNumber: "REF-C"),
                admin.Id, admin.Id));
        Assert.Contains("excedente", exhausted.Message, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(2, await h.SalesDb.SalesReturns.AsNoTracking().CountAsync());
        Assert.Equal(2, await h.SalesDb.CashTransactions.AsNoTracking()
            .CountAsync(t => t.Source == CashTransactionSource.CreditRefund));
        Assert.Equal(100m, await h.Drawer.GetPhysicalBalanceAsync(session.Id, PettyCashCurrency.BsS));
    }
}
