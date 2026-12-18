using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Messages;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// T2 (S1, S3-S7, WPF): Cashier blind Daily Closure (blind metadata only, physical declarations,
/// single derived USD, bill calculator, recount observation, Reporte Z result) while preserving
/// the Admin/Manager path and restricting manual drawer close to Admin/Manager.
/// </summary>
[Collection(CommandCenter.Tests.CurrencyDisplayStateCollection.Name)]
public class WpfBlindDailyClosureTests
{
    private static UserSession Session(
        UserRole role,
        bool canCloseCashDrawer = false,
        bool canCloseDailySales = true)
    {
        var session = new UserSession();
        session.SetUser(new UserDto
        {
            Id = 1,
            Name = "Usuario Test",
            Cedula = "V-1",
            Role = role,
            CanCloseCashDrawer = canCloseCashDrawer,
            CanCloseDailySales = canCloseDailySales
        });
        return session;
    }

    private static ShiftPaymentMethodClientDto Method(
        int id,
        string name,
        string currency,
        bool isCash,
        bool hasActivity = true,
        decimal exchangeRate = 50m) => new()
    {
        Id = id,
        Name = name,
        Currency = currency,
        IsCash = isCash,
        HasActivity = hasActivity,
        ExchangeRate = exchangeRate,
        UsdTolerance = 0.05m,
        BsSTolerance = 5m
    };

    private static DailyClosureViewModel NewClosureViewModel(
        Mock<IDailyClosureClientService> service,
        Mock<IDialogService> dialog,
        UserSession session) =>
        new(service.Object, dialog.Object, session, new Mock<IFilePickerDialog>().Object);

    private static DailyClosureDto BuildSuccessClosure(CreateClosureRequest request) => new()
    {
        ClosureId = 44,
        ExchangeRate = 50m,
        Observation = request.Notes ?? request.Observation,
        Details = new List<ClosureDetailDto>
        {
            new()
            {
                PaymentMethodId = 1,
                PaymentMethodName = "Efectivo Bs.S",
                Currency = "Bs.S",
                DeclaredAmount = 480m,
                SystemAmount = 500m,
                Difference = -20m,
                Status = "Shortage"
            }
        },
        ElectronicChangeOutflows = new List<ElectronicChangeOutflowClientDto>
        {
            new()
            {
                SaleId = 10,
                InvoiceNumber = 123,
                CreatedAtUtc = new DateTime(2026, 12, 17, 14, 30, 0, DateTimeKind.Utc),
                PaymentMethodName = "Pago Móvil",
                CurrencyCode = "Bs.S",
                ReferenceNumber = "654321",
                AmountUsd = 0m,
                AmountBsS = 50m,
                CashierName = "Cajero Uno"
            }
        },
        RefundsSummary = new DailyClosureRefundsSummaryClientDto
        {
            TotalRefundsBsS = 100m,
            TotalRefundsUsd = 0m,
            PhysicalRefundsBsS = 0m,
            PhysicalRefundsUsd = 0m,
            ElectronicRefundsBsS = 100m,
            ElectronicRefundsUsd = 0m,
            ByMethod = new List<DailyClosureRefundByMethodClientDto>
            {
                new()
                {
                    PaymentMethodId = 2,
                    PaymentMethodName = "Pago Móvil",
                    CurrencyCode = "Bs.S",
                    IsElectronic = true,
                    IsPhysicalCash = false,
                    Count = 1,
                    TotalBsS = 100m,
                    TotalUsd = 0m
                }
            },
            Items = new List<DailyClosureRefundItemClientDto>
            {
                new()
                {
                    ReturnId = 1,
                    ReturnNumber = "DEV-00001",
                    SaleId = 10,
                    PaymentMethodName = "Pago Móvil",
                    CurrencyCode = "Bs.S",
                    IsPhysicalCash = false,
                    ReferenceNumber = "REF-1",
                    AmountBsS = 100m,
                    AmountUsd = 0m,
                    CashierName = "Cajero Uno"
                }
            }
        },
        ElectronicRefunds = new List<ElectronicRefundClientDto>()
    };

