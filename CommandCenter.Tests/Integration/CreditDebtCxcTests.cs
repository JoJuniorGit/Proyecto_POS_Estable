using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using CommandCenter.Tests.TestHelpers;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;
using SalesService = Sales.Module.Services.SalesService;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// 8.254: deudas de crédito creadas desde CxC (productos o monto manual, sin factura ni
/// historial), deudores frecuentes y línea cobrable de deuda en ventas (cada cobro entra como
/// venta, sin doble caja/cierre ni descuento de stock por la línea).
/// </summary>
public class CreditDebtCxcTests
{
    [Fact]
    public async Task CreateCreditDebt_WithProducts_DeductsStockWithoutInvoiceOrHistory_AndCancelRestores()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
        var customer = await SeedCustomerAsync(context);
        var items = new[]
        {
            BuildProduct(101, "Harina Pan", usdPrice: 10m, bsvPrice: 500m),
            BuildProduct(102, "Aceite", usdPrice: 20m, bsvPrice: 1000m)
        };
        var (service, inventory, _) = CreateHarness(context, items, bcvRate: 50m);

        var result = await service.CreateCreditDebtAsync(new CreateCreditDebtRequest
        {
            CustomerId = customer.Id,
            ExchangeRate = 50m,
            Items = new List<CreditDebtItemRequestDto>
            {
                new() { ProductId = 101, Quantity = 2m },
                new() { ProductId = 102, Quantity = 1m }
            }
        }, actingUserId: 7);

        Assert.Equal(customer.Id, result.CustomerId);
        Assert.Equal("ProductDebt", result.Origin);
        Assert.Equal(40.0000m, result.OriginalUSD);
        Assert.Equal(40.0000m, result.BalanceUSD);
        Assert.Equal(2000.00m, result.OriginalBsS);
        Assert.Equal(50.0000m, result.HistoricalRate);
        Assert.Equal("Vigente", result.Status);
        Assert.Equal(result.IssuedAtUtc.AddDays(30), result.DueDateUtc);
        Assert.Contains("2× Harina Pan", result.Concept);
        Assert.Contains("1× Aceite", result.Concept);

        var sale = await context.Sales.AsNoTracking().Include(s => s.Items).SingleAsync(s => s.Id == result.SaleId);
        Assert.Equal(SaleStatus.CreditDebt, sale.Status);
        Assert.Null(sale.InvoiceNumber);
        Assert.Equal(SaleType.Merchandise, sale.SaleType);
        Assert.Empty(sale.Payments);
        Assert.Equal(2, sale.Items.Count);
        Assert.All(sale.Items, item => Assert.Equal(SaleItemKind.Product, item.Kind));

        var receivable = await context.Receivables.AsNoTracking().SingleAsync(r => r.Id == result.ReceivableId);
        Assert.Equal(ReceivableOrigin.ProductDebt, receivable.Origin);
        Assert.Equal(40.0000m, receivable.OriginalUSD);
        Assert.Equal(2000.00m, receivable.OriginalBsS);

        var stockRequest = Assert.Single(inventory.Invocations
            .Where(i => i.Method.Name == nameof(IInventoryService.UpdateStockBatchAsync))
            .Select(i => i.Arguments[0]));
        var requests = ((IEnumerable<StockDeductionRequest>)stockRequest!).ToList();
        Assert.Equal(2, requests.Count);
        Assert.All(requests, request =>
        {
            Assert.True(request.QuantityChange < 0m);
            Assert.Equal(SaleStatus.CreditDebt, sale.Status);
            Assert.Equal(sale.Id, request.SaleId);
            Assert.Equal(StockMovementOriginType.System, request.OriginType);
            Assert.Equal(StockMovementReason.CreditDebt, request.ReasonCode);
            Assert.Contains($"Deuda CxC #{result.ReceivableId}", request.Reason);
        });
        Assert.Contains(requests, request => request.ProductId == 101 && request.QuantityChange == -2m);
        Assert.Contains(requests, request => request.ProductId == 102 && request.QuantityChange == -1m);

        var history = await service.GetSalesHistoryAsync(1, 20, null, null);
        Assert.Equal(0, history.TotalCount);

        var cancel = await service.CancelCreditSaleAsync(result.SaleId, "Deuda mal registrada", actingUserId: 7);
        Assert.Equal(ReceivableStatus.Anulada, cancel.Status);
        Assert.Equal(SaleStatus.Cancelled, cancel.SaleStatus);

        var cancelled = await context.Receivables.AsNoTracking().SingleAsync(r => r.Id == result.ReceivableId);
        Assert.Equal(ReceivableStatus.Anulada, cancelled.Status);
        Assert.Equal(0m, cancelled.BalanceUSD);

