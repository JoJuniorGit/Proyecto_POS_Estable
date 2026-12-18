using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// S5 (3.2b/3.2c): WPF Daily Closure uses native currency per row (USD rows display/accept USD,
/// equalize copies native expected and clamps negatives), totals stay in Bs.S, and the dedicated
/// Devoluciones / Reembolsos card is populated from preview, normal POST response and by-date.
/// </summary>
[Collection(CurrencyDisplayStateCollection.Name)]
public class PilotFixWpfDailyClosureNativeCurrencyTests
{
    private const decimal ExchangeRate = 50m;

    private static IDialogService CreateDialog() => new Mock<IDialogService>().Object;

    private static ExpectedTotalDto UsdRow(decimal expectedBsS = 50m, decimal? expectedUsd = 1m) => new()
    {
        PaymentMethodId = 1,
        PaymentMethodName = "Efectivo USD",
        ExpectedAmountBsS = expectedBsS,
        ExpectedAmountUsd = expectedUsd,
        PaymentMethodCurrency = "USD"
    };

    private static ExpectedTotalDto PagoMovilRow(decimal expectedBsS = 100m) => new()
    {
        PaymentMethodId = 2,
        PaymentMethodName = "Pago Móvil",
        ExpectedAmountBsS = expectedBsS,
        PaymentMethodCurrency = "VES"
    };

    private static DailyClosurePreviewClientDto BuildPreview(
        decimal exchangeRate,
        IEnumerable<ExpectedTotalDto>? totals = null,
        IEnumerable<ElectronicRefundClientDto>? electronicRefunds = null,
        DailyClosureRefundsSummaryClientDto? refundsSummary = null,
        IEnumerable<DailyClosureRefundByMethodClientDto>? refundsByMethod = null,
        IEnumerable<DailyClosureRefundItemClientDto>? refundItems = null) => new()
    {
        DateUtc = DateTime.UtcNow,
        ExchangeRate = exchangeRate,
        ExpectedTotals = totals?.ToList() ?? new List<ExpectedTotalDto>(),
        ElectronicRefunds = electronicRefunds?.ToList() ?? new List<ElectronicRefundClientDto>(),
        RefundsSummary = refundsSummary,
        RefundsByMethod = refundsByMethod?.ToList() ?? new List<DailyClosureRefundByMethodClientDto>(),
        RefundItems = refundItems?.ToList() ?? new List<DailyClosureRefundItemClientDto>()
    };

    private static DailyClosureRefundsSummaryClientDto BuildSummary()
    {
        var byMethod = new List<DailyClosureRefundByMethodClientDto>
        {
            new()
            {
                PaymentMethodId = 2,
                PaymentMethodName = "Pago Móvil",
                CurrencyCode = "Bs.S",
                IsElectronic = true,
                IsPhysicalCash = false,
                Count = 1,
                TotalBsS = 939.92m,
                TotalUsd = 0m
            },
            new()
            {
                PaymentMethodId = 3,
                PaymentMethodName = "Efectivo Bs.S",
                CurrencyCode = "Bs.S",
                IsElectronic = false,
                IsPhysicalCash = true,
                Count = 1,
                TotalBsS = 100m,
                TotalUsd = 0m
            }
        };
        var items = new List<DailyClosureRefundItemClientDto>
        {
            new()
            {
                ReturnId = 1,
                ReturnNumber = "DEV-00002",
                SaleId = 10,
                InvoiceNumber = 123,
                CreatedAtUtc = new DateTime(2026, 12, 17, 14, 30, 0, DateTimeKind.Utc),
                PaymentMethodId = 2,
                PaymentMethodName = "Pago Móvil",
                CurrencyCode = "Bs.S",
                IsPhysicalCash = false,
                ReferenceNumber = "654321",
                AmountBsS = 939.92m,
                AmountUsd = 0m,
                CashierName = "Cajero Uno",
                AuthorizedByUserName = "Supervisor Dos"
            },
            new()
            {
                ReturnId = 2,
                ReturnNumber = "DEV-00003",
                SaleId = 11,
                InvoiceNumber = 124,
                CreatedAtUtc = new DateTime(2026, 12, 17, 15, 0, 0, DateTimeKind.Utc),
                PaymentMethodId = 3,
                PaymentMethodName = "Efectivo Bs.S",
                CurrencyCode = "Bs.S",
                IsPhysicalCash = true,
                ReferenceNumber = null,
                AmountBsS = 100m,
                AmountUsd = 0m,
                CashierName = "Cajero Uno",
                AuthorizedByUserName = "Supervisor Dos"
            }
        };

        return new DailyClosureRefundsSummaryClientDto
        {
            TotalRefundsBsS = 1039.92m,
            TotalRefundsUsd = 0m,
            PhysicalRefundsBsS = 100m,
            PhysicalRefundsUsd = 0m,
            ElectronicRefundsBsS = 939.92m,
            ElectronicRefundsUsd = 0m,
            ByMethod = byMethod,
            Items = items
        };
    }

