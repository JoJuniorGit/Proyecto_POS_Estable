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

    private static CreateSalesReturnRequest CashRefundRequest(Sale sale, decimal qty, string? idempotencyKey = null) => new()
    {
        ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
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

        Assert.Equal(20m, preview.TotalReturnedUsd);
        Assert.Equal(10m, preview.CxcDebtReducedUsd);
        Assert.Equal(0m, preview.OpenDebtAfterUsd);
        Assert.Equal(10m, preview.EligibleCashRefundUsd);
        Assert.Equal(500m, preview.EligibleCashRefundBsS);
    }

    [Fact]
    public async Task Preview_CashRefundCappedAtVerifiedReceived_ShowsOnlyNetPaid()
    {
        using var h = new CashRefundHarness();
        var (_, _, _, _, _, sale, _) = await h.SeedCxcAsync(paidUsd: 5m, balanceUsd: 10m);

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

        Assert.Equal(5m, preview.EligibleCashRefundUsd);
        Assert.Equal(250m, preview.EligibleCashRefundBsS);
    }

    [Fact]
    public async Task Execute_CashRefundCxCExcess_CreatesPhysicalCashOutAndReducesDebtAndDrawer()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync();
        var session = await h.OpenDrawerWithBsSAsync(2000m);
        Assert.Equal(2000m, await h.Drawer.GetPhysicalBalanceAsync(session.Id, PettyCashCurrency.BsS));

        var res = await h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 2m), admin.Id, admin.Id);

        Assert.Equal(SalesReturnResolutionType.CxCDebtReductionWithCashRefund, res.ResolutionType);
        Assert.Equal(10m, res.CxcDebtReducedUsd);
        Assert.Equal(0m, res.OpenDebtAfterUsd);
        Assert.Equal(10m, res.CashRefundedUsd);
        Assert.Equal(500m, res.CashRefundedBsS);
        Assert.Equal(Rate, res.CashRefundRate);
        Assert.NotNull(res.CashTransactionId);

        var cashTx = await h.SalesDb.CashTransactions.AsNoTracking()
            .SingleAsync(t => t.Id == res.CashTransactionId!.Value);
        Assert.Equal(CashTransactionType.Expense, cashTx.Type);
        Assert.Equal(CashTransactionSource.CreditRefund, cashTx.Source);
        Assert.True(cashTx.IsPhysicalCash);
        Assert.Equal(10m, cashTx.AmountUsd);
        Assert.Equal(500m, cashTx.AmountLocal);
        Assert.Equal(Rate, cashTx.ExchangeRate);
        Assert.Equal(BsCashMethodId, cashTx.PaymentMethodId);
        Assert.Equal("Bs.S", cashTx.CurrencyCode);
        Assert.Equal(sale.Id, cashTx.SaleId);
        Assert.Contains(res.ReturnNumber, cashTx.Description, StringComparison.Ordinal);

        Assert.Equal(1500m, await h.Drawer.GetPhysicalBalanceAsync(session.Id, PettyCashCurrency.BsS));

        var receivableAfter = await h.SalesDb.Receivables.AsNoTracking().SingleAsync(r => r.SaleId == sale.Id);
        Assert.Equal(0m, receivableAfter.BalanceUSD);
        Assert.Equal(ReceivableStatus.Pagada, receivableAfter.Status);

        var ticket = await h.ReturnService.GetReturnTicketDataAsync(res.Id);
        Assert.NotNull(ticket);
        Assert.Equal(10m, ticket!.CxcDebtReducedUsd);
        Assert.Equal(10m, ticket.CashRefundedUsd);
        Assert.Equal(500m, ticket.CashRefundedBsS);

        string pdfText = Encoding.ASCII.GetString(SalesReturnReceiptPdfGenerator.BuildPdf(ticket, MoneyDisplayFormat.Venezuelan));
        Assert.Contains("REEMBOLSO EN EFECTIVO", pdfText, StringComparison.Ordinal);
        Assert.Contains("500,00", pdfText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Execute_CashRefundCappedAtVerifiedReceived_RefundsOnlyNetPaidExcess()
    {
        using var h = new CashRefundHarness();
        // Only $5 was actually received although the returned value exceeds the $10 balance by $10.
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync(paidUsd: 5m, balanceUsd: 10m);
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
        var (_, _, _, cashier, _, sale, _) = await h.SeedCxcAsync();
        await h.OpenDrawerWithBsSAsync(2000m);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 2m), cashier.Id, authorizedByUserId: null));

        Assert.False(await h.SalesDb.SalesReturns.AsNoTracking().AnyAsync());
        Assert.False(await h.SalesDb.CashTransactions.AsNoTracking().AnyAsync(t => t.Source == CashTransactionSource.CreditRefund));
        var receivableAfter = await h.SalesDb.Receivables.AsNoTracking().SingleAsync(r => r.SaleId == sale.Id);
        Assert.Equal(10m, receivableAfter.BalanceUSD);
    }

    [Fact]
    public async Task Execute_CashRefundByCashierWithValidSupervisorToken_Succeeds()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, cashier, _, sale, _) = await h.SeedCxcAsync();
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

        Assert.Equal(10m, res.CashRefundedUsd);
        Assert.Equal(admin.Id, res.AuthorizedByUserId);
    }

    [Fact]
    public async Task Execute_CashRefundWithClosedDrawer_IsRejected()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 2m), admin.Id, admin.Id));
        Assert.Contains("sesión de caja", ex.Message, StringComparison.OrdinalIgnoreCase);

        Assert.False(await h.SalesDb.SalesReturns.AsNoTracking().AnyAsync());
        var receivableAfter = await h.SalesDb.Receivables.AsNoTracking().SingleAsync(r => r.SaleId == sale.Id);
        Assert.Equal(10m, receivableAfter.BalanceUSD);
    }

    [Fact]
    public async Task Execute_CashRefundWithInsufficientPhysicalCash_IsRejectedAndRollsBack()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync();
        await h.OpenDrawerWithBsSAsync(100m);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 2m), admin.Id, admin.Id));
        Assert.Contains("insuficiente", ex.Message, StringComparison.OrdinalIgnoreCase);

        Assert.False(await h.SalesDb.SalesReturns.AsNoTracking().AnyAsync());
        Assert.False(await h.SalesDb.CashTransactions.AsNoTracking().AnyAsync(t => t.Source == CashTransactionSource.CreditRefund));
        var receivableAfter = await h.SalesDb.Receivables.AsNoTracking().SingleAsync(r => r.SaleId == sale.Id);
        Assert.Equal(10m, receivableAfter.BalanceUSD);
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
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync();
        var session = await h.OpenDrawerWithBsSAsync(2000m);
        string key = "cash-refund-replay-1";

        var first = await h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 2m, key), admin.Id, admin.Id);
        var second = await h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 2m, key), admin.Id, admin.Id);

        Assert.False(first.IsReplay);
        Assert.True(second.IsReplay);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(10m, second.CashRefundedUsd);
        Assert.Equal(1, await h.SalesDb.CashTransactions.AsNoTracking().CountAsync(t => t.Source == CashTransactionSource.CreditRefund));
        Assert.Equal(1500m, await h.Drawer.GetPhysicalBalanceAsync(session.Id, PettyCashCurrency.BsS));
    }

    [Fact]
    public async Task Execute_CashRefundWithoutExcess_IsRejected()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync();
        await h.OpenDrawerWithBsSAsync(2000m);

        // Returning 1 unit ($10) exactly settles the $10 balance: no verified excess to refund.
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
        receivable.BalanceUSD = 10m;
        await h.SalesDb.SaveChangesAsync();
        await h.OpenDrawerWithBsSAsync(2000m);

        var res = await h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 2m), admin.Id, admin.Id);

        Assert.Equal(10m, res.CashRefundedUsd);
        Assert.Equal(600m, res.CashRefundedBsS);
        Assert.Equal(60m, res.CashRefundRate);
        Assert.Equal(SaleStatus.Completed, (await h.SalesDb.Sales.AsNoTracking().SingleAsync(s => s.Id == sale.Id)).Status);
        var cashTx = await h.SalesDb.CashTransactions.AsNoTracking().SingleAsync(t => t.Id == res.CashTransactionId!.Value);
        Assert.Equal(60m, cashTx.ExchangeRate);
        Assert.Equal(600m, cashTx.AmountLocal);
    }

    [Fact]
    public async Task Execute_CashRefundMixedSale_InitialPaymentRefundedViaPhysicalLocalCashAtSalePaymentRate()
    {
        using var h = new CashRefundHarness();
        var (_, _, admin, _, _, sale, receivable) = await h.SeedCxcAsync(paidUsd: 0m, balanceUsd: 30m);
        // Mixed sale: $20 down payment by Card (method 2, non-cash), $10 financed.
        await AddInitialSalePaymentAsync(h, sale, 20m, 1000m, Rate, paymentMethodId: 2);
        receivable.OriginalUSD = 10m;
        receivable.BalanceUSD = 10m;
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
    public async Task Execute_CashRefundAfterPhase2DebtReduction_ExcludesVoidedPaymentsFromNetReceivedCap()
    {
        using var h = new CashRefundHarness();
        var (_, cust, admin, _, _, sale, receivable) = await h.SeedCxcAsync(paidUsd: 0m, balanceUsd: 30m);
        // Valid $15 received (balance $15) plus a voided $15 allocation that must not count.
        await AddCxCPaymentAsync(h, cust, receivable, admin.Id, 15m, Rate, BsCashMethodId, DateTime.UtcNow.AddDays(-1));
        await AddCxCPaymentAsync(h, cust, receivable, admin.Id, 15m, Rate, BsCashMethodId, DateTime.UtcNow.AddHours(-1), voided: true);
        receivable.BalanceUSD = 15m;
        await h.SalesDb.SaveChangesAsync();
        await h.OpenDrawerWithBsSAsync(2000m);

        // Phase-2 style debt-only return of 1 unit: cumulative guard must see it.
        var phase2 = await h.ReturnService.ExecuteReturnAsync(sale.Id, DebtOnlyRequest(sale, 1m), admin.Id, admin.Id);
        Assert.Equal(10m, phase2.CxcDebtReducedUsd);

        // 1 already returned + 3 requested > 3 sold: cumulative guard sees the phase-2 return.
        await Assert.ThrowsAsync<ArgumentException>(() =>
            h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 3m), admin.Id, admin.Id));

        var preview = await h.ReturnService.PreviewReturnAsync(sale.Id, new PreviewSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = sale.Items.Single().Id, GoodConditionQty = 1m } }
        });
        Assert.Equal(5m, preview.EligibleCashRefundUsd);
        Assert.Equal(250m, preview.EligibleCashRefundBsS);

        var res = await h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 1m), admin.Id, admin.Id);
        Assert.Equal(5m, res.CashRefundedUsd);
        Assert.Equal(250m, res.CashRefundedBsS);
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
        receivable.BalanceUSD = 10m;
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
        receivable.BalanceUSD = 10m;
        await h.SalesDb.SaveChangesAsync();
        await h.Drawer.OpenSessionAsync(2000m, Rate, openingBalanceUsd: 100m);

        var res = await h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 2m), admin.Id, admin.Id);

        Assert.Equal(10m, res.CashRefundedUsd);
        var cashTx = await h.SalesDb.CashTransactions.AsNoTracking().SingleAsync(t => t.Id == res.CashTransactionId!.Value);
        Assert.Equal(CashTransactionSource.CreditRefund, cashTx.Source);
        Assert.Equal(4, cashTx.PaymentMethodId);
        Assert.Equal("USD", cashTx.CurrencyCode);
        Assert.Equal(10m, cashTx.AmountUsd);
        Assert.Equal(500m, cashTx.AmountLocal);
    }

    [Fact]
    public async Task Execute_CashRefundDualCopWithoutCopCashMethod_FailsClosedNamingCop()
    {
        using var h = new CashRefundHarness();
        SetDualProfile(h, "COP");
        var (_, _, admin, _, _, sale, receivable) = await h.SeedCxcAsync(paidUsd: 0m, balanceUsd: 30m);
        await AddInitialSalePaymentAsync(h, sale, 20m, 1000m, Rate, paymentMethodId: 2);
        receivable.OriginalUSD = 10m;
        receivable.BalanceUSD = 10m;
        receivable.OriginalBsS = 500m;
        await h.SalesDb.SaveChangesAsync();
        await h.OpenDrawerWithBsSAsync(2000m);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 3m), admin.Id, admin.Id));

        Assert.Contains("COP", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Bs.S", ex.Message, StringComparison.Ordinal);
        Assert.False(await h.SalesDb.SalesReturns.AsNoTracking().AnyAsync());
        Assert.False(await h.SalesDb.CashTransactions.AsNoTracking().AnyAsync(t => t.Source == CashTransactionSource.CreditRefund));
        Assert.Equal(10m, (await h.SalesDb.Receivables.AsNoTracking().SingleAsync(r => r.Id == receivable.Id)).BalanceUSD);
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
        receivable.BalanceUSD = 10m;
        receivable.OriginalBsS = 500m;
        await h.SalesDb.SaveChangesAsync();
        await h.OpenDrawerWithBsSAsync(100m);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            h.ReturnService.ExecuteReturnAsync(sale.Id, CashRefundRequest(sale, 3m), admin.Id, admin.Id));

        Assert.Contains("COP", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Bs.S", ex.Message, StringComparison.Ordinal);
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
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync();
        var (_, _, _, _, _, otherSale, _) = await h.SeedCxcAsync();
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
        receivable.BalanceUSD = 10m;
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
        var (_, _, admin, _, _, sale, _) = await h.SeedCxcAsync(); // received $20, balance $10, 3 x $10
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
        Assert.Equal(10m, (await h.SalesDb.Receivables.AsNoTracking().SingleAsync(r => r.SaleId == sale.Id)).BalanceUSD);
    }
}
