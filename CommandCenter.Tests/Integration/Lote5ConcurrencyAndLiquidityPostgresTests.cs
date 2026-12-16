using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Core.Events;
using Microsoft.EntityFrameworkCore;
using Moq;
using Npgsql;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// Lote 5: pruebas de concurrencia e integridad real contra PostgreSQL 18 (carril
/// <see cref="PostgresTestLane"/>): anulaciones CxC sin liquidez o sobre Anulada/devolución,
/// pagos de &lt;= 4 Bs.S a tasa 850, depósitos concurrentes en HoldSaleAsync, cierre/rollover
/// concurrente con venta en efectivo, Single-USD en Caja Chica y Retiro de Anticipo, reintentos
/// idempotentes concurrentes en Devoluciones y Anticipos, y factura_number_seq intacta en rollbacks.
/// </summary>
[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public sealed class Lote5ConcurrencyAndLiquidityPostgresTests
{
    private const decimal Rate = 50m;

    private static InventoryDbContext CreateInventoryDb(IsolatedPostgresDatabase database) =>
        new(new DbContextOptionsBuilder<InventoryDbContext>().UseNpgsql(database.ConnectionString).Options);

    private static Mock<IMonetaryProfileService> ProfileMock(bool singleUsd = false)
    {
        var mock = new Mock<IMonetaryProfileService>();
        mock.Setup(p => p.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            singleUsd
                ? new MonetaryProfileDto
                {
                    Mode = MonetaryMode.Single,
                    PrimaryCurrencyCode = "USD",
                    PrimaryCurrencySymbol = "$",
                    IsConfigured = true
                }
                : new MonetaryProfileDto
                {
                    Mode = MonetaryMode.Dual,
                    PrimaryCurrencyCode = "USD",
                    PrimaryCurrencySymbol = "$",
                    SecondaryCurrencyCode = "VES",
                    SecondaryCurrencySymbol = "Bs.S",
                    IsConfigured = true
                });
        return mock;
    }

    private static Mock<ISystemSettingsService> SettingsMock()
    {
        var values = new Dictionary<string, string?>
        {
            [SettingKeys.Returns.ReturnWindowDays] = "0",
            [SettingKeys.CustomerCredit.AdvanceExpirationDays] = "0",
            [SettingKeys.AllowNegativeStock] = "False",
            [SettingKeys.Pricing.DefaultCashBsRoundingRule] = "ExactMath"
        };
        var mock = new Mock<ISystemSettingsService>();
        mock.Setup(s => s.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string k) => values.GetValueOrDefault(k));
        mock.Setup(s => s.GetSettingsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> keys, CancellationToken _) => keys.Distinct().ToDictionary(k => k, k => values.GetValueOrDefault(k)));
        return mock;
    }

    private static async Task SeedRateAsync(InventoryDbContext invDb, decimal rate)
    {
        var today = TimeZoneHelper.GetVenezuelaDate();
        var row = await invDb.ExchangeRateHistory.FirstOrDefaultAsync(r => r.Date == today);
        if (row is null)
        {
            invDb.ExchangeRateHistory.Add(new ExchangeRateHistory { Date = today, Rate = rate, UpdatedAt = DateTime.UtcNow });
        }
        else
        {
            row.Rate = rate;
            row.UpdatedAt = DateTime.UtcNow;
        }
        await invDb.SaveChangesAsync();
    }

    private static async Task<(Product Prod, Customer Customer, User Admin)> SeedCoreAsync(
        SalesDbContext salesDb,
        InventoryDbContext invDb,
        decimal priceUsd = 10m,
        decimal rate = Rate,
        decimal stock = 20m,
        decimal creditLimit = 500m)
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var prod = new Product
        {
            SKU = "PG5-" + suffix,
            Name = "Prod PG5 " + suffix,
            CostPriceUSD = priceUsd * 0.6m,
            PriceUSD = priceUsd,
            PriceRetailUSD = priceUsd,
            PriceBsS = Math.Round(priceUsd * rate, 2),
            StockQuantity = stock,
            IsActive = true
        };
        invDb.Products.Add(prod);
        await invDb.SaveChangesAsync();

        var customer = new Customer
        {
            CedulaOrRif = "V-" + Random.Shared.Next(10000000, 99999999),
            Name = "Cliente PG5 " + suffix,
            Phone = "04141112233",
            IsDefault = false,
            IsActive = true,
            IsCreditEnabled = true,
            CreditLimitUSD = creditLimit,
            PaymentTermDays = 10,
            CreditGraceDays = 0
        };
        var admin = new User
        {
            Name = "adm_" + suffix,
            Username = "adm_" + suffix,
            FullName = "Admin PG5",
            Cedula = "A-" + suffix,
            PasswordHash = "x",
            Role = UserRole.Admin,
            IsActive = true
        };
        salesDb.Customers.Add(customer);
        salesDb.Users.Add(admin);
        await salesDb.SaveChangesAsync();
        return (prod, customer, admin);
    }

    private static (SalesService Sales, SalesReturnService Returns, CustomerCreditService Credit, CashDrawerService Drawer, PettyCashService PettyCash) BuildStack(
        SalesDbContext salesDb,
        InventoryDbContext invDb,
        bool singleUsd = false,
        decimal rate = Rate)
    {
        var invService = new InventoryService(invDb);
        var settings = SettingsMock().Object;
        var profile = ProfileMock(singleUsd).Object;
        var rateProvider = new Mock<ITodayExchangeRateProvider>();
        rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(rate);

        var drawer = new CashDrawerService(salesDb, profile);
        var credit = new CustomerCreditService(salesDb, drawer, invService, settings, profile);
        var sales = new SalesService(salesDb, invService, Mock.Of<IDomainEventDispatcher>(), drawer, settings, customerCreditService: credit, creditService: new CreditService(salesDb), monetaryProfileService: profile);
        var returns = new SalesReturnService(salesDb, invService, drawer, credit, settings, profile, todayRateProvider: rateProvider.Object);
        var petty = new PettyCashService(salesDb, drawer, invService, settings, monetaryProfileService: profile);
        return (sales, returns, credit, drawer, petty);
    }

    private static async Task<long> GetInvoiceSequenceLastValueAsync(string connectionString)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT last_value, is_called FROM factura_number_seq", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        await reader.ReadAsync();
        long lastValue = reader.GetInt64(0);
        bool isCalled = reader.GetBoolean(1);
        return isCalled ? lastValue : 0L;
    }

    // ------------------------------------------------------------------
    // 1. CxC Void liquidity + post-return / Anulada & Returned statuses
    // ------------------------------------------------------------------

    [Fact]
    public async Task VoidCreditPayment_EnforcesCashLiquidity_And_ReturnUpdatesOverdueAndAnuladaInPostgres()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true, applyInventoryMigrations: true);
        await using var salesDb = database.CreateSalesDbContext();
        await using var invDb = CreateInventoryDb(database);
        await SeedRateAsync(invDb, Rate);
        var (prod, customer, admin) = await SeedCoreAsync(salesDb, invDb, priceUsd: 20m);

        var (sales, returns, _, drawer, _) = BuildStack(salesDb, invDb);
        await drawer.OpenSessionAsync(0m, Rate, openingBalanceUsd: 10m); // 0 Bs.S, $10 USD

        var saleDto = await sales.StartSaleAsync(admin.Id);
        await sales.UpdateSaleCustomerAsync(saleDto.Id, customer.Id);
        await sales.AddItemAsync(saleDto.Id, prod.Id, 1m, Rate); // $20 USD
        await sales.CompleteCreditSaleAsync(saleDto.Id, new CreditSaleRequest { ExchangeRate = Rate }, admin.Id);

        // Abono en efectivo Bs.S por $5 USD = 250 Bs.S
        var pay = await sales.RegisterCreditPaymentAsync(new CreditPaymentRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = 2,
            AmountUSD = 5m
        }, admin.Id);

        // Retirar los 250 Bs.S de gaveta dejando saldo Bs.S insuficiente para anular
        await drawer.AddTransactionAsync(
            (await drawer.GetActiveSessionHeaderAsync())!.Id,
            CashTransactionType.Expense,
            CashTransactionSource.CashOut,
            amountLocal: 250m,
            amountUsd: 5m,
            exchangeRate: Rate,
            description: "Salida Bs.S");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sales.VoidCreditPaymentAsync(pay.PaymentId, "Sin efectivo local", admin.Id));

        // Venta 2 vencida sin abonos -> parcial queda Vencida, total queda Anulada
        var sOverdue = new Sale
        {
            InvoiceNumber = 91002,
            CustomerId = customer.Id,
            CustomerName = customer.Name,
            CustomerCedula = customer.CedulaOrRif,
            CashierId = admin.Id,
            Date = DateTime.UtcNow.AddDays(-20),
            Status = SaleStatus.Completed,
            SaleType = SaleType.Merchandise,
            DeliveryStatus = SaleDeliveryStatus.Delivered,
            AppliedRate = Rate,
            Subtotal = 40m,
            TotalUSD = 40m,
            SubtotalBsS = 2000m,
            TotalBsS = 2000m,
            FinalPaidAmountBsS = 0m,
            Items = { new SaleItem { ProductId = prod.Id, ProductName = prod.Name, Quantity = 2m, DeliveredQuantity = 2m, UnitPrice = 20m, UnitPriceBsS = 1000m, Subtotal = 40m, SubtotalBsS = 2000m } }
        };
        salesDb.Sales.Add(sOverdue);
        await salesDb.SaveChangesAsync();
        var overdueItem = sOverdue.Items.First();

        var recOverdue = new Receivable
        {
            SaleId = sOverdue.Id,
            CustomerId = customer.Id,
            OriginalUSD = 40m,
            BalanceUSD = 40m,
            OriginalBsS = 2000m,
            HistoricalRate = Rate,
            IssuedAtUtc = DateTime.UtcNow.AddDays(-20),
            DueDateUtc = DateTime.UtcNow.AddDays(-5),
            Status = ReceivableStatus.Vencida
        };
        salesDb.Receivables.Add(recOverdue);
        await salesDb.SaveChangesAsync();

        await returns.ExecuteReturnAsync(sOverdue.Id, new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.CxCDebtReductionOnly,
            ReasonCategory = SalesReturnReasonCategory.DefectiveOrDamaged,
            Notes = "Parcial PG",
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = overdueItem.Id, GoodConditionQty = 1m } }
        }, admin.Id);
        Assert.Equal(ReceivableStatus.Vencida, (await salesDb.Receivables.AsNoTracking().SingleAsync(r => r.Id == recOverdue.Id)).Status);

        await returns.ExecuteReturnAsync(sOverdue.Id, new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.CxCDebtReductionOnly,
            ReasonCategory = SalesReturnReasonCategory.DefectiveOrDamaged,
            Notes = "Total PG",
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = overdueItem.Id, GoodConditionQty = 1m } }
        }, admin.Id);
        Assert.Equal(ReceivableStatus.Anulada, (await salesDb.Receivables.AsNoTracking().SingleAsync(r => r.Id == recOverdue.Id)).Status);
    }

    // ------------------------------------------------------------------
    // 2. Small <= 4 Bs.S cash payments at BCV 850 persisted in Postgres
    // ------------------------------------------------------------------

    [Fact]
    public async Task SmallCashPayment_4BsAtBcv850_PersistsInSalePaymentsAndCashTransactionsInPostgres()
    {
        const decimal highRate = 850m;
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true, applyInventoryMigrations: true);
        await using var salesDb = database.CreateSalesDbContext();
        await using var invDb = CreateInventoryDb(database);
        await SeedRateAsync(invDb, highRate);
        var (prod, _, admin) = await SeedCoreAsync(salesDb, invDb, priceUsd: 0.0047m, rate: highRate);

        var (sales, _, _, drawer, _) = BuildStack(salesDb, invDb, rate: highRate);
        await drawer.OpenSessionAsync(100m, highRate, openingBalanceUsd: 10m);

        var s = await sales.StartSaleAsync(admin.Id);
        await sales.AddItemAsync(s.Id, prod.Id, 1m, highRate);
        int invoice = await sales.CompleteSaleAsync(s.Id, highRate, new[] { new PaymentInfo(2, 0m, 4.00m, null) });
        Assert.True(invoice > 0);

        var payment = await salesDb.SalePayments.AsNoTracking().SingleAsync(p => p.SaleId == s.Id);
        Assert.Equal(4.00m, payment.AmountBsS);
        var cash = await salesDb.CashTransactions.AsNoTracking().SingleAsync(t => t.SaleId == s.Id && t.Type == CashTransactionType.Income);
        Assert.Equal(4.00m, cash.AmountLocal);
    }

    // ------------------------------------------------------------------
    // 3. Concurrent HoldSaleAsync deposits serialized cleanly
    // ------------------------------------------------------------------

    [Fact]
    public async Task ConcurrentHoldSaleAsync_TwoDepositsSameSale_SerializesWithoutCorruption()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true, applyInventoryMigrations: true);
        int saleId;
        int customerId;
        int adminId;

        await using (var setupSales = database.CreateSalesDbContext())
        await using (var setupInv = CreateInventoryDb(database))
        {
            await SeedRateAsync(setupInv, Rate);
            var (prod, customer, admin) = await SeedCoreAsync(setupSales, setupInv, priceUsd: 20m); // $20 = 1000 Bs.S
            var (sales, _, _, drawer, _) = BuildStack(setupSales, setupInv);
            await drawer.OpenSessionAsync(5000m, Rate, openingBalanceUsd: 100m);

            var started = await sales.StartSaleAsync(admin.Id);
            await sales.AddItemAsync(started.Id, prod.Id, 1m, Rate);
            saleId = started.Id;
            customerId = customer.Id;
            adminId = admin.Id;
        }

        var barrier = new SemaphoreSlim(0, 2);
        async Task<(bool Succeeded, SaleDto? Sale, Exception? Error)> RunDepositAsync(string key, decimal usd, decimal bss)
        {
            await using var txSales = database.CreateSalesDbContext();
            await using var txInv = CreateInventoryDb(database);
            var (sales, _, _, _, _) = BuildStack(txSales, txInv);
            await barrier.WaitAsync();
            try
            {
                var dto = await sales.HoldSaleAsync(saleId, new HoldSaleRequestDto
                {
                    CustomerId = customerId,
                    ExchangeRate = Rate,
                    InitialPayment = new AddPaymentRequestDto
                    {
                        PaymentMethodId = 3,
                        AmountUSD = usd,
                        AmountBsS = bss,
                        ExchangeRate = Rate,
                        ReferenceNumber = key
                    }
                }, actingUserId: adminId);
                return (true, dto, null);
            }
            catch (Exception ex)
            {
                return (false, null, ex);
            }
        }

        var t1 = RunDepositAsync("CONC-1", 10m, 500m);
        var t2 = RunDepositAsync("CONC-2", 10m, 500m);
        barrier.Release(2);
        var results = await Task.WhenAll(t1, t2);

        // El advisory lock serializa: el primero pasa Pending -> OnHold; el segundo re-lee OnHold sin reclamo y falla limpiamente.
        Assert.Equal(1, results.Count(r => r.Succeeded));
        Assert.Equal(1, results.Count(r => !r.Succeeded && r.Error is Sales.Module.Exceptions.HoldNotClaimedException));

        await using (var midVerify = database.CreateSalesDbContext())
        {
            var midSale = await midVerify.Sales.AsNoTracking().Include(s => s.Payments).SingleAsync(s => s.Id == saleId);
            Assert.Equal(SaleStatus.OnHold, midSale.Status);
            Assert.Single(midSale.Payments);
            Assert.Equal(500m, midSale.Payments.Sum(p => p.AmountBsS));
            Assert.Null(midSale.InvoiceNumber);
        }

        // Tras reclamar formalmente el pedido OnHold, el segundo abono completa la venta sin corrupción
        await using (var finishSales = database.CreateSalesDbContext())
        await using (var finishInv = CreateInventoryDb(database))
        {
            var (sales, _, _, _, _) = BuildStack(finishSales, finishInv);
            await sales.ClaimSaleAsync(saleId, SaleClaimAction.Checkout, adminId);
            await sales.HoldSaleAsync(saleId, new HoldSaleRequestDto
            {
                CustomerId = customerId,
                ExchangeRate = Rate,
                InitialPayment = new AddPaymentRequestDto
                {
                    PaymentMethodId = 3,
                    AmountUSD = 10m,
                    AmountBsS = 500m,
                    ExchangeRate = Rate,
                    ReferenceNumber = "CONC-FINAL"
                }
            }, actingUserId: adminId);
        }

        await using var verify = database.CreateSalesDbContext();
        var finalSale = await verify.Sales.AsNoTracking().Include(s => s.Payments).SingleAsync(s => s.Id == saleId);
        Assert.Equal(SaleStatus.Completed, finalSale.Status);
        Assert.Equal(2, finalSale.Payments.Count);
        Assert.Equal(1000m, finalSale.Payments.Sum(p => p.AmountBsS));
        Assert.NotNull(finalSale.InvoiceNumber);
    }

    // ------------------------------------------------------------------
    // 4. Concurrent Rollover + Cash Sale serialized & Closing excluded
    // ------------------------------------------------------------------

    [Fact]
    public async Task ConcurrentDailyClosureRolloverAndCashSale_SerializesAndPreservesCarryover()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true, applyInventoryMigrations: true);
        int saleId;
        int adminId;

        await using (var setupSales = database.CreateSalesDbContext())
        await using (var setupInv = CreateInventoryDb(database))
        {
            await SeedRateAsync(setupInv, Rate);
            var (prod, _, admin) = await SeedCoreAsync(setupSales, setupInv, priceUsd: 10m); // 500 Bs.S
            var (sales, _, _, drawer, _) = BuildStack(setupSales, setupInv);
            await drawer.OpenSessionAsync(1000m, Rate, openingBalanceUsd: 20m);

            var started = await sales.StartSaleAsync(admin.Id);
            await sales.AddItemAsync(started.Id, prod.Id, 1m, Rate);
            saleId = started.Id;
            adminId = admin.Id;
        }

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tSale = Task.Run(async () =>
        {
            await gate.Task;
            await using var sDb = database.CreateSalesDbContext();
            await using var iDb = CreateInventoryDb(database);
            var (sales, _, _, _, _) = BuildStack(sDb, iDb);
            try
            {
                await sales.CompleteSaleAsync(saleId, Rate, new[] { new PaymentInfo(2, 10m, 500m, null) });
                return true;
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("cerrada", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        });

        var tClosure = Task.Run(async () =>
        {
            await gate.Task;
            await using var cDb = database.CreateSalesDbContext();
            var settings = SettingsMock().Object;
            var profile = ProfileMock().Object;
            var rateProvider = new Mock<ITodayExchangeRateProvider>();
            rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);
            var drawer = new CashDrawerService(cDb, profile);
            var closureService = new DailyClosureService(cDb, rateProvider.Object, drawer, settings, profile);
            var expectedTotals = await closureService.GetExpectedTotalsByPaymentMethodAsync(DateTime.UtcNow);

            // Lote 20: el cierre declara el efectivo CONTADO por método (fondo inicial + ventas),
            // no el esperado de turno. El rollover abre la sesión siguiente con ese conteo.
            var activeSession = await drawer.GetActiveSessionHeaderAsync();
            var physicalBalances = activeSession is null
                ? Array.Empty<PhysicalMethodBalanceDto>()
                : (await drawer.GetPhysicalMethodBalancesAsync(activeSession.Id)).ToArray();
            var declarations = expectedTotals.Select(e =>
            {
                var physical = physicalBalances.FirstOrDefault(b => b.PaymentMethodId == e.PaymentMethodId);
                decimal actualBsS = physical is null
                    ? e.ExpectedAmountBsS
                    : string.Equals(physical.CurrencyCode, "USD", StringComparison.Ordinal)
                        ? PricingCalculator.RoundToDigital(physical.CurrentBalance * Rate)
                        : physical.CurrentBalance;
                return new DeclaredPaymentAmount(e.PaymentMethodId, actualBsS);
            }).ToList();
            decimal declaredLocal = declarations.First(d => d.PaymentMethodId == 2).Amount;

            var result = await closureService.CreateClosureFromCommandAsync(
                new CreateClosureCommand(DateTime.UtcNow, adminId.ToString(), "Cierre concurrente", declarations),
                CancellationToken.None);
            return (Result: result, DeclaredLocal: declaredLocal);
        });

        gate.SetResult();
        await tSale;
        var (closureResult, declaredLocal) = await tClosure;
        Assert.True(closureResult.ClosureId > 0);

        // La sesión nueva abre con el efectivo contado declarado; el saldo teórico ya no manda.
        await using var verifyDb = database.CreateSalesDbContext();
        var activeAfter = await verifyDb.CashDrawerSessions.AsNoTracking().SingleAsync(s => s.Status == CashDrawerStatus.Open);
        var closedAfter = await verifyDb.CashDrawerSessions.AsNoTracking().SingleAsync(s => s.Status == CashDrawerStatus.Closed);
        var verifyDrawer = new CashDrawerService(verifyDb, ProfileMock().Object);
        decimal newPhysicalLocal = await verifyDrawer.GetPhysicalBalanceAsync(activeAfter.Id, PettyCashCurrency.BsS);
        Assert.Equal(declaredLocal, activeAfter.OpeningBalanceLocal);
        Assert.Equal(declaredLocal, closedAfter.ClosingBalanceLocal);
        Assert.Equal(declaredLocal, newPhysicalLocal);
    }

    // ------------------------------------------------------------------
    // 5. Single-USD PettyCash + RefundAdvanceCashAsync in Postgres
    // ------------------------------------------------------------------

    [Fact]
    public async Task SingleUsdMode_PettyCashAndAdvanceRefund_UseOpeningBalanceLocalInPostgres()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true, applyInventoryMigrations: true);
        await using var salesDb = database.CreateSalesDbContext();
        await using var invDb = CreateInventoryDb(database);
        await SeedRateAsync(invDb, 1m);
        var (_, customer, admin) = await SeedCoreAsync(salesDb, invDb, rate: 1m);

        var (_, _, credit, drawer, pettyCash) = BuildStack(salesDb, invDb, singleUsd: true, rate: 1m);
        var session = await drawer.OpenSessionAsync(100m, 1m, openingBalanceUsd: 0m);

        var expense = await pettyCash.RegisterAsync(new PettyCashExpenseRequest
        {
            Amount = 25m,
            Currency = PettyCashCurrency.Usd,
            Category = PettyCashCategory.FletesAcarreo,
            Concept = "Flete Single-USD PG",
            Beneficiary = "Courier",
            ReferenceNumber = "PG-SUSD-1"
        }, actingUserId: admin.Id, actingRole: UserRole.Admin);
        Assert.Equal(25m, expense.AmountUsd);

        await credit.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = 1,
            Amount = 30m
        }, admin.Id);

        var refund = await credit.RefundAdvanceCashAsync(customer.Id, new RefundCustomerAdvanceRequest
        {
            Currency = "USD",
            Amount = 30m,
            DispensedCashPaymentMethodId = 1,
            Reason = "Retiro Single-USD PG"
        }, admin.Id, admin.Id);
        Assert.Equal(30m, refund.RefundedAmount);
        Assert.Equal(75m, await drawer.GetPhysicalBalanceAsync(session.Id, PettyCashCurrency.Usd));
    }

    // ------------------------------------------------------------------
    // 6. Concurrent same IdempotencyKey in ExecuteReturn & Advances returns replay cleanly
    // ------------------------------------------------------------------

    [Fact]
    public async Task ConcurrentRetriesWithSameIdempotencyKey_InReturnsAndAdvances_ReturnReplayWithout500()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true, applyInventoryMigrations: true);
        int saleId;
        int saleItemId;
        int customerId;
        int adminId;

        await using (var setupSales = database.CreateSalesDbContext())
        await using (var setupInv = CreateInventoryDb(database))
        {
            await SeedRateAsync(setupInv, Rate);
            var (prod, customer, admin) = await SeedCoreAsync(setupSales, setupInv, priceUsd: 20m);
            var (sales, _, _, drawer, _) = BuildStack(setupSales, setupInv);
            await drawer.OpenSessionAsync(5000m, Rate, openingBalanceUsd: 100m);

            var started = await sales.StartSaleAsync(admin.Id);
            await sales.UpdateSaleCustomerAsync(started.Id, customer.Id);
            await sales.AddItemAsync(started.Id, prod.Id, 2m, Rate);
            await sales.CompleteSaleAsync(started.Id, Rate, new[] { new PaymentInfo(2, 40m, 2000m, null) });
            saleId = started.Id;
            saleItemId = await setupSales.SaleItems.AsNoTracking().Where(i => i.SaleId == saleId).Select(i => i.Id).SingleAsync();
            customerId = customer.Id;
            adminId = admin.Id;
        }

        // A. Concurrent ExecuteReturnAsync with identical IdempotencyKey
        var returnGate = new SemaphoreSlim(0, 2);
        async Task<SalesReturnResultDto> RunReturnAsync()
        {
            await using var db = database.CreateSalesDbContext();
            await using var inv = CreateInventoryDb(database);
            var (_, returns, _, _, _) = BuildStack(db, inv);
            await returnGate.WaitAsync();
            return await returns.ExecuteReturnAsync(saleId, new CreateSalesReturnRequest
            {
                ResolutionType = SalesReturnResolutionType.StoreCredit,
                ReasonCategory = SalesReturnReasonCategory.DefectiveOrDamaged,
                Notes = "Concurrent return",
                IdempotencyKey = "RET-CONC-KEY-01",
                Items = { new SalesReturnLineRequest { OriginalOrderItemId = saleItemId, GoodConditionQty = 1m } }
            }, adminId);
        }

        var rt1 = RunReturnAsync();
        var rt2 = RunReturnAsync();
        returnGate.Release(2);
        var retResults = await Task.WhenAll(rt1, rt2);
        Assert.Equal(retResults[0].Id, retResults[1].Id);
        Assert.Equal(1, retResults.Count(r => r.IsReplay));

        // B. Concurrent RegisterAdvanceAsync, RefundAdvanceCashAsync, VoidAdvanceAsync with same IdempotencyKey
        var advGate = new SemaphoreSlim(0, 2);
        async Task<RegisterCustomerAdvanceResultDto> RunRegisterAdvAsync()
        {
            await using var db = database.CreateSalesDbContext();
            await using var inv = CreateInventoryDb(database);
            var (_, _, credit, _, _) = BuildStack(db, inv);
            await advGate.WaitAsync();
            return await credit.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
            {
                CustomerId = customerId,
                PaymentMethodId = 1,
                Amount = 50m,
                IdempotencyKey = "ADV-REG-KEY-01"
            }, adminId);
        }

        var ar1 = RunRegisterAdvAsync();
        var ar2 = RunRegisterAdvAsync();
        advGate.Release(2);
        var advResults = await Task.WhenAll(ar1, ar2);
        Assert.Equal(advResults[0].Lot.Id, advResults[1].Lot.Id);
        Assert.Equal(1, advResults.Count(r => r.IsReplay));

        int lotToVoidId = advResults[0].Lot.Id;
        var voidGate = new SemaphoreSlim(0, 2);
        async Task<VoidCustomerAdvanceResultDto> RunVoidAdvAsync()
        {
            await using var db = database.CreateSalesDbContext();
            await using var inv = CreateInventoryDb(database);
            var (_, _, credit, _, _) = BuildStack(db, inv);
            await voidGate.WaitAsync();
            return await credit.VoidAdvanceAsync(lotToVoidId, new VoidCustomerAdvanceRequest
            {
                Reason = "Anulación concurrente",
                IdempotencyKey = "ADV-VOID-KEY-01"
            }, adminId);
        }

        var vr1 = RunVoidAdvAsync();
        var vr2 = RunVoidAdvAsync();
        voidGate.Release(2);
        var voidResults = await Task.WhenAll(vr1, vr2);
        Assert.Equal(1, voidResults.Count(r => r.IsReplay));

        // Seed fresh USD advance for concurrent RefundAdvanceCashAsync
        await using (var regDb = database.CreateSalesDbContext())
        await using (var regInv = CreateInventoryDb(database))
        {
            var (_, _, credit, _, _) = BuildStack(regDb, regInv);
            await credit.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
            {
                CustomerId = customerId,
                PaymentMethodId = 1,
                Amount = 40m
            }, adminId);
        }

        var refGate = new SemaphoreSlim(0, 2);
        async Task<RefundCustomerAdvanceResultDto> RunRefundAdvAsync()
        {
            await using var db = database.CreateSalesDbContext();
            await using var inv = CreateInventoryDb(database);
            var (_, _, credit, _, _) = BuildStack(db, inv);
            await refGate.WaitAsync();
            return await credit.RefundAdvanceCashAsync(customerId, new RefundCustomerAdvanceRequest
            {
                Currency = "USD",
                Amount = 15m,
                DispensedCashPaymentMethodId = 1,
                Reason = "Retiro concurrente",
                IdempotencyKey = "ADV-REF-KEY-01"
            }, adminId, adminId);
        }

        var rf1 = RunRefundAdvAsync();
        var rf2 = RunRefundAdvAsync();
        refGate.Release(2);
        var refResults = await Task.WhenAll(rf1, rf2);
        Assert.Equal(refResults[0].CashTransactionId, refResults[1].CashTransactionId);
        Assert.Equal(1, refResults.Count(r => r.IsReplay));
    }

    // ------------------------------------------------------------------
    // 7. Over-limit / insufficient-stock rollbacks do NOT burn factura_number_seq
    // ------------------------------------------------------------------

    [Fact]
    public async Task ExpectedRollbacks_CreditOverLimitAndInsufficientStock_DoNotBurnInvoiceSequence()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true, applyInventoryMigrations: true);
        await using var salesDb = database.CreateSalesDbContext();
        await using var invDb = CreateInventoryDb(database);
        await SeedRateAsync(invDb, Rate);
        var (prod, customer, admin) = await SeedCoreAsync(salesDb, invDb, priceUsd: 20m, stock: 2m, creditLimit: 5m);

        var (sales, _, _, drawer, _) = BuildStack(salesDb, invDb);
        await drawer.OpenSessionAsync(1000m, Rate, openingBalanceUsd: 50m);

        // Emitir 1 venta válida primero para inicializar last_value de factura_number_seq (deja 1m stock)
        var baselineSale = await sales.StartSaleAsync(admin.Id);
        await sales.AddItemAsync(baselineSale.Id, prod.Id, 1m, Rate);
        int baselineInvoice = await sales.CompleteSaleAsync(baselineSale.Id, Rate, new[] { new PaymentInfo(2, 20m, 1000m, null) });
        long seqBeforeRollbacks = await GetInvoiceSequenceLastValueAsync(database.ConnectionString);
        Assert.Equal(baselineInvoice, seqBeforeRollbacks);

        // Rollback por stock insuficiente
        var sStock = await sales.StartSaleAsync(admin.Id);
        await sales.AddItemAsync(sStock.Id, prod.Id, 5m, Rate);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sales.CompleteSaleAsync(sStock.Id, Rate, new[] { new PaymentInfo(2, 100m, 5000m, null) }));
        Assert.Equal(seqBeforeRollbacks, await GetInvoiceSequenceLastValueAsync(database.ConnectionString));

        // Rollback por sobregiro de crédito (403 / CreditOverLimitRequiresAuthorizationException).
        // S3 (#13): Admin/Manager completan el sobregiro directo; el rechazo con token aplica al cajero.
        string cashierSuffix = Guid.NewGuid().ToString("N")[..6];
        var cashier = new User
        {
            Name = "cajero_" + cashierSuffix,
            Username = "cajero_" + cashierSuffix,
            FullName = "Cajero PG5",
            Cedula = "C-" + cashierSuffix,
            PasswordHash = "x",
            Role = UserRole.Cashier,
            IsActive = true
        };
        salesDb.Users.Add(cashier);
        await salesDb.SaveChangesAsync();

        var sCredit = await sales.StartSaleAsync(cashier.Id);
        await sales.UpdateSaleCustomerAsync(sCredit.Id, customer.Id);
        await sales.AddItemAsync(sCredit.Id, prod.Id, 1m, Rate); // $20 > cupo $5
        await Assert.ThrowsAsync<CreditOverLimitRequiresAuthorizationException>(() =>
            sales.CompleteCreditSaleAsync(sCredit.Id, new CreditSaleRequest { ExchangeRate = Rate }, cashier.Id));
        Assert.Equal(seqBeforeRollbacks, await GetInvoiceSequenceLastValueAsync(database.ConnectionString));
    }
}
