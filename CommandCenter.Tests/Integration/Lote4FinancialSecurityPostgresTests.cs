using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Backend.API.Services;
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Core.Services;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Core.Events;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// Lote 4: pruebas de integración contra PostgreSQL real aislado por test (carril
/// <see cref="PostgresTestLane"/>) que validan rollback transaccional, límites de reembolso en
/// devolución legacy combinada con Fase 2 y abonos anulados, Arqueo Ciego, aprobación/anulación
/// Admin-only de Caja Chica, validación de pagos de Cambio y anclaje estricto/fail-closed BCV.
/// </summary>
[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public sealed class Lote4FinancialSecurityPostgresTests
{
    private const decimal Rate = 50m;

    private static InventoryDbContext CreateInventoryDb(IsolatedPostgresDatabase database) =>
        new(new DbContextOptionsBuilder<InventoryDbContext>().UseNpgsql(database.ConnectionString).Options);

    private static Mock<IMonetaryProfileService> DualProfileMock()
    {
        var mock = new Mock<IMonetaryProfileService>();
        mock.Setup(p => p.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new MonetaryProfileDto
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

    private static Mock<ISystemSettingsService> DefaultSettingsMock(string? pettyCashThresholdUsd = "50")
    {
        var values = new Dictionary<string, string?>
        {
            [SettingKeys.Returns.ReturnWindowDays] = "0",
            [SettingKeys.CustomerCredit.AdvanceExpirationDays] = "0",
            [SettingKeys.AllowNegativeStock] = "False",
            [SettingKeys.Pricing.DefaultCashBsRoundingRule] = "ExactMath",
            [PettyCashAuthorizationPolicy.ThresholdSettingKey] = pettyCashThresholdUsd
        };

        var mock = new Mock<ISystemSettingsService>();
        mock.Setup(s => s.GetSettingAsync(It.IsAny<string>()))
            .ReturnsAsync((string key) => values.GetValueOrDefault(key));
        mock.Setup(s => s.GetSettingsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> keys, CancellationToken _) =>
                keys.Distinct().ToDictionary(k => k, k => values.GetValueOrDefault(k)));
        return mock;
    }

    private static async Task SeedTodayRateAsync(InventoryDbContext invDb, decimal rate = Rate)
    {
        var today = TimeZoneHelper.GetVenezuelaDate();
        if (!await invDb.ExchangeRateHistory.AnyAsync(r => r.Date == today))
        {
            invDb.ExchangeRateHistory.Add(new ExchangeRateHistory
            {
                Date = today,
                Rate = rate,
                UpdatedAt = DateTime.UtcNow
            });
            await invDb.SaveChangesAsync();
        }
    }

    private static async Task<(Product Prod1, Product Prod2, Customer Customer, User Admin, User Manager, User Cashier)> SeedEntitiesAsync(
        SalesDbContext salesDb,
        InventoryDbContext invDb)
    {
        var prod1 = new Product
        {
            SKU = "PG-L4-1",
            Name = "Harina PG",
            CostPriceUSD = 6m,
            PriceUSD = 10m,
            PriceRetailUSD = 10m,
            PriceBsS = 500m,
            StockQuantity = 25m,
            IsActive = true
        };
        var prod2 = new Product
        {
            SKU = "PG-L4-2",
            Name = "Queso PG",
            CostPriceUSD = 15m,
            PriceUSD = 25m,
            PriceRetailUSD = 25m,
            PriceBsS = 1250m,
            StockQuantity = 25m,
            IsActive = true
        };
        invDb.Products.AddRange(prod1, prod2);
        await invDb.SaveChangesAsync();

        var suffix = Guid.NewGuid().ToString("N")[..6];
        var customer = new Customer
        {
            CedulaOrRif = "V-" + Random.Shared.Next(10000000, 99999999),
            Name = "Cliente PG " + suffix,
            Phone = "04141112233",
            IsDefault = false,
            IsActive = true,
            IsCreditEnabled = true,
            CreditLimitUSD = 500m
        };
        var admin = new User { Name = "adm_" + suffix, Username = "adm_" + suffix, FullName = "Admin PG", Cedula = "A-" + suffix, PasswordHash = "x", Role = UserRole.Admin, IsActive = true };
        var manager = new User { Name = "mgr_" + suffix, Username = "mgr_" + suffix, FullName = "Manager PG", Cedula = "M-" + suffix, PasswordHash = "x", Role = UserRole.Manager, IsActive = true };
        var cashier = new User { Name = "caj_" + suffix, Username = "caj_" + suffix, FullName = "Cashier PG", Cedula = "C-" + suffix, PasswordHash = "x", Role = UserRole.Cashier, IsActive = true };

        salesDb.Customers.Add(customer);
        salesDb.Users.AddRange(admin, manager, cashier);
        await salesDb.SaveChangesAsync();

        return (prod1, prod2, customer, admin, manager, cashier);
    }

    private static (SalesService Sales, SalesReturnService Returns, CustomerCreditService Credit, CashDrawerService Drawer) CreateServices(
        SalesDbContext salesDb,
        InventoryDbContext invDb,
        ISystemSettingsService settings,
        IMonetaryProfileService profile)
    {
        var invService = new InventoryService(invDb);
        var rateProvider = new Mock<ITodayExchangeRateProvider>();
        rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);

        var drawer = new CashDrawerService(salesDb, profile);
        var credit = new CustomerCreditService(salesDb, drawer, invService, settings, profile);
        var sales = new SalesService(salesDb, invService, Mock.Of<IDomainEventDispatcher>(), drawer, settings, customerCreditService: credit, creditService: new CreditService(salesDb), monetaryProfileService: profile);
        var returns = new SalesReturnService(salesDb, invService, drawer, credit, settings, profile, todayRateProvider: rateProvider.Object);
        return (sales, returns, credit, drawer);
    }

    // ------------------------------------------------------------------
    // 1. Checkout & Exchange Overpayment Atomicity + Mixed Cash Change Cap
    // ------------------------------------------------------------------

    [Fact]
    public async Task CheckoutAndExchange_OverpaymentProtection_RollsBackInPostgres_AndCapsMixedChange()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true, applyInventoryMigrations: true);
        await using var salesDb = database.CreateSalesDbContext();
        await using var invDb = CreateInventoryDb(database);
        await SeedTodayRateAsync(invDb);
        var (prod1, prod2, customer, admin, _, _) = await SeedEntitiesAsync(salesDb, invDb);

        var settings = DefaultSettingsMock().Object;
        var profile = DualProfileMock().Object;
        var (salesService, returnService, _, drawer) = CreateServices(salesDb, invDb, settings, profile);

        var session = await drawer.OpenSessionAsync(20000m, Rate, openingBalanceUsd: 200m);

        var walletLot = new CustomerCreditLot
        {
            ReceiptNumber = "PG-ANT-01",
            CustomerId = customer.Id,
            Currency = "VES",
            OriginType = CustomerCreditOriginType.CashAdvance,
            ExchangeRateAtCreation = Rate,
            OriginalAmount = 1500m,
            RemainingAmount = 1500m,
            Status = CustomerCreditLotStatus.Active,
            CreatedByUserId = admin.Id
        };
        salesDb.CustomerCreditLots.Add(walletLot);
        await salesDb.SaveChangesAsync();

        // Checkout: Pago Móvil > total ($12 > $10) -> rechaza y hace rollback sin vuelto ni venta completada
        var s1 = await salesService.StartSaleAsync(admin.Id);
        await salesService.AddItemAsync(s1.Id, prod1.Id, 1m, Rate);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            salesService.CompleteSaleAsync(s1.Id, Rate, new[] { new PaymentInfo(4, 12m, 600m, "PM-PG-OVER") }));

        Assert.Equal(0, await salesDb.CashTransactions.AsNoTracking().CountAsync(t => t.SaleId == s1.Id));

        // Checkout mixto válido: 400 Bs.S tarjeta + 150 Bs.S cash -> vuelto 50 Bs.S <= 150 Bs.S efectivo
        int invoice = await salesService.CompleteSaleAsync(s1.Id, Rate, new[]
        {
            new PaymentInfo(3, 8m, 400m, "POS-PG-1"),
            new PaymentInfo(2, 3m, 150m, null)
        });
        Assert.True(invoice > 0);

        var changeTx = await salesDb.CashTransactions.AsNoTracking()
            .SingleAsync(t => t.SaleId == s1.Id && t.Type == CashTransactionType.Expense);
        Assert.Equal(50m, changeTx.AmountLocal);

        // Exchange: venta completada de 2 unidades ($20) -> devuelve 1 ($10) por prod2 ($25), dif $15 (750 Bs.S)
        var s2 = await salesService.StartSaleAsync(admin.Id);
        await salesService.UpdateSaleCustomerAsync(s2.Id, customer.Id);
        await salesService.AddItemAsync(s2.Id, prod1.Id, 2m, Rate);
        await salesService.CompleteSaleAsync(s2.Id, Rate, new[] { new PaymentInfo(2, 20m, 1000m, null) });
        var origItem = await salesDb.SaleItems.AsNoTracking().FirstAsync(i => i.SaleId == s2.Id);

        // Intento con billetera > diferencia (900 Bs.S > 750 Bs.S) -> rollback completo en Postgres
        await Assert.ThrowsAsync<ArgumentException>(() =>
            returnService.ExecuteReturnAsync(s2.Id, new CreateSalesReturnRequest
            {
                ResolutionType = SalesReturnResolutionType.MerchandiseExchange,
                ReasonCategory = SalesReturnReasonCategory.ProductExchange,
                Notes = "Exceso billetera PG",
                Items = { new SalesReturnLineRequest { OriginalOrderItemId = origItem.Id, GoodConditionQty = 1m } },
                ExchangeOrder = new ReturnExchangeOrderRequest
                {
                    Items = { new ReturnExchangeCartItemRequest { ProductId = prod2.Id, Quantity = 1m } },
                    Payments = { new ReturnExchangePaymentRequest { Amount = 18m, AmountLocal = 900m, CustomerCreditCurrency = "VES" } }
                }
            }, admin.Id));

        await using var verifyDb = database.CreateSalesDbContext();
        Assert.Equal(1500m, (await verifyDb.CustomerCreditLots.AsNoTracking().SingleAsync(l => l.Id == walletLot.Id)).RemainingAmount);
        Assert.Equal(0, await verifyDb.SalesReturns.AsNoTracking().CountAsync());
        Assert.NotEqual(0, session.Id);
    }

    // ------------------------------------------------------------------
    // 2. Legacy credit-return combined with Phase 2 + IsVoided cap
    // ------------------------------------------------------------------

    [Fact]
    public async Task LegacyCreditReturn_RespectsPhase2ReturnedUnits_RequiresReason_AndExcludesVoidedPaymentsInPostgres()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true, applyInventoryMigrations: true);
        await using var salesDb = database.CreateSalesDbContext();
        await using var invDb = CreateInventoryDb(database);
        await SeedTodayRateAsync(invDb);
        var (prod1, _, customer, admin, manager, _) = await SeedEntitiesAsync(salesDb, invDb);

        var (salesService, returnService, _, drawer) = CreateServices(salesDb, invDb, DefaultSettingsMock().Object, DualProfileMock().Object);
        await drawer.OpenSessionAsync(5000m, Rate, openingBalanceUsd: 100m);

        // Venta a crédito de 2 unidades ($20 USD)
        var sale = new Sale
        {
            InvoiceNumber = 77001,
            CustomerId = customer.Id,
            CustomerName = customer.Name,
            CustomerCedula = customer.CedulaOrRif,
            CashierId = admin.Id,
            Date = DateTime.UtcNow,
            Status = SaleStatus.Completed,
            SaleType = SaleType.Merchandise,
            DeliveryStatus = SaleDeliveryStatus.Delivered,
            AppliedRate = Rate,
            Subtotal = 20m,
            TotalUSD = 20m,
            SubtotalBsS = 1000m,
            TotalBsS = 1000m,
            FinalPaidAmountBsS = 0m,
            Items =
            {
                new SaleItem
                {
                    ProductId = prod1.Id,
                    ProductName = prod1.Name,
                    Quantity = 2m,
                    DeliveredQuantity = 2m,
                    UnitPrice = 10m,
                    UnitPriceBsS = 500m,
                    Subtotal = 20m,
                    SubtotalBsS = 1000m,
                    UnitCostUSD = 6m,
                    UnitCostLocal = 300m
                }
            }
        };
        salesDb.Sales.Add(sale);
        await salesDb.SaveChangesAsync();
        var saleItem = sale.Items.First();

        // CxC: abono válido por $5 (deuda queda en $15) + abono anulado por $15 (no cuenta)
        var receivable = new Receivable
        {
            SaleId = sale.Id,
            CustomerId = customer.Id,
            OriginalUSD = 20m,
            BalanceUSD = 15m,
            OriginalBsS = 1000m,
            HistoricalRate = Rate,
            IssuedAtUtc = DateTime.UtcNow,
            DueDateUtc = DateTime.UtcNow.AddDays(15),
            Status = ReceivableStatus.Vigente
        };
        salesDb.Receivables.Add(receivable);
        await salesDb.SaveChangesAsync();

        var validPay = new ReceivablePayment
        {
            CustomerId = customer.Id,
            PaymentMethodId = 2,
            AmountUSD = 5m,
            AmountBsS = 250m,
            PaymentRate = Rate,
            ReceivedAtUtc = DateTime.UtcNow,
            IsVoided = false
        };
        var voidedPay = new ReceivablePayment
        {
            CustomerId = customer.Id,
            PaymentMethodId = 2,
            AmountUSD = 15m,
            AmountBsS = 750m,
            PaymentRate = Rate,
            ReceivedAtUtc = DateTime.UtcNow,
            IsVoided = true,
            VoidedAtUtc = DateTime.UtcNow
        };
        salesDb.ReceivablePayments.AddRange(validPay, voidedPay);
        await salesDb.SaveChangesAsync();

        salesDb.CreditPaymentAllocations.AddRange(
            new CreditPaymentAllocation { ReceivablePaymentId = validPay.Id, ReceivableId = receivable.Id, AmountUSD = 5m, AmountBsS = 250m },
            new CreditPaymentAllocation { ReceivablePaymentId = voidedPay.Id, ReceivableId = receivable.Id, AmountUSD = 15m, AmountBsS = 750m }
        );
        await salesDb.SaveChangesAsync();

        // Fase 2 devuelve 1 unidad ($10 USD) -> reduce deuda de $15 a $5 USD
        var phase2Return = await returnService.ExecuteReturnAsync(sale.Id, new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.CxCDebtReductionOnly,
            ReasonCategory = SalesReturnReasonCategory.DefectiveOrDamaged,
            Notes = "Devolución parcial Fase 2",
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = saleItem.Id, GoodConditionQty = 1m } }
        }, admin.Id);
        Assert.Equal(10m, phase2Return.CxcDebtReducedUsd);

        // Legacy intenta devolver 2 unidades -> bloqueado porque Fase 2 ya devolvió 1 unidad
        var qtyEx = await Assert.ThrowsAsync<ArgumentException>(() =>
            salesService.RegisterCreditReturnAsync(sale.Id, new CreditReturnRequest
            {
                Reason = "Intento doble devolución",
                Items = { new CreditReturnItemRequest { SaleItemId = saleItem.Id, Quantity = 2m } }
            }, actingUserId: manager.Id));
        Assert.Contains("ya devuelta 1", qtyEx.Message);

        // Legacy sin Reason -> bloqueado
        await Assert.ThrowsAsync<ArgumentException>(() =>
            salesService.RegisterCreditReturnAsync(sale.Id, new CreditReturnRequest
            {
                Reason = "   ",
                Items = { new CreditReturnItemRequest { SaleItemId = saleItem.Id, Quantity = 1m } }
            }, actingUserId: manager.Id));

        // Legacy devuelve la 1 unidad restante ($10 USD): $5 saldan CxC restante y $5 exactos de reembolso neto (abono anulado de $15 excluido)
        var legacy = await salesService.RegisterCreditReturnAsync(sale.Id, new CreditReturnRequest
        {
            Reason = "Devolución gerencial segunda unidad",
            Items = { new CreditReturnItemRequest { SaleItemId = saleItem.Id, Quantity = 1m } }
        }, actingUserId: manager.Id);

        Assert.Equal(10m, legacy.ReturnedUSD);
        Assert.Equal(0m, legacy.BalanceAfterUSD);
        Assert.Equal(5m, legacy.RefundedUSD);
        Assert.Equal(250m, legacy.RefundedBsS);
    }

    // ------------------------------------------------------------------
    // 3. Blind Cash Count against real Postgres
    // ------------------------------------------------------------------

    [Fact]
    public async Task BlindCashCount_SanitizesCashierSession_BlocksPhysicalBalances_AndOmitsExpectedInClosureError()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true, applyInventoryMigrations: true);
        await using var salesDb = database.CreateSalesDbContext();
        await using var invDb = CreateInventoryDb(database);
        await SeedTodayRateAsync(invDb);
        var (prod1, _, customer, admin, _, cashier) = await SeedEntitiesAsync(salesDb, invDb);

        var settings = DefaultSettingsMock().Object;
        var profile = DualProfileMock().Object;
        var drawer = new CashDrawerService(salesDb, profile);
        await drawer.OpenSessionAsync(2000m, Rate, openingBalanceUsd: 100m);

        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(u => u.UserId).Returns(cashier.Id.ToString());
        currentUser.SetupGet(u => u.UserRole).Returns(UserRole.Cashier);

        var controller = new CashDrawerController(
            drawer,
            settings,
            new InventoryService(invDb),
            new UserService(salesDb),
            currentUser.Object,
            new TimeZoneProvider(settings),
            new CashAdvanceCoordinator(salesDb, Mock.Of<ISalesService>(), drawer, settings, profile),
            new IdempotencyService(salesDb))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, cashier.Id.ToString()),
                        new Claim(ClaimTypes.Role, "Cashier")
                    }, "mock"))
                }
            }
        };

        var active = await controller.GetActiveSessionAsync(CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(active.Result);
        var sessionDto = Assert.IsType<CashDrawerSessionResponseDto>(ok.Value);
        Assert.Null(sessionDto.ClosingBalanceUsd);
        Assert.Null(sessionDto.CurrencySummaries);
        Assert.Null(sessionDto.PhysicalMethodBalances);

        var methodBalances = await controller.GetPhysicalMethodBalancesAsync(sessionDto.Id, CancellationToken.None);
        Assert.IsType<ForbidResult>(methodBalances.Result);

        // Registrar venta pagada por Punto de Venta (ID 3) y omitir método 3 al cerrar -> sin monto esperado en el error
        var (salesService, _, _, _) = CreateServices(salesDb, invDb, settings, profile);
        var sale = await salesService.StartSaleAsync(admin.Id);
        await salesService.UpdateSaleCustomerAsync(sale.Id, customer.Id);
        await salesService.AddItemAsync(sale.Id, prod1.Id, 1m, Rate);
        await salesService.CompleteSaleAsync(sale.Id, Rate, new[] { new PaymentInfo(3, 10m, 500m, "POS-BLIND") });

        var rateProvider = new Mock<ITodayExchangeRateProvider>();
        rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);
        var closureService = new DailyClosureService(salesDb, rateProvider.Object, drawer, settings, profile);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            closureService.CreateClosureFromCommandAsync(
                new CreateClosureCommand(DateTime.UtcNow, cashier.Id.ToString(), "Cierre ciego", new[] { new DeclaredPaymentAmount(2, 2000m) }),
                CancellationToken.None));

        Assert.DoesNotContain("esperado", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("500.00", ex.Message, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------
    // 4. Petty Cash Manager Bypass Closure against real Postgres
    // ------------------------------------------------------------------

    [Fact]
    public async Task PettyCash_AdminOnlyThresholdAndCancellation_EnforcedEndToEndInPostgres()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true, applyInventoryMigrations: true);
        await using var salesDb = database.CreateSalesDbContext();
        await using var invDb = CreateInventoryDb(database);
        await SeedTodayRateAsync(invDb);
        var (_, _, _, admin, manager, cashier) = await SeedEntitiesAsync(salesDb, invDb);

        var settings = DefaultSettingsMock("50").Object;
        var profile = DualProfileMock().Object;
        var drawer = new CashDrawerService(salesDb, profile);
        var session = await drawer.OpenSessionAsync(10000m, Rate, openingBalanceUsd: 100m);

        var authService = new AuthorizationService(salesDb, settingsService: settings);
        var regCtx = new PettyCashExpenseAuthorizationContext
        {
            SessionId = session.Id,
            Currency = PettyCashCurrency.BsS,
            AmountBsS = 3000m,
            AmountUsd = 60m,
            Category = PettyCashCategory.FletesAcarreo,
            IsCancellation = false,
            Beneficiary = "Tealca",
            Concept = "Flete Postgres"
        };
        var regPayload = AuthorizationContextCanonicalizer.BuildPettyCashExpensePayload(regCtx);
        var regReq = (await authService.CreateAsync(new CreateAuthorizationRequestDto
        {
            ActionType = AuthorizationActionType.PettyCashExpense,
            RequestedByUserId = cashier.Id,
            RequestedByName = cashier.FullName,
            Terminal = "Caja-PG",
            ContextJson = regPayload.ContextJson,
            ContextHash = regPayload.ContextHash,
            RequesterRole = UserRole.Cashier
        })).Request!;

        var mgrApprove = await authService.ResolveAsync(regReq.Id, manager.Id, manager.FullName, approved: true, reason: "Gerente > umbral");
        Assert.Equal(ResolveAuthorizationOutcome.AlreadyResolved, mgrApprove.Outcome);
        Assert.Equal(AuthorizationStatus.Pending, mgrApprove.Request!.Status);

        var admApprove = await authService.ResolveAsync(regReq.Id, admin.Id, admin.FullName, approved: true, reason: "Admin OK");
        Assert.Equal(ResolveAuthorizationOutcome.Resolved, admApprove.Outcome);

        var cancelCtx = new PettyCashExpenseAuthorizationContext
        {
            SessionId = session.Id,
            Currency = PettyCashCurrency.BsS,
            AmountBsS = 3000m,
            AmountUsd = 60m,
            Category = PettyCashCategory.FletesAcarreo,
            IsCancellation = true,
            Beneficiary = "Tealca",
            Concept = "Flete Postgres"
        };
        var cancelPayload = AuthorizationContextCanonicalizer.BuildPettyCashExpensePayload(cancelCtx);
        var cancelReq = (await authService.CreateAsync(new CreateAuthorizationRequestDto
        {
            ActionType = AuthorizationActionType.PettyCashExpense,
            RequestedByUserId = manager.Id,
            RequestedByName = manager.FullName,
            Terminal = "Caja-PG",
            ContextJson = cancelPayload.ContextJson,
            ContextHash = cancelPayload.ContextHash,
            RequesterRole = UserRole.Manager
        })).Request!;

        var mgrCancelApprove = await authService.ResolveAsync(cancelReq.Id, manager.Id, manager.FullName, approved: true, reason: "Self");
        Assert.Equal(ResolveAuthorizationOutcome.AlreadyResolved, mgrCancelApprove.Outcome);

        var admCancelApprove = await authService.ResolveAsync(cancelReq.Id, admin.Id, admin.FullName, approved: true, reason: "Admin cancel");
        Assert.Equal(ResolveAuthorizationOutcome.Resolved, admCancelApprove.Outcome);

        var regGrantRow = await salesDb.AuthorizationRequests.SingleAsync(r => r.Id == regReq.Id);
        var cancelGrantRow = await salesDb.AuthorizationRequests.SingleAsync(r => r.Id == cancelReq.Id);
        regGrantRow.ConsumedAt = DateTime.UtcNow;
        cancelGrantRow.ConsumedAt = DateTime.UtcNow;
        await salesDb.SaveChangesAsync();

        var pettyCash = new PettyCashService(salesDb, drawer, new InventoryService(invDb), settings, monetaryProfileService: profile);

        var created = await pettyCash.RegisterAsync(new PettyCashExpenseRequest
        {
            Amount = 3000m,
            Currency = PettyCashCurrency.BsS,
            Category = PettyCashCategory.FletesAcarreo,
            Concept = "Flete Postgres",
            Beneficiary = "Tealca",
            ReferenceNumber = "PG-100"
        }, actingUserId: cashier.Id, actingRole: UserRole.Cashier, authorizedByUserId: admin.Id, authorizationRequestId: regReq.Id);

        // Lote 10 (S7): el grant de anulacion se liga al gasto exacto (ExpenseId + textos).
        string cancellationHash = AuthorizationContextCanonicalizer.ComputePettyCashExpenseHash(new PettyCashExpenseAuthorizationContext
        {
            SessionId = created.SessionId,
            Currency = PettyCashCurrency.BsS,
            AmountBsS = created.AmountBsS,
            AmountUsd = created.AmountUsd,
            Category = PettyCashCategory.FletesAcarreo,
            IsCancellation = true,
            ExpenseId = created.Id,
            Beneficiary = "Tealca",
            Concept = "Flete Postgres"
        });
        await salesDb.AuthorizationRequests
            .Where(request => request.Id == cancelReq.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(request => request.ContextHash, cancellationHash));

        // Grant de registro rechazado para anulación
        await Assert.ThrowsAsync<PettyCashAuthorizationRequiredException>(() =>
            pettyCash.CancelAsync(created.Id, "Reuso de grant", actingUserId: cashier.Id, actingRole: UserRole.Cashier, authorizedByUserId: admin.Id, authorizationRequestId: regReq.Id));

        // Grant de cancelación aprobado por Admin anula correctamente y revierte gaveta
        var cancelled = await pettyCash.CancelAsync(created.Id, "Anulación Admin PG", actingUserId: manager.Id, actingRole: UserRole.Manager, authorizedByUserId: admin.Id, authorizationRequestId: cancelReq.Id);
        Assert.Equal(PettyCashStatus.Cancelled, cancelled.Status);
    }

    // ------------------------------------------------------------------
    // 5. Exchange Payment Validation against real Postgres
    // ------------------------------------------------------------------

    [Fact]
    public async Task Exchange_InvalidPayments_RollBackCleanlyInPostgres()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true, applyInventoryMigrations: true);
        await using var salesDb = database.CreateSalesDbContext();
        await using var invDb = CreateInventoryDb(database);
        await SeedTodayRateAsync(invDb);
        var (prod1, prod2, customer, admin, _, _) = await SeedEntitiesAsync(salesDb, invDb);

        var copMethod = new PaymentMethod
        {
            Name = "Efectivo COP",
            IsCash = true,
            IsActive = true,
            Currency = "COP",
            DisplayOrder = 99
        };
        salesDb.PaymentMethods.Add(copMethod);
        await salesDb.SaveChangesAsync();

        var (salesService, returnService, _, drawer) = CreateServices(salesDb, invDb, DefaultSettingsMock().Object, DualProfileMock().Object);
        await drawer.OpenSessionAsync(10000m, Rate, openingBalanceUsd: 100m);

        var sale = await salesService.StartSaleAsync(admin.Id);
        await salesService.UpdateSaleCustomerAsync(sale.Id, customer.Id);
        await salesService.AddItemAsync(sale.Id, prod1.Id, 2m, Rate);
        await salesService.CompleteSaleAsync(sale.Id, Rate, new[] { new PaymentInfo(2, 20m, 1000m, null) });
        var origItem = await salesDb.SaleItems.AsNoTracking().FirstAsync(i => i.SaleId == sale.Id);

        CreateSalesReturnRequest BuildReq(ReturnExchangePaymentRequest pay) => new()
        {
            ResolutionType = SalesReturnResolutionType.MerchandiseExchange,
            ReasonCategory = SalesReturnReasonCategory.ProductExchange,
            Notes = "PG validación pago",
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = origItem.Id, GoodConditionQty = 1m } },
            ExchangeOrder = new ReturnExchangeOrderRequest
            {
                Items = { new ReturnExchangeCartItemRequest { ProductId = prod2.Id, Quantity = 1m } },
                Payments = { pay }
            }
        };

        await Assert.ThrowsAsync<ArgumentException>(() => returnService.ExecuteReturnAsync(sale.Id, BuildReq(new ReturnExchangePaymentRequest { PaymentMethodId = 3, Amount = 15m, AmountLocal = 400m }), admin.Id));
        await Assert.ThrowsAsync<ArgumentException>(() => returnService.ExecuteReturnAsync(sale.Id, BuildReq(new ReturnExchangePaymentRequest { PaymentMethodId = 2, Amount = 0m, AmountLocal = 750.25m }), admin.Id));
        await Assert.ThrowsAsync<ArgumentException>(() => returnService.ExecuteReturnAsync(sale.Id, BuildReq(new ReturnExchangePaymentRequest { PaymentMethodId = copMethod.Id, Amount = 15m, AmountLocal = 750m }), admin.Id));

        await using var verifyDb = database.CreateSalesDbContext();
        Assert.Equal(0, await verifyDb.SalesReturns.AsNoTracking().CountAsync());
        Assert.Equal(1, await verifyDb.Sales.AsNoTracking().CountAsync());
    }

    // ------------------------------------------------------------------
    // 6. Real Postgres BCV Anchor Fail-Closed & Strict Anchor
    // ------------------------------------------------------------------

    [Fact]
    public async Task ExchangeRateAnchor_WithRealPostgresInventory_FailsClosedWhenEmpty_AndAnchorsDiscountRate()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true, applyInventoryMigrations: true);
        await using var invDb = CreateInventoryDb(database);
        var today = TimeZoneHelper.GetVenezuelaDate();
        await invDb.ExchangeRateHistory.Where(r => r.Date == today).ExecuteDeleteAsync();

        var invService = new InventoryService(invDb);
        var anchor = new ExchangeRateAnchorService(invService, DefaultSettingsMock().Object, monetaryProfileService: DualProfileMock().Object);

        // Sin fila BCV en Postgres -> fail closed
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            anchor.ResolveAsync(50m, "PostgresAnchor", 1));

        // Con tasa oficial 50m -> cliente -9.99% (45.005m) se ancla estrictamente a 50m
        invDb.ExchangeRateHistory.Add(new ExchangeRateHistory { Date = today, Rate = 50m, UpdatedAt = DateTime.UtcNow });
        await invDb.SaveChangesAsync();

        var anchored = await anchor.ResolveAsync(45.005m, "PostgresAnchor", 1);
        Assert.Equal(ExchangeRateAnchorOutcome.Anchored, anchored.Outcome);
        Assert.Equal(50m, anchored.EffectiveRate);
    }
}