        var restockCall = inventory.Invocations
            .Where(i => i.Method.Name == nameof(IInventoryService.UpdateStockBatchAsync))
            .Last();
        var restockRequests = ((IEnumerable<StockDeductionRequest>)restockCall.Arguments[0]!).ToList();
        Assert.Equal(2, restockRequests.Count);
        Assert.All(restockRequests, request =>
        {
            Assert.True(request.QuantityChange > 0m);
            Assert.Equal(StockMovementReason.Return, request.ReasonCode);
        });
    }

    [Fact]
    public async Task CreateCreditDebt_SameIdempotencyKey_ReplaysWithoutNewDebtOrStockDeduction()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
        var customer = await SeedCustomerAsync(context);
        var item = BuildProduct(101, "Harina Pan", usdPrice: 10m, bsvPrice: 500m);
        var (service, inventory, _) = CreateHarness(context, new[] { item }, bcvRate: 50m);
        var request = new CreateCreditDebtRequest
        {
            CustomerId = customer.Id,
            ExchangeRate = 50m,
            Items = new List<CreditDebtItemRequestDto> { new() { ProductId = 101, Quantity = 2m } }
        };
        byte[] hash = { 1, 2, 3, 4 };

        var first = await service.CreateCreditDebtAsync(
            request, actingUserId: 7, cancellationToken: default, idempotencyKey: "debt-key-1",
            idempotencyPayloadHash: hash, requestPath: "/api/sales/credit-debts");
        var replay = await service.CreateCreditDebtAsync(
            request, actingUserId: 7, cancellationToken: default, idempotencyKey: "debt-key-1",
            idempotencyPayloadHash: hash, requestPath: "/api/sales/credit-debts");

        Assert.Equal(first.ReceivableId, replay.ReceivableId);
        Assert.Equal(first.SaleId, replay.SaleId);
        Assert.Equal(first.BalanceUSD, replay.BalanceUSD);
        Assert.Equal(1, await context.Receivables.AsNoTracking().CountAsync());
        Assert.Equal(1, await context.Sales.AsNoTracking().CountAsync());
        Assert.Equal(1, inventory.Invocations.Count(i => i.Method.Name == nameof(IInventoryService.UpdateStockBatchAsync)));
        Assert.Equal(1, await context.IdempotentRequests.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task CreateCreditDebt_ManualAmount_StoresConceptWithoutStockOrInvoice()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
        var customer = await SeedCustomerAsync(context);
        var (service, inventory, _) = CreateHarness(context, Array.Empty<SaleProductInfoDto>(), bcvRate: 50m);

        var result = await service.CreateCreditDebtAsync(new CreateCreditDebtRequest
        {
            CustomerId = customer.Id,
            ExchangeRate = 50m,
            AmountUSD = 25m,
            Concept = "  Préstamo personal  "
        });

        Assert.Equal("ManualDebt", result.Origin);
        Assert.Equal("Préstamo personal", result.Concept);
        Assert.Equal(25.0000m, result.OriginalUSD);
        Assert.Equal(1250.00m, result.OriginalBsS);
        Assert.Equal(25.0000m, result.BalanceUSD);

        var sale = await context.Sales.AsNoTracking().Include(s => s.Items).SingleAsync(s => s.Id == result.SaleId);
        Assert.Equal(SaleStatus.CreditDebt, sale.Status);
        Assert.Equal(SaleType.Service, sale.SaleType);
        Assert.Null(sale.InvoiceNumber);
        var line = Assert.Single(sale.Items);
        Assert.Equal(SaleItemKind.Concept, line.Kind);
        Assert.Equal(0, line.ProductId);
        Assert.Equal("Préstamo personal", line.ProductName);
        Assert.Equal(25m, line.UnitPrice);

        Assert.DoesNotContain(inventory.Invocations, i => i.Method.Name == nameof(IInventoryService.UpdateStockBatchAsync));

        var list = await new CreditService(context).GetCreditReceivablesAsync(new CreditReceivablesFilterDto
        {
            CustomerId = customer.Id,
            Page = 1,
            PageSize = 20
        });
        var row = Assert.Single(list.Items);
        Assert.Null(row.InvoiceNumber);
        Assert.Equal("ManualDebt", row.Origin);
        Assert.Equal("Préstamo personal", row.Concept);
        Assert.Equal(25m, row.BalanceUSD);
    }

    [Fact]
    public async Task CreateCreditDebt_ManualAmountInBsS_ConvertsToUsdAtAnchoredRate()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
        var customer = await SeedCustomerAsync(context);
        var (service, _, _) = CreateHarness(context, Array.Empty<SaleProductInfoDto>(), bcvRate: 50m);

        var result = await service.CreateCreditDebtAsync(new CreateCreditDebtRequest
        {
            CustomerId = customer.Id,
            ExchangeRate = 50m,
            AmountBsS = 750m,
            Concept = "Compra fiada"
        });

        Assert.Equal(15.0000m, result.OriginalUSD);
        Assert.Equal(750.00m, result.OriginalBsS);
        Assert.Equal(15.0000m, result.BalanceUSD);
    }

    [Fact]
    public async Task CreateCreditDebt_InvalidRequests_AreRejectedWithoutWrites()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
        var customer = await SeedCustomerAsync(context);
        var item = BuildProduct(101, "Harina Pan", usdPrice: 10m, bsvPrice: 500m);
        var (service, inventory, _) = CreateHarness(context, new[] { item }, bcvRate: 50m);

        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateCreditDebtAsync(new CreateCreditDebtRequest
        {
            CustomerId = customer.Id,
            ExchangeRate = 50m,
            AmountUSD = 10m
        }));
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateCreditDebtAsync(new CreateCreditDebtRequest
        {
            CustomerId = customer.Id,
            ExchangeRate = 50m,
            Items = new List<CreditDebtItemRequestDto> { new() { ProductId = 101, Quantity = 1m } },
            AmountUSD = 10m,
            Concept = "Mixto"
        }));
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateCreditDebtAsync(new CreateCreditDebtRequest
        {
            CustomerId = customer.Id,
            ExchangeRate = 50m,
            Items = new List<CreditDebtItemRequestDto> { new() { ProductId = 101, Quantity = 0m } }
        }));

        Assert.Empty(await context.Sales.AsNoTracking().ToListAsync());
        Assert.Empty(await context.Receivables.AsNoTracking().ToListAsync());
        Assert.DoesNotContain(inventory.Invocations, i => i.Method.Name == nameof(IInventoryService.UpdateStockBatchAsync));
    }

    [Fact]
    public async Task CreateCreditDebt_CustomerWithoutCreditEnabledOrOverLimit_StillRegistersAndAccumulates()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
        var customer = await SeedCustomerAsync(context, creditLimitUsd: 0m, isCreditEnabled: false);
        var item = BuildProduct(101, "Harina Pan", usdPrice: 25m, bsvPrice: 1250m);
        var (service, inventory, _) = CreateHarness(context, new[] { item }, bcvRate: 50m);

        var first = await service.CreateCreditDebtAsync(new CreateCreditDebtRequest
        {
            CustomerId = customer.Id,
            ExchangeRate = 50m,
            Items = new List<CreditDebtItemRequestDto> { new() { ProductId = 101, Quantity = 1m } }
        });
        Assert.Equal(customer.Id, first.CustomerId);
        Assert.Equal(25m, first.OriginalUSD);
        Assert.Equal(25m, first.TotalOpenDebtUSD);

        var second = await service.CreateCreditDebtAsync(new CreateCreditDebtRequest
        {
            CustomerId = customer.Id,
            ExchangeRate = 50m,
            AmountUSD = 10m,
            Concept = "Otra deuda"
        });
        Assert.Equal(customer.Id, second.CustomerId);
        Assert.Equal(35m, second.TotalOpenDebtUSD);
        Assert.Equal(2, await context.Receivables.AsNoTracking().Where(r => r.CustomerId == customer.Id).CountAsync());
        Assert.Equal(1, inventory.Invocations.Count(i => i.Method.Name == nameof(IInventoryService.UpdateStockBatchAsync)));

        var list = await new CreditService(context).GetCreditReceivablesAsync(new CreditReceivablesFilterDto
        {
            CustomerId = customer.Id,
            Page = 1,
            PageSize = 20
        });
        Assert.Equal(35m, list.FrequentDebtors.Single(d => d.CustomerId == customer.Id).TotalBalanceUSD);
    }

    [Fact]
    public async Task CreateCreditDebt_NewCustomerName_CreatesOnceThenReusesAndAccumulates()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
        var existing = await SeedCustomerAsync(context, name: "Ana Existente");
        var (service, _, _) = CreateHarness(context, Array.Empty<SaleProductInfoDto>(), bcvRate: 50m);
        int customersBefore = await context.Customers.AsNoTracking().CountAsync();

        var first = await service.CreateCreditDebtAsync(new CreateCreditDebtRequest
        {
            CustomerId = 0,
            NewCustomerName = "  Juan Pérez  ",
            ExchangeRate = 50m,
            AmountUSD = 15m,
            Concept = "Fiado inicial"
        });

        Assert.True(first.CustomerId > 0);
        Assert.Equal("Juan Pérez", first.CustomerName);
        Assert.Equal(15m, first.TotalOpenDebtUSD);
        var created = await context.Customers.AsNoTracking().SingleAsync(c => c.Id == first.CustomerId);
        Assert.Matches("^V-[0-9]{8}$", created.CedulaOrRif);
        Assert.True(created.IsActive);
        Assert.Equal(customersBefore + 1, await context.Customers.AsNoTracking().CountAsync());

        var second = await service.CreateCreditDebtAsync(new CreateCreditDebtRequest
        {
            CustomerId = 0,
            NewCustomerName = "juan pérez",
            ExchangeRate = 50m,
            AmountUSD = 10m,
            Concept = "Segunda deuda"
        });
        Assert.Equal(first.CustomerId, second.CustomerId);
        Assert.Equal(25m, second.TotalOpenDebtUSD);
        Assert.Equal(customersBefore + 1, await context.Customers.AsNoTracking().CountAsync());
        Assert.Equal(2, await context.Receivables.AsNoTracking().Where(r => r.CustomerId == first.CustomerId).CountAsync());

        // Un nombre que coincide con un cliente existente lo reutiliza (no crea duplicado).
        var reused = await service.CreateCreditDebtAsync(new CreateCreditDebtRequest
        {
            CustomerId = 0,
            NewCustomerName = "Ana Existente",
            ExchangeRate = 50m,
            AmountUSD = 5m,
            Concept = "Deuda Ana"
        });
        Assert.Equal(existing.Id, reused.CustomerId);
        Assert.Equal(5m, reused.TotalOpenDebtUSD);
        Assert.Equal(customersBefore + 1, await context.Customers.AsNoTracking().CountAsync());
    }
    [Fact]
    public async Task AddReceivableLine_AndCompleteSale_CollectsDebtOnceAsSaleWithoutDoubleCashOrStock()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
        var customer = await SeedCustomerAsync(context);
        var product = BuildProduct(200, "Café", usdPrice: 30m, bsvPrice: 1500m);
        var (service, inventory, _) = CreateHarness(context, new[] { product }, bcvRate: 50m);

        var debt = await service.CreateCreditDebtAsync(new CreateCreditDebtRequest
        {
            CustomerId = customer.Id,
            ExchangeRate = 50m,
            AmountUSD = 25m,
            Concept = "Deuda previa"
        });

        var started = await service.StartSaleAsync(cashierId: 7);
        await service.UpdateSaleCustomerAsync(started.Id, customer.Id, actingUserId: 7);
        var withProduct = await service.AddItemAsync(started.Id, product.Id, 1m, 50m);
        Assert.Single(withProduct.Items);

        var withLine = await service.AddReceivableCollectionItemAsync(
            started.Id, debt.ReceivableId, amountUSD: 10m, exchangeRate: 50m, actingUserId: 7);

        Assert.Equal(40.00m, withLine.TotalUSD);
        Assert.Equal(2000.00m, withLine.TotalBsS);
        var collectionLine = Assert.Single(withLine.Items, item => item.LineKind == "ReceivableCollection");
        Assert.Equal(debt.ReceivableId, collectionLine.ReceivableId);
        Assert.Contains($"Abono Deuda #{debt.ReceivableId}", collectionLine.ProductName);
        Assert.Equal(10m, collectionLine.UnitPrice);

        // Preview espeja el total Bs.S de la línea no inventariable.
        var preview = await new CheckoutCalculationService(service).CalculatePreviewAsync(
            started.Id, new CheckoutPreviewRequest { ExchangeRate = 50m });
        Assert.Equal(40.00m, preview.TotalUSD);
        Assert.Equal(2000.00m, preview.TotalBsS);
        Assert.False(preview.IsFullyPaid);

        inventory.Invocations.Clear();

        var invoiceNumber = await service.CompleteSaleAsync(
            started.Id,
            exchangeRate: 50m,
            payments: new[] { new PaymentInfo(1, 40m, 0m, null) },
            actingUserId: 7);

        Assert.True(invoiceNumber > 0);

        var sale = await context.Sales.AsNoTracking().Include(s => s.Items).SingleAsync(s => s.Id == started.Id);
        Assert.Equal(SaleStatus.Completed, sale.Status);
        Assert.Equal(invoiceNumber, sale.InvoiceNumber);
        Assert.Equal(2, sale.Items.Count);

        // Solo el producto descuenta stock; la línea de cobro (ProductId 0) no toca inventario.
        var stockRequests = inventory.Invocations
            .Where(i => i.Method.Name == nameof(IInventoryService.UpdateStockBatchAsync))
            .Select(i => ((IEnumerable<StockDeductionRequest>)i.Arguments[0]!).ToList())
            .ToList();
        var singleBatch = Assert.Single(stockRequests);
        var stockRequest = Assert.Single(singleBatch);
        Assert.Equal(product.Id, stockRequest.ProductId);
        Assert.Equal(-1m, stockRequest.QuantityChange);

        var receivable = await context.Receivables.AsNoTracking().SingleAsync(r => r.Id == debt.ReceivableId);
        Assert.Equal(15.0000m, receivable.BalanceUSD);
        Assert.Equal(ReceivableStatus.Parcial, receivable.Status);

        var payment = await context.ReceivablePayments.AsNoTracking()
            .Include(p => p.Allocations)
            .SingleAsync(p => p.SaleId == started.Id);
        Assert.Equal(10.0000m, payment.AmountUSD);
        Assert.Equal(500.00m, payment.AmountBsS);
        Assert.Equal(50.0000m, payment.PaymentRate);
        Assert.Equal(0.00m, payment.FxDifferenceBsS);
        Assert.Null(payment.CashTransactionId);
        Assert.Equal(1, payment.PaymentMethodId);
        Assert.Equal($"sale:{started.Id}:debt:{debt.ReceivableId}", payment.IdempotencyKey);
        var allocation = Assert.Single(payment.Allocations);
        Assert.Equal(debt.ReceivableId, allocation.ReceivableId);
        Assert.Equal(10.0000m, allocation.AmountUSD);

        // La caja solo registra el pago de la venta (40 USD = 2000 Bs.S), nunca un cobro CxC extra.
        var cashTransactions = await context.CashTransactions.AsNoTracking()
            .Where(t => t.SaleId == started.Id)
            .ToListAsync();
        var cashTx = Assert.Single(cashTransactions);
        Assert.Equal(CashTransactionSource.SalePayment, cashTx.Source);
        Assert.Equal(40.00m, cashTx.AmountUsd);
        Assert.Equal(2000.00m, cashTx.AmountLocal);
        Assert.DoesNotContain(await context.CashTransactions.AsNoTracking().ToListAsync(),
            t => t.Source == CashTransactionSource.CreditPayment);

        // Cierre Z: el cobro cuenta una sola vez (SalePayment), no se suma también ReceivablePayment.
        var closure = DailyClosureTestHelper.CreateService(context);
        var expected = await closure.GetExpectedTotalsByPaymentMethodAsync(DateTime.UtcNow);
        Assert.Equal(2000.00m, expected.Single(t => t.PaymentMethodId == 1).ExpectedAmountBsS);
        Assert.All(expected.Where(t => t.PaymentMethodId != 1), t => Assert.Equal(0m, t.ExpectedAmountBsS));

        // Historial de ventas: aparece la venta cobradora con factura; la deuda oculta no aparece.
        var history = await service.GetSalesHistoryAsync(1, 20, null, null);
        Assert.Equal(1, history.TotalCount);
        Assert.Equal(invoiceNumber, history.Items.Single().InvoiceNumber);
    }

    [Fact]
    public async Task AddReceivableLine_PartialAndFull_KeepsBalanceAndSettlesDebtWhenFullyCollected()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
        var customer = await SeedCustomerAsync(context);
        var (service, _, _) = CreateHarness(context, Array.Empty<SaleProductInfoDto>(), bcvRate: 50m);

        var debt = await service.CreateCreditDebtAsync(new CreateCreditDebtRequest
        {
            CustomerId = customer.Id,
            ExchangeRate = 50m,
            AmountUSD = 25m,
            Concept = "Mercancía fiada"
        });

        // Venta 1: abono parcial en efectivo USD.
        var first = await service.StartSaleAsync(cashierId: 7);
        await service.UpdateSaleCustomerAsync(first.Id, customer.Id, actingUserId: 7);
        await service.AddReceivableCollectionItemAsync(first.Id, debt.ReceivableId, 10m, 50m, actingUserId: 7);
        var firstInvoice = await service.CompleteSaleAsync(
            first.Id, 50m, new[] { new PaymentInfo(1, 10m, 0m, null) }, actingUserId: 7);
        Assert.True(firstInvoice > 0);

        var afterPartial = await context.Receivables.AsNoTracking().SingleAsync(r => r.Id == debt.ReceivableId);
        Assert.Equal(15.0000m, afterPartial.BalanceUSD);
        Assert.Equal(ReceivableStatus.Parcial, afterPartial.Status);

        // Venta 2: saldo restante por Punto de Venta (Bs.S); el cobro salda la deuda.
        var second = await service.StartSaleAsync(cashierId: 7);
        await service.UpdateSaleCustomerAsync(second.Id, customer.Id, actingUserId: 7);
        await service.AddReceivableCollectionItemAsync(second.Id, debt.ReceivableId, 15m, 50m, actingUserId: 7);
        var secondInvoice = await service.CompleteSaleAsync(
            second.Id, 50m, new[] { new PaymentInfo(3, 0m, 750m, "REF-1") }, actingUserId: 7);
        Assert.True(secondInvoice > firstInvoice);

        var afterFull = await context.Receivables.AsNoTracking().SingleAsync(r => r.Id == debt.ReceivableId);
        Assert.Equal(0m, afterFull.BalanceUSD);
        Assert.Equal(ReceivableStatus.Pagada, afterFull.Status);

        var payments = await context.ReceivablePayments.AsNoTracking().OrderBy(p => p.SaleId).ToListAsync();
        Assert.Equal(2, payments.Count);
        Assert.All(payments, p =>
        {
            Assert.NotNull(p.SaleId);
            Assert.Null(p.CashTransactionId);
        });
        Assert.Equal(750.00m, payments[1].AmountBsS);
        Assert.Equal(50.0000m, payments[1].PaymentRate);

        // El segundo cobro no es efectivo: no hay CashTransaction de venta; solo el primero tiene caja.
        Assert.Empty(await context.CashTransactions.AsNoTracking().Where(t => t.SaleId == second.Id).ToListAsync());
        Assert.Single(await context.CashTransactions.AsNoTracking().Where(t => t.SaleId == first.Id).ToListAsync());

        // La deuda aparece en pagadas con su origen/concepto y ambos cobros son ventas con factura.
        var paid = await new CreditService(context).GetPaidReceivablesAsync(new PaidReceivablesFilterDto
        {
            Page = 1,
            PageSize = 20
        });
        var paidRow = Assert.Single(paid.Items);
        Assert.Equal(debt.ReceivableId, paidRow.ObligationId);
        Assert.Equal("ManualDebt", paidRow.Origin);
        Assert.Equal("Mercancía fiada", paidRow.Concept);
        Assert.Equal(2, paidRow.PaymentsCount);

        var history = await service.GetSalesHistoryAsync(1, 20, null, null);
        Assert.Equal(2, history.TotalCount);
        Assert.All(history.Items, item => Assert.NotNull(item.InvoiceNumber));
    }

    [Fact]
    public async Task AddReceivableLine_ValidatesCustomerBalanceDuplicatesAndCustomerChange()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
        var customer = await SeedCustomerAsync(context);
        var other = await SeedCustomerAsync(context, name: "Otro Cliente");
        var (service, _, _) = CreateHarness(context, Array.Empty<SaleProductInfoDto>(), bcvRate: 50m);

        var debt = await service.CreateCreditDebtAsync(new CreateCreditDebtRequest
        {
            CustomerId = customer.Id,
            ExchangeRate = 50m,
            AmountUSD = 20m,
            Concept = "Deuda cliente"
        });

        var sale = await service.StartSaleAsync(cashierId: 7);
        await service.UpdateSaleCustomerAsync(sale.Id, customer.Id, actingUserId: 7);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.AddReceivableCollectionItemAsync(sale.Id, debt.ReceivableId, 20.01m, 50m, actingUserId: 7));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.AddReceivableCollectionItemAsync(sale.Id, debt.ReceivableId, 0m, 50m, actingUserId: 7));

        await service.AddReceivableCollectionItemAsync(sale.Id, debt.ReceivableId, 20m, 50m, actingUserId: 7);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.AddReceivableCollectionItemAsync(sale.Id, debt.ReceivableId, 5m, 50m, actingUserId: 7));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.UpdateSaleCustomerAsync(sale.Id, other.Id, actingUserId: 7));

        // Otra deuda de otro cliente no puede agregarse a esta venta.
        var otherDebt = await service.CreateCreditDebtAsync(new CreateCreditDebtRequest
        {
            CustomerId = other.Id,
            ExchangeRate = 50m,
            AmountUSD = 5m,
            Concept = "Deuda ajena"
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.AddReceivableCollectionItemAsync(sale.Id, otherDebt.ReceivableId, 5m, 50m, actingUserId: 7));

        // Quitar la línea restituye el total de la venta y permite cambiarla de cliente.
        var line = (await service.GetSaleAsync(sale.Id)).Items.Single();
        var without = await service.RemoveItemAsync(sale.Id, line.Id, 50m, actingUserId: 7);
        Assert.Empty(without.Items);
        await service.UpdateSaleCustomerAsync(sale.Id, other.Id, actingUserId: 7);
    }

    [Fact]
    public async Task CompleteSale_WhenDebtBalanceShrank_RejectsCollectionLineWithoutCompletingSale()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
        var customer = await SeedCustomerAsync(context);
        var (service, _, _) = CreateHarness(context, Array.Empty<SaleProductInfoDto>(), bcvRate: 50m);

        var debt = await service.CreateCreditDebtAsync(new CreateCreditDebtRequest
        {
            CustomerId = customer.Id,
            ExchangeRate = 50m,
            AmountUSD = 20m,
            Concept = "Deuda"
        });

        var sale = await service.StartSaleAsync(cashierId: 7);
        await service.UpdateSaleCustomerAsync(sale.Id, customer.Id, actingUserId: 7);
        await service.AddReceivableCollectionItemAsync(sale.Id, debt.ReceivableId, 20m, 50m, actingUserId: 7);

        // Mientras el carrito estaba abierto, otro cobro redujo la deuda a 5 USD.
        await service.RegisterCreditPaymentAsync(new CreditPaymentRequest
        {
            CustomerId = customer.Id,
            AmountUSD = 15m,
            PaymentMethodId = 3
        }, actingUserId: 7);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CompleteSaleAsync(
            sale.Id, 50m, new[] { new PaymentInfo(1, 20m, 0m, null) }, actingUserId: 7));

        var persisted = await context.Sales.AsNoTracking().SingleAsync(s => s.Id == sale.Id);
        Assert.Equal(SaleStatus.Pending, persisted.Status);
        Assert.Null(persisted.InvoiceNumber);
        Assert.Empty(await context.ReceivablePayments.AsNoTracking().Where(p => p.SaleId == sale.Id).ToListAsync());

        var receivable = await context.Receivables.AsNoTracking().SingleAsync(r => r.Id == debt.ReceivableId);
        Assert.Equal(5.0000m, receivable.BalanceUSD);
    }

    [Fact]
    public async Task GetCreditReceivables_ReturnsFrequentDebtorsOrderedByRecurrenceAndBalance()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);
        var frequent = await SeedCustomerAsync(context, name: "Ana Frecuente");
        var single = await SeedCustomerAsync(context, name: "Luis Una Deuda");
        var overdue = await SeedCustomerAsync(context, name: "Marta Mora", creditGraceDays: 1);
        var settled = await SeedCustomerAsync(context, name: "Pedro Pagado");

        await SeedReceivableAsync(context, frequent.Id, 30m, ReceivableStatus.Vigente, dueInDays: 10);
        await SeedReceivableAsync(context, frequent.Id, 20m, ReceivableStatus.Parcial, dueInDays: 15);
        await SeedReceivableAsync(context, single.Id, 5m, ReceivableStatus.Vigente, dueInDays: 10);
        await SeedReceivableAsync(context, overdue.Id, 40m, ReceivableStatus.Vencida, dueInDays: -10);
        await SeedReceivableAsync(context, settled.Id, 0m, ReceivableStatus.Pagada, dueInDays: 10);

        var rateProvider = new Mock<ITodayExchangeRateProvider>();
        rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(50m);
        var creditService = new CreditService(context, rateProvider.Object);

        var result = await creditService.GetCreditReceivablesAsync(new CreditReceivablesFilterDto
        {
            Page = 1,
            PageSize = 20
        });

        Assert.Equal(3, result.FrequentDebtors.Count);
        Assert.Equal(frequent.Id, result.FrequentDebtors[0].CustomerId);
        Assert.Equal(2, result.FrequentDebtors[0].OpenCount);
        Assert.Equal(50.0000m, result.FrequentDebtors[0].TotalBalanceUSD);
        Assert.Equal(2500.00m, result.FrequentDebtors[0].TotalBalanceTodayBsS);
        Assert.False(result.FrequentDebtors[0].HasOverdue);
        Assert.DoesNotContain(result.FrequentDebtors, debtor => debtor.CustomerId == settled.Id);

        var overdueDebtor = result.FrequentDebtors.Single(debtor => debtor.CustomerId == overdue.Id);
        Assert.True(overdueDebtor.HasOverdue);
        Assert.Equal(40.0000m, overdueDebtor.TotalBalanceUSD);
        var singleDebtor = result.FrequentDebtors.Single(debtor => debtor.CustomerId == single.Id);
        Assert.Equal(5.0000m, singleDebtor.TotalBalanceUSD);
    }

    // ---------------------------------------------------------------- helpers

    private static SaleProductInfoDto BuildProduct(int id, string name, decimal usdPrice, decimal bsvPrice) => new()
    {
        Id = id,
        Name = name,
        IsActive = true,
        IsDeleted = false,
        PriceUSD = usdPrice,
        PriceRetailUSD = usdPrice,
        PriceBsS = bsvPrice,
        CostPriceUSD = usdPrice / 2m,
        HasWholesale = false,
        IsFractional = false,
        UnitOfMeasure = UnitOfMeasureType.Und,
        RoundingRuleCashBs = RoundingRuleType.ExactMath
    };

    private static (SalesService Service, Mock<IInventoryService> Inventory, Mock<ICashDrawerService> CashDrawer) CreateHarness(
        SalesDbContext context,
        IEnumerable<SaleProductInfoDto> products,
        decimal bcvRate)
    {
        var productMap = products.ToDictionary(product => product.Id);
        var inventory = new Mock<IInventoryService>();
        inventory.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<int> ids, CancellationToken _) =>
                (IReadOnlyList<SaleProductInfoDto>)ids.Where(productMap.ContainsKey).Select(id => productMap[id]).ToList());
        inventory.Setup(i => i.GetSaleProductByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int id, CancellationToken _) => productMap.GetValueOrDefault(id));
        inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(bcvRate);
        inventory.Setup(i => i.UpdateStockBatchAsync(
                It.IsAny<IEnumerable<StockDeductionRequest>>(),
                It.IsAny<string?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        inventory.Setup(i => i.EnrollInTransactionAsync(It.IsAny<System.Data.Common.DbTransaction>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        inventory.Setup(i => i.DetachFromTransactionAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var cashDrawer = new Mock<ICashDrawerService>();
        cashDrawer.Setup(c => c.GetOrCreateActiveSessionAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });
        cashDrawer.Setup(c => c.LockOpenSessionForWriteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });

        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(s => s.GetSettingAsync(It.IsAny<string>()))
            .ReturnsAsync((string?)null);

        var rateProvider = new Mock<ITodayExchangeRateProvider>();
        rateProvider.Setup(r => r.GetEffectiveTodayRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(bcvRate);

        var service = new SalesService(
            context,
            inventory.Object,
            new Mock<IMediator>().Object,
            cashDrawer.Object,
            settings.Object,
            creditService: new CreditService(context, rateProvider.Object));

        return (service, inventory, cashDrawer);
    }

    private static async Task<Customer> SeedCustomerAsync(
        SalesDbContext context,
        string name = "Cliente Crédito",
        decimal creditLimitUsd = 1000m,
        int paymentTermDays = 30,
        int creditGraceDays = 3,
        bool isCreditEnabled = true)
    {
        var customer = new Customer
        {
            CedulaOrRif = "V-" + Guid.NewGuid().ToString("N")[..8],
            Name = name,
            IsCreditEnabled = isCreditEnabled,
            CreditLimitUSD = creditLimitUsd,
            PaymentTermDays = paymentTermDays,
            CreditGraceDays = creditGraceDays,
            CreditStatus = CreditStatus.Active,
            IsActive = true
        };
        context.Customers.Add(customer);
        await context.SaveChangesAsync();
        return customer;
    }

    private static async Task SeedReceivableAsync(
        SalesDbContext context,
        int customerId,
        decimal balanceUsd,
        ReceivableStatus status,
        int dueInDays)
    {
        var sale = new Sale
        {
            CustomerId = customerId,
            Status = SaleStatus.Completed,
            InvoiceNumber = (int)(DateTime.UtcNow.Ticks % 100000),
            Date = DateTime.UtcNow.AddDays(-20),
            AppliedRate = 50m,
            TotalUSD = balanceUsd,
            TotalBsS = Math.Round(balanceUsd * 50m, 2, MidpointRounding.AwayFromZero)
        };
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        context.Receivables.Add(new Receivable
        {
            SaleId = sale.Id,
            CustomerId = customerId,
            OriginalUSD = balanceUsd,
            BalanceUSD = balanceUsd,
            OriginalBsS = Math.Round(balanceUsd * 50m, 2, MidpointRounding.AwayFromZero),
            HistoricalRate = 50m,
            IssuedAtUtc = DateTime.UtcNow.AddDays(-20),
            DueDateUtc = DateTime.UtcNow.AddDays(dueInDays),
            Status = status
        });
        await context.SaveChangesAsync();
    }
}
