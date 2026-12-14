using System;
using System.Linq;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.Entities;
using Sales.Module.Entities;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

public sealed class SalesHistoryInvoiceSearchTests
{
    private static Sale NewSale(
        int? invoiceNumber,
        string customerName,
        string customerCedula,
        SaleDeliveryStatus deliveryStatus = SaleDeliveryStatus.Delivered,
        int? cashierId = null) => new()
    {
        InvoiceNumber = invoiceNumber,
        Date = new DateTime(2026, 12, 10, 15, 0, 0, DateTimeKind.Utc),
        Status = SaleStatus.Completed,
        DeliveryStatus = deliveryStatus,
        TotalUSD = 10m,
        TotalBsS = 500m,
        FinalPaidAmountBsS = 500m,
        AppliedRate = 50m,
        CustomerName = customerName,
        CustomerCedula = customerCedula,
        CashierId = cashierId
    };

    [Theory]
    [InlineData("0", true, 0)]
    [InlineData("12", true, 12)]
    [InlineData("007", true, 7)]
    [InlineData("2147483647", true, int.MaxValue)]
    [InlineData("", false, 0)]
    [InlineData("Maria", false, 0)]
    [InlineData("V-123", false, 0)]
    [InlineData("-12", false, 0)]
    [InlineData("+12", false, 0)]
    [InlineData("12A", false, 0)]
    [InlineData(" 12 ", false, 0)]
    [InlineData("999999999999", false, 0)]
    public void TryParseInvoicePrefix_ValidatesAsciiDigitsOnly(string term, bool expectedSuccess, int expectedPrefix)
    {
        var success = SalesHistoryService.TryParseInvoicePrefix(term, out var prefix);

        Assert.Equal(expectedSuccess, success);
        Assert.Equal(expectedPrefix, prefix);
    }

    [Fact]
    public void BuildInvoicePrefixRanges_HandlesBoundaryValuesWithoutOverflow()
    {
        Assert.Empty(SalesHistoryService.BuildInvoicePrefixRanges(-1));

        Assert.Equal(
            new[] { (0, 0) },
            SalesHistoryService.BuildInvoicePrefixRanges(0));

        Assert.Equal(
            new[]
            {
                (10, 10),
                (100, 109),
                (1_000, 1_099),
                (10_000, 10_999),
                (100_000, 109_999),
                (1_000_000, 1_099_999),
                (10_000_000, 10_999_999),
                (100_000_000, 109_999_999),
                (1_000_000_000, 1_099_999_999)
            },
            SalesHistoryService.BuildInvoicePrefixRanges(10));

        Assert.Equal(
            new[]
            {
                (214_748_364, 214_748_364),
                (2_147_483_640, int.MaxValue)
            },
            SalesHistoryService.BuildInvoicePrefixRanges(214_748_364));

        Assert.Equal(
            new[] { (int.MaxValue, int.MaxValue) },
            SalesHistoryService.BuildInvoicePrefixRanges(int.MaxValue));
    }

    [Fact]
    public async Task GetSalesHistoryAsync_NumericSearch_MatchesExactAndPrefixedInvoicesOnly()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Sales.AddRange(
            NewSale(0, "Cliente Cero", "V-88888881"),
            NewSale(10, "Cliente Diez", "V-88888882"),
            NewSale(12, "Cliente Doce", "V-88888883"),
            NewSale(120, "Cliente CientoVeinte", "V-88888884"),
            NewSale(1299, "Cliente MilDoscientos", "V-88888885"),
            NewSale(212, "Cliente DoscientosDoce", "V-88888886"),
            NewSale(312, "Cliente TrescientosDoce", "V-88888887"),
            NewSale(105, "Cliente CientoCinco", "V-88888888"),
            NewSale(1052, "Cliente MilCincuentaYDos", "V-88888889"),
            NewSale(5105, "Cliente CincoMil", "V-88888891"),
            NewSale(null, "Cliente SinFactura", "V-88888892"));
        await context.SaveChangesAsync();

        var service = new SalesHistoryService(context);

        var (prefix12Items, prefix12Count) = await service.GetSalesHistoryAsync(1, 20, null, null, search: "12");
        Assert.Equal(3, prefix12Count);
        Assert.Equal(
            new int?[] { 12, 120, 1299 },
            prefix12Items.Select(s => s.InvoiceNumber).OrderBy(n => n).ToArray());

        var (zeroItems, zeroCount) = await service.GetSalesHistoryAsync(1, 20, null, null, search: "0");
        Assert.Equal(1, zeroCount);
        Assert.Equal(0, Assert.Single(zeroItems).InvoiceNumber);