    private static ElectronicRefundClientDto BuildElectronicRefund() => new()
    {
        ReturnNumber = "DEV-00002",
        InvoiceNumber = 123,
        CreatedAtUtc = new DateTime(2026, 12, 17, 14, 30, 0, DateTimeKind.Utc),
        PaymentMethodName = "Pago Móvil",
        ReferenceNumber = "654321",
        Amount = 939.92m,
        AmountBsS = 939.92m,
        AmountUsd = 0m,
        CurrencyCode = "Bs.S",
        CashierName = "Cajero Uno",
        AuthorizedByUserName = "Supervisor Dos"
    };

    [Fact]
    public async Task EqualizeAll_UsdRow_CopiesNativeUsdExpected_NeverBsSEquivalent_AndTotalsConvertToBsS()
    {
        var service = new Mock<IDailyClosureClientService>();
        service
            .Setup(s => s.GetPreviewAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildPreview(ExchangeRate, new[] { UsdRow(), PagoMovilRow() }));

        using var vm = new DailyClosureViewModel(service.Object, CreateDialog());
        await vm.LoadExpectedTotalsAsync();

        Assert.Equal(2, vm.DetailRows.Count);
        Assert.Equal(150m, vm.TotalExpectedBsS);

        var usdRow = vm.DetailRows.Single(r => r.PaymentMethodId == 1);
        Assert.True(usdRow.IsUsd);
        Assert.Equal(1m, usdRow.ExpectedAmountNative);
        Assert.Equal("$", usdRow.RowCurrencySymbol);
        Assert.Contains("$", usdRow.ExpectedAmountDisplay);
        Assert.Contains("1,00", usdRow.ExpectedAmountDisplay);
        Assert.DoesNotContain("939,92", usdRow.ExpectedAmountDisplay);

        vm.EqualizeAllCommand.Execute(null);

        Assert.Equal(1m, usdRow.ActualAmountBsS);
        Assert.Equal(50m, usdRow.ActualAmountBsSEquivalent);
        Assert.Equal(0m, usdRow.DifferenceBsS);
        Assert.Equal("✓ Cuadrado", usdRow.DifferenceStatusText);

        var bsRow = vm.DetailRows.Single(r => r.PaymentMethodId == 2);
        Assert.Equal(100m, bsRow.ActualAmountBsS);

        Assert.Equal(150m, vm.TotalExpectedBsS);
        Assert.Equal(150m, vm.TotalActualBsS);
        Assert.Equal(0m, vm.TotalDifferenceBsS);
    }

