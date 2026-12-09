using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Backend.API.Hubs;
using Backend.API.Services;
using CommandCenter.Tests.Builders;
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Core.Events;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;
using SalesService = Sales.Module.Services.SalesService;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Pruebas unitarias de regresión para el Lote 1 (Integridad Financiera y Concurrencia).
/// Cubren: precios manuales en cambios de mercancía, consistencia USD/Bs.S en abonos CxC,
/// anclaje BCV en adelantos method-aware, vuelto local / bloqueo Saldo a Favor en HoldSaleAsync,
/// replay idempotente antes de consumir tokens single-use, lock de caja en efectivo local
/// con Amount==0, y validación de liquidez por moneda en AddTransactionAsync / VoidAdvanceAsync.
/// </summary>
public sealed class Lote1FinancialIntegrityUnitTests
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

    private static Mock<ISystemSettingsService> DefaultSettings(decimal rate = Rate, decimal commissionPct = 10m)
    {
        var store = new Dictionary<string, string?>
        {
            [SettingKeys.Returns.ReturnWindowDays] = "0",
            [SettingKeys.CustomerCredit.AdvanceExpirationDays] = "0",
            [SettingKeys.AllowNegativeStock] = "False",
            [SettingKeys.CashAdvanceTransferCommissionPct] = commissionPct.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [SettingKeys.CashAdvanceCashCommissionPct] = commissionPct.ToString(System.Globalization.CultureInfo.InvariantCulture),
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

    private static Mock<IInventoryService> CreateInventoryRateMock(decimal rate)
    {
        var inv = new Mock<IInventoryService>();
        inv.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(rate);
        return inv;
    }

    private static (SalesDbContext SalesDb, SqliteConnection SqliteConn, InventoryDbContext InvDb, InventoryService Inv, CashDrawerService Drawer, CustomerCreditService Credit, SalesReturnService Returns) CreateReturnStack(decimal rate = Rate)
    {
        var (salesDb, conn) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        TestDatabaseFactory.SeedStandardSalesDataAsync(salesDb).GetAwaiter().GetResult();

        var invDb = TestDatabaseFactory.CreateInventoryDbContext("lote1_inv_" + Guid.NewGuid().ToString("N"));
        invDb.Database.EnsureCreated();
        invDb.ExchangeRateHistory.Add(new ExchangeRateHistory
        {
            Date = TimeZoneHelper.GetVenezuelaDate(),
            Rate = rate,
            UpdatedAt = DateTime.UtcNow
        });
        invDb.SaveChanges();

        var profile = DualUsdVesProfile();
        var settings = DefaultSettings(rate);
        var invService = new InventoryService(invDb, cache: new MemoryCache(new MemoryCacheOptions()));
        var drawer = new CashDrawerService(salesDb, profile.Object);
        var credit = new CustomerCreditService(salesDb, drawer, invService, settings.Object, profile.Object);
        var rateProvider = new Mock<ITodayExchangeRateProvider>();
        rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(rate);
        var returns = new SalesReturnService(
            salesDb,
            invService,
            drawer,
            credit,
            settings.Object,
            profile.Object,
            todayRateProvider: rateProvider.Object);

        return (salesDb, conn, invDb, invService, drawer, credit, returns);
    }

    private static async Task<(Sale OriginalSale, Product ExchangeProd, Customer Customer, User Cashier, User Admin)> SeedExchangeScenarioAsync(
        SalesDbContext salesDb,
        InventoryDbContext invDb,
        int invoiceNumber = 700)
    {
        var prodOrig = new Product
        {
            SKU = "ORIG-" + Guid.NewGuid().ToString("N")[..5],
            Name = "Camisa Original",
            CostPriceUSD = 3m,
            PriceUSD = 10m,
            PriceRetailUSD = 10m,
            PriceBsS = 500m,
            StockQuantity = 10m,
            IsActive = true
        };
        var prodExch = new Product
        {
            SKU = "EXCH-" + Guid.NewGuid().ToString("N")[..5],
            Name = "Televisor Cambio",
            CostPriceUSD = 300m,
            PriceUSD = 500m,
            PriceRetailUSD = 500m,
            PriceBsS = 25000m,
            StockQuantity = 5m,
            IsActive = true
        };
        invDb.Products.AddRange(prodOrig, prodExch);
        await invDb.SaveChangesAsync();

        var customer = new Customer
        {
            CedulaOrRif = "V-" + Random.Shared.Next(10000000, 99999999),
            Name = "Cliente Cambio",
            Phone = "04141112233",
            IsDefault = false,
            IsActive = true
        };
        var cashier = new User
        {
            Name = "Cajero Prueba",
            FullName = "Cajero Prueba",
            Cedula = "CAJ-" + Random.Shared.Next(1000, 9999),
            PasswordHash = "x",
            Role = UserRole.Cashier
        };
        var admin = new User
        {
            Name = "Admin Prueba",
            FullName = "Admin Prueba",
            Cedula = "ADM-" + Random.Shared.Next(1000, 9999),
            PasswordHash = "x",
            Role = UserRole.Admin
        };
        salesDb.Customers.Add(customer);
        salesDb.Users.AddRange(cashier, admin);
        await salesDb.SaveChangesAsync();

        var sale = new Sale
        {
            InvoiceNumber = invoiceNumber,
            CustomerId = customer.Id,
            CustomerName = customer.Name,
            CustomerCedula = customer.CedulaOrRif,
            CashierId = cashier.Id,
            Status = SaleStatus.Completed,
            SaleType = SaleType.Merchandise,
            DeliveryStatus = SaleDeliveryStatus.Delivered,
            Date = DateTime.UtcNow,
            AppliedRate = Rate,
            Subtotal = 10m,
            TotalUSD = 10m,
            SubtotalBsS = 500m,
            TotalBsS = 500m,
            FinalPaidAmountBsS = 500m,
            PrimaryCurrencyCode = "USD",
            SecondaryCurrencyCode = "VES",
            MonetaryMode = "Dual"
        };
        sale.Items.Add(new SaleItem
        {
            ProductId = prodOrig.Id,
            ProductName = prodOrig.Name,
            Quantity = 1m,
            DeliveredQuantity = 1m,
            UnitPrice = 10m,
            UnitPriceBsS = 500m,
            Subtotal = 10m,
            SubtotalBsS = 500m,
            UnitCostUSD = 3m,
            UnitCostLocal = 150m
        });
        salesDb.Sales.Add(sale);
        await salesDb.SaveChangesAsync();

        return (sale, prodExch, customer, cashier, admin);
    }

    private static (AuthorizationCoordinator Coordinator, Func<string?> GetLastToken) CreateRealCoordinator(SalesDbContext db)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JwtSettings:Key"] = "Lote1_Unit_Test_Jwt_Secret_Key_At_Least_32_Chars!",
                ["JwtSettings:Issuer"] = "SolucionesPos",
                ["JwtSettings:Audience"] = "PosClient"
            })
            .Build();
        string? lastToken = null;
        var notifier = new Mock<IAuthorizationNotifier>();
        notifier.Setup(n => n.NotifyResolvedAsync(It.IsAny<AuthorizationRequestDto>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback<AuthorizationRequestDto, string?, CancellationToken>((_, tok, _) => lastToken = tok)
            .Returns(Task.CompletedTask);
        var authService = new AuthorizationService(db);
        var tokenService = new AuthorizationTokenService(config);
        var coordinator = new AuthorizationCoordinator(authService, tokenService, notifier.Object, db);
        return (coordinator, () => lastToken);
    }

    private static SalesReturnsController CreateReturnsController(
        ISalesReturnService returnService,
        int userId,
        UserRole role,
        IIdempotencyService? idempotencyService = null,
        IAuthorizationCoordinator? coordinator = null,
        string? idempotencyKeyHeader = null,
        string? authTokenHeader = null)
    {
        var userSvc = new Mock<ICurrentUserService>();
        userSvc.Setup(u => u.UserId).Returns(userId.ToString());
        userSvc.Setup(u => u.UserRole).Returns(role);

        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimTypes.Role, role.ToString())
        }, "Test"));
        if (!string.IsNullOrWhiteSpace(idempotencyKeyHeader))
        {
            http.Request.Headers["Idempotency-Key"] = idempotencyKeyHeader;
        }
        if (!string.IsNullOrWhiteSpace(authTokenHeader))
        {
            http.Request.Headers["X-Authorization-Token"] = authTokenHeader;
        }

        return new SalesReturnsController(
            returnService,
            userSvc.Object,
            DefaultSettings().Object,
            idempotencyService,
            coordinator)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
    }

    // -------------------------------------------------------------------------
    // Punto 1: Precios manuales en Cambios de Mercancía
    // -------------------------------------------------------------------------

    [Fact]
    public async Task P1_ExecuteReturnAsync_ExchangeWithCustomPriceAndUnauthorizedFlag_ThrowsUnauthorized()
    {
        var (salesDb, conn, invDb, _, _, _, returns) = CreateReturnStack();
        using var _1 = salesDb;
        using var _2 = conn;
        using var _3 = invDb;

        var (sale, exchProd, _, cashier, _) = await SeedExchangeScenarioAsync(salesDb, invDb);
        var origItemId = sale.Items.Single().Id;

        var req = new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.MerchandiseExchange,
            ReasonCategory = SalesReturnReasonCategory.ProductExchange,
            Items = new List<SalesReturnLineRequest>
            {
                new() { OriginalOrderItemId = origItemId, GoodConditionQty = 1m }
            },
            ExchangeOrder = new ReturnExchangeOrderRequest
            {
                Items = new List<ReturnExchangeCartItemRequest>
                {
                    new() { ProductId = exchProd.Id, Quantity = 1m, CustomUnitPriceUsd = 0.01m }
                }
            }
        };

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            returns.ExecuteReturnAsync(sale.Id, req, cashier.Id, isPriceOverrideAuthorized: false));

        Assert.Equal(0, await salesDb.SalesReturns.CountAsync());
        Assert.Equal(5m, (await invDb.Products.AsNoTracking().SingleAsync(p => p.Id == exchProd.Id)).StockQuantity);
    }

    [Fact]
    public async Task P1_SalesReturnsController_CashierTokenWithoutCustomPrices_RejectsTamperedCustomPriceWith403()
    {
        var (salesDb, conn, invDb, _, _, _, returns) = CreateReturnStack();
        using var _1 = salesDb;
        using var _2 = conn;
        using var _3 = invDb;

        var (sale, exchProd, customer, cashier, admin) = await SeedExchangeScenarioAsync(salesDb, invDb);
        var origItemId = sale.Items.Single().Id;
        var (coordinator, getLastToken) = CreateRealCoordinator(salesDb);

        // Supervisor aprueba una devolución normal SIN precios custom en el contexto.
        var created = await coordinator.CreateAsync(new RequestAuthorizationContract
        {
            ActionType = AuthorizationActionType.SalesReturn,
            SaleId = sale.Id,
            CustomerId = customer.Id,
            CustomerName = customer.Name,
            ReturnResolutionType = (int)SalesReturnResolutionType.MerchandiseExchange,
            ReturnTotalBsS = 500m,
            ReturnLines = new List<SalesReturnLineContract>
            {
                new() { OriginalOrderItemId = origItemId, GoodConditionQty = 1m }
            }
        }, cashier.Id, cashier.Name, UserRole.Cashier);
        Assert.Equal(CreateAuthorizationOutcome.Created, created.Outcome);

        var resolved = await coordinator.ResolveAsync(created.Request!.Id, admin.Id, admin.Name, approved: true);
        Assert.Equal(ResolveAuthorizationOutcome.Resolved, resolved.Outcome);
        string? issuedToken = getLastToken();
        Assert.False(string.IsNullOrWhiteSpace(issuedToken));

        // El cajero intenta colar CustomUnitPriceUsd = 0.01m usando el token sin precios custom.
        var req = new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.MerchandiseExchange,
            ReasonCategory = SalesReturnReasonCategory.ProductExchange,
            Items = new List<SalesReturnLineRequest>
            {
                new() { OriginalOrderItemId = origItemId, GoodConditionQty = 1m }
            },
            ExchangeOrder = new ReturnExchangeOrderRequest
            {
                Items = new List<ReturnExchangeCartItemRequest>
                {
                    new() { ProductId = exchProd.Id, Quantity = 1m, CustomUnitPriceUsd = 0.01m }
                }
            }
        };

        var controller = CreateReturnsController(
            returns,
            cashier.Id,
            UserRole.Cashier,
            coordinator: coordinator,
            authTokenHeader: issuedToken);

        var response = await controller.ExecuteReturnAsync(sale.Id, req);
        var obj = Assert.IsType<ObjectResult>(response.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, obj.StatusCode);
        Assert.Equal(0, await salesDb.SalesReturns.CountAsync());
    }

    [Fact]
    public async Task P1_SalesReturnsController_CashierTokenWithBoundCustomPricesAndAdminBypass_Succeeds()
    {
        var (salesDb, conn, invDb, _, _, _, returns) = CreateReturnStack();
        using var _1 = salesDb;
        using var _2 = conn;
        using var _3 = invDb;

        var (sale, exchProd, customer, cashier, admin) = await SeedExchangeScenarioAsync(salesDb, invDb);
        var origItemId = sale.Items.Single().Id;
        var (coordinator, getLastToken) = CreateRealCoordinator(salesDb);

        var created = await coordinator.CreateAsync(new RequestAuthorizationContract
        {
            ActionType = AuthorizationActionType.SalesReturn,
            SaleId = sale.Id,
            CustomerId = customer.Id,
            CustomerName = customer.Name,
            ReturnResolutionType = (int)SalesReturnResolutionType.MerchandiseExchange,
            ReturnTotalBsS = 500m,
            ReturnLines = new List<SalesReturnLineContract>
            {
                new() { OriginalOrderItemId = origItemId, GoodConditionQty = 1m }
            },
            ExchangeCustomPrices = new List<SalesReturnExchangeCustomPriceContract>
            {
                new() { ProductId = exchProd.Id, Quantity = 1m, CustomUnitPriceUsd = 10m }
            }
        }, cashier.Id, cashier.Name, UserRole.Cashier);
        Assert.Equal(CreateAuthorizationOutcome.Created, created.Outcome);

        var resolved = await coordinator.ResolveAsync(created.Request!.Id, admin.Id, admin.Name, approved: true);
        Assert.Equal(ResolveAuthorizationOutcome.Resolved, resolved.Outcome);
        string? issuedToken = getLastToken();
        Assert.False(string.IsNullOrWhiteSpace(issuedToken));

        var req = new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.MerchandiseExchange,
            ReasonCategory = SalesReturnReasonCategory.ProductExchange,
            Items = new List<SalesReturnLineRequest>
            {
                new() { OriginalOrderItemId = origItemId, GoodConditionQty = 1m }
            },
            ExchangeOrder = new ReturnExchangeOrderRequest
            {
                Items = new List<ReturnExchangeCartItemRequest>
                {
                    new() { ProductId = exchProd.Id, Quantity = 1m, CustomUnitPriceUsd = 10m }
                }
            }
        };

        var controller = CreateReturnsController(
            returns,
            cashier.Id,
            UserRole.Cashier,
            coordinator: coordinator,
            authTokenHeader: issuedToken);

        var response = await controller.ExecuteReturnAsync(sale.Id, req);
        var ok = Assert.IsType<OkObjectResult>(response.Result);
        var dto = Assert.IsType<SalesReturnResultDto>(ok.Value);
        Assert.Equal(500m, dto.ExchangeTotalBsS);

        // También verificamos que un Admin puede ejecutar cambio con precio manual sin token.
        var (sale2, exchProd2, _, _, _) = await SeedExchangeScenarioAsync(salesDb, invDb, invoiceNumber: 710);
        var reqAdmin = new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.MerchandiseExchange,
            ReasonCategory = SalesReturnReasonCategory.ProductExchange,
            Items = new List<SalesReturnLineRequest>
            {
                new() { OriginalOrderItemId = sale2.Items.Single().Id, GoodConditionQty = 1m }
            },
            ExchangeOrder = new ReturnExchangeOrderRequest
            {
                Items = new List<ReturnExchangeCartItemRequest>
                {
                    new() { ProductId = exchProd2.Id, Quantity = 1m, CustomUnitPriceUsd = 10m }
                }
            }
        };
        var adminController = CreateReturnsController(returns, admin.Id, UserRole.Admin);
        var adminResp = await adminController.ExecuteReturnAsync(sale2.Id, reqAdmin);
        Assert.IsType<OkObjectResult>(adminResp.Result);
    }

    // -------------------------------------------------------------------------
    // Punto 3: Consistencia USD/Bs.S y enteros en Pagos de Crédito
    // -------------------------------------------------------------------------

    private static async Task<(SalesDbContext Db, SalesService Sales, Customer Customer)> CreateCreditPaymentHarnessAsync()
    {
        var db = TestDatabaseFactory.CreateSalesDbContext("lote1_cxc_" + Guid.NewGuid().ToString("N"));
        await TestDatabaseFactory.SeedStandardSalesDataAsync(db);

        var profile = DualUsdVesProfile();
        var settings = DefaultSettings(Rate);
        var inv = CreateInventoryRateMock(Rate);
        var drawer = new CashDrawerService(db, profile.Object);
        await drawer.OpenSessionAsync(1000m, Rate, openingBalanceUsd: 500m);

        var creditService = new CustomerCreditService(db, drawer, inv.Object, settings.Object, profile.Object);
        var sales = new SalesService(
            db,
            inv.Object,
            Mock.Of<IDomainEventDispatcher>(),
            drawer,
            settings.Object,
            monetaryProfileService: profile.Object,
            customerCreditService: creditService);

        var customer = new Customer
        {
            CedulaOrRif = "V-" + Random.Shared.Next(10000000, 99999999),
            Name = "Deudor Prueba",
            Phone = "04141112233",
            IsDefault = false,
            IsActive = true,
            IsCreditEnabled = true,
            CreditLimitUSD = 500m
        };
        db.Customers.Add(customer);
        await db.SaveChangesAsync();

        var sale = new Sale
        {
            CustomerId = customer.Id,
            CustomerName = customer.Name,
            CustomerCedula = customer.CedulaOrRif,
            Status = SaleStatus.Completed,
            InvoiceNumber = 1001,
            AppliedRate = Rate,
            TotalUSD = 100m,
            TotalBsS = 5000m,
            Date = DateTime.UtcNow
        };
        db.Sales.Add(sale);
        await db.SaveChangesAsync();

        db.Receivables.Add(new Receivable
        {
            CustomerId = customer.Id,
            SaleId = sale.Id,
            OriginalUSD = 100m,
            BalanceUSD = 100m,
            Status = ReceivableStatus.Vigente,
            IssuedAtUtc = DateTime.UtcNow,
            DueDateUtc = DateTime.UtcNow.AddDays(7)
        });
        await db.SaveChangesAsync();

        return (db, sales, customer);
    }

    [Fact]
    public async Task P3_RegisterCreditPaymentAsync_InconsistentUsdAndLocalAmounts_ThrowsArgumentException()
    {
        var (db, sales, customer) = await CreateCreditPaymentHarnessAsync();
        using var _ = db;

        // Bolsillo VES: AmountUSD=100 vs AmountLocal=1 a tasa 50 -> incoherente.
        var exPocket = await Assert.ThrowsAsync<ArgumentException>(() =>
            sales.RegisterCreditPaymentAsync(new CreditPaymentRequest
            {
                CustomerId = customer.Id,
                Payments = new List<CreditPaymentMethodLineRequest>
                {
                    new() { CustomerCreditCurrency = "VES", AmountUSD = 100m, AmountLocal = 1m }
                }
            }));
        Assert.Contains("consistentes", exPocket.Message);

        // Método comercial efectivo Bs.S (Id=2): AmountUSD=100 vs AmountLocal=1 a tasa 50 -> incoherente.
        var exCommercial = await Assert.ThrowsAsync<ArgumentException>(() =>
            sales.RegisterCreditPaymentAsync(new CreditPaymentRequest
            {
                CustomerId = customer.Id,
                Payments = new List<CreditPaymentMethodLineRequest>
                {
                    new() { PaymentMethodId = 2, AmountUSD = 100m, AmountLocal = 1m }
                }
            }));
        Assert.Contains("consistentes", exCommercial.Message);
    }

    [Fact]
    public async Task P3_RegisterCreditPaymentAsync_FractionalLocalCashRejected_WhileUsdCashAllowed()
    {
        var (db, sales, customer) = await CreateCreditPaymentHarnessAsync();
        using var _ = db;

        // Efectivo Bs.S (Id=2) con decimales en Dual VES -> rechazado.
        var exCash = await Assert.ThrowsAsync<ArgumentException>(() =>
            sales.RegisterCreditPaymentAsync(new CreditPaymentRequest
            {
                CustomerId = customer.Id,
                Payments = new List<CreditPaymentMethodLineRequest>
                {
                    new() { PaymentMethodId = 2, AmountUSD = 2.01m, AmountLocal = 100.50m }
                }
            }));
        Assert.Contains("enteros", exCash.Message);

        // Efectivo USD (Id=1) NO dispara falso rechazo de enteros Bs.S.
        var res = await sales.RegisterCreditPaymentAsync(new CreditPaymentRequest
        {
            CustomerId = customer.Id,
            Payments = new List<CreditPaymentMethodLineRequest>
            {
                new() { PaymentMethodId = 1, AmountUSD = 10m }
            }
        });
        Assert.Equal(10m, res.AmountUSD);
    }

    // -------------------------------------------------------------------------
    // Punto 4: Anclaje BCV en Avances de Efectivo Method-Aware
    // -------------------------------------------------------------------------

    [Fact]
    public async Task P4_MethodAwareCashAdvance_StaleClientRate_AnchorsToBcvBeforeComputingAmounts()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext("lote1_ca_" + Guid.NewGuid().ToString("N"));
        await TestDatabaseFactory.SeedStandardSalesDataAsync(db);

        const decimal bcvRate = 100m;
        const decimal staleClientRate = 60m;

        var profile = DualUsdVesProfile();
        var settings = DefaultSettings(bcvRate, commissionPct: 10m);
        var inv = CreateInventoryRateMock(bcvRate);
        inv.Setup(i => i.GetCashAdvanceProductAsync())
            .ReturnsAsync(new SaleProductInfoDto { Id = 1, Name = "Adelanto de Efectivo", IsCashAdvance = true });

        var drawer = new CashDrawerService(db, profile.Object);
        var sales = new SalesService(db, inv.Object, Mock.Of<IDomainEventDispatcher>(), drawer, settings.Object, monetaryProfileService: profile.Object);
        var coordinator = new CashAdvanceCoordinator(db, sales, drawer, settings.Object, profile.Object);

        var session = await drawer.OpenSessionAsync(0m, bcvRate, openingBalanceUsd: 500m);

        var result = await coordinator.ProcessAsync(
            session.Id,
            requestedAmountLocal: 100m,
            paymentMethodId: 4,
            paymentMethodName: "Pago Móvil",
            isTransfer: true,
            exchangeRate: staleClientRate,
            dispensedCashPaymentMethodId: 1,
            dispensedAmount: 100m,
            receivedPaymentMethodId: 4);

        Assert.Equal(10000m, result.ReceivedAmount);
        Assert.Equal(1000m, result.ReceivedCommissionAmount);
        Assert.Equal(11000m, result.ReceivedTotalAmount);
        Assert.Equal(bcvRate, result.ExpenseTransaction.ExchangeRate);
        Assert.Equal(bcvRate, result.IncomeTransaction.ExchangeRate);

        var persistedSale = await db.Sales.AsNoTracking().SingleAsync(s => s.Id == result.RelatedSaleId);
        Assert.Equal(bcvRate, persistedSale.AppliedRate);
        Assert.Equal(11000m, persistedSale.TotalBsS);
        Assert.Equal(110m, persistedSale.TotalUSD);
    }

    // -------------------------------------------------------------------------
    // Punto 5: HoldSaleAsync vuelto local y bloqueo sobrepago Saldo a Favor
    // -------------------------------------------------------------------------

    [Fact]
    public async Task P5_HoldSaleAsync_UsdCashOverpayment_AttributesChangeToLocalDrawerAndRejectsIfNoLocalCash()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext("lote1_hold_usd_" + Guid.NewGuid().ToString("N"));
        await TestDatabaseFactory.SeedStandardSalesDataAsync(db);

        var profile = DualUsdVesProfile();
        var settings = DefaultSettings(Rate);
        var inv = CreateInventoryRateMock(Rate);
        inv.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SaleProductInfoDto>
            {
                new() { Id = 1, Name = "Cafe", PriceUSD = 15m, PriceRetailUSD = 15m, PriceBsS = 750m, IsActive = true }
            });

        var drawer = new CashDrawerService(db, profile.Object);
        // Caso A: 0 Bs.S en caja y $500 USD en caja. Pagar $15 con billete de $20 USD debe exigir Bs.S para el vuelto
        // (nunca contar los $20 USD entrantes como liquidez Bs.S!).
        await drawer.OpenSessionAsync(0m, Rate, openingBalanceUsd: 500m);

        var customer = new Customer { CedulaOrRif = "V-19111222", Name = "Cliente Hold", Phone = "0414", IsDefault = false, IsActive = true };
        db.Customers.Add(customer);
        var sale = new Sale { Status = SaleStatus.Pending, AppliedRate = Rate };
        sale.Items.Add(new SaleItem { ProductId = 1, ProductName = "Cafe", Quantity = 1m, UnitPrice = 15m, UnitPriceBsS = 750m, Subtotal = 15m, SubtotalBsS = 750m });
        db.Sales.Add(sale);
        await db.SaveChangesAsync();

        var sales = new SalesService(db, inv.Object, Mock.Of<IDomainEventDispatcher>(), drawer, settings.Object, monetaryProfileService: profile.Object);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sales.HoldSaleAsync(sale.Id, new HoldSaleRequestDto
            {
                CustomerId = customer.Id,
                ExchangeRate = Rate,
                InitialPayments = new List<AddPaymentRequestDto>
                {
                    new() { PaymentMethodId = 1, AmountUSD = 20m, AmountBsS = 1000m, ExchangeRate = Rate }
                }
            }));

        // Caso B: con Bs.S 500 en caja y una venta nueva, el vuelto (Bs.S 250) se atribuye al método local (Id=2), NUNCA al USD (Id=1).
        var session = await db.CashDrawerSessions.SingleAsync();
        session.OpeningBalanceLocal = 500m;
        var sale2 = new Sale { Status = SaleStatus.Pending, AppliedRate = Rate };
        sale2.Items.Add(new SaleItem { ProductId = 1, ProductName = "Cafe", Quantity = 1m, UnitPrice = 15m, UnitPriceBsS = 750m, Subtotal = 15m, SubtotalBsS = 750m });
        db.Sales.Add(sale2);
        await db.SaveChangesAsync();

        await sales.HoldSaleAsync(sale2.Id, new HoldSaleRequestDto
        {
            CustomerId = customer.Id,
            ExchangeRate = Rate,
            InitialPayments = new List<AddPaymentRequestDto>
            {
                new() { PaymentMethodId = 1, AmountUSD = 20m, AmountBsS = 1000m, ExchangeRate = Rate }
            }
        });

        var changeTx = await db.CashTransactions.AsNoTracking()
            .SingleAsync(t => t.SaleId == sale2.Id && t.Type == CashTransactionType.Expense);
        Assert.Equal(2, changeTx.PaymentMethodId);
        Assert.Equal("Bs.S", changeTx.CurrencyCode);
        Assert.Equal(250m, changeTx.AmountLocal);
    }

    [Fact]
    public async Task P5_HoldSaleAsync_CustomerCreditOverpayment_ThrowsArgumentException()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext("lote1_hold_cred_" + Guid.NewGuid().ToString("N"));
        await TestDatabaseFactory.SeedStandardSalesDataAsync(db);

        var profile = DualUsdVesProfile();
        var settings = DefaultSettings(Rate);
        var inv = CreateInventoryRateMock(Rate);
        inv.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SaleProductInfoDto>
            {
                new() { Id = 1, Name = "Cafe", PriceUSD = 10m, PriceRetailUSD = 10m, PriceBsS = 500m, IsActive = true }
            });

        var drawer = new CashDrawerService(db, profile.Object);
        await drawer.OpenSessionAsync(1000m, Rate, openingBalanceUsd: 100m);

        var customer = new Customer { CedulaOrRif = "V-20111222", Name = "Cliente Wallet", Phone = "0414", IsDefault = false, IsActive = true };
        db.Customers.Add(customer);
        var sale = new Sale { Status = SaleStatus.Pending, AppliedRate = Rate };
        sale.Items.Add(new SaleItem { ProductId = 1, ProductName = "Cafe", Quantity = 1m, UnitPrice = 10m, UnitPriceBsS = 500m, Subtotal = 10m, SubtotalBsS = 500m });
        db.Sales.Add(sale);
        await db.SaveChangesAsync();

        var creditService = new Mock<ICustomerCreditService>();
        var sales = new SalesService(
            db,
            inv.Object,
            Mock.Of<IDomainEventDispatcher>(),
            drawer,
            settings.Object,
            monetaryProfileService: profile.Object,
            customerCreditService: creditService.Object);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            sales.HoldSaleAsync(sale.Id, new HoldSaleRequestDto
            {
                CustomerId = customer.Id,
                ExchangeRate = Rate,
                InitialPayments = new List<AddPaymentRequestDto>
                {
                    new() { CustomerCreditCurrency = "USD", AmountUSD = 20m, AmountBsS = 1000m, ExchangeRate = Rate }
                }
            }));
        Assert.Contains("Saldo a Favor", ex.Message);
        creditService.Verify(c => c.DebitPocketInTransactionAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<decimal>(),
            It.IsAny<CustomerCreditMovementType>(), It.IsAny<decimal>(),
            It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // -------------------------------------------------------------------------
    // Punto 6: Replay idempotente antes de consumir token de un solo uso
    // -------------------------------------------------------------------------

    [Fact]
    public async Task P6_SalesReturnsController_IdempotentReplay_DoesNotConsumeSingleUseTokenAgain()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext("lote1_idem_ret_" + Guid.NewGuid().ToString("N"));
        var idempotency = new IdempotencyService(db);

        var returnService = new Mock<ISalesReturnService>();
        returnService.Setup(s => s.PreviewReturnAsync(15, It.IsAny<PreviewSalesReturnRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesReturnPreviewDto { OriginalSaleId = 15, AvailableCreditBsS = 500m, TotalReturnedBsS = 500m, EffectiveCustomerId = 42 });
        returnService.Setup(s => s.ExecuteReturnAsync(15, It.IsAny<CreateSalesReturnRequest>(), 7, It.IsAny<int?>(), It.IsAny<ClaimExecutionContext?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<int?>(), It.IsAny<byte[]>(), It.IsAny<string?>(), It.IsAny<Func<CancellationToken, Task<ConsumeAuthorizationResult>>?>()))
            .Returns(async (
                int _,
                CreateSalesReturnRequest returnRequest,
                int _,
                int? _,
                ClaimExecutionContext? _,
                bool _,
                CancellationToken _,
                int? _,
                byte[]? payloadHash,
                string? requestPath,
                Func<CancellationToken, Task<ConsumeAuthorizationResult>>? consume) =>
            {
                if (consume is not null)
                {
                    var consumed = await consume(CancellationToken.None);
                    Assert.Equal(ConsumeAuthorizationOutcome.Consumed, consumed.Outcome);
                }

                var dto = new SalesReturnResultDto { Id = 88, ReturnNumber = "DEV-00088", OriginalOrderId = 15, TotalReturnedBsS = 500m };
                Assert.False(string.IsNullOrWhiteSpace(returnRequest.IdempotencyKey));
                Assert.NotNull(payloadHash);
                if (!string.IsNullOrWhiteSpace(returnRequest.IdempotencyKey) && payloadHash is not null)
                {
                    await idempotency.RegisterSuccessAsync(
                        returnRequest.IdempotencyKey,
                        requestPath ?? "/api/sales-returns/sales/15",
                        payloadHash,
                        200,
                        System.Text.Json.JsonSerializer.Serialize(dto),
                        7,
                        CancellationToken.None);
                    Assert.Equal(1, await db.IdempotentRequests.CountAsync());
                }

                return dto;
            });

        var coordinator = new Mock<IAuthorizationCoordinator>();
        coordinator.Setup(c => c.ConsumeSalesReturnAsync("TOK-ONCE", 7, It.IsAny<SalesReturnAuthorizationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AuthorizationConsumeResult(AuthorizationConsumeStatus.Consumed, null, 1, 1));

        CreateSalesReturnRequest BuildRequest() => new()
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            ReasonCategory = SalesReturnReasonCategory.DefectiveOrDamaged,
            Items = new List<SalesReturnLineRequest> { new() { OriginalOrderItemId = 1, GoodConditionQty = 1m } }
        };

        var c1 = CreateReturnsController(returnService.Object, 7, UserRole.Cashier, idempotency, coordinator.Object, "KEY-RET-1", "TOK-ONCE");
        var r1 = await c1.ExecuteReturnAsync(15, BuildRequest());
        Assert.IsType<OkObjectResult>(r1.Result);
        var registered = await db.IdempotentRequests.AsNoTracking().SingleAsync();
        Assert.Equal("KEY-RET-1", registered.Key);
        Assert.Equal("/api/sales-returns/sales/15", registered.RequestPath);
        Assert.Equal(7, registered.UserId);

        // En el replay (misma clave y payload), aunque se envíe un token nuevo o ya usado, no debe consumirlo.
        var c2 = CreateReturnsController(returnService.Object, 7, UserRole.Cashier, idempotency, coordinator.Object, "KEY-RET-1", "TOK-FRESH-OR-CONSUMED");
        var r2 = await c2.ExecuteReturnAsync(15, BuildRequest());
        Assert.IsType<ContentResult>(r2.Result);
        Assert.Equal("HIT", c2.Response.Headers["X-Cache-Lookup"].ToString());

        coordinator.Verify(c => c.ConsumeSalesReturnAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<SalesReturnAuthorizationContext>(), It.IsAny<CancellationToken>()), Times.Once);
        returnService.Verify(s => s.ExecuteReturnAsync(It.IsAny<int>(), It.IsAny<CreateSalesReturnRequest>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<ClaimExecutionContext?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<int?>(), It.IsAny<byte[]>(), It.IsAny<string?>(), It.IsAny<Func<CancellationToken, Task<ConsumeAuthorizationResult>>?>()), Times.Once);
    }

    [Fact]
    public async Task P6_CustomerCreditController_RefundIdempotentReplay_DoesNotConsumeSingleUseTokenAgain()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext("lote1_idem_ref_" + Guid.NewGuid().ToString("N"));
        var idempotency = new IdempotencyService(db);

        var creditService = new Mock<ICustomerCreditService>();
        creditService.Setup(c => c.RefundAdvanceCashAsync(42, It.IsAny<RefundCustomerAdvanceRequest>(), 7, It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<byte[]>(), It.IsAny<string?>(), It.IsAny<Func<CancellationToken, Task<ConsumeAuthorizationResult>>?>()))
            .Returns(async (
                int _,
                RefundCustomerAdvanceRequest refundRequest,
                int _,
                int _,
                CancellationToken _,
                byte[]? payloadHash,
                string? requestPath,
                Func<CancellationToken, Task<ConsumeAuthorizationResult>>? consume) =>
            {
                if (consume is not null)
                {
                    var consumed = await consume(CancellationToken.None);
                    Assert.Equal(ConsumeAuthorizationOutcome.Consumed, consumed.Outcome);
                }

                var dto = new RefundCustomerAdvanceResultDto { CustomerId = 42, RefundedAmount = 50m, Currency = "USD" };
                if (!string.IsNullOrWhiteSpace(refundRequest.IdempotencyKey) && payloadHash is not null)
                {
                    await idempotency.RegisterSuccessAsync(
                        refundRequest.IdempotencyKey,
                        requestPath ?? "/api/customer-credit/customers/42/refund",
                        payloadHash,
                        200,
                        System.Text.Json.JsonSerializer.Serialize(dto),
                        7,
                        CancellationToken.None);
                }

                return dto;
            });

        var coordinator = new Mock<IAuthorizationCoordinator>();
        coordinator.Setup(c => c.ConsumeCustomerAdvanceRefundAsync("TOK-REF-1", 7, It.IsAny<CustomerAdvanceRefundAuthorizationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AuthorizationConsumeResult(AuthorizationConsumeStatus.Consumed, null, 2, 1));

        CustomerCreditController BuildCtrl(string authTok)
        {
            var userSvc = new Mock<ICurrentUserService>();
            userSvc.Setup(u => u.UserId).Returns("7");
            userSvc.Setup(u => u.UserRole).Returns(UserRole.Cashier);

            var http = new DefaultHttpContext();
            http.Request.Method = "POST";
            http.Request.Headers["Idempotency-Key"] = "KEY-REF-1";
            http.Request.Headers["X-Authorization-Token"] = authTok;
            http.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "7"),
                new Claim(ClaimTypes.Role, "Cashier")
            }, "Test"));

            return new CustomerCreditController(
                creditService.Object,
                userSvc.Object,
                DefaultSettings().Object,
                idempotencyService: idempotency,
                authorizationCoordinator: coordinator.Object)
            {
                ControllerContext = new ControllerContext { HttpContext = http }
            };
        }

        RefundCustomerAdvanceRequest BuildReq() => new() { Currency = "USD", Amount = 50m, Reason = "Retiro autorizado" };
        var r1 = await BuildCtrl("TOK-REF-1").RefundAdvanceCashAsync(42, BuildReq());
        Assert.IsType<OkObjectResult>(r1.Result);

        var c2 = BuildCtrl("TOK-REF-2");
        var r2 = await c2.RefundAdvanceCashAsync(42, BuildReq());
        Assert.IsType<ContentResult>(r2.Result);
        Assert.Equal("HIT", c2.Response.Headers["X-Cache-Lookup"].ToString());

        coordinator.Verify(c => c.ConsumeCustomerAdvanceRefundAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CustomerAdvanceRefundAuthorizationContext>(), It.IsAny<CancellationToken>()), Times.Once);
        creditService.Verify(c => c.RefundAdvanceCashAsync(It.IsAny<int>(), It.IsAny<RefundCustomerAdvanceRequest>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<byte[]>(), It.IsAny<string?>(), It.IsAny<Func<CancellationToken, Task<ConsumeAuthorizationResult>>?>()), Times.Once);
    }

    // -------------------------------------------------------------------------
    // Punto 7: Lock de caja para efectivo local cuando Amount == 0 y AmountLocal > 0
    // -------------------------------------------------------------------------

    [Fact]
    public async Task P7_CompleteSaleAsync_LocalOnlyCashPaymentWithZeroUsd_LocksOpenCashDrawerSession()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext("lote1_lock_local_" + Guid.NewGuid().ToString("N"));
        await TestDatabaseFactory.SeedStandardSalesDataAsync(db);

        var profile = DualUsdVesProfile();
        var settings = DefaultSettings(Rate);
        var inv = CreateInventoryRateMock(Rate);
        inv.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SaleProductInfoDto>
            {
                new() { Id = 1, Name = "Harina", PriceUSD = 20m, PriceRetailUSD = 20m, PriceBsS = 1000m, IsActive = true }
            });

        var drawerMock = new Mock<ICashDrawerService>();
        drawerMock.Setup(d => d.GetOrCreateActiveSessionAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 99, Status = CashDrawerStatus.Open });
        drawerMock.Setup(d => d.AddTransactionAsync(
                It.IsAny<int>(), It.IsAny<CashTransactionType>(), It.IsAny<CashTransactionSource>(),
                It.IsAny<decimal>(), It.IsAny<decimal>(), It.IsAny<decimal>(), It.IsAny<string>(),
                It.IsAny<int?>(), It.IsAny<bool>(), It.IsAny<int?>(),
                It.IsAny<CancellationToken>(), It.IsAny<CashTransactionIdempotency?>(), It.IsAny<string?>()))
            .ReturnsAsync(new CashTransactionResponseDto { Id = 1 });

        var sale = new Sale { Status = SaleStatus.Pending, AppliedRate = Rate };
        sale.Items.Add(new SaleItem { ProductId = 1, ProductName = "Harina", Quantity = 1m, UnitPrice = 20m, UnitPriceBsS = 1000m, Subtotal = 20m, SubtotalBsS = 1000m });
        db.Sales.Add(sale);
        await db.SaveChangesAsync();

        var sales = new SalesService(db, inv.Object, Mock.Of<IDomainEventDispatcher>(), drawerMock.Object, settings.Object, monetaryProfileService: profile.Object);

        int invoice = await sales.CompleteSaleAsync(
            sale.Id,
            exchangeRate: Rate,
            payments: new[] { new PaymentInfo(PaymentMethodId: 2, Amount: 0m, AmountLocal: 1000m, Reference: null) });

        Assert.True(invoice > 0);
        drawerMock.Verify(d => d.LockOpenSessionForWriteAsync(99, It.IsAny<CancellationToken>()), Times.Once);
    }

    // -------------------------------------------------------------------------
    // Punto 8: Liquidez física en moneda correcta (CashDrawerService & VoidAdvanceAsync)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task P8_CashDrawerAddTransactionAsync_ValidatesUsdBucketSeparatelyFromLocalDrawer()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext("lote1_liq_" + Guid.NewGuid().ToString("N"));
        await TestDatabaseFactory.SeedStandardSalesDataAsync(db);

        var drawer = new CashDrawerService(db, DualUsdVesProfile().Object);
        var session = await drawer.OpenSessionAsync(openingBalanceLocal: 0m, currentExchangeRate: Rate, openingBalanceUsd: 500m);

        // Con 0 Bs.S y $500 USD, un egreso físico de $100 USD debe aprobarse sin fallar por 0 Bs.S.
        var usdExpense = await drawer.AddTransactionAsync(
            sessionId: session.Id,
            type: CashTransactionType.Expense,
            source: CashTransactionSource.CashAdvance,
            amountLocal: 100m,
            amountUsd: 100m,
            exchangeRate: Rate,
            description: "Adelanto USD",
            referenceId: null,
            isPhysicalCash: true,
            paymentMethodId: 1,
            resolvedCurrencyCode: "USD");

        Assert.Equal("USD", usdExpense.CurrencyCode);
        Assert.Equal(400m, await drawer.GetPhysicalBalanceAsync(session.Id, PettyCashCurrency.Usd));

        // Con 10,000 Bs.S y $0 USD en la sesión, un egreso físico de $100 USD debe rechazarse.
        var sessionEntity = await db.CashDrawerSessions.SingleAsync();
        sessionEntity.OpeningBalanceLocal = 10000m;
        sessionEntity.OpeningBalanceUsd = 0m;
        db.CashTransactions.RemoveRange(db.CashTransactions);
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            drawer.AddTransactionAsync(
                sessionId: session.Id,
                type: CashTransactionType.Expense,
                source: CashTransactionSource.CashOut,
                amountLocal: 5000m,
                amountUsd: 100m,
                exchangeRate: Rate,
                description: "Egreso USD sin saldo",
                referenceId: null,
                isPhysicalCash: true,
                paymentMethodId: 1,
                resolvedCurrencyCode: "USD"));
    }

    [Fact]
    public async Task P8_VoidAdvanceAsync_InsufficientPhysicalCashInDrawer_RejectsWithoutDrivingNegative()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext("lote1_void_adv_" + Guid.NewGuid().ToString("N"));
        await TestDatabaseFactory.SeedStandardSalesDataAsync(db);

        var profile = DualUsdVesProfile();
        var settings = DefaultSettings(Rate);
        var inv = CreateInventoryRateMock(Rate);

        var drawer = new CashDrawerService(db, profile.Object);
        var credit = new CustomerCreditService(db, drawer, inv.Object, settings.Object, profile.Object);

        var customer = new Customer { CedulaOrRif = "V-21111222", Name = "Cliente Anticipo", Phone = "0414", IsDefault = false, IsActive = true };
        var admin = new User { Name = "Admin", FullName = "Admin", Cedula = "ADM-1", PasswordHash = "x", Role = UserRole.Admin };
        db.Customers.Add(customer);
        db.Users.Add(admin);
        await db.SaveChangesAsync();

        // Turno 1: recibe Bs.S 500 de anticipo en efectivo y cierra.
        var s1 = await drawer.OpenSessionAsync(0m, Rate, openingBalanceUsd: 0m);
        var adv = await credit.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = 2,
            Amount = 500m
        }, admin.Id);
        // 22A-S3: el cierre manual del turno con actividad exige su Reporte Z.
        db.DailyClosures.Add(new DailyClosure
        {
            SessionId = s1.Id,
            ClosureDate = DateTime.UtcNow,
            ExchangeRate = Rate
        });
        await db.SaveChangesAsync();
        await drawer.CloseSessionAsync(500m, Rate, actualClosingBalanceUsd: 0m);

        // Turno 2: abre solo con Bs.S 100. Anular el anticipo de Bs.S 500 debe rechazar antes de dejar saldo -400.
        var s2 = await drawer.OpenSessionAsync(100m, Rate, openingBalanceUsd: 0m);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            credit.VoidAdvanceAsync(adv.Lot.Id, new VoidCustomerAdvanceRequest { Reason = "Error de captura" }, admin.Id));
        Assert.Contains("insuficiente", ex.Message, StringComparison.OrdinalIgnoreCase);

        // El turno 2 sigue con Bs.S 100 y puede cerrar normalmente.
        Assert.Equal(100m, await drawer.GetPhysicalBalanceAsync(s2.Id, PettyCashCurrency.BsS));
        var closedS2 = await drawer.CloseSessionAsync(100m, Rate, actualClosingBalanceUsd: 0m);
        Assert.Equal(CashDrawerStatus.Closed, closedS2.Status);
        Assert.NotEqual(s1.Id, s2.Id);
    }
}