    [Fact]
    public async Task CashierLoad_UsesOnlyBlindMetadata_AndBuildsPhysicalAndElectronicRows()
    {
        var service = new Mock<IDailyClosureClientService>();
        service.Setup(s => s.GetCurrentShiftPaymentMethodsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ShiftPaymentMethodClientDto>
            {
                Method(1, "Efectivo Bs.S", "Bs.S", isCash: true),
                Method(2, "Efectivo USD", "USD", isCash: true),
                Method(3, "Pago Móvil", "Bs.S", isCash: false)
            });
        var dialog = new Mock<IDialogService>();
        using var vm = NewClosureViewModel(service, dialog, Session(UserRole.Cashier));

        await vm.LoadExpectedTotalsCommand.ExecuteAsync(null);

        Assert.True(vm.IsCashierBlindClosure);
        Assert.Equal(3, vm.DetailRows.Count);
        var physical = vm.DetailRows.Where(r => r.IsPhysicalCash).ToList();
        Assert.Equal(2, physical.Count);
        Assert.All(physical, row =>
        {
            Assert.True(row.IsPhysicalCash);
            Assert.False(row.IsElectronic);
            Assert.Equal(0m, row.ExpectedAmountBsS);
            Assert.Null(row.ExpectedAmountUsd);
        });
        var electronic = Assert.Single(vm.DetailRows, r => r.IsElectronic);
        Assert.Equal("Pago Móvil", electronic.PaymentMethodName);
        Assert.Equal(50m, vm.DetailRows[0].ExchangeRate);
        Assert.Equal(2, vm.PhysicalCashRows.Count());
        Assert.Single(vm.ElectronicMethodRows);
        Assert.True(vm.HasPhysicalCashRows);
        Assert.True(vm.HasElectronicMethodRows);
        Assert.False(vm.ShowUsdCount);
        Assert.False(vm.ShowNextOpeningFunds);
        Assert.False(vm.CanEqualize);
        Assert.True(vm.CanConfirmClosure);

        service.Verify(s => s.GetCurrentShiftPaymentMethodsAsync(It.IsAny<CancellationToken>()), Times.Once);
        service.Verify(s => s.GetExpectedTotalsAsync(It.IsAny<DateTime>()), Times.Never);
        service.Verify(s => s.GetPreviewAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Cashier_PhysicalUsdRowsDeriveSingleUsdTotal_CalculatorUpdatesRow_AndRequestSendsOnlyPhysicalRows()
    {
        var service = new Mock<IDailyClosureClientService>();
        service.Setup(s => s.GetCurrentShiftPaymentMethodsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ShiftPaymentMethodClientDto>
            {
                Method(1, "Efectivo Bs.S", "Bs.S", isCash: true),
                Method(2, "Efectivo USD", "USD", isCash: true),
                Method(3, "Pago Móvil", "Bs.S", isCash: false)
            });
        CreateClosureRequest? captured = null;
        service.Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
            .Callback<CreateClosureRequest, string?>((request, _) => captured = request)
            .ReturnsAsync(new DailyClosureDto { ClosureId = 9 });

        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>())).Returns(true);
        using var vm = NewClosureViewModel(service, dialog, Session(UserRole.Cashier));

        await vm.LoadExpectedTotalsAsync();
        var usdRow = vm.DetailRows.Single(row => row.IsUsd);
        usdRow.DenominationCalculator.SetQuantity(50m, 2);
        usdRow.DenominationCalculator.SetQuantity(10m, 1);

        Assert.Equal(110m, usdRow.DenominationCalculator.Total);
        Assert.Equal(110m, usdRow.ActualAmountBsS);
        Assert.Equal(110m, vm.DerivedPhysicalUsdTotal);
        Assert.Contains("$", vm.DerivedPhysicalUsdTotalDisplay);
        Assert.Contains("110", vm.DerivedPhysicalUsdTotalDisplay);
        Assert.True(vm.ShowDerivedPhysicalUsdTotal);
        Assert.False(vm.ShowUsdCount);

        var bsRow = vm.DetailRows.Single(row => row.IsPhysicalCash && !row.IsUsd);
        bsRow.ActualAmountBsS = 500m;

        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        var request = captured!;
        Assert.Equal(110m, request.ActualClosingBalanceUsd);
        Assert.Equal(2, request.Details.Count);
        Assert.DoesNotContain(request.Details, detail => detail.PaymentMethodId == 3);
        Assert.All(request.Details, detail => Assert.Equal(0m, detail.ExpectedAmountBsS));
        Assert.Null(request.NextOpeningFundLocal);
        Assert.Null(request.NextOpeningFundUsd);
        Assert.False(request.ConfirmDiscrepancy);
        Assert.Null(request.Notes);
    }