    [Fact]
    public async Task EqualizeAll_UsdRow_AfterIntradayRateRise_ShowsZeroVarianceAtClosingRate()
    {
        const decimal closingRate = 940.78m;
        var service = new Mock<IDailyClosureClientService>();
        service
            .Setup(s => s.GetPreviewAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildPreview(
                closingRate,
                new[] { UsdRow(expectedBsS: 2819.76m, expectedUsd: 3m) }));

        using var vm = new DailyClosureViewModel(service.Object, CreateDialog());
        await vm.LoadExpectedTotalsAsync();

        var usdRow = vm.DetailRows.Single();
        Assert.Equal(2822.34m, usdRow.ExpectedAmountBsSEquivalent);
        Assert.Equal(2822.34m, vm.TotalExpectedBsS);

        vm.EqualizeAllCommand.Execute(null);

        Assert.Equal(3m, usdRow.ActualAmountBsS);
        Assert.Equal(2822.34m, usdRow.ActualAmountBsSEquivalent);
        Assert.Equal(0m, usdRow.DifferenceUsd);
        Assert.Equal(0m, usdRow.DifferenceBsS);
        Assert.Equal("0,00", usdRow.DifferenceDisplay);
        Assert.Equal("✓ Cuadrado", usdRow.DifferenceStatusText);
        Assert.NotEqual("Sobrante", usdRow.DifferenceStatusText);
        Assert.Equal(0m, vm.TotalDifferenceBsS);
        Assert.Equal(vm.TotalExpectedBsS, vm.TotalActualBsS);
    }

    [Fact]
    public async Task EqualizeRow_UsdRow_CopiesNativeUsdExpected()
    {
        var service = new Mock<IDailyClosureClientService>();
        service
            .Setup(s => s.GetPreviewAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildPreview(ExchangeRate, new[] { UsdRow() }));

        using var vm = new DailyClosureViewModel(service.Object, CreateDialog());
        await vm.LoadExpectedTotalsAsync();

        var usdRow = vm.DetailRows.Single();
        vm.EqualizeRowCommand.Execute(usdRow);

        Assert.Equal(1m, usdRow.ActualAmountBsS);
        Assert.Equal(50m, usdRow.ActualAmountBsSEquivalent);
        Assert.Equal(0m, vm.TotalDifferenceBsS);
    }

    [Fact]
    public async Task EqualizeAll_WhenLegacyElectronicExpectedIsNegative_ClampsDeclaredToZero()
    {
        var service = new Mock<IDailyClosureClientService>();
        service
            .Setup(s => s.GetPreviewAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildPreview(ExchangeRate, new[] { PagoMovilRow(expectedBsS: -500m) }));

        using var vm = new DailyClosureViewModel(service.Object, CreateDialog());
        await vm.LoadExpectedTotalsAsync();

        var row = vm.DetailRows.Single();
        Assert.Equal(-500m, row.ExpectedAmountBsS);

        vm.EqualizeAllCommand.Execute(null);

        Assert.Equal(0m, row.ActualAmountBsS);
        Assert.All(vm.DetailRows, detail => Assert.True(detail.ActualAmountBsS >= 0m));
        Assert.Equal(0m, vm.TotalActualBsS);
        Assert.Equal(500m, vm.TotalDifferenceBsS);
    }

    [Fact]
    public void ActualAmount_WhenNegativeDeclared_IsClampedToZero()
    {
        var row = new ClosureDetailRow(1, "Efectivo USD", 50m, () => { }, "USD", 1m, ExchangeRate);

        row.ActualAmountBsS = -5m;

        Assert.Equal(0m, row.ActualAmountBsS);
    }