        var (prefix105Items, prefix105Count) = await service.GetSalesHistoryAsync(1, 20, null, null, search: "105");
        Assert.Equal(2, prefix105Count);
        Assert.Equal(
            new int?[] { 105, 1052 },
            prefix105Items.Select(s => s.InvoiceNumber).OrderBy(n => n).ToArray());
    }

    [Fact]
    public async Task GetSalesHistoryAsync_NonNumericSearch_MatchesTextFieldsAndIgnoresInvoiceNumber()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Users.Add(new User { Id = 1, Name = "Cajero12A", FullName = "Carlos Perez", Cedula = "V-88888888" });
        context.Sales.AddRange(
            NewSale(12, "Juan Perez", "V-77777777"),
            NewSale(123, "Maria Gomez", "V-55555555"),
            NewSale(456, "Ana Lopez", "V-12345678"),
            NewSale(789, "Pedro Ruiz", "V-66666666", cashierId: 1));
        await context.SaveChangesAsync();

        var service = new SalesHistoryService(context);

        var (mariaItems, mariaCount) = await service.GetSalesHistoryAsync(1, 20, null, null, search: "Maria");
        Assert.Equal(1, mariaCount);
        Assert.Equal(123, Assert.Single(mariaItems).InvoiceNumber);

        var (v123Items, v123Count) = await service.GetSalesHistoryAsync(1, 20, null, null, search: "V-123");
        Assert.Equal(1, v123Count);
        Assert.Equal(456, Assert.Single(v123Items).InvoiceNumber);

        var (negItems, negCount) = await service.GetSalesHistoryAsync(1, 20, null, null, search: "-12");
        Assert.Equal(1, negCount);
        Assert.Equal(456, Assert.Single(negItems).InvoiceNumber);

        var (alphaNumItems, alphaNumCount) = await service.GetSalesHistoryAsync(1, 20, null, null, search: "12A");
        Assert.Equal(1, alphaNumCount);
        Assert.Equal(789, Assert.Single(alphaNumItems).InvoiceNumber);
    }

    [Fact]
    public async Task GetPendingPickupsAsync_AndCount_UseIndexedPrefixSearchOnRelationalProvider()
    {
        var (context, connection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        using var _ = context;
        using var __ = connection;

        context.Sales.AddRange(
            NewSale(12, "Cliente Doce", "V-88888881", SaleDeliveryStatus.PendingPickup),
            NewSale(120, "Cliente CientoVeinte", "V-88888882", SaleDeliveryStatus.PartiallyDelivered),
            NewSale(1299, "Cliente MilDoscientos", "V-88888883", SaleDeliveryStatus.PendingPickup),
            NewSale(212, "Cliente DoscientosDoce", "V-88888884", SaleDeliveryStatus.PendingPickup),
            NewSale(312, "Cliente TrescientosDoce", "V-88888885", SaleDeliveryStatus.PendingPickup),
            NewSale(105, "Cliente CientoCinco", "V-88888886", SaleDeliveryStatus.PendingPickup),
            NewSale(1052, "Cliente MilCincuentaYDos", "V-88888887", SaleDeliveryStatus.PartiallyDelivered),
            NewSale(5105, "Cliente CincoMil", "V-88888888", SaleDeliveryStatus.PendingPickup),
            NewSale(777, "Maria Custodia", "V-77788899", SaleDeliveryStatus.PendingPickup),
            NewSale(1059, "Entregada", "V-88888889", SaleDeliveryStatus.Delivered));
        await context.SaveChangesAsync();

        var service = new SalesHistoryService(context);

        var prefix12 = (await service.GetPendingPickupsAsync(search: "12")).Select(p => p.InvoiceNumber).OrderBy(n => n).ToArray();
        Assert.Equal(new int?[] { 12, 120, 1299 }, prefix12);
        Assert.Equal(3, await service.CountPendingPickupsAsync(search: "12"));

        var prefix105 = (await service.GetPendingPickupsAsync(search: "105")).Select(p => p.InvoiceNumber).OrderBy(n => n).ToArray();
        Assert.Equal(new int?[] { 105, 1052 }, prefix105);
        Assert.Equal(2, await service.CountPendingPickupsAsync(search: "105"));

        var textOnly = (await service.GetPendingPickupsAsync(search: "V-777")).Select(p => p.InvoiceNumber).ToArray();
        Assert.Equal(new int?[] { 777 }, textOnly);

        var (history105, historyCount) = await service.GetSalesHistoryAsync(1, 20, null, null, search: "105");
        Assert.Equal(3, historyCount);
        Assert.Equal(
            new int?[] { 105, 1052, 1059 },
            history105.Select(h => h.InvoiceNumber).OrderBy(n => n).ToArray());
    }
}
