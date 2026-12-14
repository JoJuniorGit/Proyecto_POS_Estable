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
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.Entities;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class CashDrawerAndDailyClosureAggregationTests
{
    private const int UsdCashMethodId = 10;
    private const int LocalCashMethodId = 11;
    private const int UsdElectronicMethodId = 12;
    private const int LocalElectronicMethodId = 13;

    private static readonly DateTime QueryUtc = new(2026, 12, 10, 15, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime InsideWindowUtc = new(2026, 12, 10, 14, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime OutsideBeforeUtc = new(2026, 12, 10, 3, 59, 59, DateTimeKind.Utc);
    private static readonly DateTime OutsideAfterUtc = new(2026, 12, 11, 4, 0, 0, DateTimeKind.Utc);

    private sealed class SalesContextHarness : IDisposable
    {
        private readonly SqliteConnection? _connection;

        public SalesDbContext Context { get; }

        public SalesContextHarness(bool useSqlite)
        {
            if (useSqlite)
            {
                (Context, _connection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
            }
            else
            {
                Context = TestDatabaseFactory.CreateSalesDbContext();
            }
        }

        public void Dispose()
        {
            Context.Dispose();
            _connection?.Dispose();
        }
    }

    private static Mock<IMonetaryProfileService> CreateDualProfileMock()
    {
        var mock = new Mock<IMonetaryProfileService>();
        mock.Setup(s => s.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MonetaryProfileDto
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

    private static async Task SeedCustomerAndMethodsAsync(SalesDbContext context)
    {
        if (!await context.Customers.AnyAsync(c => c.Id == 1))
        {
            context.Customers.Add(new Customer
            {
                Id = 1,
                Name = "Consumidor Final",
                CedulaOrRif = "V-00000000",
                IsDefault = true,
                IsActive = true
            });
        }

        context.PaymentMethods.AddRange(
            new PaymentMethod
            {
                Id = UsdCashMethodId,
                Name = "Efectivo USD",
                IsCash = true,
                IsActive = true,
                DisplayOrder = 10,
                Currency = "USD"
            },
            new PaymentMethod
            {
                Id = LocalCashMethodId,
                Name = "Efectivo Bs.S",
                IsCash = true,
                IsActive = true,
                DisplayOrder = 11,
                Currency = "Bs.S"
            },
            new PaymentMethod
            {
                Id = UsdElectronicMethodId,
                Name = "Zelle",
                IsCash = false,
                IsActive = true,
                DisplayOrder = 12,
                Currency = "USD"
            },
            new PaymentMethod
            {
                Id = LocalElectronicMethodId,
                Name = "Pago Móvil",
                IsCash = false,
                IsActive = true,
                DisplayOrder = 13,
                Currency = "Bs.S"
            });

        await context.SaveChangesAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetActiveSessionWithTransactionsAsync_AggregatesCurrencySummariesWithParityAcrossInMemoryAndSqlite(bool useSqlite)
    {
        using var harness = new SalesContextHarness(useSqlite);
        var context = harness.Context;

        var session = new CashDrawerSession
        {
            OpenedAt = InsideWindowUtc.AddHours(-2),
            Status = CashDrawerStatus.Open,
            OpeningBalanceLocal = 1000m,
            OpeningBalanceUsd = 20m,
            OpeningExchangeRate = 50m,
            Transactions = new List<CashTransaction>
            {
                new()
                {
                    TransactionTime = InsideWindowUtc.AddMinutes(1),
                    Type = CashTransactionType.Income,
                    Source = CashTransactionSource.Opening,
                    CurrencyCode = "VES",
                    AmountLocal = 1000m,
                    AmountUsd = 20m,
                    ExchangeRate = 50m,
                    IsPhysicalCash = true,
                    Description = "Apertura"
                },
                new()
                {
                    TransactionTime = InsideWindowUtc.AddMinutes(2),
                    Type = CashTransactionType.Income,
                    Source = CashTransactionSource.SalePayment,
                    CurrencyCode = "VES",
                    AmountLocal = 300m,
                    AmountUsd = 6m,
                    ExchangeRate = 50m,
                    IsPhysicalCash = true,
                    Description = "Venta Bs.S 1"
                },
                new()
                {
                    TransactionTime = InsideWindowUtc.AddMinutes(3),
                    Type = CashTransactionType.Income,
                    Source = CashTransactionSource.SalePayment,
                    CurrencyCode = "VES",
                    AmountLocal = 200m,
                    AmountUsd = 4m,
                    ExchangeRate = 50m,
                    IsPhysicalCash = true,
                    Description = "Venta Bs.S 2"
                },
                new()
                {
                    TransactionTime = InsideWindowUtc.AddMinutes(4),
                    Type = CashTransactionType.Income,
                    Source = CashTransactionSource.SalePayment,
                    CurrencyCode = "USD",
                    AmountLocal = 500m,
                    AmountUsd = 10m,
                    ExchangeRate = 50m,
                    IsPhysicalCash = true,
                    Description = "Venta USD directa"
                },
                new()
                {
                    TransactionTime = InsideWindowUtc.AddMinutes(5),
                    Type = CashTransactionType.Income,
                    Source = CashTransactionSource.SalePayment,
                    CurrencyCode = "USD",
                    AmountLocal = 250m,
                    AmountUsd = 0m,
                    ExchangeRate = 50m,
                    IsPhysicalCash = true,
                    Description = "Venta USD fallback tasa"
                },
                new()
                {
                    TransactionTime = InsideWindowUtc.AddMinutes(6),
                    Type = CashTransactionType.Income,
                    Source = CashTransactionSource.CashIn,
                    CurrencyCode = "USD",
                    AmountLocal = 100m,
                    AmountUsd = 0m,
                    ExchangeRate = 0m,
                    IsPhysicalCash = true,
                    Description = "Sin tasa ni USD"
                },
                new()
                {
                    TransactionTime = InsideWindowUtc.AddMinutes(7),
                    Type = CashTransactionType.Expense,
                    Source = CashTransactionSource.CashOut,
                    CurrencyCode = "VES",
                    AmountLocal = 50m,
                    AmountUsd = 1m,
                    ExchangeRate = 50m,
                    IsPhysicalCash = true,
                    Description = "Retiro Bs.S"
                },
                new()
                {
                    TransactionTime = InsideWindowUtc.AddMinutes(8),
                    Type = CashTransactionType.Expense,
                    Source = CashTransactionSource.PettyCashExpense,
                    CurrencyCode = "VES",
                    AmountLocal = 80m,
                    AmountUsd = 1.6m,
                    ExchangeRate = 50m,
                    IsPhysicalCash = true,
                    Description = "Caja chica"
                },
                new()
                {
                    TransactionTime = InsideWindowUtc.AddMinutes(9),
                    Type = CashTransactionType.Income,
                    Source = CashTransactionSource.PettyCashReversal,
                    CurrencyCode = "VES",
                    AmountLocal = 30m,
                    AmountUsd = 0.6m,
                    ExchangeRate = 50m,
                    IsPhysicalCash = true,
                    Description = "Reversa caja chica"
                },
                new()
                {
                    TransactionTime = InsideWindowUtc.AddMinutes(10),
                    Type = CashTransactionType.Expense,
                    Source = CashTransactionSource.CashOut,
                    CurrencyCode = "USD",
                    AmountLocal = 150m,
                    AmountUsd = 3m,
                    ExchangeRate = 50m,
                    IsPhysicalCash = true,
                    Description = "Retiro USD"
                },
                new()
                {
                    TransactionTime = InsideWindowUtc.AddMinutes(11),
                    Type = CashTransactionType.Expense,
                    Source = CashTransactionSource.Closing,
                    CurrencyCode = "VES",
                    AmountLocal = 999m,
                    AmountUsd = 19.98m,
                    ExchangeRate = 50m,
                    IsPhysicalCash = true,
                    Description = "Cierre excluido"
                },
                new()
                {
                    TransactionTime = InsideWindowUtc.AddMinutes(12),
                    Type = CashTransactionType.Income,
                    Source = CashTransactionSource.SalePayment,
                    CurrencyCode = "VES",
                    AmountLocal = 777m,
                    AmountUsd = 15.54m,
                    ExchangeRate = 50m,
                    IsPhysicalCash = false,
                    Description = "No fisico excluido"
                }
            }
        };

        context.CashDrawerSessions.Add(session);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var service = new CashDrawerService(context, CreateDualProfileMock().Object);
        var active = await service.GetActiveSessionWithTransactionsAsync(CancellationToken.None);

        Assert.NotNull(active);
        Assert.NotNull(active!.CurrencySummaries);
        Assert.Equal(2, active.CurrencySummaries!.Count);

        var localSummary = Assert.Single(active.CurrencySummaries, s => s.IsLocal);
        Assert.Equal("VES", localSummary.CurrencyCode);
        Assert.Equal(1000m, localSummary.OpeningBalance);
        Assert.Equal(500m, localSummary.TotalPhysicalInflows);
        Assert.Equal(100m, localSummary.TotalPhysicalOutflows);
        Assert.Equal(1400m, localSummary.ExpectedCashBalance);

        var usdSummary = Assert.Single(active.CurrencySummaries, s => !s.IsLocal);
        Assert.Equal("USD", usdSummary.CurrencyCode);
        Assert.Equal(20m, usdSummary.OpeningBalance);
        Assert.Equal(15m, usdSummary.TotalPhysicalInflows);
        Assert.Equal(3m, usdSummary.TotalPhysicalOutflows);
        Assert.Equal(32m, usdSummary.ExpectedCashBalance);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetExpectedTotalsByPaymentMethodAsync_AggregatesSaleAndCreditPaymentsWithParityAcrossInMemoryAndSqlite(bool useSqlite)
    {
        using var harness = new SalesContextHarness(useSqlite);
        var context = harness.Context;
        await SeedCustomerAndMethodsAsync(context);

        var saleInWindow = new Sale
        {
            Id = 100,
            CustomerId = 1,
            Status = SaleStatus.Completed,
            Date = InsideWindowUtc,
            TotalUSD = 100m,
            TotalBsS = 5000m,
            AppliedRate = 50m
        };
        var saleOutOfWindow = new Sale
        {
            Id = 101,
            CustomerId = 1,
            Status = SaleStatus.Completed,
            Date = OutsideBeforeUtc,
            TotalUSD = 20m,
            TotalBsS = 1000m,
            AppliedRate = 50m
        };
        context.Sales.AddRange(saleInWindow, saleOutOfWindow);

        var drawerSession = new CashDrawerSession
        {
            OpenedAt = OutsideBeforeUtc,
            Status = CashDrawerStatus.Closed,
            OpeningBalanceLocal = 0m,
            OpeningExchangeRate = 50m
        };
        context.CashDrawerSessions.Add(drawerSession);
        await context.SaveChangesAsync();

        var cashTx = new CashTransaction
        {
            SessionId = drawerSession.Id,
            TransactionTime = InsideWindowUtc,
            Type = CashTransactionType.Income,
            Source = CashTransactionSource.CreditPayment,
            AmountLocal = 250m,
            AmountUsd = 5m,
            ExchangeRate = 50m,
            IsPhysicalCash = true,
            PaymentMethodId = UsdCashMethodId,
            Description = "Abono efectivo USD"
        };
        context.CashTransactions.Add(cashTx);
        await context.SaveChangesAsync();

        context.SalePayments.AddRange(
            new SalePayment
            {
                SaleId = saleInWindow.Id,
                PaymentMethodId = UsdCashMethodId,
                Amount = 10m,
                AmountBsS = 500m,
                ExchangeRate = 50m,
                CreatedAt = InsideWindowUtc
            },
            new SalePayment
            {
                SaleId = saleInWindow.Id,
                PaymentMethodId = UsdCashMethodId,
                Amount = 15m,
                AmountBsS = 750m,
                ExchangeRate = 50m,
                CreatedAt = new DateTime(1899, 12, 31, 0, 0, 0, DateTimeKind.Utc)
            },
            new SalePayment
            {
                SaleId = saleInWindow.Id,
                PaymentMethodId = LocalElectronicMethodId,
                Amount = 0m,
                AmountBsS = 400m,
                ExchangeRate = 50m,
                CreatedAt = InsideWindowUtc
            },
            new SalePayment
            {
                SaleId = saleInWindow.Id,
                PaymentMethodId = LocalElectronicMethodId,
                Amount = 0m,
                AmountBsS = 600m,
                ExchangeRate = 50m,
                CreatedAt = InsideWindowUtc
            },
            new SalePayment
            {
                SaleId = saleOutOfWindow.Id,
                PaymentMethodId = UsdCashMethodId,
                Amount = 99m,
                AmountBsS = 4950m,
                ExchangeRate = 50m,
                CreatedAt = OutsideBeforeUtc
            },
            new SalePayment
            {
                SaleId = saleInWindow.Id,
                PaymentMethodId = UsdCashMethodId,
                Amount = 88m,
                AmountBsS = 4400m,
                ExchangeRate = 50m,
                CreatedAt = OutsideAfterUtc
            });

        context.ReceivablePayments.AddRange(
            new ReceivablePayment
            {
                CustomerId = 1,
                PaymentMethodId = UsdElectronicMethodId,
                AmountUSD = 20m,
                AmountBsS = 1000m,
                PaymentRate = 50m,
                ReceivedAtUtc = InsideWindowUtc,
                IsVoided = false
            },
            new ReceivablePayment
            {
                CustomerId = 1,
                PaymentMethodId = UsdElectronicMethodId,
                AmountUSD = 30m,
                AmountBsS = 1500m,
                PaymentRate = 50m,
                ReceivedAtUtc = InsideWindowUtc,
                IsVoided = true,
                VoidedAtUtc = OutsideAfterUtc.AddHours(1)
            },
            new ReceivablePayment
            {
                CustomerId = 1,
                PaymentMethodId = UsdElectronicMethodId,
                AmountUSD = 77m,
                AmountBsS = 3850m,
                PaymentRate = 50m,
                ReceivedAtUtc = InsideWindowUtc,
                IsVoided = true,
                VoidedAtUtc = InsideWindowUtc.AddHours(1)
            },
            new ReceivablePayment
            {
                CustomerId = 1,
                PaymentMethodId = UsdCashMethodId,
                AmountUSD = 5m,
                AmountBsS = 250m,
                PaymentRate = 50m,
                ReceivedAtUtc = InsideWindowUtc,
                IsVoided = true,
                CashTransactionId = cashTx.Id,
                VoidedAtUtc = InsideWindowUtc.AddHours(1)
            },
            new ReceivablePayment
            {
                CustomerId = 1,
                PaymentMethodId = LocalCashMethodId,
                AmountUSD = 0m,
                AmountBsS = 350m,
                PaymentRate = 50m,
                ReceivedAtUtc = InsideWindowUtc,
                IsVoided = false
            });

        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var service = DailyClosureTestHelper.CreateService(context);
        var totals = await service.GetExpectedTotalsByPaymentMethodAsync(QueryUtc, CancellationToken.None);

        var usdCash = Assert.Single(totals, t => t.PaymentMethodId == UsdCashMethodId);
        Assert.Equal(1500m, usdCash.ExpectedAmountBsS);
        Assert.Equal(30m, usdCash.ExpectedAmountUsd);

        var usdElectronic = Assert.Single(totals, t => t.PaymentMethodId == UsdElectronicMethodId);
        Assert.Equal(2500m, usdElectronic.ExpectedAmountBsS);
        Assert.Equal(50m, usdElectronic.ExpectedAmountUsd);

        var localElectronic = Assert.Single(totals, t => t.PaymentMethodId == LocalElectronicMethodId);
        Assert.Equal(1000m, localElectronic.ExpectedAmountBsS);
        Assert.Null(localElectronic.ExpectedAmountUsd);

        var localCash = Assert.Single(totals, t => t.PaymentMethodId == LocalCashMethodId);
        Assert.Equal(350m, localCash.ExpectedAmountBsS);
        Assert.Null(localCash.ExpectedAmountUsd);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetExpectedTotalsByPaymentMethodAsync_MixedSalePaymentRowsWithMissingNativeUsd_NullsExpectedAmountUsd(bool useSqlite)
    {
        using var harness = new SalesContextHarness(useSqlite);
        var context = harness.Context;
        await SeedCustomerAndMethodsAsync(context);

        var sale = new Sale
        {
            Id = 200,
            CustomerId = 1,
            Status = SaleStatus.Completed,
            Date = InsideWindowUtc,
            TotalUSD = 100m,
            TotalBsS = 5000m,
            AppliedRate = 50m
        };
        context.Sales.Add(sale);

        context.SalePayments.AddRange(
            // Mixed rows on the same USD method: grouped SUM(Amount) is 50m (!= 0),
            // yet the missing-native-USD row must force ExpectedAmountUsd to null.
            new SalePayment
            {
                SaleId = sale.Id,
                PaymentMethodId = UsdCashMethodId,
                Amount = 0m,
                AmountBsS = 100m,
                ExchangeRate = 50m,
                CreatedAt = InsideWindowUtc
            },
            new SalePayment
            {
                SaleId = sale.Id,
                PaymentMethodId = UsdCashMethodId,
                Amount = 50m,
                AmountBsS = 50m,
                ExchangeRate = 50m,
                CreatedAt = InsideWindowUtc
            },
            // Clean USD method without missing-native-USD rows keeps its summed native USD total.
            new SalePayment
            {
                SaleId = sale.Id,
                PaymentMethodId = UsdElectronicMethodId,
                Amount = 10m,
                AmountBsS = 500m,
                ExchangeRate = 50m,
                CreatedAt = InsideWindowUtc
            },
            new SalePayment
            {
                SaleId = sale.Id,
                PaymentMethodId = UsdElectronicMethodId,
                Amount = 20m,
                AmountBsS = 1000m,
                ExchangeRate = 50m,
                CreatedAt = InsideWindowUtc
            });

        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var service = DailyClosureTestHelper.CreateService(context);
        var totals = await service.GetExpectedTotalsByPaymentMethodAsync(QueryUtc, CancellationToken.None);

        var mixedMethod = Assert.Single(totals, t => t.PaymentMethodId == UsdCashMethodId);
        Assert.Equal(150m, mixedMethod.ExpectedAmountBsS);
        Assert.Null(mixedMethod.ExpectedAmountUsd);

        var cleanMethod = Assert.Single(totals, t => t.PaymentMethodId == UsdElectronicMethodId);
        Assert.Equal(1500m, cleanMethod.ExpectedAmountBsS);
        Assert.Equal(30m, cleanMethod.ExpectedAmountUsd);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetExpectedTotalsByPaymentMethodAsync_MixedReceivablePaymentRowsWithMissingNativeUsd_NullsExpectedAmountUsd(bool useSqlite)
    {
        using var harness = new SalesContextHarness(useSqlite);
        var context = harness.Context;
        await SeedCustomerAndMethodsAsync(context);

        context.ReceivablePayments.AddRange(
            // Mixed rows on the same USD method: grouped SUM(AmountUSD) is 50m (!= 0),
            // yet the missing-native-USD row must force ExpectedAmountUsd to null.
            new ReceivablePayment
            {
                CustomerId = 1,
                PaymentMethodId = UsdElectronicMethodId,
                AmountUSD = 0m,
                AmountBsS = 100m,
                PaymentRate = 50m,
                ReceivedAtUtc = InsideWindowUtc,
                IsVoided = false
            },
            new ReceivablePayment
            {
                CustomerId = 1,
                PaymentMethodId = UsdElectronicMethodId,
                AmountUSD = 50m,
                AmountBsS = 50m,
                PaymentRate = 50m,
                ReceivedAtUtc = InsideWindowUtc,
                IsVoided = false
            },
            // Clean USD method keeps its summed native USD total.
            new ReceivablePayment
            {
                CustomerId = 1,
                PaymentMethodId = UsdCashMethodId,
                AmountUSD = 25m,
                AmountBsS = 1250m,
                PaymentRate = 50m,
                ReceivedAtUtc = InsideWindowUtc,
                IsVoided = false
            },
            new ReceivablePayment
            {
                CustomerId = 1,
                PaymentMethodId = UsdCashMethodId,
                AmountUSD = 15m,
                AmountBsS = 750m,
                PaymentRate = 50m,
                ReceivedAtUtc = InsideWindowUtc,
                IsVoided = false
            });

        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var service = DailyClosureTestHelper.CreateService(context);
        var totals = await service.GetExpectedTotalsByPaymentMethodAsync(QueryUtc, CancellationToken.None);

        var mixedMethod = Assert.Single(totals, t => t.PaymentMethodId == UsdElectronicMethodId);
        Assert.Equal(150m, mixedMethod.ExpectedAmountBsS);
        Assert.Null(mixedMethod.ExpectedAmountUsd);

        var cleanMethod = Assert.Single(totals, t => t.PaymentMethodId == UsdCashMethodId);
        Assert.Equal(2000m, cleanMethod.ExpectedAmountBsS);
        Assert.Equal(40m, cleanMethod.ExpectedAmountUsd);
    }
}
