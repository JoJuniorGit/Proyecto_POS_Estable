using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Hubs;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.DTOs.Profitability;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// Fase 1 (Anticipos y Saldo a Favor): suite de integración real contra PostgreSQL + WebApplicationFactory
/// (Program.cs), cubriendo bolsillos VES/USD y Single mode, bloqueo de Cliente General, expiración FEFO,
/// aislamiento contable (Caja/Cierre Diario/Rentabilidad), consumo mixto CxC y anulación atómica,
/// anulación de anticipos en turno abierto vs cerrado, matriz RBAC + autorización Admin-only de retiro
/// en efectivo, concurrencia multi-caja (SELECT ... FOR UPDATE + pg_advisory_xact_lock) y recibos PDF.
/// </summary>
[Collection(PostgresRealCollection.Name)]
[Trait("Category", "RequiresDocker")]
public sealed class CustomerCreditPostgresTests
{
    private const decimal Rate = 50m;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private static HttpRequestMessage PostJsonWithIdempotency(string uri, object payload, string? authToken = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = JsonContent.Create(payload)
        };
        req.Headers.Add("Idempotency-Key", "pg-" + Guid.NewGuid().ToString("N"));
        if (!string.IsNullOrWhiteSpace(authToken))
        {
            req.Headers.Add("X-Authorization-Token", authToken);
        }
        return req;
    }

    private static async Task<JsonElement> OpenShiftAsync(HttpClient client, decimal openingLocal = 500m, decimal openingUsd = 50m)
    {
        using var req = PostJsonWithIdempotency("/api/cashdrawer/open-session", new
        {
            openingBalanceLocal = openingLocal,
            openingBalanceUsd = openingUsd,
            currentExchangeRate = Rate
        });
        using var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return await resp.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task CloseShiftAsync(
        AuthorizationEndToEndApplication app,
        HttpClient client,
        decimal closingLocal,
        decimal closingUsd)
    {
        // Unified closure control center (S8): the legacy HTTP close route is retired for every
        // caller; it must answer 409 with the exact Cierre Diario message without closing.
        using (var legacyReq = PostJsonWithIdempotency("/api/cashdrawer/close", new
        {
            actualClosingBalanceLocal = closingLocal,
            actualClosingBalanceUsd = closingUsd,
            currentExchangeRate = Rate
        }))
        using (var legacyResp = await client.SendAsync(legacyReq))
        {
            Assert.Equal(HttpStatusCode.Conflict, legacyResp.StatusCode);
            var legacyProblem = await legacyResp.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
            Assert.Equal(
                "El cierre de caja y dinero se realiza únicamente desde la sección de Cierre Diario.",
                legacyProblem.GetProperty("detail").GetString());
        }

        // Internal drawer closing remains intact for Daily Closure rollover; close the shift here
        // to keep this customer-credit scenario deterministic (no automatic next-shift opening).
        using var scope = app.Factory.Services.CreateScope();
        var drawer = scope.ServiceProvider.GetRequiredService<ICashDrawerService>();
        await drawer.CloseSessionAsync(closingLocal, Rate, actualClosingBalanceUsd: closingUsd);
    }

    private static async Task<Customer> SeedCustomerAsync(AuthorizationEndToEndApplication app, bool creditEnabled = true)
    {
        await using var db = app.CreateSalesDbContext();
        var customer = new Customer
        {
            CedulaOrRif = "V-" + Random.Shared.Next(10_000_000, 99_999_999),
            Name = "Cliente Postgres " + Guid.NewGuid().ToString("N")[..6],
            Phone = "0414-5550011",
            IsDefault = false,
            IsActive = true,
            IsCreditEnabled = creditEnabled,
            CreditLimitUSD = creditEnabled ? 500m : 0m,
            PaymentTermDays = 30,
            CreditGraceDays = 5,
            CreditStatus = CreditStatus.Active
        };
        db.Customers.Add(customer);
        await db.SaveChangesAsync();
        return customer;
    }

    private static async Task<(int UsdCashId, int BsCashId, int PagoMovilId, int ZelleUsdId)> ResolveOrSeedPaymentMethodsAsync(
        AuthorizationEndToEndApplication app)
    {
        await using var db = app.CreateSalesDbContext();
        var methods = await db.PaymentMethods.Where(p => !p.IsDeleted).ToListAsync();

        var usdCash = methods.FirstOrDefault(p => p.IsCash && string.Equals(p.Currency, "USD", StringComparison.OrdinalIgnoreCase));
        if (usdCash == null)
        {
            usdCash = new PaymentMethod { Name = "Efectivo USD", IsCash = true, IsActive = true, DisplayOrder = 1, Currency = "USD" };
            db.PaymentMethods.Add(usdCash);
        }

        var bsCash = methods.FirstOrDefault(p => p.IsCash && string.Equals(p.Currency, "Bs.S", StringComparison.OrdinalIgnoreCase));
        if (bsCash == null)
        {
            bsCash = new PaymentMethod { Name = "Efectivo Bs.S", IsCash = true, IsActive = true, DisplayOrder = 2, Currency = "Bs.S" };
            db.PaymentMethods.Add(bsCash);
        }

        var pagoMovil = methods.FirstOrDefault(p => !p.IsCash && p.Name.Contains("Pago", StringComparison.OrdinalIgnoreCase));
        if (pagoMovil == null)
        {
            pagoMovil = new PaymentMethod { Name = "Pago Móvil", IsCash = false, IsActive = true, DisplayOrder = 4, Currency = "Bs.S" };
            db.PaymentMethods.Add(pagoMovil);
        }
        else
        {
            pagoMovil.Currency = "Bs.S";
            pagoMovil.IsCash = false;
            pagoMovil.IsActive = true;
        }

        var zelleUsd = methods.FirstOrDefault(p => !p.IsCash && p.Name.Contains("Binance", StringComparison.OrdinalIgnoreCase))
            ?? new PaymentMethod { Name = "Binance USDT", IsCash = false, IsActive = true, DisplayOrder = 12, Currency = "USD" };
        if (zelleUsd.Id == 0)
        {
            db.PaymentMethods.Add(zelleUsd);
        }

        await db.SaveChangesAsync();

        await using (var invDb = app.CreateInventoryDbContext())
        {
            var today = Core.Helpers.TimeZoneHelper.GetVenezuelaDate();
            var existingRate = await invDb.ExchangeRateHistory.FirstOrDefaultAsync(e => e.Date == today);
            if (existingRate == null)
            {
                invDb.ExchangeRateHistory.Add(new Core.Entities.ExchangeRateHistory
                {
                    Date = today,
                    Rate = Rate,
                    UpdatedAt = DateTime.UtcNow
                });
                await invDb.SaveChangesAsync();
            }
        }

        return (usdCash.Id, bsCash.Id, pagoMovil.Id, zelleUsd.Id);
    }

    // ---------------------------------------------------------------- Criterios 1 y 2

    [Fact]
    public async Task Postgres_PocketSeparation_GeneralCustomerRejection_And_SingleMode_EnforcedEndToEnd()
    {
        await using var app = await AuthorizationEndToEndApplication.CreateAsync("cc_pockets");
        var admin = await app.CreateUserAsync(8101, UserRole.Admin, "Admin Bolsillos", "Pass123!");
        var adminHttp = app.CreateHttpClient(app.IssueToken(admin));
        var customer = await SeedCustomerAsync(app);
        var (usdCashId, bsCashId, pagoMovilId, zelleUsdId) = await ResolveOrSeedPaymentMethodsAsync(app);
        await OpenShiftAsync(adminHttp);

        // Cliente General (Id=1) rechazado con 400 Bad Request
        using (var req = PostJsonWithIdempotency("/api/customer-credit/advances", new RegisterCustomerAdvanceRequest
        {
            CustomerId = 1,
            PaymentMethodId = bsCashId,
            Amount = 100m
        }))
        {
            using var resp = await adminHttp.SendAsync(req);
            string rawBody = await resp.Content.ReadAsStringAsync();
            Assert.True(resp.StatusCode == HttpStatusCode.BadRequest, $"Expected 400 BadRequest, got {(int)resp.StatusCode}: {rawBody}");
        }

        // Depósitos separados por moneda (Bs.S y USD)
        using (var r1 = PostJsonWithIdempotency("/api/customer-credit/advances", new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = pagoMovilId,
            Amount = 450m,
            PaymentReference = "PM-9001"
        }))
        {
            using var resp1 = await adminHttp.SendAsync(r1);
            Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);
        }

        using (var r2 = PostJsonWithIdempotency("/api/customer-credit/advances", new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = zelleUsdId,
            Amount = 35m,
            PaymentReference = "BN-7721"
        }))
        {
            using var resp2 = await adminHttp.SendAsync(r2);
            Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
        }

        var balances = await adminHttp.GetFromJsonAsync<CustomerCreditBalancesDto>(
            $"/api/customer-credit/customers/{customer.Id}/balances", JsonOptions);
        Assert.NotNull(balances);
        Assert.True(balances!.IsDual);
        Assert.Equal(450.00m, balances.BalanceLocal);
        Assert.Equal(35.00m, balances.BalanceUsd);
    }

    [Fact]
    public async Task Postgres_SingleMode_HidesAndBlocksSecondaryPocket_OnSingleInstall()
    {
        await using var app = await AuthorizationEndToEndApplication.CreateAsync("cc_single");
        var admin = await app.CreateUserAsync(8111, UserRole.Admin, "Admin Single", "Pass123!");
        var adminHttp = app.CreateHttpClient(app.IssueToken(admin));

        using var singleResp = await adminHttp.PutAsJsonAsync("/api/settings/monetary-profile", new MonetaryProfileDto
        {
            Mode = MonetaryMode.Single,
            PrimaryCurrencyCode = "USD",
            PrimaryCurrencySymbol = "$",
            SecondaryCurrencyCode = null,
            SecondaryCurrencySymbol = null,
            IsConfigured = true
        });
        Assert.Equal(HttpStatusCode.OK, singleResp.StatusCode);

        var customer = await SeedCustomerAsync(app);
        var (usdCashId, bsCashId, _, _) = await ResolveOrSeedPaymentMethodsAsync(app);
        await OpenShiftAsync(adminHttp, openingLocal: 0m, openingUsd: 50m);

        var singleBalances = await adminHttp.GetFromJsonAsync<CustomerCreditBalancesDto>(
            $"/api/customer-credit/customers/{customer.Id}/balances", JsonOptions);
        Assert.NotNull(singleBalances);
        Assert.False(singleBalances!.IsDual);
        Assert.Equal(0m, singleBalances.BalanceLocal);

        using (var rBsBlocked = PostJsonWithIdempotency("/api/customer-credit/advances", new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = bsCashId,
            Amount = 100m
        }))
        {
            using var respBlocked = await adminHttp.SendAsync(rBsBlocked);
            Assert.Equal(HttpStatusCode.BadRequest, respBlocked.StatusCode);
        }

        using (var rUsdOk = PostJsonWithIdempotency("/api/customer-credit/advances", new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = usdCashId,
            Amount = 15m
        }))
        {
            using var respUsdOk = await adminHttp.SendAsync(rUsdOk);
            Assert.Equal(HttpStatusCode.OK, respUsdOk.StatusCode);
        }
    }

    // ---------------------------------------------------------------- Criterio 3

    [Fact]
    public async Task Postgres_ExpirationImmutability_And_FefoConsumption_OrderEnforced()
    {
        await using var app = await AuthorizationEndToEndApplication.CreateAsync("cc_expiry");
        var admin = await app.CreateUserAsync(8102, UserRole.Admin, "Admin Vigencia", "Pass123!");
        var adminHttp = app.CreateHttpClient(app.IssueToken(admin));
        var customer = await SeedCustomerAsync(app);
        var (usdCashId, _, _, _) = await ResolveOrSeedPaymentMethodsAsync(app);
        await OpenShiftAsync(adminHttp);

        using (var set10 = await adminHttp.PostAsJsonAsync("/api/settings/advance-expiration-days", new AdvanceExpirationSettingDto { Days = 10 }))
        {
            Assert.Equal(HttpStatusCode.OK, set10.StatusCode);
        }

        RegisterCustomerAdvanceResultDto? firstAdv;
        using (var r1 = PostJsonWithIdempotency("/api/customer-credit/advances", new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = usdCashId,
            Amount = 25m
        }))
        {
            using var resp = await adminHttp.SendAsync(r1);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            firstAdv = await resp.Content.ReadFromJsonAsync<RegisterCustomerAdvanceResultDto>(JsonOptions);
        }
        Assert.NotNull(firstAdv?.Lot.ExpiresAtUtc);
        DateTime originalExpiry = firstAdv!.Lot.ExpiresAtUtc!.Value;

        using (var set45 = await adminHttp.PostAsJsonAsync("/api/settings/advance-expiration-days", new AdvanceExpirationSettingDto { Days = 45 }))
        {
            Assert.Equal(HttpStatusCode.OK, set45.StatusCode);
        }

        await using (var db = app.CreateSalesDbContext())
        {
            var persisted = await db.CustomerCreditLots.AsNoTracking().FirstAsync(l => l.Id == firstAdv.Lot.Id);
            Assert.Equal(originalExpiry, persisted.ExpiresAtUtc);

            // Insertar lote ya vencido y lote FEFO más próximo (+2 días)
            var now = DateTime.UtcNow;
            db.CustomerCreditLots.AddRange(
                new CustomerCreditLot
                {
                    ReceiptNumber = "ANT-EXP-01",
                    CustomerId = customer.Id,
                    Currency = "USD",
                    OriginType = CustomerCreditOriginType.CashAdvance,
                    OriginalAmount = 100m,
                    RemainingAmount = 100m,
                    Status = CustomerCreditLotStatus.Active,
                    CreatedAtUtc = now.AddDays(-15),
                    ExpiresAtUtc = now.AddMinutes(-30),
                    CreatedByUserId = admin.Id
                },
                new CustomerCreditLot
                {
                    ReceiptNumber = "ANT-FEFO-01",
                    CustomerId = customer.Id,
                    Currency = "USD",
                    OriginType = CustomerCreditOriginType.CashAdvance,
                    OriginalAmount = 15m,
                    RemainingAmount = 15m,
                    Status = CustomerCreditLotStatus.Active,
                    CreatedAtUtc = now.AddMinutes(-10),
                    ExpiresAtUtc = now.AddDays(2),
                    CreatedByUserId = admin.Id
                });
            await db.SaveChangesAsync();
        }

        var balances = await adminHttp.GetFromJsonAsync<CustomerCreditBalancesDto>(
            $"/api/customer-credit/customers/{customer.Id}/balances", JsonOptions);
        Assert.Equal(40.00m, balances!.BalanceUsd); // 25 + 15 (excluye 100 vencidos)

        // Vender producto de $20 pagado 100% con Saldo a Favor USD: debe agotar ANT-FEFO-01 ($15) y tomar $5 de firstAdv
        var product = await app.CreateProductAsync(9201, "Café Especial", 20m, 20m * Rate, stock: 10m);
        using var startResp = await adminHttp.PostAsync("/api/sales/start", null);
        Assert.Equal(HttpStatusCode.OK, startResp.StatusCode);
        var started = await startResp.Content.ReadFromJsonAsync<SaleDto>(JsonOptions);

        await SendOkAsync(adminHttp, $"/api/sales/{started!.Id}/items", new
        {
            productId = product.Id,
            quantity = 1m,
            exchangeRate = Rate
        });

        using var assignCust = await adminHttp.PutAsJsonAsync($"/api/sales/{started.Id}/customer", new { customerId = customer.Id });
        Assert.Equal(HttpStatusCode.OK, assignCust.StatusCode);

        using (var completeReq = PostJsonWithIdempotency($"/api/sales/{started.Id}/complete", new CompleteSaleRequest
        {
            ExchangeRate = Rate,
            Payments = new[]
            {
                new SalePaymentDto
                {
                    PaymentMethodId = 0,
                    CustomerCreditCurrency = "USD",
                    Amount = 20m,
                    AmountBsS = 20m * Rate,
                    ExchangeRate = Rate
                }
            }
        }))
        {
            using var completeResp = await adminHttp.SendAsync(completeReq);
            Assert.Equal(HttpStatusCode.OK, completeResp.StatusCode);
        }

        await using (var dbCheck = app.CreateSalesDbContext())
        {
            var expired = await dbCheck.CustomerCreditLots.AsNoTracking().FirstAsync(l => l.ReceiptNumber == "ANT-EXP-01");
            var fefo = await dbCheck.CustomerCreditLots.AsNoTracking().FirstAsync(l => l.ReceiptNumber == "ANT-FEFO-01");
            var lot10 = await dbCheck.CustomerCreditLots.AsNoTracking().FirstAsync(l => l.Id == firstAdv.Lot.Id);
            Assert.Equal(CustomerCreditLotStatus.Expired, expired.Status);
            Assert.Equal(0m, fefo.RemainingAmount);
            Assert.Equal(CustomerCreditLotStatus.Consumed, fefo.Status);
            Assert.Equal(20.00m, lot10.RemainingAmount);
            Assert.Equal(CustomerCreditLotStatus.Active, lot10.Status);
        }
    }

    // ---------------------------------------------------------------- Criterio 4

    [Fact]
    public async Task Postgres_AccountingIsolation_PosCreditSaleClosureAndProfitability_ReflectTrueCashAndMargin()
    {
        await using var app = await AuthorizationEndToEndApplication.CreateAsync("cc_accounting");
        var admin = await app.CreateUserAsync(8103, UserRole.Admin, "Admin Contabilidad", "Pass123!");
        var adminHttp = app.CreateHttpClient(app.IssueToken(admin));
        var customer = await SeedCustomerAsync(app);
        var (usdCashId, bsCashId, pagoMovilId, _) = await ResolveOrSeedPaymentMethodsAsync(app);
        await OpenShiftAsync(adminHttp, openingLocal: 500m, openingUsd: 50m);

        // Anticipos: 500 Bs.S efectivo + 300 Bs.S Pago Móvil + $20 USD efectivo
        await SendOkAsync(adminHttp, "/api/customer-credit/advances", new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = bsCashId,
            Amount = 500m
        });
        await SendOkAsync(adminHttp, "/api/customer-credit/advances", new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = pagoMovilId,
            Amount = 300m,
            PaymentReference = "PM-ACC"
        });
        await SendOkAsync(adminHttp, "/api/customer-credit/advances", new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = usdCashId,
            Amount = 20m
        });

        // Verificar que anticipos NO generan rentabilidad
        var profBefore = await adminHttp.GetFromJsonAsync<ProfitabilitySummaryDto>(
            "/api/profitability/summary?preset=Today", JsonOptions);
        Assert.NotNull(profBefore);
        Assert.Equal(0m, profBefore!.Accrued.NetSales);
        Assert.Equal(0m, profBefore.Realized.CollectedRevenue);

        // Venta POS de $15 USD (costo $7.50) pagada con $10 Saldo a Favor USD + 250 Bs.S Saldo a Favor VES
        var product = await app.CreateProductAsync(9202, "Repuesto Motor", 15m, 15m * Rate, stock: 5m);
        using var startResp = await adminHttp.PostAsync("/api/sales/start", null);
        var started = await startResp.Content.ReadFromJsonAsync<SaleDto>(JsonOptions);
        await SendOkAsync(adminHttp, $"/api/sales/{started!.Id}/items", new { productId = product.Id, quantity = 1m, exchangeRate = Rate });
        using var assignCust4 = await adminHttp.PutAsJsonAsync($"/api/sales/{started.Id}/customer", new { customerId = customer.Id });
        Assert.Equal(HttpStatusCode.OK, assignCust4.StatusCode);

        using (var compReq = PostJsonWithIdempotency($"/api/sales/{started.Id}/complete", new CompleteSaleRequest
        {
            ExchangeRate = Rate,
            Payments = new[]
            {
                new SalePaymentDto { PaymentMethodId = 0, CustomerCreditCurrency = "USD", Amount = 10m, AmountBsS = 500m, ExchangeRate = Rate },
                new SalePaymentDto { PaymentMethodId = 0, CustomerCreditCurrency = "VES", Amount = 5m, AmountBsS = 250m, ExchangeRate = Rate }
            }
        }))
        {
            using var compResp = await adminHttp.SendAsync(compReq);
            Assert.Equal(HttpStatusCode.OK, compResp.StatusCode);
        }

        // Expected totals de cierre:
        // Efectivo Bs.S esperado = 500 (solo el anticipo, NO suma los 250 consumidos del bolsillo)
        // Pago Móvil esperado = 300
        // Efectivo USD esperado en Bs.S (si se lista) = 20 * 50 = 1000 (solo el anticipo, NO suma los $10 consumidos)
        var expected = await adminHttp.GetFromJsonAsync<List<ExpectedTotalDto>>(
            $"/api/dailyclosure/expected-totals?dateUtc={Uri.EscapeDataString(DateTime.UtcNow.ToString("O"))}",
            JsonOptions);
        Assert.NotNull(expected);
        var bsExpected = expected!.First(e => e.PaymentMethodId == bsCashId);
        var pmExpected = expected.First(e => e.PaymentMethodId == pagoMovilId);
        var usdExpected = expected.First(e => e.PaymentMethodId == usdCashId);
        Assert.Equal(500.00m, bsExpected.ExpectedAmountBsS);
        Assert.Equal(300.00m, pmExpected.ExpectedAmountBsS);
        Assert.Equal(1000.00m, usdExpected.ExpectedAmountBsS);

        // Registrar cierre diario y validar línea informativa
        var details = expected.Select(e => new CreateClosureDetailRequest
        {
            PaymentMethodId = e.PaymentMethodId,
            PaymentMethodName = e.PaymentMethodName,
            ExpectedAmountBsS = e.ExpectedAmountBsS,
            ActualAmountBsS = e.ExpectedAmountBsS
        }).ToList();

        using var closureReq = PostJsonWithIdempotency("/api/dailyclosure", new CreateClosureRequest
        {
            ClosureDate = DateTime.UtcNow,
            ActualClosingBalanceUsd = 70m, // 50 apertura + 20 anticipo
            Details = details
        });
        using var closureResp = await adminHttp.SendAsync(closureReq);
        Assert.Equal(HttpStatusCode.OK, closureResp.StatusCode);
        var closureCreated = await closureResp.Content.ReadFromJsonAsync<JsonElement>();
        int closureId = closureCreated.GetProperty("closureId").GetInt32();
        var closureDetail = await adminHttp.GetFromJsonAsync<JsonElement>($"/api/dailyclosure/{closureId}");
        var creditSummary = closureDetail.GetProperty("customerCreditSummary");
        Assert.Equal(800.00m, creditSummary.GetProperty("advancesLocal").GetDecimal());
        Assert.Equal(20.00m, creditSummary.GetProperty("advancesUsd").GetDecimal());
        Assert.Equal(250.00m, creditSummary.GetProperty("posConsumedLocal").GetDecimal());
        Assert.Equal(10.00m, creditSummary.GetProperty("posConsumedUsd").GetDecimal());

        // Rentabilidad reconoce 100% de la venta ($15) y el desglose incluye los métodos virtuales Saldo a Favor
        var profAfter = await adminHttp.GetFromJsonAsync<ProfitabilitySummaryDto>(
            "/api/profitability/summary?preset=Today", JsonOptions);
        Assert.Equal(15.00m, profAfter!.Accrued.NetSales);
        Assert.Equal(7.50m, profAfter.Accrued.Cogs);

        var breakdown = await adminHttp.GetFromJsonAsync<ProfitabilityBreakdownDto>(
            "/api/profitability/breakdown?preset=Today", JsonOptions);
        Assert.NotNull(breakdown);
        Assert.Contains(breakdown!.PaymentMethods, m => m.PaymentMethodName.Contains("Saldo a Favor", StringComparison.OrdinalIgnoreCase));
    }

    // ---------------------------------------------------------------- Criterio 5

    [Fact]
    public async Task Postgres_MixedCxcPayment_And_AtomicVoid_RestoresReceivableAndCreditPockets()
    {
        await using var app = await AuthorizationEndToEndApplication.CreateAsync("cc_cxc");
        var admin = await app.CreateUserAsync(8104, UserRole.Admin, "Admin CxC", "Pass123!");
        var adminHttp = app.CreateHttpClient(app.IssueToken(admin));
        var customer = await SeedCustomerAsync(app, creditEnabled: true);
        var (usdCashId, bsCashId, pagoMovilId, _) = await ResolveOrSeedPaymentMethodsAsync(app);
        await OpenShiftAsync(adminHttp, openingLocal: 500m, openingUsd: 50m);

        // Venta a crédito de $40 USD
        var product = await app.CreateProductAsync(9203, "Batería", 40m, 40m * Rate, stock: 5m);
        using var startResp = await adminHttp.PostAsync("/api/sales/start", null);
        var started = await startResp.Content.ReadFromJsonAsync<SaleDto>(JsonOptions);
        await SendOkAsync(adminHttp, $"/api/sales/{started!.Id}/items", new { productId = product.Id, quantity = 1m, exchangeRate = Rate });
        using var assignCust4 = await adminHttp.PutAsJsonAsync($"/api/sales/{started.Id}/customer", new { customerId = customer.Id });
        Assert.Equal(HttpStatusCode.OK, assignCust4.StatusCode);

        using (var creditReq = PostJsonWithIdempotency($"/api/sales/{started.Id}/complete-credit", new CreditSaleRequest
        {
            ExchangeRate = Rate
        }))
        {
            using var creditResp = await adminHttp.SendAsync(creditReq);
            Assert.Equal(HttpStatusCode.OK, creditResp.StatusCode);
        }

        // Anticipos: $15 USD + 500 Bs.S (= $10 USD)
        await SendOkAsync(adminHttp, "/api/customer-credit/advances", new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = usdCashId,
            Amount = 15m
        });
        await SendOkAsync(adminHttp, "/api/customer-credit/advances", new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = bsCashId,
            Amount = 500m
        });

        // Abono mixto: $15 Saldo USD + 500 Bs.S Saldo VES ($10) + $5 Pago Móvil (250 Bs.S) = $30 total
        CreditPaymentResultDto? payResult;
        using (var payReq = PostJsonWithIdempotency("/api/sales/credit-payments", new CreditPaymentRequest
        {
            CustomerId = customer.Id,
            AmountUSD = 30m,
            Payments = new List<CreditPaymentMethodLineRequest>
            {
                new() { PaymentMethodId = 0, CustomerCreditCurrency = "USD", AmountUSD = 15m },
                new() { PaymentMethodId = 0, CustomerCreditCurrency = "VES", AmountUSD = 10m },
                new() { PaymentMethodId = pagoMovilId, AmountUSD = 5m, ReferenceNumber = "PM-CXC-01" }
            }
        }))
        {
            using var payResp = await adminHttp.SendAsync(payReq);
            Assert.Equal(HttpStatusCode.OK, payResp.StatusCode);
            payResult = await payResp.Content.ReadFromJsonAsync<CreditPaymentResultDto>(JsonOptions);
        }

        Assert.NotNull(payResult);
        Assert.Equal(30.00m, payResult!.AmountUSD);
        var midProfile = await adminHttp.GetFromJsonAsync<JsonElement>($"/api/sales/customers/{customer.Id}/credit-profile");
        Assert.Equal(10.00m, midProfile.GetProperty("currentDebtUSD").GetDecimal());

        var midBalances = await adminHttp.GetFromJsonAsync<CustomerCreditBalancesDto>(
            $"/api/customer-credit/customers/{customer.Id}/balances", JsonOptions);
        Assert.Equal(0m, midBalances!.BalanceUsd);
        Assert.Equal(0m, midBalances.BalanceLocal);

        // Anular el abono CxC: debe restaurar deuda a $40 USD y reintegrar ambos bolsillos ($15 USD y 500 Bs.S)
        using (var voidReq = PostJsonWithIdempotency($"/api/sales/credit-payments/{payResult.PaymentId}/void", new
        {
            reason = "Error de registro en abono mixto"
        }))
        {
            using var voidResp = await adminHttp.SendAsync(voidReq);
            Assert.Equal(HttpStatusCode.OK, voidResp.StatusCode);
        }

        var restoredProfile = await adminHttp.GetFromJsonAsync<JsonElement>($"/api/sales/customers/{customer.Id}/credit-profile");
        Assert.Equal(40.00m, restoredProfile.GetProperty("currentDebtUSD").GetDecimal());

        var restoredBalances = await adminHttp.GetFromJsonAsync<CustomerCreditBalancesDto>(
            $"/api/customer-credit/customers/{customer.Id}/balances", JsonOptions);
        Assert.Equal(15.00m, restoredBalances!.BalanceUsd);
        Assert.Equal(500.00m, restoredBalances.BalanceLocal);
    }

    // ---------------------------------------------------------------- Criterio 6

    [Fact]
    public async Task Postgres_VoidAdvance_OpenAndClosedShift_And_PartiallyConsumedBlocked()
    {
        await using var app = await AuthorizationEndToEndApplication.CreateAsync("cc_void");
        var admin = await app.CreateUserAsync(8105, UserRole.Admin, "Admin Anulacion", "Pass123!");
        var adminHttp = app.CreateHttpClient(app.IssueToken(admin));
        var customer = await SeedCustomerAsync(app);
        var (usdCashId, bsCashId, _, _) = await ResolveOrSeedPaymentMethodsAsync(app);

        var shift1 = await OpenShiftAsync(adminHttp, openingLocal: 100m, openingUsd: 10m);
        int shift1Id = shift1.GetProperty("id").GetInt32();

        var advOpen = await SendPostTypedAsync<RegisterCustomerAdvanceResultDto>(adminHttp, "/api/customer-credit/advances", new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = usdCashId,
            Amount = 40m
        });
        var advAcrossClose = await SendPostTypedAsync<RegisterCustomerAdvanceResultDto>(adminHttp, "/api/customer-credit/advances", new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = bsCashId,
            Amount = 200m
        });

        // 1. Anular en mismo turno abierto
        var voidOpen = await SendPostTypedAsync<VoidCustomerAdvanceResultDto>(
            adminHttp,
            $"/api/customer-credit/advances/{advOpen.Lot.Id}/void",
            new VoidCustomerAdvanceRequest { Reason = "Error de digitación en turno abierto" });
        Assert.True(voidOpen.RevertedInOriginalShift);
        Assert.Equal(CustomerCreditLotStatus.Voided, voidOpen.Lot.Status);

        // 2. Cerrar turno 1 (incluye los 200 Bs.S de advAcrossClose: 100 + 200 = 300 Bs.S, 10 USD)
        // 22A-S3: el cierre manual con actividad exige Reporte Z; se siembra el DailyClosure del turno
        // para satisfacer el guard de producción. No se abre turno siguiente: el paso 3 espera 409.
        await using (var db = app.CreateSalesDbContext())
        {
            db.DailyClosures.Add(new DailyClosure
            {
                SessionId = shift1Id,
                ClosureDate = DateTime.UtcNow,
                ExchangeRate = Rate,
                UserId = admin.Id.ToString()
            });
            await db.SaveChangesAsync();
        }

        await CloseShiftAsync(app, adminHttp, closingLocal: 300m, closingUsd: 10m);

        // 3. Sin caja abierta: anular advAcrossClose debe fallar con 409 Conflict
        using (var noShiftReq = PostJsonWithIdempotency($"/api/customer-credit/advances/{advAcrossClose.Lot.Id}/void",
            new VoidCustomerAdvanceRequest { Reason = "Intento sin turno abierto" }))
        {
            using var noShiftResp = await adminHttp.SendAsync(noShiftReq);
            Assert.Equal(HttpStatusCode.Conflict, noShiftResp.StatusCode);
        }

        // 4. Abrir turno 2: anular advAcrossClose registra corrección en turno 2 sin mutar turno 1
        var shift2 = await OpenShiftAsync(adminHttp, openingLocal: 500m, openingUsd: 10m);
        int shift2Id = shift2.GetProperty("id").GetInt32();

        var voidClosed = await SendPostTypedAsync<VoidCustomerAdvanceResultDto>(
            adminHttp,
            $"/api/customer-credit/advances/{advAcrossClose.Lot.Id}/void",
            new VoidCustomerAdvanceRequest { Reason = "Corrección de anticipo de turno anterior" });
        Assert.False(voidClosed.RevertedInOriginalShift);
        Assert.Equal(CustomerCreditLotStatus.Voided, voidClosed.Lot.Status);

        await using (var db = app.CreateSalesDbContext())
        {
            var s1 = await db.CashDrawerSessions.AsNoTracking().FirstAsync(s => s.Id == shift1Id);
            Assert.Equal(300m, s1.ClosingBalanceLocal);
            var s2Tx = await db.CashTransactions.AsNoTracking().FirstAsync(t => t.Id == voidClosed.CashTransactionId);
            Assert.Equal(shift2Id, s2Tx.SessionId);
            Assert.Equal(CashTransactionSource.CustomerAdvanceVoid, s2Tx.Source);
        }

        // 5. Anticipo parcialmente consumido no se puede anular (409 Conflict)
        var advPartial = await SendPostTypedAsync<RegisterCustomerAdvanceResultDto>(adminHttp, "/api/customer-credit/advances", new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = usdCashId,
            Amount = 30m
        });
        var product = await app.CreateProductAsync(9204, "Cable USB", 10m, 10m * Rate, stock: 5m);
        using var sStart = await adminHttp.PostAsync("/api/sales/start", null);
        var started = await sStart.Content.ReadFromJsonAsync<SaleDto>(JsonOptions);
        await SendOkAsync(adminHttp, $"/api/sales/{started!.Id}/items", new { productId = product.Id, quantity = 1m, exchangeRate = Rate });
        using var assignCust6 = await adminHttp.PutAsJsonAsync($"/api/sales/{started.Id}/customer", new { customerId = customer.Id });
        Assert.Equal(HttpStatusCode.OK, assignCust6.StatusCode);
        using (var compReq = PostJsonWithIdempotency($"/api/sales/{started.Id}/complete", new CompleteSaleRequest
        {
            ExchangeRate = Rate,
            Payments = new[] { new SalePaymentDto { PaymentMethodId = 0, CustomerCreditCurrency = "USD", Amount = 10m, AmountBsS = 500m, ExchangeRate = Rate } }
        }))
        {
            using var compResp = await adminHttp.SendAsync(compReq);
            Assert.Equal(HttpStatusCode.OK, compResp.StatusCode);
        }

        using (var partialVoidReq = PostJsonWithIdempotency($"/api/customer-credit/advances/{advPartial.Lot.Id}/void",
            new VoidCustomerAdvanceRequest { Reason = "Ya fue consumido parcialmente" }))
        {
            using var partialVoidResp = await adminHttp.SendAsync(partialVoidReq);
            Assert.Equal(HttpStatusCode.Conflict, partialVoidResp.StatusCode);
        }
    }

    // ---------------------------------------------------------------- Criterio 7

    [Fact]
    public async Task Postgres_RbacMatrix_And_AdminOnlyRefundAuthorizationFlow()
    {
        await using var app = await AuthorizationEndToEndApplication.CreateAsync("cc_rbac");
        var admin = await app.CreateUserAsync(8106, UserRole.Admin, "Admin RBAC", "Pass123!");
        var manager = await app.CreateUserAsync(8107, UserRole.Manager, "Supervisor RBAC", "Pass123!");
        var cashier = await app.CreateUserAsync(8108, UserRole.Cashier, "Cajero RBAC", "Pass123!");
        var driver = await app.CreateUserAsync(8109, UserRole.Driver, "Chofer RBAC", "Pass123!");

        var adminHttp = app.CreateHttpClient(app.IssueToken(admin));
        var managerHttp = app.CreateHttpClient(app.IssueToken(manager));
        var cashierHttp = app.CreateHttpClient(app.IssueToken(cashier));
        var driverHttp = app.CreateHttpClient(app.IssueToken(driver));

        var customer = await SeedCustomerAsync(app);
        var (usdCashId, _, _, _) = await ResolveOrSeedPaymentMethodsAsync(app);
        await OpenShiftAsync(cashierHttp, openingLocal: 1000m, openingUsd: 100m);

        // Driver bloqueado en toda la API
        Assert.Equal(HttpStatusCode.Forbidden, (await driverHttp.GetAsync("/api/customer-credit")).StatusCode);
        using (var drAdv = PostJsonWithIdempotency("/api/customer-credit/advances", new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = usdCashId,
            Amount = 10m
        }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await driverHttp.SendAsync(drAdv)).StatusCode);
        }

        // Cajero puede registrar anticipo
        var lotResult = await SendPostTypedAsync<RegisterCustomerAdvanceResultDto>(
            cashierHttp,
            "/api/customer-credit/advances",
            new RegisterCustomerAdvanceRequest
            {
                CustomerId = customer.Id,
                PaymentMethodId = usdCashId,
                Amount = 50m
            });

        // Cajero NO puede anular ni configurar vigencia ni devolver efectivo sin Admin
        using (var cashierVoid = PostJsonWithIdempotency($"/api/customer-credit/advances/{lotResult.Lot.Id}/void",
            new VoidCustomerAdvanceRequest { Reason = "Cajero intenta anular" }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await cashierHttp.SendAsync(cashierVoid)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await cashierHttp.PostAsJsonAsync(
            "/api/settings/advance-expiration-days", new AdvanceExpirationSettingDto { Days = 15 })).StatusCode);

        var refundRequest = new RefundCustomerAdvanceRequest
        {
            Currency = "USD",
            Amount = 20m,
            Reason = "Devolución solicitada por el cliente"
        };
        using (var refundNoAuth = PostJsonWithIdempotency($"/api/customer-credit/customers/{customer.Id}/refund", refundRequest))
        {
            using var resp = await cashierHttp.SendAsync(refundNoAuth);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            var err = await resp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(err.GetProperty("authorizationRequired").GetBoolean());
            Assert.Equal("CustomerAdvanceRefund", err.GetProperty("authorizationAction").GetString());
        }

        // Cajero solicita autorización CustomerAdvanceRefund -> Manager NO puede aprobarla -> Admin SÍ puede
        int requestId = await AuthorizationEndToEndApi.CreateRequestAsync(cashierHttp, new RequestAuthorizationContract
        {
            ActionType = AuthorizationActionType.CustomerAdvanceRefund,
            CustomerId = customer.Id,
            CustomerName = customer.Name,
            CustomerCreditCurrency = "USD",
            CustomerCreditAmount = 20m,
            Terminal = "Caja-RBAC"
        });

        using (var mgrApprove = await managerHttp.PostAsJsonAsync($"/api/authorizations/{requestId}/resolve",
            new { approved = true, reason = "Supervisor intentando" }))
        {
            Assert.False(mgrApprove.IsSuccessStatusCode);
        }

        await AuthorizationEndToEndApi.ResolveAsync(adminHttp, requestId, approved: true, "Aprobado por Admin");
        var status = await AuthorizationEndToEndApi.GetStatusAsync(cashierHttp, requestId);
        string token = AuthorizationEndToEndApi.ReadRequiredToken(status);

        // Reintento del Cajero con X-Authorization-Token aprobado por Admin
        using (var refundWithAuth = PostJsonWithIdempotency(
            $"/api/customer-credit/customers/{customer.Id}/refund",
            refundRequest,
            token))
        {
            using var okResp = await cashierHttp.SendAsync(refundWithAuth);
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
            var refundRes = await okResp.Content.ReadFromJsonAsync<RefundCustomerAdvanceResultDto>(JsonOptions);
            Assert.Equal(20.00m, refundRes!.RefundedAmount);
            Assert.Equal(30.00m, refundRes.BalanceAfterPocket);
            Assert.Equal(admin.Id, refundRes.AuthorizedByAdminId);
        }
    }

    // ---------------------------------------------------------------- Criterio 8

    [Fact]
    public async Task Postgres_ConcurrentMultiCajaDebit_SerializesWithAdvisoryLock_NeverOverdraws()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(seedStandardSalesData: true);

        int customerId;
        int actorId;
        await using (var setup = database.CreateSalesDbContext())
        {
            var user = new User
            {
                Id = 901,
                Username = "concurrent_cashier",
                Name = "Cajero Concurrencia",
                FullName = "Cajero Concurrencia",
                Cedula = "V-90000901",
                Role = UserRole.Cashier,
                IsActive = true
            };
            setup.Users.Add(user);

            var customer = new Customer
            {
                Name = "Cliente Concurrencia",
                CedulaOrRif = "V-88990011",
                IsDefault = false,
                IsActive = true
            };
            setup.Customers.Add(customer);
            await setup.SaveChangesAsync();

            setup.CustomerCreditLots.Add(new CustomerCreditLot
            {
                ReceiptNumber = "ANT-CONC-01",
                CustomerId = customer.Id,
                Currency = "USD",
                OriginType = CustomerCreditOriginType.CashAdvance,
                OriginalAmount = 100m,
                RemainingAmount = 100m,
                Status = CustomerCreditLotStatus.Active,
                CreatedAtUtc = DateTime.UtcNow,
                CreatedByUserId = user.Id
            });
            await setup.SaveChangesAsync();
            customerId = customer.Id;
            actorId = user.Id;
        }

        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<(bool Succeeded, string? Error)> DebitarAsync()
        {
            await using var ctx = database.CreateSalesDbContext();
            var inv = new Mock<IInventoryService>();
            inv.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);
            var drawer = new CashDrawerService(ctx);
            var svc = new CustomerCreditService(ctx, drawer, inv.Object);

            await gate.Task;
            try
            {
                var strategy = ctx.Database.CreateExecutionStrategy();
                await strategy.ExecuteAsync(async () =>
                {
                    await using var tx = await ctx.Database.BeginTransactionAsync();
                    await svc.DebitPocketInTransactionAsync(
                        customerId,
                        "USD",
                        70m,
                        CustomerCreditMovementType.PosConsumption,
                        Rate,
                        actorId,
                        reason: "Carrera concurrente");
                    await tx.CommitAsync();
                });
                return (true, null);
            }
            catch (Exception ex) when (ex is InvalidOperationException or DbUpdateException)
            {
                return (false, ex.Message);
            }
        }

        var t1 = Task.Run(DebitarAsync);
        var t2 = Task.Run(DebitarAsync);
        gate.SetResult(true);

        var results = await Task.WhenAll(t1, t2);
        Assert.True(results.Count(r => r.Succeeded) == 1, $"Errors: {string.Join(" | ", results.Select(r => r.Error))}");
        Assert.Equal(1, results.Count(r => !r.Succeeded));

        await using var verify = database.CreateSalesDbContext();
        var lot = await verify.CustomerCreditLots.AsNoTracking().SingleAsync(l => l.CustomerId == customerId);
        Assert.Equal(30.00m, lot.RemainingAmount);
        Assert.True(lot.RemainingAmount >= 0m);

        var moves = await verify.CustomerCreditMovements.AsNoTracking().Where(m => m.CustomerId == customerId).ToListAsync();
        Assert.Single(moves);
    }

    // ---------------------------------------------------------------- Criterio 9

    [Fact]
    public async Task Postgres_AdvancePdfReceiptAndTicketEndpoints_ReturnValidPdfAndThermalLines()
    {
        await using var app = await AuthorizationEndToEndApplication.CreateAsync("cc_receipt");
        var cashier = await app.CreateUserAsync(8110, UserRole.Cashier, "Cajero Ticket", "Pass123!");
        var cashierHttp = app.CreateHttpClient(app.IssueToken(cashier));
        var customer = await SeedCustomerAsync(app);
        var (_, _, pagoMovilId, _) = await ResolveOrSeedPaymentMethodsAsync(app);
        await OpenShiftAsync(cashierHttp);

        var created = await SendPostTypedAsync<RegisterCustomerAdvanceResultDto>(
            cashierHttp,
            "/api/customer-credit/advances",
            new RegisterCustomerAdvanceRequest
            {
                CustomerId = customer.Id,
                PaymentMethodId = pagoMovilId,
                Amount = 750m,
                PaymentReference = "PM-TICKET-99"
            });

        using var ticketResp = await cashierHttp.GetAsync($"/api/customer-credit/advances/{created.Lot.Id}/ticket");
        Assert.Equal(HttpStatusCode.OK, ticketResp.StatusCode);
        var ticket = await ticketResp.Content.ReadFromJsonAsync<CustomerAdvanceTicketDto>(JsonOptions);
        Assert.NotNull(ticket);
        Assert.Equal(created.Lot.ReceiptNumber, ticket!.ReceiptNumber);
        Assert.NotEmpty(ticket.ThermalLines);

        using var pdfResp = await cashierHttp.GetAsync($"/api/customer-credit/advances/{created.Lot.Id}/receipt");
        Assert.Equal(HttpStatusCode.OK, pdfResp.StatusCode);
        Assert.Equal("application/pdf", pdfResp.Content.Headers.ContentType?.MediaType);
        byte[] pdfBytes = await pdfResp.Content.ReadAsByteArrayAsync();
        string pdfText = Encoding.ASCII.GetString(pdfBytes);
        Assert.StartsWith("%PDF-1.4", pdfText, StringComparison.Ordinal);
        Assert.Contains(created.Lot.ReceiptNumber, pdfText, StringComparison.Ordinal);
    }

    private static async Task SendOkAsync(HttpClient client, string uri, object payload)
    {
        using var req = PostJsonWithIdempotency(uri, payload);
        using var resp = await client.SendAsync(req);
        if (!resp.IsSuccessStatusCode)
        {
            string body = await resp.Content.ReadAsStringAsync();
            Assert.Fail($"{uri} failed with {(int)resp.StatusCode} ({resp.StatusCode}): {body}");
        }
    }

    private static async Task<T> SendPostTypedAsync<T>(HttpClient client, string uri, object payload)
    {
        using var req = PostJsonWithIdempotency(uri, payload);
        using var resp = await client.SendAsync(req);
        if (!resp.IsSuccessStatusCode)
        {
            string body = await resp.Content.ReadAsStringAsync();
            Assert.Fail($"{uri} failed with {(int)resp.StatusCode} ({resp.StatusCode}): {body}");
        }
        var result = await resp.Content.ReadFromJsonAsync<T>(JsonOptions);
        return result ?? throw new InvalidOperationException($"Respuesta vacía en {uri}.");
    }
}
