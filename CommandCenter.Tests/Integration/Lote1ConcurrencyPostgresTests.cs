using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using CommandCenter.Tests.Builders;
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Core.Events;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Npgsql;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;
using SalesService = Sales.Module.Services.SalesService;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// Pruebas de concurrencia y locks contra PostgreSQL real para el Lote 1:
/// - Punto 2: recarga de Sale tras pg_advisory_xact_lock(2, saleId) en CompleteSaleAsync.
/// - Punto 5: lock de sesión abierta en rama parcial de HoldSaleAsync.
/// - Punto 6: propagación de Idempotency-Key desde header en RegisterCreditPaymentAsync bajo concurrencia.
/// - Punto 7: LockOpenSessionForWriteAsync cuando un pago en efectivo local llega con Amount==0, AmountLocal&gt;0.
/// </summary>
[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public class Lote1ConcurrencyPostgresTests
{
    private const decimal Rate = 50m;

    private static Mock<IMonetaryProfileService> DualUsdVesProfile()
    {
        var profile = new Mock<IMonetaryProfileService>();
        profile.Setup(p => p.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new MonetaryProfileDto
        {
            Mode = MonetaryMode.Dual,
            PrimaryCurrencyCode = "USD",
            PrimaryCurrencySymbol = "$",
            SecondaryCurrencyCode = "VES",
            SecondaryCurrencySymbol = "Bs.S",
            IsConfigured = true
        });
        return profile;
    }

    private static Mock<ISystemSettingsService> DefaultSettings()
    {
        var store = new Dictionary<string, string?>
        {
            [SettingKeys.AllowNegativeStock] = "False",
            ["NeverRoundDown"] = "False"
        };
        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(s => s.GetSettingAsync(It.IsAny<string>()))
            .ReturnsAsync((string k) => store.GetValueOrDefault(k));
        settings.Setup(s => s.GetSettingsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> keys, CancellationToken _) =>
                keys.Distinct().ToDictionary(k => k, k => store.GetValueOrDefault(k)));
        return settings;
    }

    private static SalesService CreateSalesService(SalesDbContext context, IInventoryService? inventoryOverride = null)
    {
        var profile = DualUsdVesProfile();
        var settings = DefaultSettings();
        var inv = inventoryOverride ?? CreateDefaultInventoryMock().Object;
        var drawer = new CashDrawerService(context, profile.Object);
        return new SalesService(
            context,
            inv,
            Mock.Of<IDomainEventDispatcher>(),
            drawer,
            settings.Object,
            monetaryProfileService: profile.Object);
    }

    private static Mock<IInventoryService> CreateDefaultInventoryMock()
    {
        var inv = new Mock<IInventoryService>();
        inv.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);
        inv.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SaleProductInfoDto>
            {
                new() { Id = 1, Name = "Producto PG", PriceUSD = 100m, PriceRetailUSD = 100m, PriceBsS = 5000m, IsActive = true }
            });
        return inv;
    }

    private static async Task<bool> WaitForUngrantedAdvisoryLockAsync(
        string connectionString,
        int lockClass,
        int lockKey,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT COUNT(*) FROM pg_locks " +
                "WHERE locktype = 'advisory' AND NOT granted AND objsubid = 2 " +
                "AND classid::bigint = @class AND objid::bigint = @key",
                connection);
            command.Parameters.AddWithValue("class", (long)lockClass);
            command.Parameters.AddWithValue("key", (long)lockKey);
            long waiting = (long)(await command.ExecuteScalarAsync())!;
            if (waiting > 0) return true;
            await Task.Delay(80);
        }
        return false;
    }

    private static async Task<bool> WaitForUngrantedSingleKeyAdvisoryLockAsync(
        string connectionString,
        long lockKey,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT COUNT(*) FROM pg_locks " +
                "WHERE locktype = 'advisory' AND NOT granted AND objsubid = 1 " +
                "AND ((classid::bigint << 32) | (objid::bigint & x'ffffffff'::bigint)) = @key",
                connection);
            command.Parameters.AddWithValue("key", lockKey);
            long waiting = (long)(await command.ExecuteScalarAsync())!;
            if (waiting > 0) return true;
            await Task.Delay(80);
        }
        return false;
    }

    [Fact]
    public async Task P2_CompleteSaleAsync_ConcurrentDoubleSubmit_ReturnsSameInvoiceAndAdvancesSequenceOnce()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true);

        int saleId;
        await using (var seed = database.CreateSalesDbContext())
        {
            var drawer = new CashDrawerService(seed, DualUsdVesProfile().Object);
            await drawer.OpenSessionAsync(5000m, Rate, openingBalanceUsd: 100m);

            var sale = new Sale
            {
                Status = SaleStatus.Pending,
                AppliedRate = Rate
            };
            sale.Items.Add(new SaleItem
            {
                ProductId = 1,
                ProductName = "Producto PG",
                Quantity = 1m,
                UnitPrice = 100m,
                UnitPriceBsS = 5000m,
                Subtotal = 100m,
                SubtotalBsS = 5000m
            });
            seed.Sales.Add(sale);
            await seed.SaveChangesAsync();
            saleId = sale.Id;
        }

        // Retener el lock de venta (2, saleId) para que ambas peticiones queden encoladas
        // tras haber leído la venta en Pending antes del lock (reproduce la ventana de carrera).
        await using var gate = new NpgsqlConnection(database.ConnectionString);
        await gate.OpenAsync();
        await using var gateTx = await gate.BeginTransactionAsync();
        await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(2, @saleId)", gate, gateTx))
        {
            lockCmd.Parameters.AddWithValue("saleId", saleId);
            await lockCmd.ExecuteScalarAsync();
        }

        var payments = new[] { new PaymentInfo(PaymentMethodId: 3, Amount: 100m, AmountLocal: 5000m, Reference: null) };

        var t1 = Task.Run(async () =>
        {
            await using var ctx = database.CreateSalesDbContext();
            return await CreateSalesService(ctx).CompleteSaleAsync(saleId, Rate, payments);
        });
        var t2 = Task.Run(async () =>
        {
            await using var ctx = database.CreateSalesDbContext();
            return await CreateSalesService(ctx).CompleteSaleAsync(saleId, Rate, payments);
        });

        // Esperamos a que al menos ambos entren a esperar el advisory lock de venta.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            await using var probe = new NpgsqlConnection(database.ConnectionString);
            await probe.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                "SELECT COUNT(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND objsubid = 2 AND classid::bigint = 2 AND objid::bigint = @id",
                probe);
            cmd.Parameters.AddWithValue("id", (long)saleId);
            if ((long)(await cmd.ExecuteScalarAsync())! >= 2) break;
            await Task.Delay(80);
        }

        await gateTx.RollbackAsync();

        int[] invoices = await Task.WhenAll(t1, t2);
        Assert.Equal(invoices[0], invoices[1]);

        await using var verify = database.CreateSalesDbContext();
        var persistedSale = await verify.Sales.AsNoTracking().SingleAsync(s => s.Id == saleId);
        Assert.Equal(SaleStatus.Completed, persistedSale.Status);
        Assert.Equal(invoices[0], persistedSale.InvoiceNumber);
        Assert.Equal(1, await verify.SalePayments.CountAsync(p => p.SaleId == saleId));

        // Verificar que la secuencia fiscal no quemó un consecutivo fantasma.
        await using var seqConn = new NpgsqlConnection(database.ConnectionString);
        await seqConn.OpenAsync();
        await using var seqCmd = new NpgsqlCommand("SELECT last_value FROM factura_number_seq", seqConn);
        long lastValue = (long)(await seqCmd.ExecuteScalarAsync())!;
        Assert.Equal((long)invoices[0], lastValue);
    }

    [Fact]
    public async Task P2_CompleteSaleAsync_ConcurrentHoldAbonoBeforeLock_ReloadsAbonoAndRecordsChange()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true);

        int saleId;
        int sessionId;
        await using (var seed = database.CreateSalesDbContext())
        {
            var drawer = new CashDrawerService(seed, DualUsdVesProfile().Object);
            sessionId = (await drawer.OpenSessionAsync(5000m, Rate, openingBalanceUsd: 100m)).Id;

            var customer = new Customer { CedulaOrRif = "V-30111222", Name = "Cliente Race", Phone = "0414", IsDefault = false, IsActive = true };
            seed.Customers.Add(customer);
            await seed.SaveChangesAsync();

            const int actorId = 9100;
            var sale = new Sale
            {
                Status = SaleStatus.OnHold,
                CustomerId = customer.Id,
                CustomerName = customer.Name,
                CustomerCedula = customer.CedulaOrRif,
                ClaimedByUserId = actorId,
                ClaimAction = SaleClaimAction.Editing,
                ClaimedByUserName = "Concurrency Cashier",
                ClaimedAtUtc = DateTime.UtcNow,
                AppliedRate = Rate,
                Subtotal = 100m,
                TotalUSD = 100m,
                SubtotalBsS = 5000m,
                TotalBsS = 5000m
            };
            sale.Items.Add(new SaleItem
            {
                ProductId = 1,
                ProductName = "Producto PG",
                Quantity = 1m,
                UnitPrice = 100m,
                UnitPriceBsS = 5000m,
                Subtotal = 100m,
                SubtotalBsS = 5000m
            });
            seed.Sales.Add(sale);
            await seed.SaveChangesAsync();
            saleId = sale.Id;
        }

        // Sesión externa toma lock (2, saleId) mientras checkout hace su lectura pre-lock (Payments vacío).
        await using var gate = new NpgsqlConnection(database.ConnectionString);
        await gate.OpenAsync();
        await using var gateTx = await gate.BeginTransactionAsync();
        await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(2, @saleId)", gate, gateTx))
        {
            lockCmd.Parameters.AddWithValue("saleId", saleId);
            await lockCmd.ExecuteScalarAsync();
        }

        var checkoutTask = Task.Run(async () =>
        {
            await using var ctx = database.CreateSalesDbContext();
            return await CreateSalesService(ctx).CompleteSaleAsync(
                saleId,
                exchangeRate: Rate,
                payments: new[] { new PaymentInfo(PaymentMethodId: 2, Amount: 100m, AmountLocal: 5000m, Reference: null) },
                actingUserId: 9100);
        });

        Assert.True(await WaitForUngrantedAdvisoryLockAsync(database.ConnectionString, 2, saleId, TimeSpan.FromSeconds(20)));

        // Antes de liberar la venta al checkout, inyectamos el abono concurrente de $50 (como AddPaymentToHoldSaleAsync,
        // que inserta en SalePayments sin tocar la fila Sales ni cambiar Sales.xmin).
        await using (var abonoConn = new NpgsqlConnection(database.ConnectionString))
        {
            await abonoConn.OpenAsync();
            await using var insertPay = new NpgsqlCommand(
                "INSERT INTO \"SalePayments\" (\"SaleId\", \"PaymentMethodId\", \"Amount\", \"AmountBsS\", \"ExchangeRate\", \"CreatedAt\", \"CurrencyCode\", \"OriginalAmount\", \"FeePercentage\", \"FeeFixedAmount\", \"FeeAmountUsd\", \"FeeAmountLocal\", \"FeeRate\", \"FeeConfigured\") " +
                "VALUES (@saleId, 3, 50.00, 2500.00, 50.0000, NOW(), 'Bs.S', 2500.00, 0, 0, 0, 0, 0, FALSE)",
                abonoConn);
            insertPay.Parameters.AddWithValue("saleId", saleId);
            await insertPay.ExecuteNonQueryAsync();
        }

        await gateTx.RollbackAsync();

        int invoice = await checkoutTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(invoice > 0);

        await using var verify = database.CreateSalesDbContext();
        var persistedSale = await verify.Sales.AsNoTracking().SingleAsync(s => s.Id == saleId);
        Assert.Equal(SaleStatus.Completed, persistedSale.Status);

        // El checkout recargó el abono de $50 (2500 Bs.S) + los $100 (5000 Bs.S) nuevos = 7500 Bs.S,
        // por lo que debe registrar el vuelto de Bs.S 2500 ($50) en caja.
        Assert.Equal(7500m, persistedSale.FinalPaidAmountBsS);
        var changeTx = await verify.CashTransactions.AsNoTracking()
            .SingleAsync(t => t.SessionId == sessionId && t.SaleId == saleId && t.Type == CashTransactionType.Expense);
        Assert.Equal(2500m, changeTx.AmountLocal);
    }

    [Fact]
    public async Task P5_HoldSaleAsync_PartialCashAgainstConcurrentlyClosedSession_RejectsWithoutPersisting()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true);

        int saleId;
        int customerId;
        int sessionId;
        await using (var seed = database.CreateSalesDbContext())
        {
            var drawer = new CashDrawerService(seed, DualUsdVesProfile().Object);
            sessionId = (await drawer.OpenSessionAsync(1000m, Rate, openingBalanceUsd: 100m)).Id;

            var customer = new Customer { CedulaOrRif = "V-31111222", Name = "Cliente Hold Lock", Phone = "0414", IsDefault = false, IsActive = true };
            seed.Customers.Add(customer);
            var sale = new Sale { Status = SaleStatus.Pending, AppliedRate = Rate };
            sale.Items.Add(new SaleItem { ProductId = 1, ProductName = "Producto PG", Quantity = 1m, UnitPrice = 100m, UnitPriceBsS = 5000m, Subtotal = 100m, SubtotalBsS = 5000m });
            seed.Sales.Add(sale);
            await seed.SaveChangesAsync();
            saleId = sale.Id;
            customerId = customer.Id;
        }

        // Tomamos el lock de la sesión para simular un cierre concurrente en progreso mientras HoldSaleAsync
        // lee la sesión abierta y construye el abono inicial parcial en efectivo.
        await using var gate = new NpgsqlConnection(database.ConnectionString);
        await gate.OpenAsync();
        await using var gateTx = await gate.BeginTransactionAsync();
        await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@sessionId)", gate, gateTx))
        {
            lockCmd.Parameters.AddWithValue("sessionId", (long)sessionId);
            await lockCmd.ExecuteScalarAsync();
        }

        var holdTask = Task.Run(async () =>
        {
            await using var ctx = database.CreateSalesDbContext();
            await CreateSalesService(ctx).HoldSaleAsync(saleId, new HoldSaleRequestDto
            {
                CustomerId = customerId,
                ExchangeRate = Rate,
                InitialPayments = new List<AddPaymentRequestDto>
                {
                    new() { PaymentMethodId = 2, AmountUSD = 20m, AmountBsS = 1000m, ExchangeRate = Rate }
                }
            });
        });

        Assert.True(await WaitForUngrantedSingleKeyAdvisoryLockAsync(database.ConnectionString, sessionId, TimeSpan.FromSeconds(20)));

        // Cerramos la sesión en BD antes de liberar el lock de sesión (simulando que el cierre ganó el lock).
        await using (var closeConn = new NpgsqlConnection(database.ConnectionString))
        {
            await closeConn.OpenAsync();
            await using var closeCmd = new NpgsqlCommand(
                "UPDATE \"CashDrawerSessions\" SET \"Status\" = @closed, \"ClosedAt\" = NOW() WHERE \"Id\" = @id",
                closeConn);
            closeCmd.Parameters.AddWithValue("closed", (int)CashDrawerStatus.Closed);
            closeCmd.Parameters.AddWithValue("id", sessionId);
            await closeCmd.ExecuteNonQueryAsync();
        }

        await gateTx.RollbackAsync();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => holdTask.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Contains("cerrada", ex.Message, StringComparison.OrdinalIgnoreCase);

        await using var verify = database.CreateSalesDbContext();
        Assert.Equal(0, await verify.CashTransactions.CountAsync(t => t.SessionId == sessionId && t.SaleId == saleId));
        Assert.Equal(0, await verify.SalePayments.CountAsync(p => p.SaleId == saleId));
    }

    [Fact]
    public async Task P6_RegisterCreditPaymentAsync_HeaderOnlyIdempotencyKey_ConcurrentCalls_ChargesOnce()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true);

        int customerId;
        int methodId;
        await using (var seed = database.CreateSalesDbContext())
        {
            var drawer = new CashDrawerService(seed, DualUsdVesProfile().Object);
            await drawer.OpenSessionAsync(1000m, Rate, openingBalanceUsd: 100m);

            methodId = await seed.PaymentMethods
                .Where(pm => !pm.IsCash && pm.IsActive)
                .Select(pm => pm.Id)
                .FirstAsync();

            var customer = new Customer
            {
                CedulaOrRif = "V-32111222",
                Name = "Cliente Idem Header",
                Phone = "0414",
                IsDefault = false,
                IsActive = true,
                IsCreditEnabled = true,
                CreditLimitUSD = 500m
            };
            seed.Customers.Add(customer);
            await seed.SaveChangesAsync();
            customerId = customer.Id;

            for (int i = 0; i < 2; i++)
            {
                var sale = new Sale
                {
                    CustomerId = customerId,
                    CustomerName = customer.Name,
                    CustomerCedula = customer.CedulaOrRif,
                    Status = SaleStatus.Completed,
                    InvoiceNumber = 2000 + i,
                    AppliedRate = Rate,
                    TotalUSD = 50m,
                    TotalBsS = 2500m,
                    Date = DateTime.UtcNow
                };
                seed.Sales.Add(sale);
                await seed.SaveChangesAsync();

                seed.Receivables.Add(new Receivable
                {
                    CustomerId = customerId,
                    SaleId = sale.Id,
                    OriginalUSD = 50m,
                    BalanceUSD = 50m,
                    Status = ReceivableStatus.Vigente,
                    IssuedAtUtc = DateTime.UtcNow,
                    DueDateUtc = DateTime.UtcNow.AddDays(7)
                });
            }
            await seed.SaveChangesAsync();
        }

        async Task<ActionResult<CreditPaymentResultDto>> InvokeAsync(string key)
        {
            await using var ctx = database.CreateSalesDbContext();
            var sales = CreateSalesService(ctx);
            var idempotency = new IdempotencyService(ctx);
            var userSvc = new Mock<ICurrentUserService>();
            userSvc.Setup(u => u.UserId).Returns("1");

            var http = new DefaultHttpContext();
            http.Request.Method = "POST";
            http.Request.Headers["Idempotency-Key"] = key;
            http.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "1"),
                new Claim(ClaimTypes.Role, "Cashier")
            }, "Test"));

            var controller = new SalesController(sales, userSvc.Object, idempotency)
            {
                ControllerContext = new ControllerContext { HttpContext = http }
            };

            // El body omite IdempotencyKey (solo viaja en el header HTTP).
            var request = new CreditPaymentRequest
            {
                CustomerId = customerId,
                AmountUSD = 50m,
                PaymentMethodId = methodId,
                IdempotencyKey = null
            };
            return await controller.RegisterCreditPaymentAsync(request);
        }

        // Retener el lock de cartera (3, customerId) para que ambas peticiones pasen ResolveAsync en MISS
        // y entren simultáneamente al lock de cliente.
        await using var gate = new NpgsqlConnection(database.ConnectionString);
        await gate.OpenAsync();
        await using var gateTx = await gate.BeginTransactionAsync();
        await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(3, @customerId)", gate, gateTx))
        {
            lockCmd.Parameters.AddWithValue("customerId", customerId);
            await lockCmd.ExecuteScalarAsync();
        }

        const string sharedKey = "CXC-HDR-ONLY-001";
        var r1 = Task.Run(() => InvokeAsync(sharedKey));
        var r2 = Task.Run(() => InvokeAsync(sharedKey));

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            await using var probe = new NpgsqlConnection(database.ConnectionString);
            await probe.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                "SELECT COUNT(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND objsubid = 2 AND classid::bigint = 3 AND objid::bigint = @id",
                probe);
            cmd.Parameters.AddWithValue("id", (long)customerId);
            if ((long)(await cmd.ExecuteScalarAsync())! >= 2) break;
            await Task.Delay(80);
        }

        await gateTx.RollbackAsync();

        var responses = await Task.WhenAll(r1, r2);
        Assert.All(responses, res => Assert.True(res.Result is OkObjectResult or ContentResult));

        await using var verify = database.CreateSalesDbContext();
        Assert.Equal(1, await verify.ReceivablePayments.CountAsync(p => p.CustomerId == customerId));
        decimal remainingDebt = await verify.Receivables
            .Where(r => r.CustomerId == customerId)
            .SumAsync(r => r.BalanceUSD);
        Assert.Equal(50m, remainingDebt);
    }

    [Fact]
    public async Task P7_CompleteSaleAsync_LocalOnlyCashAgainstConcurrentlyClosedSession_RejectsWithoutPersisting()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true);

        int saleId;
        int sessionId;
        await using (var seed = database.CreateSalesDbContext())
        {
            var drawer = new CashDrawerService(seed, DualUsdVesProfile().Object);
            sessionId = (await drawer.OpenSessionAsync(1000m, Rate, openingBalanceUsd: 100m)).Id;

            var sale = new Sale { Status = SaleStatus.Pending, AppliedRate = Rate };
            sale.Items.Add(new SaleItem { ProductId = 1, ProductName = "Producto PG", Quantity = 1m, UnitPrice = 10m, UnitPriceBsS = 500m, Subtotal = 10m, SubtotalBsS = 500m });
            seed.Sales.Add(sale);
            await seed.SaveChangesAsync();
            saleId = sale.Id;
        }

        // Retener el lock de sesión para simular un cierre concurrente mientras CompleteSaleAsync
        // llega con { Amount = 0, AmountLocal = 500 } en efectivo Bs.S.
        await using var gate = new NpgsqlConnection(database.ConnectionString);
        await gate.OpenAsync();
        await using var gateTx = await gate.BeginTransactionAsync();
        await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@sessionId)", gate, gateTx))
        {
            lockCmd.Parameters.AddWithValue("sessionId", (long)sessionId);
            await lockCmd.ExecuteScalarAsync();
        }

        var checkoutTask = Task.Run(async () =>
        {
            await using var ctx = database.CreateSalesDbContext();
            var inv = new Mock<IInventoryService>();
            inv.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);
            inv.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<SaleProductInfoDto>
                {
                    new() { Id = 1, Name = "Producto PG", PriceUSD = 10m, PriceRetailUSD = 10m, PriceBsS = 500m, IsActive = true }
                });
            return await CreateSalesService(ctx, inv.Object).CompleteSaleAsync(
                saleId,
                exchangeRate: Rate,
                payments: new[] { new PaymentInfo(PaymentMethodId: 2, Amount: 0m, AmountLocal: 500m, Reference: null) });
        });

        Assert.True(await WaitForUngrantedSingleKeyAdvisoryLockAsync(database.ConnectionString, sessionId, TimeSpan.FromSeconds(20)));

        await using (var closeConn = new NpgsqlConnection(database.ConnectionString))
        {
            await closeConn.OpenAsync();
            await using var closeCmd = new NpgsqlCommand(
                "UPDATE \"CashDrawerSessions\" SET \"Status\" = @closed, \"ClosedAt\" = NOW() WHERE \"Id\" = @id",
                closeConn);
            closeCmd.Parameters.AddWithValue("closed", (int)CashDrawerStatus.Closed);
            closeCmd.Parameters.AddWithValue("id", sessionId);
            await closeCmd.ExecuteNonQueryAsync();
        }

        await gateTx.RollbackAsync();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => checkoutTask.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Contains("cerrada", ex.Message, StringComparison.OrdinalIgnoreCase);

        await using var verify = database.CreateSalesDbContext();
        Assert.Equal(0, await verify.CashTransactions.CountAsync(t => t.SessionId == sessionId && t.SaleId == saleId));
        var persistedSale = await verify.Sales.AsNoTracking().SingleAsync(s => s.Id == saleId);
        Assert.Equal(SaleStatus.Pending, persistedSale.Status);
    }
}