    [Fact]
    public async Task ConfirmClosure_SendsNativeUsdDeclaration_AndBsSDeclaration_ForEqualizedRows()
    {
        var service = new Mock<IDailyClosureClientService>();
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>())).Returns(true);
        CreateClosureRequest? captured = null;
        service
            .Setup(s => s.GetPreviewAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildPreview(ExchangeRate, new[] { UsdRow(), PagoMovilRow() }));
        service
            .Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
            .Callback<CreateClosureRequest, string?>((request, _) => captured = request)
            .ReturnsAsync(new DailyClosureDto
            {
                ClosureId = 15,
                ExchangeRate = ExchangeRate,
                TotalExpectedBsS = 150m,
                TotalActualBsS = 150m,
                TotalDifferenceBsS = 0m
            });

        using var vm = new DailyClosureViewModel(service.Object, dialog.Object);
        await vm.LoadExpectedTotalsAsync();

        var usdRow = vm.DetailRows.Single(r => r.PaymentMethodId == 1);
        vm.EqualizeAllCommand.Execute(null);
        Assert.Equal(1m, usdRow.ActualAmountBsS);
        Assert.Equal(1m, vm.DerivedPhysicalUsdTotal);
        Assert.False(vm.ShowDerivedPhysicalUsdTotal);

        Assert.Equal(150m, vm.TotalExpectedBsS);
        Assert.Equal(150m, vm.TotalActualBsS);
        Assert.Equal(0m, vm.TotalDifferenceBsS);
        Assert.True(vm.ConfirmClosureCommand.CanExecute(null));

        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        var request = captured!;
        var usdDetail = request.Details.Single(d => d.PaymentMethodId == 1);
        Assert.Equal(1.00m, usdDetail.ActualAmountBsS);
        Assert.Equal(50m, usdDetail.ExpectedAmountBsS);
        var bsDetail = request.Details.Single(d => d.PaymentMethodId == 2);
        Assert.Equal(100m, bsDetail.ActualAmountBsS);
        Assert.Equal(1m, request.ActualClosingBalanceUsd);
        Assert.NotNull(vm.LastCreatedClosure);
        Assert.Equal(15, vm.LastCreatedClosure!.ClosureId);
    }

    [Fact]
    public async Task LoadExpectedTotals_FromPreview_PopulatesSeparatedRefundsSection()
    {
        var service = new Mock<IDailyClosureClientService>();
        service
            .Setup(s => s.GetPreviewAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildPreview(
                ExchangeRate,
                new[] { PagoMovilRow() },
                refundsSummary: BuildSummary()));

        using var vm = new DailyClosureViewModel(service.Object, CreateDialog());
        await vm.LoadExpectedTotalsAsync();

        Assert.True(vm.HasElectronicRefunds);
        Assert.Equal(1039.92m, vm.TotalRefundsBsS);
        Assert.Equal(0m, vm.TotalRefundsUsd);
        Assert.Equal(100m, vm.PhysicalRefundsBsS);
        Assert.Equal(939.92m, vm.ElectronicRefundsBsS);
        Assert.Equal(0m, vm.PhysicalRefundsUsd);
        Assert.Equal(0m, vm.ElectronicRefundsUsd);

        var pagoMovilGroup = vm.RefundMethodGroups.Single(g => g.PaymentMethodName == "Pago Móvil");
        Assert.Equal(939.92m, pagoMovilGroup.TotalBsS);
        Assert.True(pagoMovilGroup.IsElectronic);
        Assert.False(pagoMovilGroup.IsPhysicalCash);
        Assert.Equal("Electrónico", pagoMovilGroup.ClassDisplay);
        Assert.Contains("939,92", pagoMovilGroup.AmountDisplay);

        var physicalGroup = vm.RefundMethodGroups.Single(g => g.PaymentMethodName == "Efectivo Bs.S");
        Assert.Equal(100m, physicalGroup.TotalBsS);
        Assert.True(physicalGroup.IsPhysicalCash);
        Assert.Equal("Efectivo físico", physicalGroup.ClassDisplay);

        Assert.Equal(2, vm.RefundItems.Count);
        var electronicItem = vm.RefundItems.Single(i => i.ReturnNumber == "DEV-00002");
        Assert.Equal("Pago Móvil", electronicItem.PaymentMethodName);
        Assert.Equal("654321", electronicItem.ReferenceDisplay);
        Assert.Equal("Electrónico", electronicItem.ClassTag);
        Assert.Contains("939,92", electronicItem.AmountDisplay);
        Assert.Equal("Cajero Uno", electronicItem.CashierName);
        Assert.Equal("Supervisor Dos", electronicItem.AuthorizerDisplay);
        var physicalItem = vm.RefundItems.Single(i => i.ReturnNumber == "DEV-00003");
        Assert.Equal("Efectivo físico", physicalItem.ClassTag);

        // ElectronicRefunds stays populated (derived from separated items when legacy list absent).
        var electronicRow = Assert.Single(vm.ElectronicRefunds);
        Assert.Equal("DEV-00002", electronicRow.ReturnNumber);
    }

    [Fact]
    public async Task ConfirmClosure_NormalPostResponse_PopulatesRefundsSection_AndSurvivesPostCloseReload()
    {
        var service = new Mock<IDailyClosureClientService>();
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>())).Returns(true);

        var previewBefore = BuildPreview(ExchangeRate, new[] { PagoMovilRow(100m) });
        var previewAfterClose = BuildPreview(ExchangeRate);
        service
            .SetupSequence(s => s.GetPreviewAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(previewBefore)
            .ReturnsAsync(previewAfterClose);

        var summary = BuildSummary();
        service
            .Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
            .ReturnsAsync(new DailyClosureDto
            {
                ClosureId = 22,
                ExchangeRate = ExchangeRate,
                TotalExpectedBsS = 100m,
                TotalActualBsS = 100m,
                TotalDifferenceBsS = 0m,
                ElectronicRefunds = new List<ElectronicRefundClientDto> { BuildElectronicRefund() },
                RefundsSummary = summary,
                RefundsByMethod = summary.ByMethod,
                RefundItems = summary.Items
            });

        using var vm = new DailyClosureViewModel(service.Object, dialog.Object);
        await vm.LoadExpectedTotalsAsync();
        vm.DetailRows.Single().ActualAmountBsS = 100m;

        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        service.Verify(s => s.GetClosureByDateAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
        service.Verify(s => s.GetExpectedTotalsAsync(It.IsAny<DateTime>()), Times.Never);
        Assert.NotNull(vm.LastCreatedClosure);
        Assert.Equal(22, vm.LastCreatedClosure!.ClosureId);

        // The dedicated Devoluciones card is populated straight from the POST CloseShiftResult
        // (and is not wiped by the expected-totals reload that follows the close).
        Assert.True(vm.HasElectronicRefunds);
        Assert.Equal(1039.92m, vm.TotalRefundsBsS);
        Assert.Equal(100m, vm.PhysicalRefundsBsS);
        Assert.Equal(939.92m, vm.ElectronicRefundsBsS);
        Assert.Equal(2, vm.RefundMethodGroups.Count);
        Assert.Equal(2, vm.RefundItems.Count);
        Assert.Contains(vm.RefundItems, i => i.ReturnNumber == "DEV-00002" && i.ClassTag == "Electrónico");
        Assert.Contains(vm.RefundItems, i => i.ReturnNumber == "DEV-00003" && i.ClassTag == "Efectivo físico");
        Assert.Contains(vm.ElectronicRefunds, r => r.ReturnNumber == "DEV-00002");
        Assert.True(vm.IsSaved);
    }

    [Fact]
    public async Task LoadExpectedTotals_LegacyElectronicRefundsOnlyPayload_BuildsSeparatedRefundsView()
    {
        var service = new Mock<IDailyClosureClientService>();
        var legacy = new ElectronicRefundClientDto
        {
            ReturnNumber = "DEV-00077",
            InvoiceNumber = 123,
            CreatedAtUtc = new DateTime(2026, 12, 13, 14, 30, 0, DateTimeKind.Utc),
            PaymentMethodName = "Transferencia",
            ReferenceNumber = "REF-9",
            Amount = 1234.56m,
            CurrencyCode = "Bs.S",
            CashierName = "Cajero Uno",
            AuthorizedByUserName = "Supervisor Dos"
        };
        service
            .Setup(s => s.GetPreviewAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildPreview(ExchangeRate, electronicRefunds: new[] { legacy }));

        using var vm = new DailyClosureViewModel(service.Object, CreateDialog());
        await vm.LoadExpectedTotalsAsync();

        Assert.True(vm.HasElectronicRefunds);
        Assert.Equal(1234.56m, vm.TotalRefundsBsS);
        Assert.Equal(0m, vm.PhysicalRefundsBsS);
        Assert.Equal(1234.56m, vm.ElectronicRefundsBsS);
        var group = Assert.Single(vm.RefundMethodGroups);
        Assert.Equal("Transferencia", group.PaymentMethodName);
        Assert.Equal(1234.56m, group.TotalBsS);
        Assert.True(group.IsElectronic);
        Assert.Contains("1.234,56", group.AmountDisplay);
        var item = Assert.Single(vm.RefundItems);
        Assert.Equal("DEV-00077", item.ReturnNumber);
        Assert.Equal("Electrónico", item.ClassTag);
        Assert.Contains("1.234,56", item.AmountDisplay);
        var legacyRow = Assert.Single(vm.ElectronicRefunds);
        Assert.Equal("DEV-00077", legacyRow.ReturnNumber);
        Assert.Contains("1.234,56", legacyRow.AmountDisplay);
    }

    [Fact]
    public async Task DailyClosureClientService_GetPreviewAsync_DeserializesCamelCaseContract()
    {
        const string payload = """
        {
          "dateUtc": "2026-12-17T12:00:00Z",
          "exchangeRate": 50.0,
          "expectedTotals": [
            { "paymentMethodId": 1, "paymentMethodName": "Efectivo USD", "expectedAmountBsS": 50.0,
              "expectedAmountUsd": 1.0, "paymentMethodCurrency": "USD" }
          ],
          "electronicRefunds": [
            { "returnNumber": "DEV-00002", "invoiceNumber": 123, "createdAtUtc": "2026-12-17T14:30:00Z",
              "paymentMethodName": "Pago Móvil", "referenceNumber": "654321", "amount": 939.92,
              "amountBsS": 939.92, "currencyCode": "Bs.S", "cashierName": "Cajero Uno",
              "authorizedByUserName": "Supervisor Dos" }
          ],
          "refundsSummary": {
            "totalRefundsBsS": 939.92,
            "totalRefundsUsd": 0,
            "physicalRefundsBsS": 0,
            "physicalRefundsUsd": 0,
            "electronicRefundsBsS": 939.92,
            "electronicRefundsUsd": 0,
            "byMethod": [
              { "paymentMethodId": 2, "paymentMethodName": "Pago Móvil", "currencyCode": "Bs.S",
                "isPhysicalCash": false, "isElectronic": true, "count": 1, "totalBsS": 939.92, "totalUsd": 0 }
            ],
            "items": [
              { "returnId": 1, "returnNumber": "DEV-00002", "saleId": 10, "invoiceNumber": 123,
                "createdAtUtc": "2026-12-17T14:30:00Z", "paymentMethodId": 2, "paymentMethodName": "Pago Móvil",
                "currencyCode": "Bs.S", "isPhysicalCash": false, "referenceNumber": "654321",
                "amountBsS": 939.92, "amountUsd": 0, "cashierName": "Cajero Uno",
                "authorizedByUserName": "Supervisor Dos" }
            ]
          },
          "refundsByMethod": [],
          "refundItems": []
        }
        """;
        var handler = new RecordingHandler(payload);
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var service = new DailyClosureClientService(client);

        var preview = await service.GetPreviewAsync(new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc));

        Assert.NotNull(preview);
        var parsedPreview = preview!;
        Assert.Equal(ExchangeRate, parsedPreview.ExchangeRate);
        var total = Assert.Single(parsedPreview.ExpectedTotals);
        Assert.Equal(1m, total.ExpectedAmountUsd);
        Assert.Equal("USD", total.PaymentMethodCurrency);
        var refund = Assert.Single(parsedPreview.ElectronicRefunds);
        Assert.Equal("DEV-00002", refund.ReturnNumber);
        Assert.NotNull(parsedPreview.RefundsSummary);
        var summary = parsedPreview.RefundsSummary!;
        Assert.Equal(939.92m, summary.TotalRefundsBsS);
        var method = Assert.Single(summary.ByMethod);
        Assert.Equal("Pago Móvil", method.PaymentMethodName);
        Assert.True(method.IsElectronic);
        Assert.Equal(939.92m, method.TotalBsS);
        var item = Assert.Single(summary.Items);
        Assert.Equal("DEV-00002", item.ReturnNumber);
        Assert.Equal("654321", item.ReferenceNumber);
        Assert.Equal(939.92m, item.AmountBsS);
        Assert.NotNull(handler.LastRequest);
        var request = handler.LastRequest!;
        Assert.Equal("/api/dailyclosure/preview", request.RequestUri!.AbsolutePath);
        Assert.Contains("dateUtc=", request.RequestUri.Query, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DailyClosureClientService_GetPreviewAsync_NotFoundReturnsNullForLegacyFallback()
    {
        var handler = new RecordingHandler("{}", HttpStatusCode.NotFound);
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var service = new DailyClosureClientService(client);

        var preview = await service.GetPreviewAsync(new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc));

        Assert.Null(preview);
    }

    [Fact]
    public async Task DailyClosureClientService_CreateClosure_DeserializesRefundsFieldsFromPostResponse()
    {
        const string payload = """
        {
          "closureId": 22,
          "exchangeRate": 50.0,
          "details": [],
          "electronicRefunds": [
            { "returnNumber": "DEV-00002", "paymentMethodName": "Pago Móvil", "referenceNumber": "654321",
              "amount": 939.92, "amountBsS": 939.92, "currencyCode": "Bs.S", "cashierName": "Cajero Uno" }
          ],
          "refundsSummary": {
            "totalRefundsBsS": 939.92,
            "totalRefundsUsd": 0,
            "physicalRefundsBsS": 0,
            "physicalRefundsUsd": 0,
            "electronicRefundsBsS": 939.92,
            "electronicRefundsUsd": 0,
            "byMethod": [
              { "paymentMethodId": 2, "paymentMethodName": "Pago Móvil", "currencyCode": "Bs.S",
                "isPhysicalCash": false, "isElectronic": true, "count": 1, "totalBsS": 939.92, "totalUsd": 0 }
            ],
            "items": [
              { "returnId": 1, "returnNumber": "DEV-00002", "paymentMethodId": 2,
                "paymentMethodName": "Pago Móvil", "currencyCode": "Bs.S", "isPhysicalCash": false,
                "referenceNumber": "654321", "amountBsS": 939.92, "amountUsd": 0, "cashierName": "Cajero Uno" }
            ]
          },
          "refundsByMethod": [],
          "refundItems": []
        }
        """;
        var handler = new RecordingHandler(payload);
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var service = new DailyClosureClientService(client);

        var closure = await service.CreateClosureAsync(new CreateClosureRequest { Details = new List<CreateClosureDetailRequest>() });

        Assert.Equal(22, closure.ClosureId);
        Assert.Equal(ExchangeRate, closure.ExchangeRate);
        Assert.NotNull(closure.RefundsSummary);
        var summary = closure.RefundsSummary!;
        Assert.Equal(939.92m, summary.TotalRefundsBsS);
        var item = Assert.Single(summary.Items);
        Assert.Equal("DEV-00002", item.ReturnNumber);
        var refund = Assert.Single(closure.ElectronicRefunds);
        Assert.Equal("DEV-00002", refund.ReturnNumber);
        Assert.NotNull(handler.LastRequest);
        var request = handler.LastRequest!;
        Assert.Equal("POST", request.Method.Method);
        Assert.Equal("/api/dailyclosure", request.RequestUri!.AbsolutePath);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly string _json;
        private readonly HttpStatusCode _statusCode;

        public RecordingHandler(string json, HttpStatusCode statusCode = HttpStatusCode.OK)
        {
            _json = json;
            _statusCode = statusCode;
        }

        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(new HttpResponseMessage(_statusCode)
            {
                Content = new StringContent(_json, Encoding.UTF8, "application/json")
            });
        }
    }
}
