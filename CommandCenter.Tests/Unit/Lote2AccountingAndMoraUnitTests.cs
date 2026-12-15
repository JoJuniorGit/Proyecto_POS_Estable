using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using CommandCenter.Tests.Builders;
using CommandCenter.Tests.TestHelpers;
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
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.DTOs.Profitability;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;
using SalesService = Sales.Module.Services.SalesService;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Pruebas unitarias de regresión para el Lote 2 (Contabilidad, Arqueo Ciego, P&amp;L y Mora).
/// Cubren: bloqueo completo de arqueo ciego en controlador y recibos en disco para cajeros con
/// ID numérico, exclusión de pagos CxC anulados en Cierres/P&amp;L, acotación de ventana en re-lecturas,
/// rentabilidad realizada sin doble conteo de cambios y con anulación de ventas, costo recuperado en
/// merma, mora UTC-4, etiqueta ImputationMode FIFO, y precios manuales en moneda local.
/// </summary>
public sealed class Lote2AccountingAndMoraUnitTests
{
    private const decimal Rate = 50m;
    private const string TimeZoneId = "Lote2/UTC-4";

    private static readonly TimeZoneInfo VenezuelaTz = TimeZoneInfo.CreateCustomTimeZone(
        TimeZoneId,
        TimeSpan.FromHours(-4),
        "Venezuela UTC-4",
        "Venezuela UTC-4");