    [Fact]
    public async Task CashierWithoutPhysicalUsdRow_SendsNullUsdCount()
    {
        var service = new Mock<IDailyClosureClientService>();
        service.Setup(s => s.GetCurrentShiftPaymentMethodsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ShiftPaymentMethodClientDto>
            {
                Method(1, "Efectivo Bs.S", "Bs.S", isCash: true)
            });
        CreateClosureRequest? captured = null;
        service.Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
            .Callback<CreateClosureRequest, string?>((request, _) => captured = request)
            .ReturnsAsync(new DailyClosureDto { ClosureId = 10 });

        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>())).Returns(true);
        using var vm = NewClosureViewModel(service, dialog, Session(UserRole.Cashier));
        await vm.LoadExpectedTotalsAsync();
        vm.DetailRows[0].ActualAmountBsS = 300m;

        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        var request = captured!;
        Assert.Null(request.ActualClosingBalanceUsd);
        Assert.Single(request.Details);
    }

    [Fact]
    public void DenominationCalculator_SumsDenominationsClampsNegativeAndIgnoresUnknown()
    {
        decimal? callbackTotal = null;
        var calculator = new DenominationCalculatorViewModel("USD", total => callbackTotal = total);

        calculator.SetQuantity(20m, 3);
        Assert.Equal(60m, calculator.Total);
        Assert.Equal(60m, callbackTotal);
        Assert.Contains(calculator.Denominations, entry => entry.Denomination == 20m);

        calculator.SetQuantity(20m, -2);
        Assert.Equal(0m, calculator.Total);
        Assert.Equal(0m, callbackTotal);

        calculator.SetQuantity(999m, 4);
        Assert.Equal(0m, calculator.Total);

        calculator.SetQuantity(1m, 2);
        Assert.Equal(2m, calculator.Total);
    }

    [Fact]
    public async Task BlindRecount409_TransitionsToAttempt2_SendsConfirmDiscrepancyAndNotes_AndShowsReporteZ()
    {
        var service = new Mock<IDailyClosureClientService>();
        service.Setup(s => s.GetCurrentShiftPaymentMethodsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ShiftPaymentMethodClientDto>
            {
                Method(1, "Efectivo Bs.S", "Bs.S", isCash: true)
            });
        var requests = new List<CreateClosureRequest>();
        var keys = new List<string?>();
        var dates = new List<DateTime>();
        service.Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
            .Returns<CreateClosureRequest, string?>((request, key) =>
            {
                requests.Add(request);
                keys.Add(key);
                dates.Add(request.ClosureDate);
                if (requests.Count == 1)
                {
                    throw new BlindRecountRequiredException(BlindRecountRequiredException.DefaultMessage);
                }

                return Task.FromResult(BuildSuccessClosure(request));
            });

        string? confirmMessage = null;
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>()))
            .Callback<string, string>((_, message) => confirmMessage ??= message)
            .Returns(true);
        using var vm = NewClosureViewModel(service, dialog, Session(UserRole.Cashier));

        await vm.LoadExpectedTotalsAsync();
        vm.DetailRows[0].ActualAmountBsS = 480m;
        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        Assert.True(vm.IsRecountRequired);
        Assert.True(vm.RequiresDiscrepancyNote);
        Assert.Equal(BlindRecountRequiredException.DefaultMessage, vm.BlindRecountMessage);
        Assert.False(vm.IsSaved);
        Assert.Null(vm.LastCreatedClosure);
        Assert.Single(vm.DetailRows);
        Assert.True(vm.CanConfirmClosure);
        Assert.Equal(0m, vm.TotalExpectedBsS);
        Assert.NotNull(confirmMessage);
        var firstConfirm = confirmMessage!;
        Assert.DoesNotContain("Esperado", firstConfirm, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Sistema", firstConfirm, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Diferencia", firstConfirm, StringComparison.OrdinalIgnoreCase);
        dialog.Verify(d => d.ShowInfo(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        dialog.Verify(d => d.ShowError(It.IsAny<string>(), It.IsAny<string>()), Times.Never);

        vm.Observation = "  Faltaron 20 Bs.S  ";
        await Task.Delay(30);
        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        Assert.Equal(2, requests.Count);
        Assert.False(requests[0].ConfirmDiscrepancy);
        Assert.Null(requests[0].Notes);
        Assert.True(requests[1].ConfirmDiscrepancy);
        Assert.Equal("Faltaron 20 Bs.S", requests[1].Notes);
        Assert.NotEqual(keys[0], keys[1]);
        Assert.NotEqual(dates[0], dates[1]);

        Assert.False(vm.IsRecountRequired);
        Assert.Null(vm.BlindRecountMessage);
        Assert.True(vm.IsSaved);
        Assert.NotNull(vm.LastCreatedClosure);
        Assert.True(vm.HasClosureReport);
        var reportRow = Assert.Single(vm.ClosureReportRows);
        Assert.Equal("Efectivo Bs.S", reportRow.PaymentMethodName);
        Assert.Equal(480m, reportRow.DeclaredAmount);
        Assert.Equal(500m, reportRow.SystemAmount);
        Assert.Equal(-20m, reportRow.Difference);
        Assert.Equal("Shortage", reportRow.Status);
        Assert.Equal("Faltante", reportRow.StatusDisplay);
        Assert.Contains("480", reportRow.DeclaredDisplay);
        Assert.Contains("500", reportRow.SystemDisplay);
        Assert.Contains("-20", reportRow.DifferenceDisplay);

        Assert.True(vm.HasElectronicChangeOutflows);
        var outflow = Assert.Single(vm.ElectronicChangeOutflowRows);
        Assert.Equal("Pago Móvil", outflow.PaymentMethodName);
        Assert.Equal("654321", outflow.ReferenceDisplay);
        Assert.Contains("50", outflow.AmountDisplay);

        Assert.True(vm.HasElectronicRefunds);
        Assert.Single(vm.RefundMethodGroups);
        Assert.Single(vm.RefundItems);
        Assert.Equal("Faltaron 20 Bs.S", vm.ClosureObservationDisplay);
        Assert.True(vm.HasClosureObservation);
        dialog.Verify(d => d.ShowInfo("Éxito de Cierre", It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task BlindRecount_Attempt2WithBlankObservation_StillSendsConfirmDiscrepancy_SoServerCanCommitCorrectedTypo()
    {
        var service = new Mock<IDailyClosureClientService>();
        service.Setup(s => s.GetCurrentShiftPaymentMethodsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ShiftPaymentMethodClientDto>
            {
                Method(1, "Efectivo Bs.S", "Bs.S", isCash: true)
            });
        var requests = new List<CreateClosureRequest>();
        service.Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
            .Returns<CreateClosureRequest, string?>((request, _) =>
            {
                requests.Add(request);
                if (requests.Count == 1)
                {
                    throw new BlindRecountRequiredException();
                }

                return Task.FromResult(new DailyClosureDto { ClosureId = 45, ExchangeRate = 50m });
            });

        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>())).Returns(true);
        using var vm = NewClosureViewModel(service, dialog, Session(UserRole.Cashier));
        await vm.LoadExpectedTotalsAsync();
        vm.DetailRows[0].ActualAmountBsS = 490m;
        await vm.ConfirmClosureCommand.ExecuteAsync(null);
        Assert.True(vm.IsRecountRequired);

        vm.DetailRows[0].ActualAmountBsS = 500m;
        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        Assert.Equal(2, requests.Count);
        Assert.True(requests[1].ConfirmDiscrepancy);
        Assert.Null(requests[1].Notes);
        Assert.Equal(500m, requests[1].Details.Single().ActualAmountBsS);
        Assert.False(vm.IsRecountRequired);
        Assert.True(vm.IsSaved);
    }

    [Fact]
    public async Task CashierAllZeroPhysicalDeclaration_ConfirmationShowsExplicitZeroWarning()
    {
        var service = new Mock<IDailyClosureClientService>();
        service.Setup(s => s.GetCurrentShiftPaymentMethodsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ShiftPaymentMethodClientDto>
            {
                Method(1, "Efectivo Bs.S", "Bs.S", isCash: true)
            });
        string? confirmMessage = null;
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>()))
            .Callback<string, string>((_, message) => confirmMessage = message)
            .Returns(false);
        using var vm = NewClosureViewModel(service, dialog, Session(UserRole.Cashier));
        await vm.LoadExpectedTotalsAsync();

        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        Assert.NotNull(confirmMessage);
        var zeroConfirm = confirmMessage!;
        Assert.Contains("ADVERTENCIA", zeroConfirm, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cero", zeroConfirm, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("¿Confirma", zeroConfirm, StringComparison.OrdinalIgnoreCase);
        service.Verify(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task AdminPath_UsesPreviewAndEqualizeAll_WithExplicitUsdAndNextOpeningFunds()
    {
        var service = new Mock<IDailyClosureClientService>();
        var preview = new DailyClosurePreviewClientDto
        {
            DateUtc = DateTime.UtcNow,
            ExchangeRate = 50m,
            ExpectedTotals = new List<ExpectedTotalDto>
            {
                new()
                {
                    PaymentMethodId = 1,
                    PaymentMethodName = "Efectivo Bs.S",
                    ExpectedAmountBsS = 500m,
                    PaymentMethodCurrency = "Bs.S",
                    IsCash = true
                },
                new()
                {
                    PaymentMethodId = 2,
                    PaymentMethodName = "Efectivo USD",
                    ExpectedAmountBsS = 250m,
                    ExpectedAmountUsd = 5m,
                    PaymentMethodCurrency = "USD",
                    IsCash = true
                }
            }
        };
        service.SetupSequence(s => s.GetPreviewAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(preview)
            .ReturnsAsync(new DailyClosurePreviewClientDto { ExchangeRate = 50m });
        CreateClosureRequest? captured = null;
        service.Setup(s => s.CreateClosureAsync(It.IsAny<CreateClosureRequest>(), It.IsAny<string?>()))
            .Callback<CreateClosureRequest, string?>((request, _) => captured = request)
            .ReturnsAsync(new DailyClosureDto
            {
                ClosureId = 55,
                ExchangeRate = 50m,
                Details = new List<ClosureDetailDto>
                {
                    new()
                    {
                        PaymentMethodId = 1,
                        PaymentMethodName = "Efectivo Bs.S",
                        Currency = "Bs.S",
                        DeclaredAmount = 500m,
                        SystemAmount = 500m,
                        Difference = 0m,
                        Status = "Balanced"
                    },
                    new()
                    {
                        PaymentMethodId = 2,
                        PaymentMethodName = "Efectivo USD",
                        Currency = "USD",
                        DeclaredAmount = 5m,
                        SystemAmount = 5m,
                        Difference = 0m,
                        Status = "Balanced"
                    }
                }
            });

        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>())).Returns(true);
        using var vm = new DailyClosureViewModel(
            service.Object,
            dialog.Object,
            Session(UserRole.Admin),
            new Mock<IFilePickerDialog>().Object);

        await vm.LoadExpectedTotalsAsync();

        Assert.False(vm.IsCashierBlindClosure);
        Assert.True(vm.ShowNextOpeningFunds);
        Assert.True(vm.CanEqualize);
        Assert.False(vm.ShowUsdCount);
        Assert.True(vm.HasPhysicalUsdRow);
        Assert.False(vm.ShowDerivedPhysicalUsdTotal);
        Assert.Equal(750m, vm.TotalExpectedBsS);

        vm.EqualizeAllCommand.Execute(null);
        var usdRow = vm.DetailRows.Single(row => row.IsUsd);
        Assert.Equal(5m, usdRow.ActualAmountBsS);
        Assert.Equal(750m, vm.TotalActualBsS);
        Assert.Equal(0m, vm.TotalDifferenceBsS);

        Assert.Equal(5m, vm.DerivedPhysicalUsdTotal);
        vm.NextOpeningFundLocalText = "100";
        vm.NextOpeningFundUsdText = "2";
        await vm.ConfirmClosureCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        var request = captured!;
        Assert.Equal(2, request.Details.Count);
        Assert.Equal(5m, request.Details.Single(d => d.PaymentMethodId == 2).ActualAmountBsS);
        Assert.Equal(250m, request.Details.Single(d => d.PaymentMethodId == 2).ExpectedAmountBsS);
        Assert.Equal(500m, request.Details.Single(d => d.PaymentMethodId == 1).ActualAmountBsS);
        Assert.Equal(5m, request.ActualClosingBalanceUsd);
        Assert.Equal(100m, request.NextOpeningFundLocal);
        Assert.Equal(2m, request.NextOpeningFundUsd);
        Assert.False(request.ConfirmDiscrepancy);
        Assert.Null(request.Notes);

        service.Verify(s => s.GetPreviewAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        service.Verify(s => s.GetExpectedTotalsAsync(It.IsAny<DateTime>()), Times.Never);
        service.Verify(s => s.GetCurrentShiftPaymentMethodsAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DailyClosureClient_GetCurrentShiftPaymentMethodsAsync_UsesBlindEndpointAndParsesMetadata()
    {
        const string json = """
            [
              { "id": 1, "name": "Efectivo Bs.S", "currency": "Bs.S", "isCash": true,
                "hasActivity": true, "exchangeRate": 50.25, "usdTolerance": 0.05, "bsSTolerance": 5.00 },
              { "id": 2, "name": "Pago Móvil", "currency": "Bs.S", "isCash": false,
                "hasActivity": true, "exchangeRate": 50.25, "usdTolerance": 0.05, "bsSTolerance": 5.00 }
            ]
            """;
        var handler = new ScriptedHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var service = new DailyClosureClientService(client);

        var methods = await service.GetCurrentShiftPaymentMethodsAsync();

        Assert.Equal(2, methods.Count);
        Assert.Equal(HttpMethod.Get, handler.LastRequest!.Method);
        Assert.Equal("/api/shifts/current/payment-methods", handler.LastRequest.RequestUri!.AbsolutePath);
        var cash = methods.Single(m => m.Id == 1);
        Assert.True(cash.IsCash);
        Assert.True(cash.HasActivity);
        Assert.Equal("Bs.S", cash.Currency);
        Assert.Equal(50.25m, cash.ExchangeRate);
        Assert.Equal(0.05m, cash.UsdTolerance);
        Assert.Equal(5m, cash.BsSTolerance);
        Assert.False(methods.Single(m => m.Id == 2).IsCash);
    }

    [Fact]
    public async Task DailyClosureClient_CreateClosure_BlindRecount409_ThrowsBlindRecountRequiredException()
    {
        const string body = """
            { "code": "BLIND_RECOUNT_REQUIRED", "requiresRecount": true,
              "message": "Se detectó una diferencia en el conteo de efectivo. Verifica tus billetes y vuelve a confirmar." }
            """;
        var handler = new ScriptedHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        });
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var service = new DailyClosureClientService(client);

        var ex = await Assert.ThrowsAsync<BlindRecountRequiredException>(
            () => service.CreateClosureAsync(new CreateClosureRequest()));

        Assert.True(ex.RequiresRecount);
        Assert.Equal(BlindRecountRequiredException.DefaultMessage, ex.Message);
    }

    [Fact]
    public async Task DailyClosureClient_CreateClosure_Duplicate409_StillThrowsConflictException()
    {
        var handler = new ScriptedHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = new StringContent("""{"message":"El cierre ya está registrado."}""", Encoding.UTF8, "application/json")
        });
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var service = new DailyClosureClientService(client);

        var ex = await Assert.ThrowsAsync<DailyClosureConflictException>(
            () => service.CreateClosureAsync(new CreateClosureRequest()));

        Assert.Contains("El cierre ya está registrado", ex.Message);
    }

    [Theory]
    [InlineData("{\"message\":\"Debe ingresar una observación explicando la diferencia antes de confirmar el cierre.\"}")]
    [InlineData("{\"title\":\"Bad Request\",\"detail\":\"Debe ingresar una observación explicando la diferencia antes de confirmar el cierre.\"}")]
    [InlineData("{\"title\":\"Bad Request\",\"extensions\":{\"message\":\"Debe ingresar una observación explicando la diferencia antes de confirmar el cierre.\"}}")]
    public async Task DailyClosureClient_CreateClosure_400ProblemDetails_SurfacesServerMessage(string body)
    {
        var handler = new ScriptedHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        });
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var service = new DailyClosureClientService(client);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CreateClosureAsync(new CreateClosureRequest()));

        Assert.Equal(
            "Debe ingresar una observación explicando la diferencia antes de confirmar el cierre.",
            ex.Message);
    }

    [Fact]
    public async Task DailyClosureClient_CreateClosure_IncludesConfirmDiscrepancyAndNotesWhenSet()
    {
        var handler = new ScriptedHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"closureId":1}""", Encoding.UTF8, "application/json")
        });
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var service = new DailyClosureClientService(client);

        await service.CreateClosureAsync(new CreateClosureRequest
        {
            ConfirmDiscrepancy = true,
            Notes = "Diferencia de conteo",
            Details = new List<CreateClosureDetailRequest>()
        });

        Assert.NotNull(handler.LastBody);
        Assert.Contains("\"confirmDiscrepancy\":true", handler.LastBody!, StringComparison.Ordinal);
        Assert.Contains("\"notes\":\"Diferencia de conteo\"", handler.LastBody!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CashDrawer_CashierNavigateToClosure_SendsMessage_WithoutMonetaryCloseDialogOrSessionClose()
    {
        var active = new CashDrawerSessionDto { Id = 3, Status = CashDrawerStatus.Open };
        var cash = new Mock<ICashDrawerService>();
        cash.Setup(s => s.GetActiveSessionAsync()).ReturnsAsync(active);
        var dialog = new Mock<IDialogService>();
        var rate = new Mock<IExchangeRateService>();
        rate.SetupGet(r => r.CurrentRate).Returns(50m);

        var vm = new CashDrawerViewModel(
            cash.Object,
            rate.Object,
            dialog.Object,
            new Mock<IPaymentService>().Object,
            Session(UserRole.Cashier, canCloseCashDrawer: true));
        WeakReferenceMessenger.Default.UnregisterAll(vm);
        vm.ActiveSession = active;

        var sink = new NavigateToDailyClosureSink();
        WeakReferenceMessenger.Default.Register<NavigateToDailyClosureMessage>(sink);
        try
        {
            Assert.Null(typeof(CashDrawerViewModel).GetProperty("CloseCashDrawerCommand"));
            Assert.True(vm.CanNavigateToDailyClosure);
            Assert.True(vm.ShowNavigateToDailyClosureAction);

            await vm.NavigateToDailyClosureCommand.ExecuteAsync(null);

            Assert.True(sink.Received);
            dialog.Verify(d => d.ShowCashDrawerCloseDialogAsync(
                It.IsAny<decimal>(),
                It.IsAny<decimal>(),
                It.IsAny<decimal?>(),
                It.IsAny<bool>()), Times.Never);
            dialog.Verify(d => d.ShowWarning(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            cash.Verify(s => s.CloseSessionAsync(
                It.IsAny<decimal>(),
                It.IsAny<decimal>(),
                It.IsAny<decimal?>(),
                It.IsAny<int?>(),
                It.IsAny<decimal?>(),
                It.IsAny<decimal?>()), Times.Never);

            vm.ActiveSession = null;
            Assert.False(vm.CanNavigateToDailyClosure);
            Assert.False(vm.ShowNavigateToDailyClosureAction);
        }
        finally
        {
            WeakReferenceMessenger.Default.Unregister<NavigateToDailyClosureMessage>(sink);
        }
    }

    [Theory]
    [InlineData(UserRole.Admin)]
    [InlineData(UserRole.Manager)]
    public async Task CashDrawer_AdminAndManager_OnlyNavigateToClosure_WithoutMonetaryClose(UserRole role)
    {
        var active = new CashDrawerSessionDto { Id = 3, Status = CashDrawerStatus.Open };
        var cash = new Mock<ICashDrawerService>();
        cash.Setup(s => s.GetActiveSessionAsync()).ReturnsAsync(active);
        var dialog = new Mock<IDialogService>();
        var rate = new Mock<IExchangeRateService>();
        rate.SetupGet(r => r.CurrentRate).Returns(50m);

        var vm = new CashDrawerViewModel(
            cash.Object,
            rate.Object,
            dialog.Object,
            new Mock<IPaymentService>().Object,
            Session(role, canCloseCashDrawer: role == UserRole.Manager));
        WeakReferenceMessenger.Default.UnregisterAll(vm);
        vm.ActiveSession = active;

        var sink = new NavigateToDailyClosureSink();
        WeakReferenceMessenger.Default.Register<NavigateToDailyClosureMessage>(sink);
        try
        {
            Assert.Null(typeof(CashDrawerViewModel).GetProperty("CloseCashDrawerCommand"));
            Assert.True(vm.ShowNavigateToDailyClosureAction);

            await vm.NavigateToDailyClosureCommand.ExecuteAsync(null);

            Assert.True(sink.Received);
            dialog.Verify(d => d.ShowCashDrawerCloseDialogAsync(
                It.IsAny<decimal>(),
                It.IsAny<decimal>(),
                It.IsAny<decimal?>(),
                It.IsAny<bool>()), Times.Never);
            cash.Verify(s => s.CloseSessionAsync(
                It.IsAny<decimal>(),
                It.IsAny<decimal>(),
                It.IsAny<decimal?>(),
                It.IsAny<int?>(),
                It.IsAny<decimal?>(),
                It.IsAny<decimal?>()), Times.Never);
        }
        finally
        {
            WeakReferenceMessenger.Default.Unregister<NavigateToDailyClosureMessage>(sink);
        }
    }

    [Fact]
    public void ClosureReportRow_LegacyBsSFields_FallbackToDeclaredSystemDifference()
    {
        var row = new ClosureReportRowViewModel(new ClosureDetailDto
        {
            PaymentMethodId = 1,
            PaymentMethodName = "Efectivo Bs.S",
            ExpectedAmountBsS = 650m,
            ActualAmountBsS = 640m,
            DifferenceBsS = 10m
        });

        Assert.Equal(640m, row.DeclaredAmount);
        Assert.Equal(650m, row.SystemAmount);
        Assert.Equal(10m, row.Difference);
        Assert.Equal("Surplus", row.Status);
        Assert.Equal("Sobrante", row.StatusDisplay);
        Assert.Contains("640", row.DeclaredDisplay);
        Assert.Contains("650", row.SystemDisplay);
        Assert.Contains("10", row.DifferenceDisplay);
    }

    [Fact]
    public async Task DailyClosureClient_CreateClosure_DeserializesNativeReportDetailsAndElectronicChangeOutflows()
    {
        const string payload = """
            {
              "closureId": 77,
              "exchangeRate": 50.0,
              "observation": "Diferencia observada",
              "details": [
                { "paymentMethodId": 2, "paymentMethodName": "Efectivo USD", "currency": "USD",
                  "declaredAmount": 4.5, "systemAmount": 5.0, "difference": -0.5, "status": "Shortage" }
              ],
              "electronicChangeOutflows": [
                { "saleId": 10, "invoiceNumber": 123, "createdAt": "2026-12-17T14:30:00Z",
                  "paymentMethodName": "Pago Móvil", "currencyCode": "Bs.S", "referenceNumber": "654321",
                  "amountUsd": 0, "amountBsS": 50, "cashierName": "Cajero Uno",
                  "createdAtUtc": "2026-12-17T14:30:00Z", "methodName": "Pago Móvil", "amount": 50 }
              ]
            }
            """;
        var handler = new ScriptedHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        });
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var service = new DailyClosureClientService(client);

        var closure = await service.CreateClosureAsync(new CreateClosureRequest());

        Assert.Equal(77, closure.ClosureId);
        Assert.Equal("Diferencia observada", closure.Observation);
        var detail = Assert.Single(closure.Details);
        Assert.Equal("USD", detail.Currency);
        Assert.Equal(4.5m, detail.DeclaredAmount);
        Assert.Equal(5.0m, detail.SystemAmount);
        Assert.Equal(-0.5m, detail.Difference);
        Assert.Equal("Shortage", detail.Status);
        var outflow = Assert.Single(closure.ElectronicChangeOutflows);
        Assert.Equal(10, outflow.SaleId);
        Assert.Equal(123, outflow.InvoiceNumber);
        Assert.Equal("Pago Móvil", outflow.PaymentMethodName);
        Assert.Equal("Pago Móvil", outflow.MethodName);
        Assert.Equal("654321", outflow.ReferenceNumber);
        Assert.Equal(50m, outflow.AmountBsS);
        Assert.Equal(50m, outflow.Amount);
        Assert.NotNull(outflow.CreatedAtUtc);
        Assert.Equal(outflow.CreatedAt, outflow.CreatedAtUtc);
    }

    public sealed class NavigateToDailyClosureSink : IRecipient<NavigateToDailyClosureMessage>
    {
        public bool Received { get; private set; }

        public void Receive(NavigateToDailyClosureMessage message) => Received = true;
    }

    private sealed class ScriptedHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public ScriptedHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public HttpRequestMessage? LastRequest { get; private set; }

        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return _responder(request);
        }
    }
}
