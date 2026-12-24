using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Sales.Module.Data;
using Sales.Module.Entities;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

public sealed class SalesAuditServiceTests
{
    private static readonly DateOnly EarlierDay = new(2026, 12, 20);
    private static readonly DateOnly LatestDay = new(2026, 12, 21);

    private static async Task<(SalesDbContext Db, int EarlierClosureId, int LatestClosureId)> CreateSeededContextAsync()
    {
        var db = TestDatabaseFactory.CreateSalesDbContext();

        db.Users.AddRange(
            new User { Id = 7, Name = "Ana Pérez", Cedula = "V-1", Username = "ana" },
            new User { Id = 8, Name = "Luis Gómez", Cedula = "V-2", Username = "luis" });
        db.PaymentMethods.AddRange(
            new PaymentMethod { Id = 1, Name = "Efectivo", IsCash = true, Currency = "Bs.S", DisplayOrder = 1 },
            new PaymentMethod { Id = 2, Name = "Tarjeta (Punto de Venta)", Currency = "Bs.S", DisplayOrder = 2 },
            new PaymentMethod { Id = 3, Name = "BIOpago", Currency = "Bs.S", DisplayOrder = 3 },
            new PaymentMethod { Id = 4, Name = "Transferencia / Pago Móvil", Currency = "Bs.S", DisplayOrder = 4 },
            new PaymentMethod { Id = 5, Name = "Tarjeta de Débito (TDD)", Currency = "Bs.S", DisplayOrder = 5 },
            new PaymentMethod { Id = 6, Name = "Tarjeta de Crédito (TDC)", Currency = "Bs.S", DisplayOrder = 6 },
            new PaymentMethod { Id = 7, Name = "Divisas (USD)", IsCash = true, Currency = "USD", DisplayOrder = 7 },
            new PaymentMethod { Id = 8, Name = "Zelle", Currency = "USD", DisplayOrder = 8 });

        var earlierClosure = new DailyClosure
        {
            ClosureDate = new DateTime(2026, 12, 20, 22, 0, 0, DateTimeKind.Utc),
            BusinessDay = EarlierDay,
            UserId = "7"
        };
        var latestClosure = new DailyClosure
        {
            ClosureDate = new DateTime(2026, 12, 21, 22, 30, 0, DateTimeKind.Utc),
            BusinessDay = LatestDay,
            UserId = "8"
        };
        db.DailyClosures.AddRange(earlierClosure, latestClosure);
        await db.SaveChangesAsync();

        var earlierSale = AddSale(db, EarlierDay, SaleStatus.Completed, 900, "Cliente Anterior", new DateTime(2026, 12, 20, 15, 0, 0, DateTimeKind.Utc));
        await db.SaveChangesAsync();
        await AddPaymentAsync(db, earlierSale.Id, paymentMethodId: 2, amountUsd: 7m, amountBsS: 280m, "ANT-1", new DateTime(2026, 12, 20, 15, 0, 0, DateTimeKind.Utc));

        var saleA = AddSale(db, LatestDay, SaleStatus.Completed, 1001, "María López", new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc));
        var saleB = AddSale(db, LatestDay, SaleStatus.Completed, 1002, null, new DateTime(2026, 12, 21, 11, 0, 0, DateTimeKind.Utc), SaleType.CashAdvance);
        var saleC = AddSale(db, LatestDay, SaleStatus.Completed, 1003, "Pedro Pérez", new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc));
        var cancelled = AddSale(db, LatestDay, SaleStatus.Cancelled, 1004, "Anulada", new DateTime(2026, 12, 21, 12, 30, 0, DateTimeKind.Utc));
        var onHold = AddSale(db, LatestDay, SaleStatus.OnHold, 1005, "En Espera", new DateTime(2026, 12, 21, 12, 40, 0, DateTimeKind.Utc));
        var quarantined = AddSale(db, LatestDay, SaleStatus.Quarantined, 1006, "Cuarentena", new DateTime(2026, 12, 21, 12, 50, 0, DateTimeKind.Utc));
        await db.SaveChangesAsync();

        await AddPaymentAsync(db, saleA.Id, 2, 10m, 400m, "P-001", new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc));
        await AddPaymentAsync(db, saleA.Id, 1, 5m, 200m, null, new DateTime(2026, 12, 21, 10, 0, 1, DateTimeKind.Utc));
        await AddPaymentAsync(db, saleB.Id, 3, 2m, 80m, "B-001", new DateTime(2026, 12, 21, 11, 0, 0, DateTimeKind.Utc));
        await AddPaymentAsync(db, saleB.Id, 6, 3m, 120m, "P-002", new DateTime(2026, 12, 21, 11, 0, 1, DateTimeKind.Utc));
        await AddPaymentAsync(db, saleC.Id, 4, 4m, 160m, "T-001", new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc));
        await AddPaymentAsync(db, saleC.Id, 5, 1m, 40m, "P-003", new DateTime(2026, 12, 21, 12, 1, 0, DateTimeKind.Utc));
        await AddPaymentAsync(db, cancelled.Id, 2, 9m, 360m, "ANUL-1", new DateTime(2026, 12, 21, 12, 30, 0, DateTimeKind.Utc));
        await AddPaymentAsync(db, onHold.Id, 2, 9m, 360m, "HOLD-1", new DateTime(2026, 12, 21, 12, 40, 0, DateTimeKind.Utc));
        await AddPaymentAsync(db, quarantined.Id, 2, 9m, 360m, "QUAR-1", new DateTime(2026, 12, 21, 12, 50, 0, DateTimeKind.Utc));

        return (db, earlierClosure.Id, latestClosure.Id);
    }

    private static Sale AddSale(
        SalesDbContext db,
        DateOnly businessDay,
        SaleStatus status,
        int invoiceNumber,
        string? customerName,
        DateTime dateUtc,
        SaleType saleType = SaleType.Merchandise)
    {
        var sale = new Sale
        {
            InvoiceNumber = invoiceNumber,
            BusinessDay = businessDay,
            Status = status,
            SaleType = saleType,
            CustomerName = customerName,
            Date = dateUtc,
            TotalUSD = 1m,
            TotalBsS = 1m,
            AppliedRate = 1m
        };
        db.Sales.Add(sale);
        return sale;
    }

    private static Task AddPaymentAsync(
        SalesDbContext db,
        int saleId,
        int paymentMethodId,
        decimal amountUsd,
        decimal amountBsS,
        string? reference,
        DateTime createdAt)
    {
        db.SalePayments.Add(new SalePayment
        {
            SaleId = saleId,
            PaymentMethodId = paymentMethodId,
            Amount = amountUsd,
            AmountBsS = amountBsS,
            ExchangeRate = 40m,
            ReferenceNumber = reference,
            CreatedAt = createdAt,
            CurrencyCode = "Bs.S"
        });
        return db.SaveChangesAsync();
    }

    [Fact]
    public async Task GetSalesAuditAsync_WithoutClosureId_UsesLatestClosureAndSplitsThreeGroups()
    {
        var (db, _, latestClosureId) = await CreateSeededContextAsync();
        await using var _ = db;
        var service = new SalesAuditService(db);

        var response = await service.GetSalesAuditAsync(closureId: null);

        Assert.Equal(new[] { latestClosureId, latestClosureId - 1 }, response.Closures.Select(closure => closure.Id).ToArray());
        Assert.Equal("Luis Gómez", response.Closures[0].CashierName);
        Assert.Equal("Ana Pérez", response.Closures[1].CashierName);
        Assert.NotNull(response.SelectedClosure);
        Assert.Equal(latestClosureId, response.SelectedClosure!.Id);
        Assert.Equal(LatestDay, response.SelectedClosure.BusinessDay);

        Assert.Equal(
            new[]
            {
                SalesAuditPaymentGroupKeys.Punto,
                SalesAuditPaymentGroupKeys.Biopago,
                SalesAuditPaymentGroupKeys.TransferenciaPagoMovil
            },
            response.Groups.Select(group => group.Key).ToArray());
        Assert.Equal(new[] { "Punto", "Biopago", "Transferencia / Pago Móvil" }, response.Groups.Select(group => group.Label).ToArray());

        var punto = response.Groups[0];
        Assert.Equal(3, punto.Count);
        Assert.Equal(new[] { "P-003", "P-002", "P-001" }, punto.Items.Select(item => item.ReferenceNumber).ToArray());
        Assert.Equal(14m, punto.TotalAmountUsd);
        Assert.Equal(560m, punto.TotalAmountBsS);
        Assert.Equal(new[] { false, true, false }, punto.Items.Select(item => item.IsCashAdvance).ToArray());

        var biopago = response.Groups[1];
        Assert.Equal(1, biopago.Count);
        Assert.Equal("B-001", biopago.Items[0].ReferenceNumber);
        Assert.Equal(2m, biopago.TotalAmountUsd);
        Assert.Equal(80m, biopago.TotalAmountBsS);
        Assert.True(biopago.Items[0].IsCashAdvance);
        Assert.Equal("Consumidor Final", biopago.Items[0].CustomerName);

        var transfer = response.Groups[2];
        Assert.Equal(1, transfer.Count);
        Assert.Equal("T-001", transfer.Items[0].ReferenceNumber);
        Assert.Equal("María López", punto.Items[^1].CustomerName);
        Assert.Equal(4m, transfer.TotalAmountUsd);
        Assert.Equal(160m, transfer.TotalAmountBsS);
    }

    [Fact]
    public async Task GetSalesAuditAsync_WithEarlierClosureId_ReturnsOnlyThatBusinessDay()
    {
        var (db, earlierClosureId, _) = await CreateSeededContextAsync();
        await using var _ = db;
        var service = new SalesAuditService(db);

        var response = await service.GetSalesAuditAsync(earlierClosureId);

        Assert.Equal(earlierClosureId, response.SelectedClosure!.Id);
        Assert.Equal(EarlierDay, response.SelectedClosure.BusinessDay);
        Assert.Equal(1, response.Groups[0].Count);
        Assert.Equal("ANT-1", response.Groups[0].Items[0].ReferenceNumber);
        Assert.Equal(0, response.Groups[1].Count);
        Assert.Equal(0, response.Groups[2].Count);
    }

    [Fact]
    public async Task GetSalesAuditAsync_UnknownClosureId_ThrowsKeyNotFoundException()
    {
        var (db, _, _) = await CreateSeededContextAsync();
        await using var _ = db;
        var service = new SalesAuditService(db);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.GetSalesAuditAsync(999));
    }

    [Fact]
    public async Task GetSalesAuditAsync_NoClosures_ReturnsEmptyClosuresAndThreeEmptyGroups()
    {
        await using var db = TestDatabaseFactory.CreateSalesDbContext();
        var service = new SalesAuditService(db);

        var response = await service.GetSalesAuditAsync(closureId: null);

        Assert.Empty(response.Closures);
        Assert.Null(response.SelectedClosure);
        Assert.Equal(3, response.Groups.Count);
        Assert.All(response.Groups, group =>
        {
            Assert.Equal(0, group.Count);
            Assert.Empty(group.Items);
            Assert.Equal(0m, group.TotalAmountUsd);
            Assert.Equal(0m, group.TotalAmountBsS);
        });
    }

    [Fact]
    public async Task GetSalesAuditAsync_OnSqlite_TranslatesQueryAndReturnsGroups()
    {
        var (db, connection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        await using var _ = db;
        using var __ = connection;

        db.PaymentMethods.AddRange(
            new PaymentMethod { Id = 101, Name = "BIOpago", Currency = "Bs.S", DisplayOrder = 10 },
            new PaymentMethod { Id = 102, Name = "Tarjeta (Punto de Venta)", Currency = "Bs.S", DisplayOrder = 11 });
        db.DailyClosures.Add(new DailyClosure
        {
            Id = 5,
            ClosureDate = new DateTime(2026, 12, 21, 22, 0, 0, DateTimeKind.Utc),
            BusinessDay = LatestDay,
            UserId = "cajero-sin-id"
        });
        await db.SaveChangesAsync();

        var sale = AddSale(db, LatestDay, SaleStatus.Completed, 2001, "Cliente SQLite", new DateTime(2026, 12, 21, 15, 0, 0, DateTimeKind.Utc));
        await db.SaveChangesAsync();
        await AddPaymentAsync(db, sale.Id, 101, 2m, 80m, "BIO-SQL", new DateTime(2026, 12, 21, 15, 1, 0, DateTimeKind.Utc));
        await AddPaymentAsync(db, sale.Id, 102, 1m, 40m, "PDV-SQL", new DateTime(2026, 12, 21, 15, 0, 30, DateTimeKind.Utc));

        var service = new SalesAuditService(db);
        var response = await service.GetSalesAuditAsync(null);

        Assert.Equal(5, response.SelectedClosure!.Id);
        Assert.Equal("cajero-sin-id", response.SelectedClosure.CashierName);
        Assert.Equal("PDV-SQL", response.Groups[0].Items[0].ReferenceNumber);
        Assert.Equal("BIO-SQL", response.Groups[1].Items[0].ReferenceNumber);
        Assert.Equal(0, response.Groups[2].Count);
    }

    [Theory]
    [InlineData("Tarjeta (Punto de Venta)", SalesAuditPaymentCategory.Punto)]
    [InlineData("Punto de Venta", SalesAuditPaymentCategory.Punto)]
    [InlineData("Tarjeta de Débito (TDD)", SalesAuditPaymentCategory.Punto)]
    [InlineData("Tarjeta de Crédito (TDC)", SalesAuditPaymentCategory.Punto)]
    [InlineData("BIOpago", SalesAuditPaymentCategory.Biopago)]
    [InlineData("biopago", SalesAuditPaymentCategory.Biopago)]
    [InlineData("Transferencia / Pago Móvil", SalesAuditPaymentCategory.TransferenciaPagoMovil)]
    [InlineData("Pago Movil", SalesAuditPaymentCategory.TransferenciaPagoMovil)]
    [InlineData("Transferencia bancaria", SalesAuditPaymentCategory.TransferenciaPagoMovil)]
    [InlineData("Efectivo", null)]
    [InlineData("Divisas (USD)", null)]
    [InlineData("Zelle", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Classify_MapsPaymentMethodNamesToReviewGroups(string? methodName, SalesAuditPaymentCategory? expected)
    {
        Assert.Equal(expected, SalesAuditPaymentClassifier.Classify(methodName));
    }
}