    private static readonly DateTime WindowFromUtc = new(2026, 11, 2, 4, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime WindowToUtc = new(2026, 11, 3, 4, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime WindowMidUtc = new(2026, 11, 2, 14, 0, 0, DateTimeKind.Utc);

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
            ["NeverRoundDown"] = "False",
            ["CurrencyFormat"] = "Venezuelan"
        };
        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(s => s.GetSettingAsync(It.IsAny<string>()))
            .ReturnsAsync((string k) => store.GetValueOrDefault(k));
        settings.Setup(s => s.GetSettingsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> keys, CancellationToken _) =>
                keys.Distinct().ToDictionary(k => k, k => store.GetValueOrDefault(k)));
        return settings;
    }

    private static ProfitabilityService CreateProfitabilityService(SalesDbContext context)
    {
        var tzProvider = new Mock<ITimeZoneProvider>();
        tzProvider.Setup(t => t.GetTimeZoneInfoAsync(It.IsAny<CancellationToken>())).ReturnsAsync(VenezuelaTz);
        tzProvider.Setup(t => t.GetTimeZoneIdAsync(It.IsAny<CancellationToken>())).ReturnsAsync(TimeZoneId);
        return new ProfitabilityService(context, tzProvider.Object, DualUsdVesProfile().Object);
    }

    private static ProfitabilityFilterDto CreateWindowFilter() => new()
    {
        Preset = ProfitabilityPeriodPreset.Custom,
        FromDate = new DateOnly(2026, 11, 2),
        ToDate = new DateOnly(2026, 11, 2),
        GroupBy = ProfitabilityGroupBy.Day
    };

    private static CashDrawerController CreateCashDrawerController(
        ICashDrawerService cashDrawerService,
        string userId,
        UserRole role)
    {
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(u => u.UserId).Returns(userId);
        currentUser.SetupGet(u => u.UserRole).Returns(role);

        var tz = new Mock<ITimeZoneProvider>();
        tz.Setup(t => t.GetTimeZoneInfoAsync(It.IsAny<CancellationToken>())).ReturnsAsync(VenezuelaTz);
        tz.Setup(t => t.GetTimeZoneIdAsync(It.IsAny<CancellationToken>())).ReturnsAsync(TimeZoneId);

        var inv = new Mock<IInventoryService>();
        inv.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);

        var profile = DualUsdVesProfile().Object;
        var sales = new Mock<ISalesService>();
        var coordinator = new CashAdvanceCoordinator(
            TestDatabaseFactory.CreateSalesDbContext(),
            sales.Object,
            cashDrawerService,
            Mock.Of<ISystemSettingsService>(),
            profile);

        var controller = new CashDrawerController(
            cashDrawerService,
            DefaultSettings().Object,
            inv.Object,
            Mock.Of<IUserService>(),
            currentUser.Object,
            tz.Object,
            coordinator,
            monetaryProfileService: profile);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, userId),
                    new Claim(ClaimTypes.Role, role.ToString())
                }, "TestAuth"))
            }
        };
        return controller;
    }

    [Fact]
    public async Task P1_GetActiveSessionAsync_CashierWithNumericId_HidesClosingUsdAndCurrencySummaries()
    {
        var sessionDto = new CashDrawerSessionResponseDto
        {
            Id = 10,
            OpenedAt = WindowMidUtc,
            Status = CashDrawerStatus.Open,
            OpeningBalanceLocal = 1000m,
            OpeningBalanceUsd = 20m,
            OpeningExchangeRate = Rate,
            ClosingBalanceLocal = 1500m,
            ClosingBalanceUsd = 70m,
            Transactions = new List<CashTransactionResponseDto>
            {
                new()
                {
                    Id = 1,
                    SessionId = 10,
                    TransactionTime = WindowMidUtc,
                    Type = CashTransactionType.Income,
                    Source = CashTransactionSource.SalePayment,
                    AmountUsd = 50m,
                    ExchangeRate = Rate,
                    AmountLocal = 500m,
                    Description = "Venta",
                    IsPhysicalCash = true,
                    PaymentMethodId = 1
                }
            },
            CurrencySummaries = new List<CurrencySessionSummaryDto>
            {
                new()
                {
                    CurrencyCode = "VES",
                    CurrencySymbol = "Bs.S",
                    OpeningBalance = 1000m,
                    TotalPhysicalInflows = 500m,
                    TotalPhysicalOutflows = 0m,
                    ExpectedCashBalance = 1500m,
                    IsLocal = true
                },
                new()
                {
                    CurrencyCode = "USD",
                    CurrencySymbol = "$",
                    OpeningBalance = 20m,
                    TotalPhysicalInflows = 50m,
                    TotalPhysicalOutflows = 0m,
                    ExpectedCashBalance = 70m,
                    IsLocal = false
                }
            }
        };

        var drawerMock = new Mock<ICashDrawerService>();
        drawerMock.Setup(d => d.GetActiveSessionWithTransactionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(sessionDto);

        var cashierController = CreateCashDrawerController(drawerMock.Object, "5", UserRole.Cashier);
        var cashierResult = Assert.IsType<OkObjectResult>((await cashierController.GetActiveSessionAsync(CancellationToken.None)).Result);
        var cashierPayload = Assert.IsType<CashDrawerSessionResponseDto>(cashierResult.Value);

        Assert.Null(cashierPayload.ClosingBalanceLocal);
        Assert.Null(cashierPayload.ClosingBalanceUsd);
        Assert.Null(cashierPayload.CurrencySummaries);
        // Model A (S1): the non-Admin lean payload carries no ledger at all.
        Assert.Null(cashierPayload.Transactions);
        Assert.Equal(0m, cashierPayload.OpeningBalanceLocal);
        Assert.Equal(0m, cashierPayload.OpeningBalanceUsd);

        var adminController = CreateCashDrawerController(drawerMock.Object, "1", UserRole.Admin);
        var adminResult = Assert.IsType<OkObjectResult>((await adminController.GetActiveSessionAsync(CancellationToken.None)).Result);
        var adminPayload = Assert.IsType<CashDrawerSessionResponseDto>(adminResult.Value);

        Assert.Equal(70m, adminPayload.ClosingBalanceUsd);
        Assert.NotNull(adminPayload.CurrencySummaries);
        Assert.Equal(2, adminPayload.CurrencySummaries.Count);
    }

    [Fact]
    public async Task P1_WriteClosedClosureReceiptsAsync_CashierWithUserId5_WritesAuditReceiptWithExpectedAndDiffTotalsAfterClosure()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Users.Add(new User
        {
            Id = 5,
            Username = "operador5",
            PasswordHash = "hash",
            Name = "María Operadora",
            Role = UserRole.Cashier,
            IsActive = true
        });
        await context.SaveChangesAsync();

        var service = new DailyClosureService(
            context,
            DailyClosureTestHelper.CreateMocks().rateProvider.Object,
            new CashDrawerService(context, DualUsdVesProfile().Object),
            DefaultSettings().Object,
            DualUsdVesProfile().Object);

        int closureId = 900051;
        var dirs = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CommandCenterPOS", "Closures"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Registro de cierres"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Registro de cierres")
        }.Where(d => !string.IsNullOrWhiteSpace(d)).ToList();

        static HashSet<string> TryGetFiles(string dir, string pattern)
        {
            if (!Directory.Exists(dir)) return new HashSet<string>();
            try { return Directory.GetFiles(dir, pattern).ToHashSet(); }
            catch (UnauthorizedAccessException) { return new HashSet<string>(); }
            catch (IOException) { return new HashSet<string>(); }
        }

        var createdFiles = new List<string>();
        var beforeByDir = dirs.ToDictionary(d => d, d => TryGetFiles(d, $"*_{closureId}_*.txt"));

        try
        {
            var closure = new DailyClosure
            {
                Id = closureId,
                UserId = "5",
                Observation = "V-55555555",
                ExchangeRate = Rate,
                ClosureDate = WindowMidUtc,
                TotalExpectedBsS = 5000m,
                TotalActualBsS = 4900m,
                TotalDifferenceBsS = -100m,
                Details = new List<ClosureDetail>
                {
                    new()
                    {
                        PaymentMethodId = 1,
                        PaymentMethodName = "Efectivo Bs.S",
                        ExpectedAmountBsS = 5000m,
                        ActualAmountBsS = 4900m,
                        DifferenceBsS = -100m
                    }
                }
            };

            // 1-arg call resolves role from UserId="5" in DB (no "Cajero" substring in UserId).
            await service.WriteClosedClosureReceiptsAsync(ShiftReportMapper.MapClosure(closure));

            string? writtenTxtPath = null;
            foreach (var dir in dirs)
            {
                foreach (var file in TryGetFiles(dir, $"*_{closureId}_*"))
                {
                    if (!beforeByDir[dir].Contains(file))
                    {
                        createdFiles.Add(file);
                        if (file.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                        {
                            writtenTxtPath ??= file;
                        }
                    }
                }
            }

            Assert.False(string.IsNullOrWhiteSpace(writtenTxtPath), "Se esperaba que el servicio escribiera el comprobante TXT.");
            string receiptText = await File.ReadAllTextAsync(writtenTxtPath!);
            Assert.Contains("COMPROBANTE DE CIERRE Y AUDITORÍA DE CAJA", receiptText, StringComparison.Ordinal);
            Assert.Contains("MONTO SISTEMA", receiptText, StringComparison.Ordinal);
            Assert.Contains("TOTAL ESPERADO", receiptText, StringComparison.Ordinal);
            Assert.Contains("DIFERENCIA TOTAL", receiptText, StringComparison.Ordinal);
            Assert.DoesNotContain("COMPROBANTE DE ARQUEO A CIEGAS", receiptText, StringComparison.Ordinal);
        }
        finally
        {
            foreach (var file in createdFiles.Where(File.Exists))
            {
                try { File.Delete(file); } catch { }
            }
        }
    }

    [Fact]
    public async Task P2_DailyClosure_ExcludesVoidedElectronicCreditPaymentInShift_PreservesLaterShiftVoid()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var customer = new Customer
        {
            CedulaOrRif = "V-22222222",
            Name = "Cliente CxC",
            IsActive = true,
            IsCreditEnabled = true,
            CreditLimitUSD = 1000m
        };
        context.Customers.Add(customer);
        await context.SaveChangesAsync();

        var drawer = new CashDrawerService(context, DualUsdVesProfile().Object);
        var openTime = WindowFromUtc.AddHours(1); // 05:00Z
        var closeTime = WindowFromUtc.AddHours(8); // 12:00Z

        var session = await drawer.OpenSessionAsync(0m, Rate, openingBalanceUsd: 0m);
        var trackedSession = await context.CashDrawerSessions.SingleAsync(s => s.Id == session.Id);
        trackedSession.OpenedAt = openTime;
        await context.SaveChangesAsync();

        context.ReceivablePayments.AddRange(
            // Válido en turno actual (Método 2 electrónico: Bs 1000) -> DEBE sumar.
            new ReceivablePayment
            {
                CustomerId = customer.Id,
                PaymentMethodId = 2,
                AmountUSD = 20m,
                AmountBsS = 1000m,
                PaymentRate = Rate,
                ReceivedAtUtc = openTime.AddHours(1),
                IsVoided = false
            },
            // Anulado electrónico DENTRO del turno (CashTransactionId == null) -> DEBE excluirse.
            new ReceivablePayment
            {
                CustomerId = customer.Id,
                PaymentMethodId = 2,
                AmountUSD = 40m,
                AmountBsS = 2000m,
                PaymentRate = Rate,
                ReceivedAtUtc = openTime.AddHours(2),
                IsVoided = true,
                VoidedAtUtc = openTime.AddHours(3),
                CashTransactionId = null
            },
            // Anulado electrónico en TURNO POSTERIOR (VoidedAtUtc >= closeTime) -> NO debe alterar el cierre anterior.
            new ReceivablePayment
            {
                CustomerId = customer.Id,
                PaymentMethodId = 2,
                AmountUSD = 10m,
                AmountBsS = 500m,
                PaymentRate = Rate,
                ReceivedAtUtc = openTime.AddHours(4),
                IsVoided = true,
                VoidedAtUtc = closeTime.AddHours(2),
                CashTransactionId = null
            });
        await context.SaveChangesAsync();

        var rateProvider = DailyClosureTestHelper.CreateMocks().rateProvider;
        var service = new DailyClosureService(
            context,
            rateProvider.Object,
            drawer,
            DefaultSettings().Object,
            DualUsdVesProfile().Object);

        var result = await service.CreateClosureFromCommandAsync(
            new CreateClosureCommand(
                ClosureDateUtc: closeTime,
                UserId: "1",
                Observation: null,
                Declarations: new List<DeclaredPaymentAmount>
                {
                    new(PaymentMethodId: 1, Amount: 0m),
                    new(PaymentMethodId: 2, Amount: 1500m)
                }),
            CancellationToken.None);

        var electronicDetail = result.Details.Single(d => d.PaymentMethodId == 2);
        Assert.Equal(1500m, electronicDetail.SystemAmount);
        Assert.Equal(0m, electronicDetail.Difference);
    }

    [Fact]
    public async Task P2_DailyClosure_GetClosureAsync_BoundsSameDayWindowAtClosureDate()
    {
        var (context, conn) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        await using var _conn = conn;
        await using var _ctx = context;
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var closure1Time = new DateTime(2026, 11, 2, 13, 0, 0, DateTimeKind.Utc);
        var laterShiftTime = new DateTime(2026, 11, 2, 18, 0, 0, DateTimeKind.Utc);

        var customer = new Customer { CedulaOrRif = "V-33333333", Name = "Cliente Turno 2", IsActive = true };
        context.Customers.Add(customer);
        context.CashDrawerSessions.AddRange(
            new CashDrawerSession { Id = 1, OpenedAt = closure1Time.AddHours(-2), ClosedAt = closure1Time, Status = CashDrawerStatus.Closed, OpeningBalanceLocal = 1000m, OpeningExchangeRate = Rate },
            new CashDrawerSession { Id = 2, OpenedAt = closure1Time.AddMinutes(5), Status = CashDrawerStatus.Open, OpeningBalanceLocal = 1000m, OpeningExchangeRate = Rate });
        await context.SaveChangesAsync();

        var closure1 = new DailyClosure
        {
            ClosureDate = closure1Time,
            UserId = "1",
            ExchangeRate = Rate,
            SessionId = null, // Ejercita ruta legacy sin SessionId en PettyCashSummary
            Details = new List<ClosureDetail>
            {
                new() { PaymentMethodId = 1, PaymentMethodName = "Efectivo", ExpectedAmountBsS = 0m, ActualAmountBsS = 0m }
            }
        };
        context.DailyClosures.Add(closure1);

        // Gasto y movimiento CxC del turno 1 (antes de closure1Time)
        context.PettyCashExpenses.AddRange(
            new PettyCashExpense
            {
                VoucherNumber = 1,
                SessionId = 1,
                Category = PettyCashCategory.Varios,
                Currency = PettyCashCurrency.BsS,
                AmountUsd = 2m,
                AmountBsS = 100m,
                HistoricalRate = Rate,
                Concept = "Turno 1",
                Beneficiary = "Prov 1",
                ReferenceNumber = "R1",
                CreatedByUserId = 1,
                CreatedAtUtc = closure1Time.AddHours(-1),
                Status = PettyCashStatus.Active
            },
            // Turno 2 el mismo día (después de closure1Time) -> NO debe contaminar GetClosureAsync(closure1.Id)
            new PettyCashExpense
            {
                VoucherNumber = 2,
                SessionId = 2,
                Category = PettyCashCategory.Varios,
                Currency = PettyCashCurrency.BsS,
                AmountUsd = 10m,
                AmountBsS = 500m,
                HistoricalRate = Rate,
                Concept = "Turno 2",
                Beneficiary = "Prov 2",
                ReferenceNumber = "R2",
                CreatedByUserId = 1,
                CreatedAtUtc = laterShiftTime,
                Status = PettyCashStatus.Active
            });

        var lot = new CustomerCreditLot
        {
            ReceiptNumber = "ANT-SHIFT-2",
            CustomerId = customer.Id,
            Currency = "VES",
            ExchangeRateAtCreation = Rate,
            OriginalAmount = 900m,
            RemainingAmount = 900m,
            CreatedAtUtc = laterShiftTime,
            CreatedByUserId = 1
        };
        context.CustomerCreditLots.Add(lot);
        await context.SaveChangesAsync();

        context.CustomerCreditMovements.Add(new CustomerCreditMovement
        {
            CustomerId = customer.Id,
            LotId = lot.Id,
            UserId = 1,
            Currency = "VES",
            AmountSigned = 900m,
            MovementType = CustomerCreditMovementType.AdvanceDeposit,
            CreatedAtUtc = laterShiftTime
        });
        await context.SaveChangesAsync();

        var service = DailyClosureTestHelper.CreateService(context);
        var loaded = await service.GetClosureAsync(closure1.Id);

        Assert.NotNull(loaded);
        Assert.NotNull(loaded.PettyCashSummary);
        Assert.Equal(1, loaded.PettyCashSummary.ActiveCount);
        Assert.Equal(100m, loaded.PettyCashSummary.TotalBsS);
        Assert.Null(loaded.CustomerCreditSummary);
    }

    [Fact]
    public async Task P2_ProfitabilityService_ExcludesVoidedReceivablePayments_AcrossAllQueries()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.PaymentMethods.Add(new PaymentMethod { Id = 3, Name = "Zelle", IsCash = false, IsActive = true, DisplayOrder = 1, Currency = "USD" });

        var sale = new Sale
        {
            Id = 1,
            InvoiceNumber = 1001,
            Date = WindowMidUtc,
            Status = SaleStatus.Completed,
            SaleType = SaleType.Merchandise,
            TotalUSD = 100m,
            TotalBsS = 5000m,
            AppliedRate = Rate
        };
        sale.Items.Add(new SaleItem
        {
            Id = 1,
            SaleId = 1,
            ProductId = 10,
            ProductName = "Café",
            Quantity = 1m,
            UnitPrice = 100m,
            UnitPriceBsS = 5000m,
            Subtotal = 100m,
            SubtotalBsS = 5000m,
            UnitCostUSD = 60m,
            UnitCostLocal = 3000m
        });
        context.Sales.Add(sale);
        context.Receivables.Add(new Receivable
        {
            Id = 1,
            SaleId = 1,
            CustomerId = 1,
            OriginalUSD = 100m,
            BalanceUSD = 40m,
            OriginalBsS = 5000m,
            HistoricalRate = Rate,
            IssuedAtUtc = WindowMidUtc,
            DueDateUtc = WindowMidUtc.AddDays(5),
            Status = ReceivableStatus.Parcial
        });

        context.ReceivablePayments.AddRange(
            new ReceivablePayment
            {
                Id = 1,
                CustomerId = 1,
                PaymentMethodId = 3,
                AmountUSD = 60m,
                AmountBsS = 3000m,
                PaymentRate = Rate,
                ReceivedAtUtc = WindowMidUtc.AddMinutes(10),
                FeeAmountUsd = 3m,
                FeeAmountLocal = 150m,
                FeeConfigured = true,
                IsVoided = false
            },
            new ReceivablePayment
            {
                Id = 2,
                CustomerId = 1,
                PaymentMethodId = 3,
                AmountUSD = 40m,
                AmountBsS = 2000m,
                PaymentRate = Rate,
                ReceivedAtUtc = WindowMidUtc.AddMinutes(20),
                FeeAmountUsd = 2m,
                FeeAmountLocal = 100m,
                FeeConfigured = true,
                IsVoided = true,
                VoidedAtUtc = WindowMidUtc.AddMinutes(25)
            });

        context.CreditPaymentAllocations.AddRange(
            new CreditPaymentAllocation { Id = 1, ReceivablePaymentId = 1, ReceivableId = 1, AmountUSD = 60m, AmountBsS = 3000m },
            new CreditPaymentAllocation { Id = 2, ReceivablePaymentId = 2, ReceivableId = 1, AmountUSD = 40m, AmountBsS = 2000m });

        await context.SaveChangesAsync();

        var summary = await CreateProfitabilityService(context).GetSummaryAsync(CreateWindowFilter());

        Assert.Equal(60m, summary.Realized.CollectedRevenue);
        Assert.Equal(36m, summary.Realized.RealizedCogs);
        Assert.Equal(3m, summary.Accrued.PaymentMethodFees);
        Assert.Equal(3m, summary.Realized.PaymentMethodFees);

        var method = Assert.Single(summary.Breakdown.PaymentMethods);
        Assert.Equal(60m, method.CollectedAmount);
        Assert.Equal(3m, method.FeeAmount);

        var bucket = Assert.Single(summary.Breakdown.Series);
        Assert.Equal(60m, bucket.RealizedCollectedRevenue);
        Assert.Equal(21m, bucket.RealizedNetProfit); // 60 - 36 - 3
        Assert.Equal(37m, bucket.AccruedNetProfit);  // (100 - 60) - 3
    }

    [Fact]
    public async Task P4_ProfitabilityService_Realized_IncludesExchangeOrderSettlement_AndReversesCancelledSales()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.PaymentMethods.Add(new PaymentMethod { Id = 2, Name = "Efectivo", IsCash = true, IsActive = true, DisplayOrder = 1 });

        // Venta 1 (Cambio, regla Lote 6): total 100 USD, 50 efectivo + 50 crédito de devolución (SalesReturnId != null)
        // Reconoce sus 100 USD de ingreso y 60 USD de CMV (la reversa de la venta devuelta vive en el SalesReturn origen).
        var exchangeSale = new Sale
        {
            Id = 1,
            InvoiceNumber = 2001,
            Date = WindowMidUtc,
            Status = SaleStatus.Completed,
            SaleType = SaleType.Merchandise,
            TotalUSD = 100m,
            TotalBsS = 5000m,
            AppliedRate = Rate
        };
        exchangeSale.Items.Add(new SaleItem
        {
            Id = 1,
            SaleId = 1,
            ProductId = 10,
            ProductName = "P1",
            Quantity = 1m,
            UnitPrice = 100m,
            UnitPriceBsS = 5000m,
            Subtotal = 100m,
            SubtotalBsS = 5000m,
            UnitCostUSD = 60m,
            UnitCostLocal = 3000m
        });

        // Venta 2: pagada y anulada dentro de la ventana -> debe quedar neteada a 0 en Realized y Series
        var cancelledSale = new Sale
        {
            Id = 2,
            InvoiceNumber = 2002,
            Date = WindowMidUtc,
            CancelledAtUtc = WindowMidUtc.AddHours(1),
            Status = SaleStatus.Cancelled,
            SaleType = SaleType.Merchandise,
            TotalUSD = 80m,
            TotalBsS = 4000m,
            AppliedRate = Rate
        };
        cancelledSale.Items.Add(new SaleItem
        {
            Id = 2,
            SaleId = 2,
            ProductId = 20,
            ProductName = "P2",
            Quantity = 1m,
            UnitPrice = 80m,
            UnitPriceBsS = 4000m,
            Subtotal = 80m,
            SubtotalBsS = 4000m,
            UnitCostUSD = 40m,
            UnitCostLocal = 2000m
        });

        context.Sales.AddRange(exchangeSale, cancelledSale);
        context.SalePayments.AddRange(
            new SalePayment { Id = 1, SaleId = 1, PaymentMethodId = 2, CreatedAt = WindowMidUtc, Amount = 50m, AmountBsS = 2500m, ExchangeRate = Rate },
            new SalePayment { Id = 2, SaleId = 1, PaymentMethodId = null, SalesReturnId = 99, CreatedAt = WindowMidUtc, Amount = 50m, AmountBsS = 2500m, ExchangeRate = Rate },
            new SalePayment { Id = 3, SaleId = 2, PaymentMethodId = 2, CreatedAt = WindowMidUtc, Amount = 80m, AmountBsS = 4000m, ExchangeRate = Rate });
        await context.SaveChangesAsync();

        var summary = await CreateProfitabilityService(context).GetSummaryAsync(CreateWindowFilter());

        Assert.Equal(100m, summary.Realized.CollectedRevenue);
        Assert.Equal(60m, summary.Realized.RealizedCogs);
        Assert.Equal(40m, summary.Realized.RealizedGrossProfit);

        var bucket = Assert.Single(summary.Breakdown.Series);
        Assert.Equal(100m, bucket.RealizedCollectedRevenue);
        Assert.Equal(40m, bucket.RealizedNetProfit);
    }

    [Fact]
    public async Task P4_ProfitabilityService_BreakdownProducts_UsesRecoveredCostQuantityForDamagedReturns()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var sale = new Sale
        {
            Id = 1,
            InvoiceNumber = 3001,
            Date = WindowMidUtc,
            Status = SaleStatus.Completed,
            SaleType = SaleType.Merchandise,
            TotalUSD = 100m,
            TotalBsS = 5000m,
            AppliedRate = Rate
        };
        sale.Items.Add(new SaleItem
        {
            Id = 1,
            SaleId = 1,
            ProductId = 10,
            ProductName = "Vidrio Frágil",
            Quantity = 2m,
            UnitPrice = 50m,
            UnitPriceBsS = 2500m,
            Subtotal = 100m,
            SubtotalBsS = 5000m,
            UnitCostUSD = 30m,
            UnitCostLocal = 1500m
        });
        context.Sales.Add(sale);

        // Devolución dañada (merma): 1 unidad devuelta, 0 recuperada para inventario
        var salesReturn = new SalesReturn
        {
            Id = 1,
            ReturnNumber = "DEV-L2-1",
            OriginalOrderId = 1,
            CreatedAtUtc = WindowMidUtc.AddMinutes(30),
            OriginalExchangeRate = Rate,
            TotalReturnedUsd = 50m,
            TotalReturnedBsS = 2500m
        };
        salesReturn.Items.Add(new SalesReturnItem
        {
            Id = 1,
            SalesReturnId = 1,
            OriginalOrderItemId = 1,
            ProductId = 10,
            ProductName = "Vidrio Frágil",
            GoodConditionQty = 0m,
            DamagedMermaQty = 1m,
            CustodyReleasedQty = 0m,
            OriginalUnitPriceUsd = 50m,
            OriginalUnitPriceBsS = 2500m,
            UnitCostAtSale = 30m,
            UnitCostLocalAtSale = 1500m,
            LineTotalUsd = 50m,
            LineTotalBsS = 2500m
        });
        context.SalesReturns.Add(salesReturn);
        await context.SaveChangesAsync();

        var summary = await CreateProfitabilityService(context).GetSummaryAsync(CreateWindowFilter());
        var productBreakdown = Assert.Single(summary.Breakdown.Products);

        Assert.Equal(50m, summary.Accrued.NetSales);
        Assert.Equal(60m, summary.Accrued.Cogs);
        Assert.Equal(-10m, summary.Accrued.GrossProfit);

        Assert.Equal(50m, productBreakdown.Revenue);
        Assert.Equal(60m, productBreakdown.Cogs);
        Assert.Equal(summary.Accrued.GrossProfit, productBreakdown.GrossProfit);
    }

    [Fact]
    public void P5_CreditService_IsOverdueBeyondGrace_UsesVenezuelaDateForLateNightUtc()
    {
        // 22:00 VET del 2026-11-10 == 02:00 UTC del 2026-11-11.
        var dueAt22VetNov10Utc = new DateTime(2026, 11, 11, 2, 0, 0, DateTimeKind.Utc);

        Assert.False(CreditService.IsOverdueBeyondGrace(dueAt22VetNov10Utc, graceDays: 0, new DateOnly(2026, 11, 10)));
        Assert.True(CreditService.IsOverdueBeyondGrace(dueAt22VetNov10Utc, graceDays: 0, new DateOnly(2026, 11, 11)));
    }

    [Fact]
    public async Task P5_CreditService_GetReceivablePaymentTimelineAsync_LabelsMultiInvoicePaymentAsFifo()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Users.Add(new User { Id = 1, Username = "admin", PasswordHash = "x", Name = "Admin", Role = UserRole.Admin, IsActive = true });
        context.PaymentMethods.Add(new PaymentMethod { Id = 3, Name = "Zelle", Currency = "USD", IsActive = true, DisplayOrder = 1 });
        context.Customers.Add(new Customer { Id = 1, CedulaOrRif = "V-111", Name = "Cliente FIFO", IsActive = true });

        context.Sales.AddRange(
            new Sale { Id = 1, InvoiceNumber = 101, CustomerId = 1, Date = WindowMidUtc, TotalUSD = 50m, TotalBsS = 2500m, AppliedRate = Rate, Status = SaleStatus.Completed },
            new Sale { Id = 2, InvoiceNumber = 102, CustomerId = 1, Date = WindowMidUtc, TotalUSD = 50m, TotalBsS = 2500m, AppliedRate = Rate, Status = SaleStatus.Completed });

        context.Receivables.AddRange(
            new Receivable { Id = 1, SaleId = 1, CustomerId = 1, OriginalUSD = 50m, BalanceUSD = 0m, OriginalBsS = 2500m, HistoricalRate = Rate, IssuedAtUtc = WindowMidUtc, DueDateUtc = WindowMidUtc.AddDays(5), Status = ReceivableStatus.Pagada },
            new Receivable { Id = 2, SaleId = 2, CustomerId = 1, OriginalUSD = 50m, BalanceUSD = 20m, OriginalBsS = 2500m, HistoricalRate = Rate, IssuedAtUtc = WindowMidUtc, DueDateUtc = WindowMidUtc.AddDays(5), Status = ReceivableStatus.Parcial });

        // Abono 1 repartido entre dos facturas (FIFO); Abono 2 aplicado solo a Factura 1.
        context.ReceivablePayments.AddRange(
            new ReceivablePayment { Id = 10, CustomerId = 1, PaymentMethodId = 3, AmountUSD = 60m, AmountBsS = 3000m, PaymentRate = Rate, ReceivedAtUtc = WindowMidUtc.AddHours(1), ReceivedByUserId = 1 },
            new ReceivablePayment { Id = 11, CustomerId = 1, PaymentMethodId = 3, AmountUSD = 20m, AmountBsS = 1000m, PaymentRate = Rate, ReceivedAtUtc = WindowMidUtc.AddHours(2), ReceivedByUserId = 1 });

        context.CreditPaymentAllocations.AddRange(
            new CreditPaymentAllocation { Id = 1, ReceivablePaymentId = 10, ReceivableId = 1, AmountUSD = 30m, AmountBsS = 1500m },
            new CreditPaymentAllocation { Id = 2, ReceivablePaymentId = 10, ReceivableId = 2, AmountUSD = 30m, AmountBsS = 1500m },
            new CreditPaymentAllocation { Id = 3, ReceivablePaymentId = 11, ReceivableId = 1, AmountUSD = 20m, AmountBsS = 1000m });
        await context.SaveChangesAsync();

        var service = new CreditService(context);
        var timeline = await service.GetReceivablePaymentTimelineAsync(1);

        Assert.Equal(2, timeline.Payments.Count);
        var fifoPayment = timeline.Payments.Single(p => p.PaymentId == 10);
        var specificPayment = timeline.Payments.Single(p => p.PaymentId == 11);

        Assert.Equal("FIFO", fifoPayment.ImputationMode);
        Assert.Equal("Factura específica", specificPayment.ImputationMode);
    }

    [Fact]
    public async Task P6_SalesService_AddItemAsync_LocalCustomPriceOnly_PreservesCustomPriceAndSplitsCatalogAddition()
    {
        var (context, conn) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        await using var _conn = conn;
        await using var _ctx = context;
        await TestDatabaseFactory.SeedStandardSalesDataAsync(context);

        var inv = new Mock<IInventoryService>();
        inv.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);
        inv.Setup(i => i.GetSaleProductByIdAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SaleProductInfoDto
            {
                Id = 1,
                Name = "Producto Catálogo",
                PriceUSD = 100m,
                PriceRetailUSD = 100m,
                PriceBsS = 5000m,
                IsActive = true
            });
        inv.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SaleProductInfoDto>
            {
                new()
                {
                    Id = 1,
                    Name = "Producto Catálogo",
                    PriceUSD = 100m,
                    PriceRetailUSD = 100m,
                    PriceBsS = 5000m,
                    IsActive = true
                }
            });

        var profile = DualUsdVesProfile().Object;
        var drawer = new CashDrawerService(context, profile);
        var salesService = new SalesService(
            context,
            inv.Object,
            Mock.Of<IDomainEventDispatcher>(),
            drawer,
            DefaultSettings().Object,
            monetaryProfileService: profile);

        var sale = await salesService.StartSaleAsync();

        var afterCustom = await salesService.AddItemAsync(
            sale.Id,
            productId: 1,
            quantity: 1m,
            exchangeRate: Rate,
            customUnitPriceUsd: null,
            customUnitPriceLocal: 250m,
            isPriceOverrideAuthorized: true);

        var customLine = Assert.Single(afterCustom.Items);
        Assert.Equal(5m, customLine.UnitPrice);
        Assert.Equal(250m, customLine.UnitPriceBsS);
        Assert.Equal(5m, afterCustom.TotalUSD);
        Assert.Equal(250m, afterCustom.TotalBsS);

        // Agregar el mismo producto sin override crea línea separada a precio de catálogo ($100)
        var afterCatalog = await salesService.AddItemAsync(
            sale.Id,
            productId: 1,
            quantity: 1m,
            exchangeRate: Rate);

        Assert.Equal(2, afterCatalog.Items.Count);
        Assert.Contains(afterCatalog.Items, i => i.UnitPrice == 5m && i.UnitPriceBsS == 250m);
        Assert.Contains(afterCatalog.Items, i => i.UnitPrice == 100m && i.UnitPriceBsS == 5000m);
        Assert.Equal(105m, afterCatalog.TotalUSD);
    }
}
