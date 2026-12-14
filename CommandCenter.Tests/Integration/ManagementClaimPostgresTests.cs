using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Core.Events;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Exceptions;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// Pruebas de concurrencia y exclusividad real contra PostgreSQL (carril aislado por test)
/// para Retiros Pendientes y Cuentas por Cobrar (incluyendo colisión FIFO vs Factura).
/// </summary>
[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public class ManagementClaimPostgresTests
{
    private static SalesService CreateSalesService(
        SalesDbContext context,
        Mock<ICashDrawerService>? cashDrawerOut = null,
        decimal bcvRate = 50m)
    {
        var inventory = new Mock<IInventoryService>();
        inventory
            .Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(bcvRate);

        var cashDrawer = cashDrawerOut ?? new Mock<ICashDrawerService>();
        cashDrawer
            .Setup(d => d.GetOrCreateActiveSessionAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });

        return new SalesService(
            context,
            inventory.Object,
            Mock.Of<IDomainEventDispatcher>(),
            cashDrawer.Object,
            Mock.Of<ISystemSettingsService>(),
            creditService: new CreditService(context));
    }

    private static SalesReturnService CreateSalesReturnService(SalesDbContext context)
    {
        var inventory = new Mock<IInventoryService>();
        inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(50m);
        inventory
            .Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<SaleProductInfoDto>());

        var settingsStore = new Dictionary<string, string?>
        {
            [SettingKeys.Returns.ReturnWindowDays] = "0",
            [SettingKeys.CustomerCredit.AdvanceExpirationDays] = "0",
            [SettingKeys.AllowNegativeStock] = "False"
        };
        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(s => s.GetSettingAsync(It.IsAny<string>()))
            .ReturnsAsync((string k) => settingsStore.GetValueOrDefault(k));
        settings.Setup(s => s.GetSettingsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> keys, CancellationToken _) =>
                keys.Distinct().ToDictionary(k => k, k => settingsStore.GetValueOrDefault(k)));

        var profile = new Mock<IMonetaryProfileService>();
        profile.Setup(m => m.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            new MonetaryProfileDto
            {
                Mode = MonetaryMode.Dual,
                PrimaryCurrencyCode = "USD",
                PrimaryCurrencySymbol = "$",
                SecondaryCurrencyCode = "VES",
                SecondaryCurrencySymbol = "Bs.S"
            });

        var rateProvider = new Mock<ITodayExchangeRateProvider>();
        rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(50m);

        return new SalesReturnService(
            context,
            inventory.Object,
            new CashDrawerService(context),
            Mock.Of<ICustomerCreditService>(),
            settings.Object,
            profile.Object,
            todayRateProvider: rateProvider.Object);
    }

    private static async Task<(int CashierAId, int CashierBId, int AdminId)> SeedActorsAsync(SalesDbContext context)
    {
        var baseId = Random.Shared.Next(200_000, 900_000);
        var cashierA = new User
        {
            Id = baseId + 1,
            Username = "ca_" + Guid.NewGuid().ToString("N")[..10],
            Cedula = "CA-" + Guid.NewGuid().ToString("N")[..8],
            Name = "Cajero A",
            PasswordHash = "hash",
            Role = UserRole.Cashier,
            IsActive = true
        };
        var cashierB = new User
        {
            Id = baseId + 2,
            Username = "cb_" + Guid.NewGuid().ToString("N")[..10],
            Cedula = "CB-" + Guid.NewGuid().ToString("N")[..8],
            Name = "Cajero B",
            PasswordHash = "hash",
            Role = UserRole.Cashier,
            IsActive = true
        };
        var admin = new User
        {
            Id = baseId + 3,
            Username = "ad_" + Guid.NewGuid().ToString("N")[..10],
            Cedula = "AD-" + Guid.NewGuid().ToString("N")[..8],
            Name = "Supervisor Admin",
            PasswordHash = "hash",
            Role = UserRole.Admin,
            IsActive = true
        };

        context.Users.AddRange(cashierA, cashierB, admin);
        await context.SaveChangesAsync();
        return (cashierA.Id, cashierB.Id, admin.Id);
    }

    private static async Task<(int SaleId, int SaleItemId)> SeedPendingPickupSaleAsync(
        SalesDbContext context,
        decimal qty = 4m)
    {
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var saleId = Random.Shared.Next(1_500_000_000, 2_000_000_000);
        var saleItemId = Random.Shared.Next(1_500_000_000, 2_000_000_000);
        var sale = new SaleBuilder()
            .WithId(saleId)
            .WithAppliedRate(50m)
            .WithStatus(SaleStatus.Completed)
            .WithDeliveryStatus(SaleDeliveryStatus.PendingPickup)
            .WithItem(7, "Producto Custodia", qty, 10m)
            .Build();
        sale.InvoiceNumber = null;
        sale.Items.Single().Id = saleItemId;

        context.Sales.Add(sale);
        await context.SaveChangesAsync();
        return (sale.Id, sale.Items.Single().Id);
    }

    private static async Task<(Customer Customer, Receivable Rec1, Receivable Rec2)> SeedCreditPortfolioAsync(SalesDbContext context)
    {
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        if (!await context.PaymentMethods.AnyAsync(p => p.Id == 1))
        {
            context.PaymentMethods.Add(new PaymentMethod { Id = 1, Name = "Efectivo USD", IsCash = true, IsActive = true, DisplayOrder = 1 });
            await context.SaveChangesAsync();
        }

        var customerId = Random.Shared.Next(200_000, 900_000);
        var customer = new Customer
        {
            Id = customerId,
            CedulaOrRif = "V-" + Guid.NewGuid().ToString("N")[..8],
            Name = "Cliente Exclusivo CxC",
            IsCreditEnabled = true,
            CreditLimitUSD = 2000m,
            PaymentTermDays = 30,
            CreditStatus = CreditStatus.Active,
            IsActive = true
        };
        context.Customers.Add(customer);
        await context.SaveChangesAsync();

        var baseSaleId = Random.Shared.Next(1_500_000_000, 1_900_000_000);
        var sale1 = new Sale
        {
            Id = baseSaleId + 1,
            CustomerId = customer.Id,
            Status = SaleStatus.Completed,
            InvoiceNumber = 9101,
            Date = DateTime.UtcNow.AddDays(-5),
            AppliedRate = 50m,
            TotalUSD = 100m,
            TotalBsS = 5000m,
            Items = new List<SaleItem>
            {
                new()
                {
                    Id = baseSaleId + 11,
                    ProductId = 7,
                    ProductName = "Item CxC 1",
                    Quantity = 2m,
                    UnitPrice = 50m,
                    UnitPriceBsS = 2500m,
                    Subtotal = 100m,
                    SubtotalBsS = 5000m
                }
            }
        };
        var sale2 = new Sale
        {
            Id = baseSaleId + 2,
            CustomerId = customer.Id,
            Status = SaleStatus.Completed,
            InvoiceNumber = 9102,
            Date = DateTime.UtcNow.AddDays(-2),
            AppliedRate = 50m,
            TotalUSD = 80m,
            TotalBsS = 4000m,
            Items = new List<SaleItem>
            {
                new()
                {
                    Id = baseSaleId + 12,
                    ProductId = 7,
                    ProductName = "Item CxC 2",
                    Quantity = 1m,
                    UnitPrice = 80m,
                    UnitPriceBsS = 4000m,
                    Subtotal = 80m,
                    SubtotalBsS = 4000m
                }
            }
        };
        context.Sales.AddRange(sale1, sale2);
        await context.SaveChangesAsync();

        var rec1 = new Receivable
        {
            Id = baseSaleId + 21,
            SaleId = sale1.Id,
            CustomerId = customer.Id,
            OriginalUSD = 100m,
            BalanceUSD = 100m,
            OriginalBsS = 5000m,
            HistoricalRate = 50m,
            IssuedAtUtc = sale1.Date,
            DueDateUtc = DateTime.UtcNow.AddDays(10),
            Status = ReceivableStatus.Vigente
        };
        var rec2 = new Receivable
        {
            Id = baseSaleId + 22,
            SaleId = sale2.Id,
            CustomerId = customer.Id,
            OriginalUSD = 80m,
            BalanceUSD = 80m,
            OriginalBsS = 4000m,
            HistoricalRate = 50m,
            IssuedAtUtc = sale2.Date,
            DueDateUtc = DateTime.UtcNow.AddDays(15),
            Status = ReceivableStatus.Vigente
        };
        context.Receivables.AddRange(rec1, rec2);
        await context.SaveChangesAsync();

        return (customer, rec1, rec2);
    }

    [Fact]
    public async Task PendingPickup_Exclusivity_BlocksSecondTerminalClaimAndDirectMutations()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync();
        await using var setupCtx = database.CreateSalesDbContext();
        var (saleId, saleItemId) = await SeedPendingPickupSaleAsync(setupCtx, qty: 4m);
        var (cashierA, cashierB, _) = await SeedActorsAsync(setupCtx);

        // Caja A reclama la custodia
        await using var ctxA = database.CreateSalesDbContext();
        var claimServiceA = new ManagementClaimService(ctxA);
        var claimA = await claimServiceA.ClaimAsync(
            ClaimResourceTypes.PendingPickup,
            saleId,
            cashierA,
            new ClaimResourceRequestDto { SessionId = "sess-A", Terminal = "CAJA-01" },
            canForce: false);

        Assert.True(claimA.IsActive);
        Assert.NotNull(claimA.ClaimToken);
        Assert.Equal("CAJA-01", claimA.ClaimedByTerminal);

        // Caja B intenta reclamar -> 409/ResourceLockedException con datos de Caja A
        await using var ctxB = database.CreateSalesDbContext();
        var claimServiceB = new ManagementClaimService(ctxB);
        var claimEx = await Assert.ThrowsAsync<ResourceLockedException>(() => claimServiceB.ClaimAsync(
            ClaimResourceTypes.PendingPickup,
            saleId,
            cashierB,
            new ClaimResourceRequestDto { SessionId = "sess-B", Terminal = "CAJA-02" },
            canForce: false));

        Assert.Equal(cashierA, claimEx.ClaimedByUserId);
        Assert.Equal("CAJA-01", claimEx.ClaimedByTerminal);
        Assert.False(claimEx.IsLostClaim);

        // Caja B intenta ejecutar entregas directas contra el servicio sin pasar por la UI -> bloqueado
        var salesB = CreateSalesService(ctxB);
        await Assert.ThrowsAsync<ResourceLockedException>(() => salesB.DeliverPartialAsync(
            saleId,
            new[] { (saleItemId, 1m) },
            "Intento B",
            actingUserId: cashierB,
            new ClaimExecutionContext { ActingUserId = cashierB, SessionId = "sess-B", Terminal = "CAJA-02" }));

        await Assert.ThrowsAsync<ResourceLockedException>(() => salesB.ConfirmPickupAsync(
            saleId,
            actingUserId: cashierB,
            new ClaimExecutionContext { ActingUserId = cashierB, SessionId = "sess-B", Terminal = "CAJA-02" }));

        // Ninguna unidad fue alterada
        await using var verifyCtx = database.CreateSalesDbContext();
        var persistedItem = await verifyCtx.SaleItems.AsNoTracking().SingleAsync(i => i.Id == saleItemId);
        Assert.Equal(0m, persistedItem.DeliveredQuantity);
    }

    [Fact]
    public async Task PendingPickup_ConcurrentDoubleFullDelivery_OnlyOneWinsAndNeverOverDelivers()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync();
        await using var setupCtx = database.CreateSalesDbContext();
        var (saleId, saleItemId) = await SeedPendingPickupSaleAsync(setupCtx, qty: 2m);
        var (cashierA, cashierB, _) = await SeedActorsAsync(setupCtx);

        await using var ctxA = database.CreateSalesDbContext();
        await using var ctxB = database.CreateSalesDbContext();
        var serviceA = CreateSalesService(ctxA);
        var serviceB = CreateSalesService(ctxB);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<bool> RunDeliveryAsync(SalesService service, int actorId)
        {
            await gate.Task;
            try
            {
                await service.DeliverPartialAsync(
                    saleId,
                    new[] { (saleItemId, 2m) },
                    $"Concurrent-{actorId}",
                    actorId);
                return true;
            }
            catch (Exception ex) when (ex is InvalidOperationException or DbUpdateConcurrencyException or ResourceLockedException)
            {
                return false;
            }
        }

        var t1 = Task.Run(() => RunDeliveryAsync(serviceA, cashierA));
        var t2 = Task.Run(() => RunDeliveryAsync(serviceB, cashierB));
        gate.SetResult();

        var results = await Task.WhenAll(t1, t2);
        Assert.Equal(1, results.Count(r => r));
        Assert.Equal(1, results.Count(r => !r));

        await using var verifyCtx = database.CreateSalesDbContext();
        var sale = await verifyCtx.Sales.Include(s => s.Items).AsNoTracking().SingleAsync(s => s.Id == saleId);
        Assert.Equal(SaleDeliveryStatus.Delivered, sale.DeliveryStatus);
        Assert.Equal(2m, sale.Items.Single().DeliveredQuantity);
    }

    [Fact]
    public async Task CreditCustomer_Exclusivity_BlocksFifoVsInvoiceCollisionAndCancelAndReturn()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync();
        await using var setupCtx = database.CreateSalesDbContext();
        var (customer, rec1, rec2) = await SeedCreditPortfolioAsync(setupCtx);
        var (cashierA, cashierB, adminId) = await SeedActorsAsync(setupCtx);

        // Caja A reclama cartera del Cliente X para cobrar Factura #2
        await using var ctxA = database.CreateSalesDbContext();
        var claimServiceA = new ManagementClaimService(ctxA);
        await claimServiceA.ClaimAsync(
            ClaimResourceTypes.CreditCustomer,
            customer.Id,
            cashierA,
            new ClaimResourceRequestDto { SessionId = "sess-cxc-A", Terminal = "CAJA-01" },
            canForce: false);

        // Caja B intenta: reclamar mismo cliente, cobrar FIFO, cobrar rec1/rec2 por factura, anular o devolver
        await using var ctxB = database.CreateSalesDbContext();
        var claimServiceB = new ManagementClaimService(ctxB);
        await Assert.ThrowsAsync<ResourceLockedException>(() => claimServiceB.ClaimAsync(
            ClaimResourceTypes.CreditCustomer,
            customer.Id,
            cashierB,
            new ClaimResourceRequestDto { SessionId = "sess-cxc-B", Terminal = "CAJA-02" },
            canForce: false));

        var salesB = CreateSalesService(ctxB);
        var ctxExecB = new ClaimExecutionContext { ActingUserId = cashierB, SessionId = "sess-cxc-B", Terminal = "CAJA-02" };

        // Colisión FIFO vs Factura específica
        await Assert.ThrowsAsync<ResourceLockedException>(() => salesB.RegisterCreditPaymentAsync(
            new CreditPaymentRequest
            {
                CustomerId = customer.Id,
                AmountUSD = 50m,
                PaymentMethodId = 1,
                ReceivableIds = null // FIFO
            },
            cashierB,
            ctxExecB));

        await Assert.ThrowsAsync<ResourceLockedException>(() => salesB.RegisterCreditPaymentAsync(
            new CreditPaymentRequest
            {
                CustomerId = customer.Id,
                AmountUSD = 30m,
                PaymentMethodId = 1,
                ReceivableIds = new List<int> { rec1.Id } // Factura específica distinta a rec2
            },
            cashierB,
            ctxExecB));

        await Assert.ThrowsAsync<ResourceLockedException>(() => salesB.CancelCreditSaleAsync(
            rec2.SaleId,
            "Intento concurrente",
            cashierB,
            ctxExecB));

        var sale2ItemId = await ctxB.SaleItems.Where(i => i.SaleId == rec2.SaleId).Select(i => i.Id).SingleAsync();
        var returnsB = CreateSalesReturnService(ctxB);
        await Assert.ThrowsAsync<ResourceLockedException>(() => returnsB.ExecuteReturnAsync(
            rec2.SaleId,
            new CreateSalesReturnRequest
            {
                ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
                ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
                Items = { new SalesReturnLineRequest { OriginalOrderItemId = sale2ItemId, GoodConditionQty = 1m } }
            },
            adminId,
            adminId,
            claimContext: new ClaimExecutionContext { ActingUserId = adminId, SessionId = "sess-cxc-B", Terminal = "CAJA-02" }));

        // Cero pagos o mutaciones creados
        await using var verifyCtx = database.CreateSalesDbContext();
        Assert.Equal(0, await verifyCtx.ReceivablePayments.CountAsync());
        Assert.Equal(100m, (await verifyCtx.Receivables.FindAsync(rec1.Id))!.BalanceUSD);
        Assert.Equal(80m, (await verifyCtx.Receivables.FindAsync(rec2.Id))!.BalanceUSD);
    }

    [Fact]
    public async Task FullLifecycle_AcquireHeartbeatRelease_AllowsSecondTerminalToProceed()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync();
        await using var setupCtx = database.CreateSalesDbContext();
        var (saleId, saleItemId) = await SeedPendingPickupSaleAsync(setupCtx, qty: 3m);
        var (cashierA, cashierB, _) = await SeedActorsAsync(setupCtx);

        var clock = DateTime.UtcNow;
        await using var ctxA = database.CreateSalesDbContext();
        var claimsA = new ManagementClaimService(ctxA, leaseDuration: TimeSpan.FromSeconds(90), utcNow: () => clock);

        var acquired = await claimsA.ClaimAsync(
            ClaimResourceTypes.PendingPickup,
            saleId,
            cashierA,
            new ClaimResourceRequestDto { SessionId = "s-life-a", Terminal = "TERM-A" },
            canForce: false);
        Assert.Equal(clock.AddSeconds(90), acquired.ExpiresAt);

        // Heartbeat extiende TTL
        clock = clock.AddSeconds(40);
        var renewed = await claimsA.HeartbeatAsync(
            ClaimResourceTypes.PendingPickup,
            saleId,
            cashierA,
            new HeartbeatClaimRequestDto { ClaimToken = acquired.ClaimToken, SessionId = "s-life-a" });
        Assert.Equal(acquired.ClaimToken, renewed.ClaimToken);
        Assert.Equal(clock.AddSeconds(90), renewed.ExpiresAt);

        // Liberación explícita permite a Caja B reclamar y entregar
        await claimsA.ReleaseAsync(
            ClaimResourceTypes.PendingPickup,
            saleId,
            cashierA,
            force: false,
            canForce: false,
            new ReleaseClaimRequestDto { ClaimToken = acquired.ClaimToken, SessionId = "s-life-a" });

        await using var ctxB = database.CreateSalesDbContext();
        var claimsB = new ManagementClaimService(ctxB, leaseDuration: TimeSpan.FromSeconds(90), utcNow: () => clock);
        var claimB = await claimsB.ClaimAsync(
            ClaimResourceTypes.PendingPickup,
            saleId,
            cashierB,
            new ClaimResourceRequestDto { SessionId = "s-life-b", Terminal = "TERM-B" },
            canForce: false);

        var salesB = CreateSalesService(ctxB);
        var receipt = await salesB.DeliverPartialAsync(
            saleId,
            new[] { (saleItemId, 1m) },
            "Retiro tras liberación",
            cashierB,
            new ClaimExecutionContext
            {
                ActingUserId = cashierB,
                ClaimToken = claimB.ClaimToken,
                SessionId = "s-life-b",
                Terminal = "TERM-B",
                RequireActiveClaim = true
            });

        Assert.Equal(1m, receipt.Items.Single().QuantityDelivered);
        Assert.False(await ctxB.ManagementClaims.AnyAsync(c => c.ResourceType == ClaimResourceTypes.PendingPickup && c.ResourceId == saleId));
    }

    [Fact]
    public async Task TtlExpiry_AndAdminForceReleaseAudit_DisplacesStaleTerminalWithLostClaim409()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync();
        await using var setupCtx = database.CreateSalesDbContext();
        var (customer, rec1, _) = await SeedCreditPortfolioAsync(setupCtx);
        var (cashierA, cashierB, adminId) = await SeedActorsAsync(setupCtx);

        var clock = DateTime.UtcNow;

        // 1. Caja A adquiere y su TTL expira
        await using var ctx1 = database.CreateSalesDbContext();
        var svc1 = new ManagementClaimService(ctx1, leaseDuration: TimeSpan.FromSeconds(60), utcNow: () => clock);
        var claimA = await svc1.ClaimAsync(
            ClaimResourceTypes.CreditCustomer,
            customer.Id,
            cashierA,
            new ClaimResourceRequestDto { SessionId = "s-exp-a", Terminal = "CAJA-01" },
            canForce: false);

        // Avanza el reloj mas alla del TTL -> Caja B puede adquirir sin intervencion manual
        clock = clock.AddSeconds(65);
        await using var ctx2 = database.CreateSalesDbContext();
        var svc2 = new ManagementClaimService(ctx2, leaseDuration: TimeSpan.FromSeconds(60), utcNow: () => clock);
        var claimB = await svc2.ClaimAsync(
            ClaimResourceTypes.CreditCustomer,
            customer.Id,
            cashierB,
            new ClaimResourceRequestDto { SessionId = "s-exp-b", Terminal = "CAJA-02" },
            canForce: false);
        Assert.Equal(cashierB, claimB.ClaimedByUserId);

        // 2. Admin fuerza la liberacion del reclamo activo de Caja B con motivo auditado
        await using var ctxAdmin = database.CreateSalesDbContext();
        var svcAdmin = new ManagementClaimService(ctxAdmin, leaseDuration: TimeSpan.FromSeconds(60), utcNow: () => clock);
        await svcAdmin.ReleaseAsync(
            ClaimResourceTypes.CreditCustomer,
            customer.Id,
            adminId,
            force: true,
            canForce: true,
            new ReleaseClaimRequestDto { Reason = "Terminal B se reinició" });

        var audit = await ctxAdmin.ManagementClaimAudits
            .AsNoTracking()
            .Where(a => a.ResourceType == ClaimResourceTypes.CreditCustomer
                && a.ResourceId == customer.Id
                && a.EventType == "ForceRelease")
            .SingleAsync();
        Assert.Equal(adminId, audit.ActorUserId);
        Assert.Equal(cashierB, audit.PreviousUserId);
        Assert.Equal("CAJA-02", audit.PreviousTerminal);
        Assert.Equal("Terminal B se reinició", audit.Reason);

        // 3. Caja B desplazada intenta confirmar abono tardío usando su antiguo ClaimToken -> LostClaim
        await using var ctxLate = database.CreateSalesDbContext();
        var salesLate = CreateSalesService(ctxLate);
        var lateEx = await Assert.ThrowsAsync<ResourceLockedException>(() => salesLate.RegisterCreditPaymentAsync(
            new CreditPaymentRequest
            {
                CustomerId = customer.Id,
                AmountUSD = 25m,
                PaymentMethodId = 1,
                ReceivableIds = new List<int> { rec1.Id }
            },
            cashierB,
            new ClaimExecutionContext
            {
                ActingUserId = cashierB,
                ClaimToken = claimB.ClaimToken,
                SessionId = "s-exp-b",
                Terminal = "CAJA-02",
                RequireActiveClaim = true
            }));

        Assert.True(lateEx.IsLostClaim);
        Assert.Equal(ResourceLockedException.LostClaimMessage, lateEx.Message);
        Assert.Equal(0, await ctxLate.ReceivablePayments.CountAsync());
        Assert.NotEqual(claimA.ClaimToken, claimB.ClaimToken);
    }
}
