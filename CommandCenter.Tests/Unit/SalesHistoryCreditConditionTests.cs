using System;
using System.Linq;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.Events;
using Core.Interfaces;
using Moq;
using Sales.Module.Data;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;
using SalesService = Sales.Module.Services.SalesService;
using ICashDrawerService = Sales.Module.Interfaces.ICashDrawerService;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Historial de ventas: marca de crédito (sobrevive al pago de la deuda) y filtro de condición
/// resuelto en servidor. La condición se deriva de la obligación CxC 1:1 no anulada.
/// </summary>
public class SalesHistoryCreditConditionTests
{
    private static (SalesService service, SalesDbContext context) CreateService()
    {
        var context = TestDatabaseFactory.CreateSalesDbContext();
        var inventoryMock = new Mock<IInventoryService>();
        var mediatorMock = new Mock<IDomainEventDispatcher>();
        var cashDrawerMock = new Mock<ICashDrawerService>();
        var settingsMock = new Mock<ISystemSettingsService>();

        var service = new SalesService(
            context,
            inventoryMock.Object,
            mediatorMock.Object,
            cashDrawerMock.Object,
            settingsMock.Object);

        return (service, context);
    }

    private static Sale NewSale(int id, int invoice, string customerName) => new()
    {
        Id = id,
        InvoiceNumber = invoice,
        Date = new DateTime(2026, 12, 10, 15, 0, 0, DateTimeKind.Utc),
        Status = SaleStatus.Completed,
        TotalUSD = 10m,
        TotalBsS = 500m,
        FinalPaidAmountBsS = 500m,
        AppliedRate = 50m,
        CustomerName = customerName,
        CustomerCedula = $"V-{id:00000000}"
    };

    private static Receivable NewReceivable(
        int id,
        int saleId,
        ReceivableStatus status,
        decimal balanceUsd) => new()
    {
        Id = id,
        SaleId = saleId,
        CustomerId = 1,
        OriginalUSD = 10m,
        BalanceUSD = balanceUsd,
        OriginalBsS = 500m,
        HistoricalRate = 50m,
        IssuedAtUtc = new DateTime(2026, 12, 10, 15, 0, 0, DateTimeKind.Utc),
        DueDateUtc = new DateTime(2027, 1, 10, 0, 0, 0, DateTimeKind.Utc),
        Status = status
    };

    [Fact]
    public async Task GetSalesHistoryAsync_MarksCreditSalesAndKeepsTheConditionAfterPayment()
    {
        var (service, context) = CreateService();
        context.Sales.AddRange(
            NewSale(1, 101, "Ana"),
            NewSale(2, 102, "Beto"),
            NewSale(3, 103, "Carla"));
        context.Receivables.AddRange(
            NewReceivable(1, 1, ReceivableStatus.Vigente, 8m),
            NewReceivable(2, 2, ReceivableStatus.Pagada, 0m));
        await context.SaveChangesAsync();

        var (items, totalCount) = await service.GetSalesHistoryAsync(1, 20, null, null);
        var list = items.ToList();

        Assert.Equal(3, totalCount);

        var pending = list.Single(s => s.Id == 1);
        Assert.True(pending.IsCredit);
        Assert.Equal("Pendiente", pending.CreditStatus);
        Assert.Equal(8m, pending.CreditBalanceUSD);
        Assert.Equal(400m, pending.CreditBalanceBsS);

        var paid = list.Single(s => s.Id == 2);
        Assert.True(paid.IsCredit);
        Assert.Equal("Saldada", paid.CreditStatus);
        Assert.Equal(0m, paid.CreditBalanceUSD);
        Assert.Equal(0m, paid.CreditBalanceBsS);

        var cash = list.Single(s => s.Id == 3);
        Assert.False(cash.IsCredit);
        Assert.Null(cash.CreditStatus);
    }

    [Fact]
    public async Task GetSaleHistoryDetailAsync_ReturnsCreditStatusAndSnapshotBalance()
    {
        var (service, context) = CreateService();
        context.Sales.AddRange(NewSale(1, 101, "Ana"), NewSale(2, 102, "Beto"));
        context.Receivables.AddRange(
            NewReceivable(1, 1, ReceivableStatus.Parcial, 3.5m),
            NewReceivable(2, 2, ReceivableStatus.Pagada, 0m));
        await context.SaveChangesAsync();

        var detail = await service.GetSaleHistoryDetailAsync(1);

        Assert.True(detail.IsCredit);
        Assert.Equal("Parcial", detail.CreditStatus);
        Assert.Equal(3.5m, detail.CreditBalanceUSD);
        Assert.Equal(175m, detail.CreditBalanceBsS);

        // La marca sobrevive al pago: la obligación saldada sigue identificando la venta.
        var paidDetail = await service.GetSaleHistoryDetailAsync(2);
        Assert.True(paidDetail.IsCredit);
        Assert.Equal("Saldada", paidDetail.CreditStatus);
        Assert.Equal(0m, paidDetail.CreditBalanceUSD);
        Assert.Equal(0m, paidDetail.CreditBalanceBsS);
    }

    [Fact]
    public async Task GetSalesHistoryAsync_AppliesSaleConditionFilterAndTotalsAcrossPagination()
    {
        var (service, context) = CreateService();
        context.Sales.AddRange(
            NewSale(1, 101, "Ana"),
            NewSale(2, 102, "Beto"),
            NewSale(3, 103, "Carla"),
            NewSale(4, 104, "Diego"));
        context.Receivables.AddRange(
            NewReceivable(1, 1, ReceivableStatus.Vigente, 8m),
            NewReceivable(2, 2, ReceivableStatus.Pagada, 0m),
            // Obligación anulada: la venta no cuenta como crédito (convención de CxC).
            NewReceivable(3, 4, ReceivableStatus.Anulada, 0m));
        await context.SaveChangesAsync();

        var (allItems, allTotal) = await service.GetSalesHistoryAsync(1, 20, null, null, null, "all");
        Assert.Equal(4, allTotal);
        Assert.Equal(4, allItems.Count());

        // Filtro de crédito con paginación: el total refleja el universo filtrado.
        var (creditPage1, creditTotal) = await service.GetSalesHistoryAsync(1, 1, null, null, null, "credit");
        var (creditPage2, _) = await service.GetSalesHistoryAsync(2, 1, null, null, null, "credit");
        Assert.Equal(2, creditTotal);
        Assert.Single(creditPage1);
        Assert.Single(creditPage2);
        Assert.NotEqual(creditPage1.Single().Id, creditPage2.Single().Id);

        var (cashItems, cashTotal) = await service.GetSalesHistoryAsync(1, 20, null, null, null, "cash");
        Assert.Equal(2, cashTotal);
        Assert.Equal(new[] { 3, 4 }, cashItems.Select(s => s.Id).OrderBy(id => id).ToArray());

        // Combinado con rango de fechas (el filtro se aplica antes de paginar y contar).
        var (datedItems, datedTotal) = await service.GetSalesHistoryAsync(
            1, 20,
            new DateTime(2026, 12, 10),
            new DateTime(2026, 12, 10),
            null,
            "CREDIT");
        Assert.Equal(2, datedTotal);
        Assert.All(datedItems, sale => Assert.True(sale.IsCredit));

        // Valor desconocido: se comporta como "todas".
        var (unknownItems, unknownTotal) = await service.GetSalesHistoryAsync(1, 20, null, null, null, "bogus");
        Assert.Equal(4, unknownTotal);
        Assert.Equal(4, unknownItems.Count());
    }
}
