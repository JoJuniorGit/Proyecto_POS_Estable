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
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// Fase 2 (Devoluciones, Cambios y Notas de Crédito): suite integral PostgreSQL real + WebApplicationFactory
/// cubriendo los 9 criterios obligatorios de la especificación (multi-día, precio histórico inmutable, asiento
/// doble merma Kardex, custodia Retiros Pendientes, prelación CxC + VES, 3 casos Cambio por Mercancía,
/// CLIENTE GENERAL, plazo + RBAC Supervisor/Admin, y concurrencia multi-caja con reclamos exclusivos).
/// </summary>
[Collection(PostgresRealCollection.Name)]
[Trait("Category", "RequiresDocker")]
public sealed class SalesReturnPostgresTests
{
    private const decimal Rate = 50m;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private static HttpRequestMessage PostJson(string uri, object payload, string? authToken = null, Guid? claimToken = null, string? claimSession = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = JsonContent.Create(payload)
        };
        req.Headers.Add("Idempotency-Key", "pg-ret-" + Guid.NewGuid().ToString("N"));
        if (!string.IsNullOrWhiteSpace(authToken))
        {
            req.Headers.Add("X-Authorization-Token", authToken);
        }
        if (claimToken.HasValue)
        {
            req.Headers.Add("X-Claim-Token", claimToken.Value.ToString());
            if (!string.IsNullOrWhiteSpace(claimSession))
            {
                req.Headers.Add("X-Claim-Session", claimSession);
            }
            req.Headers.Add("X-Require-Active-Claim", "true");
        }
        return req;
    }

    private static async Task<Customer> SeedCustomerAsync(AuthorizationEndToEndApplication app, bool isDefault = false)
    {
        await using var db = app.CreateSalesDbContext();
        if (isDefault)
        {
            var existingDefault = await db.Customers.FirstOrDefaultAsync(c => c.IsDefault);
            if (existingDefault != null) return existingDefault;
        }

        var cust = new Customer
        {
            CedulaOrRif = isDefault ? "V-00000000" : "V-" + Random.Shared.Next(10_000_000, 99_999_999),
            Name = isDefault ? "CLIENTE GENERAL" : "Cliente Return " + Guid.NewGuid().ToString("N")[..6],
            Phone = "04145550099",
            IsDefault = isDefault,
            IsActive = true,
            IsCreditEnabled = !isDefault,
            CreditLimitUSD = isDefault ? 0m : 500m,
            PaymentTermDays = 30,
            CreditGraceDays = 5,
            CreditStatus = CreditStatus.Active
        };
        db.Customers.Add(cust);
        await db.SaveChangesAsync();
        return cust;
    }

    private static async Task<Product> SeedProductAsync(
        AuthorizationEndToEndApplication app,
        decimal priceUsd = 20m,
        decimal costUsd = 10m,
        decimal stock = 10m)
    {
        await using var inv = app.CreateInventoryDbContext();
        var today = Core.Helpers.TimeZoneHelper.GetVenezuelaDate();
        if (!await inv.ExchangeRateHistory.AnyAsync(e => e.Date == today))
        {
            inv.ExchangeRateHistory.Add(new ExchangeRateHistory { Date = today, Rate = Rate, UpdatedAt = DateTime.UtcNow });
        }

        var prod = new Product
        {
            SKU = "RET-" + Guid.NewGuid().ToString("N")[..6],
            Name = "Prod Return " + Guid.NewGuid().ToString("N")[..4],
            CostPriceUSD = costUsd,
            PriceUSD = priceUsd,
            PriceRetailUSD = priceUsd,
            PriceBsS = priceUsd * Rate,
            StockQuantity = stock,
            IsActive = true
        };
        inv.Products.Add(prod);
        await inv.SaveChangesAsync();
        return prod;
    }

    private static async Task<(int BsCashId, int PagoMovilId)> EnsurePaymentMethodsAndShiftAsync(
        AuthorizationEndToEndApplication app,
        HttpClient client)
    {
        await using var db = app.CreateSalesDbContext();
        var bsCash = await db.PaymentMethods.FirstOrDefaultAsync(p => !p.IsDeleted && p.IsCash && (p.Currency == "Bs.S" || p.Currency == "VES"));
        if (bsCash == null)
        {
            bsCash = new PaymentMethod { Name = "Efectivo Bs.S", IsCash = true, IsActive = true, Currency = "Bs.S", DisplayOrder = 2 };
            db.PaymentMethods.Add(bsCash);
        }
        var pm = await db.PaymentMethods.FirstOrDefaultAsync(p => !p.IsDeleted && !p.IsCash && p.Currency == "Bs.S");
        if (pm == null)
        {
            pm = new PaymentMethod { Name = "Pago Móvil", IsCash = false, IsActive = true, Currency = "Bs.S", DisplayOrder = 4 };
            db.PaymentMethods.Add(pm);
        }
        await db.SaveChangesAsync();

        using var openReq = PostJson("/api/cashdrawer/open-session", new { openingBalanceLocal = 1000m, openingBalanceUsd = 50m, currentExchangeRate = Rate });
        await client.SendAsync(openReq);
        return (bsCash.Id, pm.Id);
    }

    private static async Task<SaleDto> CompleteCashSaleAsync(
        HttpClient client,
        int customerId,
        int productId,
        decimal qty,
        decimal unitPriceUsd,
        int bsCashMethodId,
        bool isPendingPickup = false)
    {
        using var start = await client.PostAsync("/api/sales/start", null);
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        var sale = (await start.Content.ReadFromJsonAsync<SaleDto>(JsonOptions))!;

        using var addReq = PostJson($"/api/sales/{sale.Id}/items", new { productId, quantity = qty, exchangeRate = Rate });
        using var addResp = await client.SendAsync(addReq);
        Assert.Equal(HttpStatusCode.OK, addResp.StatusCode);

        using var custResp = await client.PutAsJsonAsync($"/api/sales/{sale.Id}/customer", new { customerId });
        Assert.Equal(HttpStatusCode.OK, custResp.StatusCode);

        decimal totalBsS = qty * unitPriceUsd * Rate;
        using var compReq = PostJson($"/api/sales/{sale.Id}/complete", new CompleteSaleRequest
        {
            ExchangeRate = Rate,
            IsPendingPickup = isPendingPickup,
            Payments = new[]
            {
                new SalePaymentDto { PaymentMethodId = bsCashMethodId, Amount = qty * unitPriceUsd, AmountBsS = totalBsS, ExchangeRate = Rate }
            }
        });
        using var compResp = await client.SendAsync(compReq);
        if (!compResp.IsSuccessStatusCode)
        {
            Assert.Fail(await compResp.Content.ReadAsStringAsync());
        }

        return (await client.GetFromJsonAsync<SaleDto>($"/api/sales/{sale.Id}", JsonOptions))!;
    }

    [Fact]
    public async Task Criterio1_y_2_PartialMultiDayReturns_And_ImmutableHistoricalPricing()
    {
        await using var app = await AuthorizationEndToEndApplication.CreateAsync("sr_partial_hist");
        var admin = await app.CreateUserAsync(8201, UserRole.Admin, "Admin Partial", "Pass123!");
        var client = app.CreateHttpClient(app.IssueToken(admin));
        var cust = await SeedCustomerAsync(app);
        var prod = await SeedProductAsync(app, priceUsd: 20m, costUsd: 8m, stock: 10m);
        var (bsCashId, _) = await EnsurePaymentMethodsAndShiftAsync(app, client);

        var sale = await CompleteCashSaleAsync(client, cust.Id, prod.Id, qty: 3m, unitPriceUsd: 20m, bsCashId);
        int itemId = sale.Items.Single().Id;

        // Día 1: cambiar catálogo de $20 a $40 DESPUÉS de facturar.
        await using (var inv = app.CreateInventoryDbContext())
        {
            var p = await inv.Products.FirstAsync(x => x.Id == prod.Id);
            p.PriceUSD = 40m;
            p.PriceBsS = 40m * Rate;
            await inv.SaveChangesAsync();
        }

        // Devolver 1 hoy -> acredita Bs.S 1000 (precio histórico $20), nunca Bs.S 2000.
        using (var req1 = PostJson($"/api/sales-returns/sales/{sale.Id}", new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = itemId, GoodConditionQty = 1m } }
        }))
        {
            using var resp1 = await client.SendAsync(req1);
            Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);
            var r1 = (await resp1.Content.ReadFromJsonAsync<SalesReturnResultDto>(JsonOptions))!;
            Assert.Equal(1000m, r1.CreditNoteGeneratedBsS);
        }

        // Devolver 2 mañana -> acumula 3/3 = OK (Bs.S 2000).
        using (var req2 = PostJson($"/api/sales-returns/sales/{sale.Id}", new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = itemId, GoodConditionQty = 2m } }
        }))
        {
            using var resp2 = await client.SendAsync(req2);
            Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
            var r2 = (await resp2.Content.ReadFromJsonAsync<SalesReturnResultDto>(JsonOptions))!;
            Assert.Equal(2000m, r2.CreditNoteGeneratedBsS);
        }

        // Intentar devolver una 4ta unidad -> rechazado 400 Bad Request.
        using (var req4 = PostJson($"/api/sales-returns/sales/{sale.Id}", new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = itemId, GoodConditionQty = 1m } }
        }))
        {
            using var resp4 = await client.SendAsync(req4);
            Assert.Equal(HttpStatusCode.BadRequest, resp4.StatusCode);
        }
    }

    [Fact]
    public async Task Criterio3_y_4_KardexDoubleEntryMerma_And_CustodyReleaseClosesPendingPickup()
    {
        await using var app = await AuthorizationEndToEndApplication.CreateAsync("sr_kardex_cust");
        var admin = await app.CreateUserAsync(8202, UserRole.Admin, "Admin Kardex", "Pass123!");
        var client = app.CreateHttpClient(app.IssueToken(admin));
        var cust = await SeedCustomerAsync(app);
        var prodA = await SeedProductAsync(app, priceUsd: 20m, costUsd: 11m, stock: 13m); // tras venta de 3 queda en 10
        var (bsCashId, _) = await EnsurePaymentMethodsAndShiftAsync(app, client);

        var saleCash = await CompleteCashSaleAsync(client, cust.Id, prodA.Id, qty: 3m, unitPriceUsd: 20m, bsCashId);
        // En catalogo cambiamos CostPriceUSD a $15 para probar costo histórico ($11) en Merma.
        await using (var inv = app.CreateInventoryDbContext())
        {
            var p = await inv.Products.FirstAsync(x => x.Id == prodA.Id);
            p.CostPriceUSD = 15m;
            await inv.SaveChangesAsync();
        }

        using (var req = PostJson($"/api/sales-returns/sales/{saleCash.Id}", new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            ReasonCategory = SalesReturnReasonCategory.DefectiveOrDamaged,
            Notes = "1 dañada por golpe",
            Items =
            {
                new SalesReturnLineRequest { OriginalOrderItemId = saleCash.Items.Single().Id, GoodConditionQty = 2m, DamagedMermaQty = 1m }
            }
        }))
        {
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var ret = (await resp.Content.ReadFromJsonAsync<SalesReturnResultDto>(JsonOptions))!;
            Assert.NotNull(ret.Items.Single().KardexReturnMovementId);
            Assert.NotNull(ret.Items.Single().KardexMermaMovementId);
        }

        // Stock pasó de 10 -> 12 (+2 vendibles, la dañada netea 0).
        await using (var invVerify = app.CreateInventoryDbContext())
        {
            var prodNow = await invVerify.Products.AsNoTracking().SingleAsync(x => x.Id == prodA.Id);
            Assert.Equal(12m, prodNow.StockQuantity);
        }

        var mermaSummary = await client.GetFromJsonAsync<StockKardexSummaryDto>("/api/stock-movements/summary?reasonCodes=Damage", JsonOptions);
        Assert.NotNull(mermaSummary);
        Assert.Equal(11.00m, mermaSummary!.LossesValueUsd);

        var totalOutSummary = await client.GetFromJsonAsync<StockKardexSummaryDto>("/api/stock-movements/summary", JsonOptions);
        Assert.NotNull(totalOutSummary);
        Assert.Equal(44.00m, totalOutSummary!.LossesValueUsd);

        // Criterio 4: Devolución desde Custodia (Retiros Pendientes)
        var prodCust = await SeedProductAsync(app, priceUsd: 15m, costUsd: 7m, stock: 10m);
        var custodySale = await CompleteCashSaleAsync(client, cust.Id, prodCust.Id, qty: 3m, unitPriceUsd: 15m, bsCashId, isPendingPickup: true);

        // Prohibido marcar merma en unidades de custodia sin entregar
        using (var badMerma = PostJson($"/api/sales-returns/sales/{custodySale.Id}", new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            ReasonCategory = SalesReturnReasonCategory.DefectiveOrDamaged,
            Notes = "Intento merma en custodia",
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = custodySale.Items.Single().Id, DamagedMermaQty = 1m } }
        }))
        {
            using var badResp = await client.SendAsync(badMerma);
            Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
        }

        using (var custRetReq = PostJson($"/api/sales-returns/sales/{custodySale.Id}", new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = custodySale.Items.Single().Id, CustodyReleasedQty = 3m } }
        }))
        {
            using var custRetResp = await client.SendAsync(custRetReq);
            Assert.Equal(HttpStatusCode.OK, custRetResp.StatusCode);
        }

        // Custodia cerró automáticamente y ya no aparece en Retiros Pendientes; las 3 unidades
        // liberadas reingresan al stock vendible (asiento de kardex +3).
        var pickups = await client.GetFromJsonAsync<List<PendingPickupDto>>("/api/sales/pending-pickups", JsonOptions);
        Assert.DoesNotContain(pickups!, p => p.SaleId == custodySale.Id);
        await using (var invVerify2 = app.CreateInventoryDbContext())
        {
            var pcNow = await invVerify2.Products.AsNoTracking().SingleAsync(x => x.Id == prodCust.Id);
            Assert.Equal(10m, pcNow.StockQuantity);

            var custodyMovement = await invVerify2.StockMovements.AsNoTracking()
                .SingleAsync(m => m.SaleId == custodySale.Id && m.Reason.Contains("Custodia"));
            Assert.Equal(3m, custodyMovement.QuantityChange);
            Assert.Equal(10m, custodyMovement.NewStockLevel);
        }
    }

    [Fact]
    public async Task Criterio5_CxcPriority_And_VesOnlySurplus()
    {
        await using var app = await AuthorizationEndToEndApplication.CreateAsync("sr_cxc_ves");
        var admin = await app.CreateUserAsync(8203, UserRole.Admin, "Admin CxC", "Pass123!");
        var client = app.CreateHttpClient(app.IssueToken(admin));
        var cust = await SeedCustomerAsync(app);
        var prod = await SeedProductAsync(app, priceUsd: 10m, costUsd: 5m, stock: 20m);
        var (_, pmId) = await EnsurePaymentMethodsAndShiftAsync(app, client);

        // Factura a crédito por $100 (10 uds x $10) con abono inicial/CxC de $60 -> saldo abierto $40.
        using var start = await client.PostAsync("/api/sales/start", null);
        var sale = (await start.Content.ReadFromJsonAsync<SaleDto>(JsonOptions))!;
        await (await client.SendAsync(PostJson($"/api/sales/{sale.Id}/items", new { productId = prod.Id, quantity = 10m, exchangeRate = Rate }))).EnsureSuccessStatusCodeAsync();
        await client.PutAsJsonAsync($"/api/sales/{sale.Id}/customer", new { customerId = cust.Id });

        using (var creditReq = PostJson($"/api/sales/{sale.Id}/complete-credit", new CreditSaleRequest { ExchangeRate = Rate }))
        {
            using var crResp = await client.SendAsync(creditReq);
            Assert.Equal(HttpStatusCode.OK, crResp.StatusCode);
        }

        using (var payReq = PostJson("/api/sales/credit-payments", new CreditPaymentRequest
        {
            CustomerId = cust.Id,
            AmountUSD = 60m,
            PaymentMethodId = pmId,
            ReferenceNumber = "REF-CXC-5"
        }))
        {
            using var payResp = await client.SendAsync(payReq);
            Assert.Equal(HttpStatusCode.OK, payResp.StatusCode);
        }

        var loadedSale = (await client.GetFromJsonAsync<SaleDto>($"/api/sales/{sale.Id}", JsonOptions))!;
        // Devolver 7 unidades ($70): $40 liquidan CxC a Pagada ($0) y $30 * 50 = Bs.S 1500 entran solo al bolsillo VES.
        using (var retReq = PostJson($"/api/sales-returns/sales/{sale.Id}", new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = loadedSale.Items.Single().Id, GoodConditionQty = 7m } }
        }))
        {
            using var retResp = await client.SendAsync(retReq);
            Assert.Equal(HttpStatusCode.OK, retResp.StatusCode);
            var ret = (await retResp.Content.ReadFromJsonAsync<SalesReturnResultDto>(JsonOptions))!;
            Assert.Equal(40.00m, ret.CxcDebtReducedUsd);
            Assert.Equal(0m, ret.OpenDebtAfterUsd);
            Assert.Equal(1500m, ret.CreditNoteGeneratedBsS);
        }

        var balances = (await client.GetFromJsonAsync<CustomerCreditBalancesDto>($"/api/customer-credit/customers/{cust.Id}/balances", JsonOptions))!;
        Assert.Equal(1500m, balances.BalanceLocal);
        Assert.Equal(0m, balances.BalanceUsd);

        await using var verify = app.CreateSalesDbContext();
        var receivable = await verify.Receivables.AsNoTracking().SingleAsync(r => r.SaleId == sale.Id);
        Assert.Equal(ReceivableStatus.Pagada, receivable.Status);
        Assert.Equal(0m, receivable.BalanceUSD);
    }

    [Fact]
    public async Task Criterio6_y_7_MerchandiseExchange3Cases_And_GeneralCustomerRules()
    {
        await using var app = await AuthorizationEndToEndApplication.CreateAsync("sr_exchange");
        var admin = await app.CreateUserAsync(8204, UserRole.Admin, "Admin Exchange", "Pass123!");
        var client = app.CreateHttpClient(app.IssueToken(admin));
        var regCust = await SeedCustomerAsync(app);
        var genCust = await SeedCustomerAsync(app, isDefault: true);
        var prod20 = await SeedProductAsync(app, priceUsd: 20m, costUsd: 10m, stock: 20m);
        var prod30 = await SeedProductAsync(app, priceUsd: 30m, costUsd: 15m, stock: 20m);
        var prod10 = await SeedProductAsync(app, priceUsd: 10m, costUsd: 5m, stock: 20m);
        var (bsCashId, _) = await EnsurePaymentMethodsAndShiftAsync(app, client);

        // Caso 6a + Criterio 7: CLIENTE GENERAL con cambio exacto ($20 = Bs.S 1000) -> PASA con 0 en Caja.
        var saleGen = await CompleteCashSaleAsync(client, genCust.Id, prod20.Id, qty: 1m, unitPriceUsd: 20m, bsCashId);
        using (var exExactReq = PostJson($"/api/sales-returns/sales/{saleGen.Id}", new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.MerchandiseExchange,
            ReasonCategory = SalesReturnReasonCategory.ProductExchange,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = saleGen.Items.Single().Id, GoodConditionQty = 1m } },
            ExchangeOrder = new ReturnExchangeOrderRequest
            {
                Items = { new ReturnExchangeCartItemRequest { ProductId = prod10.Id, Quantity = 2m } } // Bs.S 1000 exacto
            }
        }))
        {
            using var resp = await client.SendAsync(exExactReq);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var r = (await resp.Content.ReadFromJsonAsync<SalesReturnResultDto>(JsonOptions))!;
            Assert.NotNull(r.ExchangeOrderId);
            Assert.Equal(0m, r.CreditNoteGeneratedBsS);

            await using var db = app.CreateSalesDbContext();
            var txs = await db.CashTransactions.AsNoTracking().Where(t => t.SaleId == r.ExchangeOrderId).ToListAsync();
            Assert.Empty(txs);
            var payments = await db.SalePayments.AsNoTracking().Where(p => p.SaleId == r.ExchangeOrderId).ToListAsync();
            Assert.Equal(r.Id, payments.Single().SalesReturnId);
        }

        // Caso 6b: Nuevo mayor ($30 vs $20 devuelto) -> ingresa a Caja SOLO la diferencia ($10 = Bs.S 500).
        var saleHigher = await CompleteCashSaleAsync(client, regCust.Id, prod20.Id, qty: 1m, unitPriceUsd: 20m, bsCashId);
        using (var exHighReq = PostJson($"/api/sales-returns/sales/{saleHigher.Id}", new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.MerchandiseExchange,
            ReasonCategory = SalesReturnReasonCategory.ProductExchange,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = saleHigher.Items.Single().Id, GoodConditionQty = 1m } },
            ExchangeOrder = new ReturnExchangeOrderRequest
            {
                Items = { new ReturnExchangeCartItemRequest { ProductId = prod30.Id, Quantity = 1m } }, // Bs.S 1500
                Payments = { new ReturnExchangePaymentRequest { PaymentMethodId = bsCashId, Amount = 10m, AmountLocal = 500m } }
            }
        }))
        {
            using var resp = await client.SendAsync(exHighReq);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var r = (await resp.Content.ReadFromJsonAsync<SalesReturnResultDto>(JsonOptions))!;
            await using var db = app.CreateSalesDbContext();
            var txs = await db.CashTransactions.AsNoTracking().Where(t => t.SaleId == r.ExchangeOrderId).ToListAsync();
            Assert.Single(txs);
            Assert.Equal(500m, txs.Single().AmountLocal);
        }

        // Caso 6c + Criterio 7b: CLIENTE GENERAL con sobrante ($10 vs $20) bloqueado 400; tras reasignar a regCust pasa y acredita VES 500!
        var saleLowerGen = await CompleteCashSaleAsync(client, genCust.Id, prod20.Id, qty: 1m, unitPriceUsd: 20m, bsCashId);
        using (var badLow = PostJson($"/api/sales-returns/sales/{saleLowerGen.Id}", new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.MerchandiseExchange,
            ReasonCategory = SalesReturnReasonCategory.ProductExchange,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = saleLowerGen.Items.Single().Id, GoodConditionQty = 1m } },
            ExchangeOrder = new ReturnExchangeOrderRequest
            {
                Items = { new ReturnExchangeCartItemRequest { ProductId = prod10.Id, Quantity = 1m } }
            }
        }))
        {
            using var badResp = await client.SendAsync(badLow);
            Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
        }

        using (var okLow = PostJson($"/api/sales-returns/sales/{saleLowerGen.Id}", new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.MerchandiseExchange,
            ReasonCategory = SalesReturnReasonCategory.ProductExchange,
            ReassignCustomerId = regCust.Id,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = saleLowerGen.Items.Single().Id, GoodConditionQty = 1m } },
            ExchangeOrder = new ReturnExchangeOrderRequest
            {
                Items = { new ReturnExchangeCartItemRequest { ProductId = prod10.Id, Quantity = 1m } }
            }
        }))
        {
            using var okResp = await client.SendAsync(okLow);
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
            var r = (await okResp.Content.ReadFromJsonAsync<SalesReturnResultDto>(JsonOptions))!;
            Assert.Equal(500m, r.CreditNoteGeneratedBsS);
            var bal = (await client.GetFromJsonAsync<CustomerCreditBalancesDto>($"/api/customer-credit/customers/{regCust.Id}/balances", JsonOptions))!;
            Assert.Equal(500m, bal.BalanceLocal);
        }
    }

    [Fact]
    public async Task Criterio8_WindowDays_RbacDriverBlocked_And_CashierSupervisorAuthorizationFlow()
    {
        await using var app = await AuthorizationEndToEndApplication.CreateAsync("sr_rbac_auth");
        var admin = await app.CreateUserAsync(8205, UserRole.Admin, "Admin Auth", "Pass123!");
        var cashier = await app.CreateUserAsync(8206, UserRole.Cashier, "Cashier Auth", "Pass123!");
        var thirdPartyCashier = await app.CreateUserAsync(8299, UserRole.Cashier, "Cashier ThirdParty", "Pass123!");
        var driver = await app.CreateUserAsync(8207, UserRole.Driver, "Driver Auth", "Pass123!");

        var adminHttp = app.CreateHttpClient(app.IssueToken(admin));
        var cashierHttp = app.CreateHttpClient(app.IssueToken(cashier));
        var thirdPartyCashierHttp = app.CreateHttpClient(app.IssueToken(thirdPartyCashier));
        var driverHttp = app.CreateHttpClient(app.IssueToken(driver));

        var cust = await SeedCustomerAsync(app);
        var prod = await SeedProductAsync(app, priceUsd: 20m, costUsd: 10m, stock: 10m);
        var (bsCashId, _) = await EnsurePaymentMethodsAndShiftAsync(app, adminHttp);
        var sale = await CompleteCashSaleAsync(adminHttp, cust.Id, prod.Id, qty: 2m, unitPriceUsd: 20m, bsCashId);

        // Driver bloqueado
        Assert.Equal(HttpStatusCode.Forbidden, (await driverHttp.GetAsync($"/api/sales-returns/sales/{sale.Id}/returnable")).StatusCode);

        // Cajero sin autorización -> 403 con extensión SalesReturn
        var payload = new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = sale.Items.Single().Id, GoodConditionQty = 1m } }
        };
        using (var unauthReq = PostJson($"/api/sales-returns/sales/{sale.Id}", payload))
        {
            using var unauthResp = await cashierHttp.SendAsync(unauthReq);
            Assert.Equal(HttpStatusCode.Forbidden, unauthResp.StatusCode);
            var body = await unauthResp.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("SalesReturn", body.GetProperty("authorizationAction").GetString());
        }

        // Solicitar autorización + aprobar por Admin
        using var createAuthResp = await cashierHttp.PostAsJsonAsync("/api/authorizations", new
        {
            actionType = (int)AuthorizationActionType.SalesReturn,
            saleId = sale.Id,
            returnResolutionType = (int)SalesReturnResolutionType.StoreCredit,
            returnTotalBsS = 1000m,
            customerId = cust.Id,
            customerName = cust.Name,
            returnLines = new[]
            {
                new
                {
                    originalOrderItemId = sale.Items.Single().Id,
                    goodConditionQty = 1m,
                    damagedMermaQty = 0m,
                    custodyReleasedQty = 0m
                }
            },
            exchangePriceListType = (string?)null,
            terminal = "CAJA-1"
        });
        Assert.Equal(HttpStatusCode.OK, createAuthResp.StatusCode);
        int requestId = (await createAuthResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("requestId").GetInt32();

        using var resolveResp = await adminHttp.PostAsJsonAsync($"/api/authorizations/{requestId}/resolve", new { approved = true, reason = "OK Supervisor" });
        Assert.Equal(HttpStatusCode.OK, resolveResp.StatusCode);

        var statusJson = await cashierHttp.GetFromJsonAsync<JsonElement>($"/api/authorizations/{requestId}");
        string token = statusJson.GetProperty("token").GetString()!;

        using (var authReq = PostJson($"/api/sales-returns/sales/{sale.Id}", payload, authToken: token))
        {
            using var authResp = await cashierHttp.SendAsync(authReq);
            Assert.Equal(HttpStatusCode.OK, authResp.StatusCode);
            var r = (await authResp.Content.ReadFromJsonAsync<SalesReturnResultDto>(JsonOptions))!;
            Assert.Equal(cashier.Id, r.CreatedByUserId);
            Assert.Equal(admin.Id, r.AuthorizedByUserId);

            // Ticket & PDF endpoints: executing cashier succeeds; unrelated third-party cashier gets 403
            using var ticketResp = await cashierHttp.GetAsync($"/api/sales-returns/{r.Id}/ticket");
            Assert.Equal(HttpStatusCode.OK, ticketResp.StatusCode);

            using var pdfResp = await cashierHttp.GetAsync($"/api/sales-returns/{r.Id}/receipt");
            Assert.Equal(HttpStatusCode.OK, pdfResp.StatusCode);
            string pdf = Encoding.ASCII.GetString(await pdfResp.Content.ReadAsByteArrayAsync());
            Assert.StartsWith("%PDF-1.4", pdf, StringComparison.Ordinal);

            Assert.Equal(HttpStatusCode.Forbidden, (await thirdPartyCashierHttp.GetAsync($"/api/sales-returns/sales/{sale.Id}/returnable")).StatusCode);
            using (var foreignPreview = PostJson($"/api/sales-returns/sales/{sale.Id}/preview", new PreviewSalesReturnRequest()))
            {
                Assert.Equal(HttpStatusCode.Forbidden, (await thirdPartyCashierHttp.SendAsync(foreignPreview)).StatusCode);
            }
            Assert.Equal(HttpStatusCode.Forbidden, (await thirdPartyCashierHttp.GetAsync($"/api/sales-returns/sales/{sale.Id}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await thirdPartyCashierHttp.GetAsync($"/api/sales-returns/{r.Id}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await thirdPartyCashierHttp.GetAsync($"/api/sales-returns/{r.Id}/ticket")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await thirdPartyCashierHttp.GetAsync($"/api/sales-returns/{r.Id}/receipt")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await thirdPartyCashierHttp.GetAsync("/api/sales-returns/sales/999999/returnable")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await thirdPartyCashierHttp.GetAsync("/api/sales-returns/999999/receipt")).StatusCode);
        }

        // Plazo máximo configurable rechaza factura vencida
        await (await adminHttp.PostAsJsonAsync("/api/settings/return-window-days", new ReturnWindowSettingDto { Days = 2 })).EnsureSuccessStatusCodeAsync();
        await using (var db = app.CreateSalesDbContext())
        {
            var s = await db.Sales.FirstAsync(x => x.Id == sale.Id);
            s.Date = DateTime.UtcNow.AddDays(-5);
            await db.SaveChangesAsync();
        }
        using var expiredReq = PostJson($"/api/sales-returns/sales/{sale.Id}", payload);
        using var expiredResp = await adminHttp.SendAsync(expiredReq);
        Assert.Equal(HttpStatusCode.Conflict, expiredResp.StatusCode);
    }

    [Fact]
    public async Task Criterio9_MultiTerminalConcurrency_LastUnitRace_And_ActiveCustodyClaimConflict409()
    {
        await using var app = await AuthorizationEndToEndApplication.CreateAsync("sr_conc");
        var admin1 = await app.CreateUserAsync(8208, UserRole.Admin, "Admin Caja 1", "Pass123!");
        var admin2 = await app.CreateUserAsync(8209, UserRole.Admin, "Admin Caja 2", "Pass123!");
        var client1 = app.CreateHttpClient(app.IssueToken(admin1));
        var client2 = app.CreateHttpClient(app.IssueToken(admin2));
        var cust = await SeedCustomerAsync(app);
        var prod = await SeedProductAsync(app, priceUsd: 20m, costUsd: 10m, stock: 10m);
        var (bsCashId, _) = await EnsurePaymentMethodsAndShiftAsync(app, client1);

        var sale = await CompleteCashSaleAsync(client1, cust.Id, prod.Id, qty: 1m, unitPriceUsd: 20m, bsCashId);
        int itemId = sale.Items.Single().Id;

        var barrier = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<HttpStatusCode> ReturnLastAsync(HttpClient c)
        {
            await barrier.Task;
            using var req = PostJson($"/api/sales-returns/sales/{sale.Id}", new CreateSalesReturnRequest
            {
                ResolutionType = SalesReturnResolutionType.StoreCredit,
                ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
                Items = { new SalesReturnLineRequest { OriginalOrderItemId = itemId, GoodConditionQty = 1m } }
            });
            using var resp = await c.SendAsync(req);
            return resp.StatusCode;
        }

        var t1 = Task.Run(() => ReturnLastAsync(client1));
        var t2 = Task.Run(() => ReturnLastAsync(client2));
        barrier.SetResult(true);
        var statuses = await Task.WhenAll(t1, t2);

        Assert.Equal(1, statuses.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(1, statuses.Count(s => s is HttpStatusCode.BadRequest or HttpStatusCode.Conflict));

        // Carrera 2: reclamo activo de custodia bloquea con 409 Conflict a otra caja
        var custSale = await CompleteCashSaleAsync(client1, cust.Id, prod.Id, qty: 2m, unitPriceUsd: 20m, bsCashId, isPendingPickup: true);
        using var claimResp = await client1.PostAsJsonAsync($"/api/sales/pending-pickups/{custSale.Id}/claim", new ClaimResourceRequestDto
        {
            SessionId = "TERM-1",
            Terminal = "CAJA-1"
        });
        Assert.Equal(HttpStatusCode.OK, claimResp.StatusCode);

        using var conflictReq = PostJson($"/api/sales-returns/sales/{custSale.Id}", new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.StoreCredit,
            ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = custSale.Items.Single().Id, CustodyReleasedQty = 1m } }
        });
        using var conflictResp = await client2.SendAsync(conflictReq);
        Assert.Equal(HttpStatusCode.Conflict, conflictResp.StatusCode);
    }

    // Step 2 Wave 1 (S3): cash refund of verified CxC overpayment through the general returns
    // engine on real PostgreSQL (advisory locks + locked drawer session). PG lane only: without
    // TEST_POSTGRES_CONNECTION the collection fixture keeps this test out of local runs.
    [Fact]
    public async Task CxCExcessOverpaid_ReturnedInCash_CreatesPhysicalDrawerOutOnSettledSale()
    {
        await using var app = await AuthorizationEndToEndApplication.CreateAsync("sr_cxc_cash_a");
        var admin = await app.CreateUserAsync(8601, UserRole.Admin, "Admin CxC Cash", "Pass123!");
        var client = app.CreateHttpClient(app.IssueToken(admin));
        var cust = await SeedCustomerAsync(app);
        var prod = await SeedProductAsync(app, priceUsd: 10m, costUsd: 6m, stock: 10m);
        var (bsCashId, _) = await EnsurePaymentMethodsAndShiftAsync(app, client);

        int saleId;
        int saleItemId;
        await using (var db = app.CreateSalesDbContext())
        {
            var sale = new Sale
            {
                InvoiceNumber = await db.Sales.CountAsync() + 900,
                CustomerId = cust.Id,
                CustomerName = cust.Name,
                CustomerCedula = cust.CedulaOrRif,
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
            db.Sales.Add(sale);
            await db.SaveChangesAsync();
            saleId = sale.Id;
            saleItemId = sale.Items.Single().Id;

            var receivable = new Receivable
            {
                SaleId = sale.Id,
                CustomerId = cust.Id,
                OriginalUSD = 30m,
                BalanceUSD = 0m,
                OriginalBsS = 1500m,
                HistoricalRate = Rate,
                IssuedAtUtc = DateTime.UtcNow.AddDays(-2),
                DueDateUtc = DateTime.UtcNow.AddDays(28),
                Status = ReceivableStatus.Parcial
            };
            db.Receivables.Add(receivable);
            await db.SaveChangesAsync();

            var payment = new ReceivablePayment
            {
                CustomerId = cust.Id,
                AmountUSD = 10m,
                AmountBsS = 500m,
                PaymentRate = Rate,
                PaymentMethodId = bsCashId,
                ReceivedAtUtc = DateTime.UtcNow.AddDays(-1),
                ReceivedByUserId = admin.Id,
                IsVoided = false
            };
            db.ReceivablePayments.Add(payment);
            await db.SaveChangesAsync();
            db.CreditPaymentAllocations.Add(new CreditPaymentAllocation
            {
                ReceivablePaymentId = payment.Id,
                ReceivableId = receivable.Id,
                AmountUSD = 10m,
                AmountBsS = 500m,
                FxDifferenceBsS = 0m
            });
            await db.SaveChangesAsync();
        }

        using (var previewReq = PostJson($"/api/sales-returns/sales/{saleId}/preview", new PreviewSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = saleItemId, GoodConditionQty = 2m } }
        }))
        {
            using var previewResp = await client.SendAsync(previewReq);
            Assert.Equal(HttpStatusCode.OK, previewResp.StatusCode);
            var preview = (await previewResp.Content.ReadFromJsonAsync<SalesReturnPreviewDto>(JsonOptions))!;
            Assert.Equal(0m, preview.CxcDebtReducedUsd);
            Assert.True(preview.CanRefundMoney);
            Assert.Equal(10m, preview.EligibleCashRefundUsd);
            Assert.Equal(500m, preview.EligibleCashRefundBsS);
        }

        using (var req = PostJson($"/api/sales-returns/sales/{saleId}", new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
            ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
            Items = { new SalesReturnLineRequest { OriginalOrderItemId = saleItemId, GoodConditionQty = 2m } }
        }))
        {
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var ret = (await resp.Content.ReadFromJsonAsync<SalesReturnResultDto>(JsonOptions))!;
            Assert.Equal(SalesReturnResolutionType.CxCDebtReductionWithCashRefund, ret.ResolutionType);
            Assert.Equal("Reembolso de dinero", ret.ResolutionLabel);
            Assert.Equal(0m, ret.CxcDebtReducedUsd);
            Assert.Equal(10m, ret.RefundedUsd);
            Assert.Equal(10m, ret.CashRefundedUsd);
            Assert.Equal(500m, ret.CashRefundedBsS);
            Assert.NotNull(ret.CashTransactionId);
        }

        await using (var verifyDb = app.CreateSalesDbContext())
        {
            var receivableAfter = await verifyDb.Receivables.AsNoTracking().SingleAsync(r => r.SaleId == saleId);
            Assert.Equal(0m, receivableAfter.BalanceUSD);

            var persistedReturn = await verifyDb.SalesReturns.AsNoTracking().SingleAsync(r => r.OriginalOrderId == saleId);
            Assert.Equal(10m, persistedReturn.RefundedUsd);
            Assert.Equal(500m, persistedReturn.RefundedLocal);
            Assert.True(persistedReturn.RefundIsPhysicalCash);
            Assert.NotNull(persistedReturn.CashShiftId);
            Assert.NotNull(persistedReturn.RefundCashTransactionId);

            var cashTx = await verifyDb.CashTransactions.AsNoTracking()
                .SingleAsync(t => t.SaleId == saleId && t.Source == CashTransactionSource.CreditRefund);
            Assert.Equal(CashTransactionType.Expense, cashTx.Type);
            Assert.True(cashTx.IsPhysicalCash);
            Assert.Equal(10m, cashTx.AmountUsd);
            Assert.Equal(500m, cashTx.AmountLocal);
            Assert.Equal(bsCashId, cashTx.PaymentMethodId);
            Assert.Equal(cashTx.Id, persistedReturn.RefundCashTransactionId);
            Assert.Equal(cashTx.SessionId, persistedReturn.CashShiftId);
        }
    }

    // ---- Money Refund pre-pilot PG proofs (Major #2): invariants SQLite cannot exercise ----

    private static Mock<IMonetaryProfileService> ClosureProfileMock()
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

    private static Mock<ISystemSettingsService> ClosureSettingsMock()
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

    // Real drawer service on purpose: the closure must take the genuine
    // pg_advisory_xact_lock(sessionId) that serializes against the refund path.
    private static DailyClosureService CreateRealClosureService(Sales.Module.Data.SalesDbContext db)
    {
        var rateProvider = new Mock<ITodayExchangeRateProvider>();
        rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);
        var drawer = new CashDrawerService(db, ClosureProfileMock().Object);
        return new DailyClosureService(db, rateProvider.Object, drawer, ClosureSettingsMock().Object, ClosureProfileMock().Object);
    }

    private static async Task EnableElectronicPayoutAsync(AuthorizationEndToEndApplication app, int pagoMovilId)
    {
        await using var db = app.CreateSalesDbContext();
        var method = await db.PaymentMethods.FirstAsync(p => p.Id == pagoMovilId);
        method.AllowsRefundPayout = true;
        // El helper habilita el método para reembolso: la bandera configurable nueva
        // también debe quedar habilitada o el guard S17 lo rechazaría.
        method.AllowForRefund = true;
        method.RequiresReference = true;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task MoneyRefundBackfill_SqlLinksPhysicalRefund_ExcludesCreditLinkedAndFlagsMethods()
    {
        await using var app = await AuthorizationEndToEndApplication.CreateAsync("sr_bf_sql");
        var admin = await app.CreateUserAsync(8602, UserRole.Admin, "Admin Backfill", "Pass123!");
        var cust = await SeedCustomerAsync(app);

        int cashMethodId;
        int cardMethodId;
        int pagoMovilMethodId;
        int sessionId;
        int saleId;
        int txAId;
        int srAId;
        int srBId;
        await using (var db = app.CreateSalesDbContext())
        {
            var session = new CashDrawerSession
            {
                Status = CashDrawerStatus.Open,
                OpeningBalanceLocal = 1000m,
                OpeningBalanceUsd = 20m,
                OpeningExchangeRate = Rate
            };
            db.CashDrawerSessions.Add(session);

            var cash = new PaymentMethod { Name = "Efectivo Backfill", IsCash = true, IsActive = true, Currency = "Bs.S", DisplayOrder = 2, AllowsRefundPayout = false };
            var card = new PaymentMethod { Name = "Tarjeta Backfill", IsCash = false, IsActive = true, Currency = "Bs.S", DisplayOrder = 5, AllowsRefundPayout = true };
            var pagoMovil = new PaymentMethod { Name = "Pago Móvil Backfill", IsCash = false, IsActive = true, Currency = "Bs.S", DisplayOrder = 6, RequiresReference = true, AllowsRefundPayout = false };
            db.PaymentMethods.AddRange(cash, card, pagoMovil);
            await db.SaveChangesAsync();
            cashMethodId = cash.Id;
            cardMethodId = card.Id;
            pagoMovilMethodId = pagoMovil.Id;
            sessionId = session.Id;

            var sale = new Sale
            {
                InvoiceNumber = await db.Sales.CountAsync() + 900,
                CustomerId = cust.Id,
                CustomerName = cust.Name,
                CustomerCedula = cust.CedulaOrRif,
                CashierId = admin.Id,
                Date = DateTime.UtcNow.AddDays(-1),
                Status = SaleStatus.Completed,
                SaleType = SaleType.Merchandise,
                DeliveryStatus = SaleDeliveryStatus.Delivered,
                AppliedRate = Rate,
                Subtotal = 30m,
                TotalUSD = 30m,
                SubtotalBsS = 1500m,
                TotalBsS = 1500m
            };
            db.Sales.Add(sale);
            await db.SaveChangesAsync();
            saleId = sale.Id;

            var receivable = new Receivable
            {
                SaleId = sale.Id,
                CustomerId = cust.Id,
                OriginalUSD = 30m,
                BalanceUSD = 0m,
                OriginalBsS = 1500m,
                HistoricalRate = Rate,
                IssuedAtUtc = DateTime.UtcNow.AddDays(-2),
                DueDateUtc = DateTime.UtcNow.AddDays(28),
                Status = ReceivableStatus.Parcial
            };
            db.Receivables.Add(receivable);
            await db.SaveChangesAsync();

            var srA = new SalesReturn
            {
                ReturnNumber = "DEV-90001",
                OriginalOrderId = sale.Id,
                CustomerId = cust.Id,
                CustomerName = cust.Name,
                CustomerCedula = cust.CedulaOrRif,
                ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
                ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
                TotalReturnedBsS = 625m,
                TotalReturnedUsd = 12.50m,
                OriginalExchangeRate = Rate,
                RefundedUsd = 0m,
                RefundedLocal = 0m,
                RefundIsPhysicalCash = null,
                CreatedAtUtc = DateTime.UtcNow.AddDays(-1)
            };
            var txA = new CashTransaction
            {
                SessionId = session.Id,
                TransactionTime = DateTime.UtcNow.AddDays(-1),
                Type = CashTransactionType.Expense,
                Source = CashTransactionSource.CreditRefund,
                AmountUsd = 12.50m,
                AmountLocal = 625m,
                ExchangeRate = Rate,
                Description = $"Reembolso devolución [DEV-90001] venta N° {sale.InvoiceNumber}",
                SaleId = sale.Id,
                IsPhysicalCash = true,
                PaymentMethodId = cash.Id,
                CurrencyCode = "Bs.S",
                ReferenceNumber = "REF-BF-1"
            };
            var srB = new SalesReturn
            {
                ReturnNumber = "DEV-90002",
                OriginalOrderId = sale.Id,
                CustomerId = cust.Id,
                CustomerName = cust.Name,
                CustomerCedula = cust.CedulaOrRif,
                ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
                ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
                TotalReturnedBsS = 250m,
                TotalReturnedUsd = 5m,
                OriginalExchangeRate = Rate,
                RefundedUsd = 0m,
                RefundedLocal = 0m,
                RefundIsPhysicalCash = null,
                CreatedAtUtc = DateTime.UtcNow.AddDays(-1)
            };
            var txB = new CashTransaction
            {
                SessionId = session.Id,
                TransactionTime = DateTime.UtcNow.AddDays(-1),
                Type = CashTransactionType.Expense,
                Source = CashTransactionSource.CreditRefund,
                AmountUsd = 5m,
                AmountLocal = 250m,
                ExchangeRate = Rate,
                Description = $"Reembolso devolución [DEV-90002] venta N° {sale.InvoiceNumber}",
                SaleId = sale.Id,
                IsPhysicalCash = true,
                PaymentMethodId = cash.Id,
                CurrencyCode = "Bs.S",
                ReferenceNumber = "REF-BF-2"
            };
            db.SalesReturns.AddRange(srA, srB);
            db.CashTransactions.AddRange(txA, txB);
            await db.SaveChangesAsync();
            srAId = srA.Id;
            srBId = srB.Id;
            txAId = txA.Id;

            // Legacy CreditReturn linked to txB: the NOT EXISTS guard must keep srB unlinked.
            db.CreditReturns.Add(new CreditReturn
            {
                SaleId = sale.Id,
                ReceivableId = receivable.Id,
                CustomerId = cust.Id,
                ReturnedUSD = 5m,
                RefundedUSD = 5m,
                RefundedBsS = 250m,
                RefundRate = Rate,
                CashTransactionId = txB.Id,
                CreatedAtUtc = DateTime.UtcNow.AddDays(-1)
            });
            await db.SaveChangesAsync();
        }

        // Exact backfill SQL from migration 20261213195800_AddMoneyRefundPayoutColumns (:128-154).
        const string backfillPaymentMethodsSql =
            "UPDATE \"PaymentMethods\" SET \"AllowsRefundPayout\" = CASE "
            + "WHEN \"Name\" ILIKE '%tarjeta%' OR \"Name\" ILIKE '%card%' THEN false "
            + "WHEN \"IsCash\" = true OR \"Name\" ILIKE '%transfer%' OR \"Name\" ILIKE '%pago m_vil%' OR \"Name\" ILIKE '%pago movil%' OR \"Name\" ILIKE '%zelle%' THEN true "
            + "ELSE false END;";
        const string backfillSalesReturnsSql =
            "UPDATE \"SalesReturns\" AS sr SET "
            + "\"RefundCashTransactionId\" = ct.\"Id\", "
            + "\"RefundedUsd\" = ct.\"AmountUsd\", "
            + "\"RefundedLocal\" = ct.\"AmountLocal\", "
            + "\"RefundRate\" = ct.\"ExchangeRate\", "
            + "\"RefundIsPhysicalCash\" = ct.\"IsPhysicalCash\", "
            + "\"RefundPayoutMethodId\" = ct.\"PaymentMethodId\", "
            + "\"RefundCurrencyCode\" = ct.\"CurrencyCode\", "
            + "\"RefundReferenceNumber\" = ct.\"ReferenceNumber\", "
            + "\"CashShiftId\" = COALESCE(sr.\"CashShiftId\", ct.\"SessionId\") "
            + "FROM \"CashTransactions\" AS ct "
            + "WHERE sr.\"ResolutionType\" = 3 "
            + "AND ct.\"Source\" = 8 AND ct.\"Type\" = 1 "
            + "AND ct.\"SaleId\" = sr.\"OriginalOrderId\" "
            + "AND ct.\"Description\" LIKE '%[' || sr.\"ReturnNumber\" || ']%' "
            + "AND NOT EXISTS (SELECT 1 FROM \"CreditReturns\" AS cr WHERE cr.\"CashTransactionId\" = ct.\"Id\");";

        await using (var sqlDb = app.CreateSalesDbContext())
        {
            await sqlDb.Database.ExecuteSqlRawAsync(backfillPaymentMethodsSql);
            await sqlDb.Database.ExecuteSqlRawAsync(backfillSalesReturnsSql);

            var srA = await sqlDb.SalesReturns.AsNoTracking().SingleAsync(r => r.Id == srAId);
            Assert.Equal(12.50m, srA.RefundedUsd);
            Assert.Equal(625m, srA.RefundedLocal);
            Assert.Equal(Rate, srA.RefundRate);
            Assert.True(srA.RefundIsPhysicalCash);
            Assert.Equal(txAId, srA.RefundCashTransactionId);
            Assert.Equal(cashMethodId, srA.RefundPayoutMethodId);
            Assert.Equal("Bs.S", srA.RefundCurrencyCode);
            Assert.Equal("REF-BF-1", srA.RefundReferenceNumber);
            Assert.Equal(sessionId, srA.CashShiftId);

            var srB = await sqlDb.SalesReturns.AsNoTracking().SingleAsync(r => r.Id == srBId);
            Assert.Null(srB.RefundCashTransactionId);
            Assert.Null(srB.RefundPayoutMethodId);
            Assert.Null(srB.RefundIsPhysicalCash);
            Assert.Equal(0m, srB.RefundedUsd);
            Assert.Equal(0m, srB.RefundedLocal);

            Assert.True(await sqlDb.PaymentMethods.AsNoTracking().Where(p => p.Id == cashMethodId).Select(p => p.AllowsRefundPayout).SingleAsync());
            Assert.False(await sqlDb.PaymentMethods.AsNoTracking().Where(p => p.Id == cardMethodId).Select(p => p.AllowsRefundPayout).SingleAsync());
            Assert.True(await sqlDb.PaymentMethods.AsNoTracking().Where(p => p.Id == pagoMovilMethodId).Select(p => p.AllowsRefundPayout).SingleAsync());
            Assert.Equal(saleId, (await sqlDb.SalesReturns.AsNoTracking().SingleAsync(r => r.Id == srAId)).OriginalOrderId);
        }
    }

    [Fact]
    public async Task ElectronicRefund_RacingShiftClose_NeverOrphansInClosedShift()
    {
        await using var app = await AuthorizationEndToEndApplication.CreateAsync("sr_ref_close");
        var admin = await app.CreateUserAsync(8603, UserRole.Admin, "Admin Race Close", "Pass123!");
        var client = app.CreateHttpClient(app.IssueToken(admin));
        var cust = await SeedCustomerAsync(app);
        var prod = await SeedProductAsync(app, priceUsd: 20m, costUsd: 10m, stock: 10m);
        var (bsCashId, pagoMovilId) = await EnsurePaymentMethodsAndShiftAsync(app, client);
        await EnableElectronicPayoutAsync(app, pagoMovilId);

        var sale = await CompleteCashSaleAsync(client, cust.Id, prod.Id, qty: 1m, unitPriceUsd: 20m, bsCashId);
        int itemId = sale.Items.Single().Id;

        var barrier = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var refundTask = Task.Run(async () =>
        {
            await barrier.Task;
            using var req = PostJson($"/api/sales-returns/sales/{sale.Id}", new CreateSalesReturnRequest
            {
                ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
                ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
                RefundPayoutMethodId = pagoMovilId,
                RefundReferenceNumber = "REF-RACE-B",
                Items = { new SalesReturnLineRequest { OriginalOrderItemId = itemId, GoodConditionQty = 1m } }
            });
            using var resp = await client.SendAsync(req);
            return resp.StatusCode;
        });

        var closureTask = Task.Run(async () =>
        {
            await barrier.Task;
            await using var cDb = app.CreateSalesDbContext();
            var closureService = CreateRealClosureService(cDb);
            return await closureService.CreateClosureFromCommandAsync(
                // Declarar el efectivo teórico de la gaveta: apertura 1000 + venta en efectivo 1000.
                new CreateClosureCommand(DateTime.UtcNow, admin.Id.ToString(), "Cierre concurrente refund", new[] { new DeclaredPaymentAmount(bsCashId, 2000m) }),
                CancellationToken.None);
        });

        barrier.SetResult(true);
        var refundStatus = await refundTask;
        var closureResult = await closureTask;
        Assert.True(closureResult.ClosureId > 0);

        await using var verifyDb = app.CreateSalesDbContext();
        var closedSession = await verifyDb.CashDrawerSessions.AsNoTracking().SingleAsync(s => s.Status == CashDrawerStatus.Closed);
        var newSession = await verifyDb.CashDrawerSessions.AsNoTracking().SingleAsync(s => s.Status == CashDrawerStatus.Open);
        var returns = await verifyDb.SalesReturns.AsNoTracking().Where(r => r.OriginalOrderId == sale.Id).ToListAsync();
        var txs = await verifyDb.CashTransactions.AsNoTracking()
            .Where(t => t.SaleId == sale.Id && t.Source == CashTransactionSource.CreditRefund).ToListAsync();

        // Physical drawer of the closed shift is untouched by the electronic payout in every branch:
        // opening Bs.S 1000 + cash sale Bs.S 1000.
        var verifyDrawer = new CashDrawerService(verifyDb, ClosureProfileMock().Object);
        Assert.Equal(2000m, await verifyDrawer.GetPhysicalBalanceAsync(closedSession.Id, PettyCashCurrency.BsS));

        if (refundStatus == HttpStatusCode.OK)
        {
            var persistedReturn = Assert.Single(returns);
            var tx = Assert.Single(txs);
            Assert.False(tx.IsPhysicalCash);
            Assert.Equal(tx.Id, persistedReturn.RefundCashTransactionId);
            Assert.Equal(20m, persistedReturn.RefundedUsd);
            Assert.Equal(1000m, persistedReturn.RefundedLocal);

            if (persistedReturn.CashShiftId == closedSession.Id)
            {
                // Refund committed first: it must be inside the closure electronic audit.
                Assert.Equal(closedSession.Id, tx.SessionId);
                await using var closureDb = app.CreateSalesDbContext();
                var closureDto = await CreateRealClosureService(closureDb).GetClosureAsync(closureResult.ClosureId);
                Assert.NotNull(closureDto);
                Assert.Contains(closureDto!.ElectronicRefunds ?? Array.Empty<ElectronicRefundClosureDto>(),
                    r => r.ReturnNumber == persistedReturn.ReturnNumber);
            }
            else
            {
                // Refund resolved the session after rollover: it landed in the NEW open shift,
                // never as an orphan movement inside the closed one.
                Assert.Equal(newSession.Id, persistedReturn.CashShiftId);
                Assert.Equal(newSession.Id, tx.SessionId);
            }
        }
        else
        {
            // Closure committed first: clean rejection, no return and no orphan movement.
            Assert.Empty(returns);
            Assert.Empty(txs);
        }
    }

    [Fact]
    public async Task ConcurrentElectronicRefunds_TotalRefundedNeverExceedsNetReceivedCap()
    {
        await using var app = await AuthorizationEndToEndApplication.CreateAsync("sr_ref_cap");
        var admin1 = await app.CreateUserAsync(8604, UserRole.Admin, "Admin Cap 1", "Pass123!");
        var admin2 = await app.CreateUserAsync(8605, UserRole.Admin, "Admin Cap 2", "Pass123!");
        var client1 = app.CreateHttpClient(app.IssueToken(admin1));
        var client2 = app.CreateHttpClient(app.IssueToken(admin2));
        var cust = await SeedCustomerAsync(app);
        var prod = await SeedProductAsync(app, priceUsd: 20m, costUsd: 10m, stock: 10m);
        var (bsCashId, pagoMovilId) = await EnsurePaymentMethodsAndShiftAsync(app, client1);
        await EnableElectronicPayoutAsync(app, pagoMovilId);

        // Fully paid sale: 2 units x $20 = $40 net received is the refund cap.
        var sale = await CompleteCashSaleAsync(client1, cust.Id, prod.Id, qty: 2m, unitPriceUsd: 20m, bsCashId);
        int itemId = sale.Items.Single().Id;

        var barrier = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<HttpStatusCode> RefundFullAsync(HttpClient c, string reference)
        {
            await barrier.Task;
            using var req = PostJson($"/api/sales-returns/sales/{sale.Id}", new CreateSalesReturnRequest
            {
                ResolutionType = SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
                ReasonCategory = SalesReturnReasonCategory.CustomerPurchaseError,
                RefundPayoutMethodId = pagoMovilId,
                RefundReferenceNumber = reference,
                Items = { new SalesReturnLineRequest { OriginalOrderItemId = itemId, GoodConditionQty = 2m } }
            });
            using var resp = await c.SendAsync(req);
            return resp.StatusCode;
        }

        var t1 = Task.Run(() => RefundFullAsync(client1, "REF-CAP-1"));
        var t2 = Task.Run(() => RefundFullAsync(client2, "REF-CAP-2"));
        barrier.SetResult(true);
        var statuses = await Task.WhenAll(t1, t2);

        Assert.Equal(1, statuses.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(1, statuses.Count(s => s is HttpStatusCode.BadRequest or HttpStatusCode.Conflict));

        await using var verifyDb = app.CreateSalesDbContext();
        var returns = await verifyDb.SalesReturns.AsNoTracking().Where(r => r.OriginalOrderId == sale.Id).ToListAsync();
        var totalRefundedUsd = returns.Sum(r => r.RefundedUsd);
        Assert.True(totalRefundedUsd <= sale.TotalUSD,
            $"Total refunded {totalRefundedUsd} exceeds net-received cap {sale.TotalUSD}.");
        Assert.Equal(40m, totalRefundedUsd);
        Assert.Single(returns);
    }
}

internal static class HttpResponseExtensions
{
    public static async Task EnsureSuccessStatusCodeAsync(this HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync();
            throw new InvalidOperationException($"HTTP {(int)response.StatusCode} ({response.StatusCode}): {body}");
        }
    }
}
