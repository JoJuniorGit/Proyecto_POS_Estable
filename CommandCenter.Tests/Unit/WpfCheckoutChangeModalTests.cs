using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Core.Helpers;
using Desktop.Client.Helpers;
using Desktop.Client.Presentation;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;
using SalePaymentDto = Desktop.Client.Services.SalePaymentDto;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// S1/S4/S6/S7 — WPF multi-leg Change: modelo puro del modal (moneda, decimales, referencias,
/// sobre-asignación, multi-leg), disparo desde CheckoutViewModel, contrato HTTP de settings y
/// payload de CompleteSale, y desglose de vuelto en Historial.
/// </summary>
[Collection(CurrencyDisplayStateCollection.Name)]
public class WpfCheckoutChangeModalTests
{
    private const decimal Rate = 50m;

    private static PaymentMethodDto MakeMethod(
        int id,
        string name,
        bool isCash,
        string currency,
        bool requiresReference = false,
        bool isActive = true,
        bool isDeleted = false) => new()
    {
        Id = id,
        Name = name,
        IsCash = isCash,
        Currency = currency,
        RequiresReference = requiresReference,
        IsActive = isActive,
        IsDeleted = isDeleted,
        DisplayOrder = id
    };

    private static async Task AwaitPreviewAsync(CheckoutViewModel vm)
    {
        var pending = vm.PendingPreview;
        if (pending != null)
        {
            await pending;
        }
    }

    private static void AddPayment(CheckoutViewModel vm, PaymentMethodDto method, string amountText)
    {
        vm.SelectedMethod = method;
        vm.AmountBsSText = amountText;
        vm.AddPaymentCommand.Execute(null);
    }

    private static CheckoutViewModel CreateCheckout(
        Mock<ISalesService> sales,
        Mock<IDialogService>? dialog,
        IReadOnlyList<PaymentMethodDto> methods,
        decimal totalUsd,
        decimal changeDueBsS = 0m,
        bool autoBsSChangeEnabled = true)
    {
        decimal totalBsS = totalUsd * Rate;
        sales.Setup(s => s.GetCheckoutPreviewAsync(
                It.IsAny<int>(),
                It.IsAny<decimal>(),
                It.IsAny<IEnumerable<SalePaymentDto>>()))
            .ReturnsAsync((int _, decimal rate, IEnumerable<SalePaymentDto> payments) =>
            {
                var list = payments.ToList();
                decimal paidBsS = list.Sum(p => p.AmountBsS);
                decimal paidUsd = list.Sum(p =>
                {
                    if (p.Amount > 0m) return p.Amount;
                    return p.AmountBsS > 0m && rate > 0m ? PricingCalculator.ToUSD(p.AmountBsS, rate) : 0m;
                });
                decimal remainingBsS = Math.Max(0m, totalBsS - paidBsS);
                decimal remainingUsd = Math.Max(0m, totalUsd - paidUsd);

                return new CheckoutPreviewClientDto
                {
                    TotalUSD = totalUsd,
                    TotalBsS = totalBsS,
                    TotalPaidUSD = paidUsd,
                    TotalPaidBsS = paidBsS,
                    RemainingBalanceUSD = remainingUsd,
                    RemainingBalanceBsS = remainingBsS,
                    ChangeDueBsS = changeDueBsS,
                    ChangeDueUSD = changeDueBsS > 0m ? PricingCalculator.ToUSD(changeDueBsS, rate) : 0m,
                    IsFullyPaid = remainingUsd <= 0.05m || remainingBsS <= 0.05m * rate,
                    AutoBsSChangeEnabled = autoBsSChangeEnabled
                };
            });

        var sale = new SaleDto
        {
            Id = 42,
            Status = "Draft",
            TotalUSD = totalUsd,
            TotalBsS = totalBsS,
            AppliedRate = Rate,
            CustomerId = 1,
            CustomerName = "María Pérez"
        };

        var vm = new CheckoutViewModel(
            sale,
            new ObservableCollection<PaymentMethodDto>(methods),
            sales.Object,
            Rate,
            new UserSession(),
            overrideSale: null,
            dialogService: dialog?.Object);
        WeakReferenceMessenger.Default.UnregisterAll(vm);
        return vm;
    }

    private static void WithDualProfile(Action action)
    {
        var previousFormat = CurrencyDisplay.Current;
        try
        {
            CurrencyDisplay.Current = MoneyDisplayFormat.Venezuelan;
            CurrencyDisplay.SetMonetaryProfile(new MonetaryProfileDto
            {
                Mode = MonetaryMode.Dual,
                PrimaryCurrencyCode = "USD",
                PrimaryCurrencySymbol = "$",
                SecondaryCurrencyCode = "VES",
                SecondaryCurrencySymbol = "Bs.S",
                IsConfigured = true
            });
            action();
        }
        finally
        {
            CurrencyDisplay.Current = previousFormat;
            CurrencyDisplay.SetMonetaryProfile(null);
        }
    }

    private static string ReadRepoFile(params string[] relativeParts)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(new[] { current.FullName }.Concat(relativeParts).ToArray());
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            current = current.Parent;
        }

        throw new FileNotFoundException($"No se encontró {Path.Combine(relativeParts)}.");
    }

    // ── Modelo puro del modal ──────────────────────────────────────────────

    [Fact]
    public void ChangeDistribution_BsSOnlySale_ListsAllActiveBsSMethods_AndExcludesUsdInactiveDeleted()
    {
        var cashBsS = MakeMethod(1, "Efectivo Bs.S", true, "Bs.S");
        var pagoMovil = MakeMethod(2, "Pago Móvil", false, "VES", requiresReference: true);
        var legacyLocal = MakeMethod(3, "Transferencia", false, string.Empty);
        var usdCash = MakeMethod(4, "Efectivo USD", true, "USD");
        var zelle = MakeMethod(5, "Zelle USD", false, "USD");
        var inactive = MakeMethod(6, "Punto de Venta", false, "VES", isActive: false);
        var deleted = MakeMethod(7, "Tarjeta", false, "Bs.S", isDeleted: true);

        var vm = new ChangeDistributionViewModel(
            new[] { cashBsS, pagoMovil, legacyLocal, usdCash, zelle, inactive, deleted },
            totalChangeBsS: 1000m,
            totalChangeUsd: 20m,
            exchangeRate: Rate,
            paymentsAreBsSOnly: true);

        Assert.Equal(new[] { cashBsS, pagoMovil, legacyLocal }, vm.Methods);
        Assert.DoesNotContain(vm.Methods, method => method.Currency == "USD");
        Assert.DoesNotContain(inactive, vm.Methods);
        Assert.DoesNotContain(deleted, vm.Methods);
    }

    [Fact]
    public void ChangeDistribution_UsdOrMixedSale_ListsAllActiveUsdAndBsSPhysicalAndElectronicMethods()
    {
        var cashBsS = MakeMethod(1, "Efectivo Bs.S", true, "Bs.S");
        var pagoMovil = MakeMethod(2, "Pago Móvil", false, "VES");
        var usdCash = MakeMethod(4, "Efectivo USD", true, "USD");
        var zelle = MakeMethod(5, "Zelle USD", false, "USD");
        var legacyUsdName = MakeMethod(8, "Divisas USD", true, string.Empty);
        var inactive = MakeMethod(6, "Punto de Venta", false, "VES", isActive: false);
        var deleted = MakeMethod(7, "Tarjeta", false, "Bs.S", isDeleted: true);
        var otherCurrency = MakeMethod(9, "Euro", false, "EUR");

        var vm = new ChangeDistributionViewModel(
            new[] { cashBsS, pagoMovil, usdCash, zelle, legacyUsdName, inactive, deleted, otherCurrency },
            totalChangeBsS: 1000m,
            totalChangeUsd: 20m,
            exchangeRate: Rate,
            paymentsAreBsSOnly: false);

        Assert.Contains(cashBsS, vm.Methods);
        Assert.Contains(pagoMovil, vm.Methods);
        Assert.Contains(usdCash, vm.Methods);
        Assert.Contains(zelle, vm.Methods);
        Assert.Contains(legacyUsdName, vm.Methods);
        Assert.DoesNotContain(inactive, vm.Methods);
        Assert.DoesNotContain(deleted, vm.Methods);
        Assert.DoesNotContain(otherCurrency, vm.Methods);
        Assert.Equal(5, vm.Methods.Count);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    public void ShouldOpenChangeDistributionModal_AlwaysReturnsTrue(
        bool autoBsSChangeEnabled,
        bool paymentsAreBsSOnly,
        bool expected)
    {
        Assert.Equal(
            expected,
            ChangeDistributionViewModel.ShouldOpenChangeDistributionModal(autoBsSChangeEnabled, paymentsAreBsSOnly));
    }

    [Fact]
    public void ChangeDistribution_SelectingMethod_PrefillsRemainingInMethodCurrency_AndSwitchClearsReference()
    {
        var local = MakeMethod(1, "Efectivo Bs.S", true, "VES");
        var usd = MakeMethod(2, "Efectivo USD", true, "USD");
        var vm = new ChangeDistributionViewModel(
            new[] { local, usd },
            totalChangeBsS: 512.34m,
            totalChangeUsd: 14.04m,
            exchangeRate: 36.50m,
            paymentsAreBsSOnly: false);

        Assert.Same(local, vm.SelectedMethod);
        Assert.Equal(512.34m, DesktopMoneyParser.ParseOrZero(vm.AmountText));
        Assert.Equal("Bs.S", vm.SelectedMethodCurrencySymbol);

        vm.ReferenceText = "12345";
        vm.SelectedMethod = usd;

        Assert.Equal(string.Empty, vm.ReferenceText);
        Assert.Equal(14.04m, DesktopMoneyParser.ParseOrZero(vm.AmountText));
        Assert.Equal("$", vm.SelectedMethodCurrencySymbol);
        Assert.False(vm.IsReferenceRequired);

        vm.ReferenceText = "90009";
        vm.SelectedMethod = local;

        Assert.Equal(string.Empty, vm.ReferenceText);
        Assert.Equal(512.34m, DesktopMoneyParser.ParseOrZero(vm.AmountText));
    }

    [Fact]
    public void ChangeDistribution_MultiLegMixedUsdAndBsS_AddsOrderedLegs_AndRemoveUpdatesBalance()
    {
        var usdCash = MakeMethod(4, "Efectivo USD", true, "USD");
        var pagoMovil = MakeMethod(2, "Pago Móvil", false, "VES", requiresReference: true);
        var vm = new ChangeDistributionViewModel(
            new[] { usdCash, pagoMovil },
            totalChangeBsS: 5000m,
            totalChangeUsd: 100m,
            exchangeRate: Rate,
            paymentsAreBsSOnly: false);

        vm.SelectedMethod = usdCash;
        vm.AmountText = "5";
        Assert.True(vm.CanAddLeg);
        vm.AddLegCommand.Execute(null);

        var first = Assert.Single(vm.Legs);
        Assert.Equal(usdCash.Id, first.PaymentMethodId);
        Assert.Equal(5.00m, first.Amount);
        Assert.Equal(250m, first.AmountBsS);
        Assert.True(first.IsCash);
        Assert.Null(first.ReferenceNumber);
        Assert.Equal(4750m, vm.RemainingBsS);
        Assert.False(vm.CanConfirm);
        Assert.False(vm.ConfirmCommand.CanExecute(null));

        vm.SelectedMethod = pagoMovil;
        Assert.Equal(4750m, DesktopMoneyParser.ParseOrZero(vm.AmountText));
        vm.ReferenceText = "  12345  ";
        vm.AmountText = "4750";
        Assert.True(vm.CanAddLeg);
        vm.AddLegCommand.Execute(null);

        Assert.Equal(2, vm.Legs.Count);
        Assert.Equal(5000m, vm.AssignedBsS);
        Assert.Equal(0m, vm.RemainingBsS);
        Assert.Equal(100m, vm.AssignedUsd);
        Assert.True(vm.CanConfirm);
        Assert.True(vm.ConfirmCommand.CanExecute(null));

        var requests = vm.BuildRequestLegs();
        Assert.Equal(2, requests.Count);
        Assert.Equal(usdCash.Id, requests[0].PaymentMethodId);
        Assert.Equal(5.00m, requests[0].Amount);
        Assert.Null(requests[0].ReferenceNumber);
        Assert.Equal(pagoMovil.Id, requests[1].PaymentMethodId);
        Assert.Equal(4750m, requests[1].Amount);
        Assert.Equal("12345", requests[1].ReferenceNumber);

        bool? closedWith = null;
        vm.RequestClose += (_, confirmed) => closedWith = confirmed;
        vm.ConfirmCommand.Execute(null);
        Assert.True(closedWith == true);
        Assert.NotNull(vm.Result);
        Assert.Equal(2, vm.Result!.Count);

        vm.RemoveLegCommand.Execute(vm.Legs[0]);
        Assert.Single(vm.Legs);
        Assert.Equal(4750m, vm.AssignedBsS);
        Assert.False(vm.CanConfirm);
        Assert.False(vm.ConfirmCommand.CanExecute(null));
    }

    [Fact]
    public void ChangeDistribution_RequiresReference_BlocksBlankAndShort_AndTrimsOptionalReference()
    {
        var optional = MakeMethod(1, "Efectivo Bs.S", true, "VES");
        var required = MakeMethod(2, "Pago Móvil", false, "VES", requiresReference: true);
        var vm = new ChangeDistributionViewModel(
            new[] { optional, required },
            totalChangeBsS: 1000m,
            totalChangeUsd: 20m,
            exchangeRate: Rate,
            paymentsAreBsSOnly: true);

        vm.SelectedMethod = required;
        vm.AmountText = "300";

        Assert.True(vm.IsReferenceRequired);
        Assert.Contains("Pago Móvil", vm.ReferenceValidationMessage);
        Assert.Contains("referencia", vm.ReferenceValidationMessage);
        Assert.False(vm.CanAddLeg);
        vm.AddLegCommand.Execute(null);
        Assert.Empty(vm.Legs);

        vm.ReferenceText = "1234";
        Assert.False(vm.CanAddLeg);
        Assert.Contains("5", vm.ReferenceValidationMessage);

        vm.ReferenceText = "  99999  ";
        Assert.True(vm.CanAddLeg);
        vm.AddLegCommand.Execute(null);
        var requiredLeg = Assert.Single(vm.Legs);
        Assert.Equal("99999", requiredLeg.ReferenceNumber);

        vm.SelectedMethod = optional;
        Assert.False(vm.IsReferenceRequired);
        vm.AmountText = "200";
        vm.ReferenceText = string.Empty;
        Assert.Null(vm.ReferenceValidationMessage);
        Assert.True(vm.CanAddLeg);
        vm.ReferenceText = "  77777  ";
        Assert.True(vm.CanAddLeg);
        vm.AddLegCommand.Execute(null);

        Assert.Equal(2, vm.Legs.Count);
        Assert.Equal("77777", vm.Legs[1].ReferenceNumber);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ChangeDistribution_DecimalPhysicalAndElectronicAmounts_AreAcceptedWithTwoDecimals(bool isCash)
    {
        var method = MakeMethod(1, isCash ? "Efectivo Bs.S" : "Pago Móvil", isCash, "VES");
        var vm = new ChangeDistributionViewModel(
            new[] { method },
            totalChangeBsS: 512.34m,
            totalChangeUsd: 14.04m,
            exchangeRate: 36.50m,
            paymentsAreBsSOnly: true);

        vm.AmountText = "512,34";
        Assert.True(vm.CanAddLeg);
        vm.AddLegCommand.Execute(null);

        var leg = Assert.Single(vm.Legs);
        Assert.Equal(512.34m, leg.Amount);
        Assert.Equal(512.34m, leg.AmountBsS);
        Assert.True(vm.CanConfirm);
    }

    [Fact]
    public void ChangeDistribution_DecimalUsdCashAmount_ConvertsAtRateAndAllowsConfirmWithinTolerance()
    {
        var usdCash = MakeMethod(4, "Efectivo USD", true, "USD");
        var vm = new ChangeDistributionViewModel(
            new[] { usdCash },
            totalChangeBsS: 512.34m,
            totalChangeUsd: 14.04m,
            exchangeRate: 36.50m,
            paymentsAreBsSOnly: false);

        vm.SelectedMethod = usdCash;
        Assert.Equal(14.04m, DesktopMoneyParser.ParseOrZero(vm.AmountText));
        Assert.True(vm.CanAddLeg);
        vm.AddLegCommand.Execute(null);

        var leg = Assert.Single(vm.Legs);
        Assert.Equal(14.04m, leg.Amount);
        Assert.Equal(512.46m, leg.AmountBsS);
        Assert.True(vm.CanConfirm);
    }

    [Fact]
    public void ChangeDistribution_BlankZeroInvalidOrOverAssignedAmount_IsRejectedWithSpanishMessages()
    {
        var method = MakeMethod(1, "Efectivo Bs.S", true, "VES");
        var vm = new ChangeDistributionViewModel(
            new[] { method },
            totalChangeBsS: 1000m,
            totalChangeUsd: 20m,
            exchangeRate: Rate,
            paymentsAreBsSOnly: true);

        vm.AmountText = string.Empty;
        Assert.False(vm.CanAddLeg);
        Assert.Contains("monto", vm.AmountValidationMessage);
        vm.AddLegCommand.Execute(null);
        Assert.Empty(vm.Legs);

        vm.AmountText = "0";
        Assert.False(vm.CanAddLeg);
        Assert.Contains("mayor a cero", vm.AmountValidationMessage);

        vm.AmountText = "abc";
        Assert.False(vm.CanAddLeg);
        Assert.Contains("válido", vm.AmountValidationMessage);

        vm.AmountText = "-5";
        Assert.False(vm.CanAddLeg);
        Assert.Contains("mayor a cero", vm.AmountValidationMessage);

        vm.AmountText = "1001.01";
        Assert.False(vm.CanAddLeg);
        Assert.Contains("excede", vm.AmountValidationMessage);
        vm.AddLegCommand.Execute(null);
        Assert.Empty(vm.Legs);

        vm.AmountText = "1001.00";
        Assert.True(vm.CanAddLeg);
        Assert.Null(vm.AmountValidationMessage);
    }

    [Fact]
    public void ChangeDistribution_Confirm_RequiresAtLeastOneLegAndAssignedWithinTolerance()
    {
        var method = MakeMethod(1, "Efectivo Bs.S", true, "VES");
        var vm = new ChangeDistributionViewModel(
            new[] { method },
            totalChangeBsS: 1000m,
            totalChangeUsd: 20m,
            exchangeRate: Rate,
            paymentsAreBsSOnly: true);

        Assert.False(vm.CanConfirm);
        Assert.False(vm.ConfirmCommand.CanExecute(null));

        vm.AmountText = "500";
        vm.AddLegCommand.Execute(null);
        Assert.False(vm.CanConfirm);

        // Efectivo físico Bs.S: se admite hasta 1.00 Bs.S de faltante de redondeo.
        vm.AmountText = "499.00";
        Assert.True(vm.CanAddLeg);
        vm.AddLegCommand.Execute(null);
        Assert.Equal(999.00m, vm.AssignedBsS);
        Assert.True(vm.CanConfirm);

        var outside = new ChangeDistributionViewModel(
            new[] { method },
            totalChangeBsS: 1000m,
            totalChangeUsd: 20m,
            exchangeRate: Rate,
            paymentsAreBsSOnly: true);
        outside.AmountText = "998.99";
        Assert.True(outside.CanAddLeg);
        outside.AddLegCommand.Execute(null);
        Assert.False(outside.CanConfirm);
    }

    // ── CheckoutViewModel: decimales, trigger, cancelación, idempotencia ──

    [Fact]
    public async Task Checkout_PhysicalCashTender_AcceptsTwoDecimals_WithoutIntegerCoercion()
    {
        var sales = new Mock<ISalesService>();
        var local = MakeMethod(1, "Efectivo Bs.S", true, "VES");
        using var vm = CreateCheckout(sales, null, new[] { local }, totalUsd: 10m);
        await AwaitPreviewAsync(vm);

        vm.SelectedMethod = local;
        vm.AmountBsSText = "125,75";
        Assert.True(vm.CanAddPayment);
        Assert.Equal(2.52m, vm.AmountUsdPreview);

        vm.AddPaymentCommand.Execute(null);

        var payment = Assert.Single(vm.Payments);
        Assert.Equal(125.75m, payment.Dto.AmountBsS);
        Assert.Equal(125.75m, payment.AmountBsS);
    }

    [Fact]
    public async Task Checkout_PaymentsAreBsSOnly_DetectsLocalAndUsdTenders()
    {
        var sales = new Mock<ISalesService>();
        var local = MakeMethod(1, "Efectivo Bs.S", true, "VES");
        var usd = MakeMethod(2, "Efectivo USD", true, "USD");
        using var vm = CreateCheckout(sales, null, new[] { local, usd }, totalUsd: 20m);
        await AwaitPreviewAsync(vm);

        AddPayment(vm, local, "200");
        await AwaitPreviewAsync(vm);
        Assert.True(vm.PaymentsAreBsSOnly);

        AddPayment(vm, usd, "5");
        await AwaitPreviewAsync(vm);
        Assert.Equal(2, vm.Payments.Count);
        Assert.False(vm.PaymentsAreBsSOnly);
    }

    [Fact]
    public async Task Checkout_AutoEnabled_BsSOnlyWithChange_OpensModal_AndSendsReturnedLegsToCompleteSale()
    {
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var local = MakeMethod(1, "Efectivo Bs.S", true, "VES");
        var expectedLegs = new List<ChangeLegRequestDto>
        {
            new() { PaymentMethodId = local.Id, Amount = 100m }
        };
        IReadOnlyList<ChangeLegRequestDto>? capturedLegs = null;
        dialog.Setup(d => d.ShowChangeDistributionDialogAsync(It.IsAny<ChangeDistributionViewModel>()))
            .Callback<ChangeDistributionViewModel>(vm => Assert.True(vm.PaymentsAreBsSOnly))
            .ReturnsAsync(expectedLegs);
        sales.Setup(s => s.CompleteSaleAsync(
                It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<IEnumerable<SalePaymentDto>>(),
                It.IsAny<decimal>(), It.IsAny<int?>(), It.IsAny<bool>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<ChangeLegRequestDto>?>()))
            .Callback<int, decimal, IEnumerable<SalePaymentDto>, decimal, int?, bool, string?, CancellationToken, IReadOnlyList<ChangeLegRequestDto>?>(
                (_, _, _, _, _, _, _, _, legs) => capturedLegs = legs)
            .ReturnsAsync(321);

        using var vm = CreateCheckout(
            sales, dialog, new[] { local }, totalUsd: 10m, changeDueBsS: 100m, autoBsSChangeEnabled: true);
        await AwaitPreviewAsync(vm);
        AddPayment(vm, local, "500");
        await AwaitPreviewAsync(vm);

        Assert.True(vm.HasChange);
        Assert.True(vm.PaymentsAreBsSOnly);
        Assert.True(vm.CanFinalize);

        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        Assert.Equal(expectedLegs, capturedLegs);
        dialog.Verify(d => d.ShowChangeDistributionDialogAsync(It.IsAny<ChangeDistributionViewModel>()), Times.Once);
        dialog.Verify(d => d.CloseCurrentModal(321), Times.Once);
    }

    [Fact]
    public async Task Checkout_AutoDisabled_BsSOnlyWithChange_OpensModal_AndSendsReturnedLegsToCompleteSale()
    {
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var local = MakeMethod(1, "Efectivo Bs.S", true, "VES");
        var pagoMovil = MakeMethod(2, "Pago Móvil", false, "VES", requiresReference: true);
        var expectedLegs = new List<ChangeLegRequestDto>
        {
            new() { PaymentMethodId = local.Id, Amount = 100m, ReferenceNumber = "10010" }
        };
        ChangeDistributionViewModel? capturedDialogVm = null;
        dialog.Setup(d => d.ShowChangeDistributionDialogAsync(It.IsAny<ChangeDistributionViewModel>()))
            .Callback<ChangeDistributionViewModel>(modalVm => capturedDialogVm = modalVm)
            .Returns(() => Task.FromResult<IReadOnlyList<ChangeLegRequestDto>?>(expectedLegs));
        IReadOnlyList<ChangeLegRequestDto>? capturedLegs = null;
        sales.Setup(s => s.CompleteSaleAsync(
                It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<IEnumerable<SalePaymentDto>>(),
                It.IsAny<decimal>(), It.IsAny<int?>(), It.IsAny<bool>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<ChangeLegRequestDto>?>()))
            .Callback<int, decimal, IEnumerable<SalePaymentDto>, decimal, int?, bool, string?, CancellationToken, IReadOnlyList<ChangeLegRequestDto>?>(
                (_, _, _, _, _, _, _, _, legs) => capturedLegs = legs)
            .ReturnsAsync(401);

        using var vm = CreateCheckout(
            sales, dialog, new[] { local, pagoMovil }, totalUsd: 10m, changeDueBsS: 100m, autoBsSChangeEnabled: false);
        await AwaitPreviewAsync(vm);
        AddPayment(vm, local, "500");
        await AwaitPreviewAsync(vm);

        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        Assert.NotNull(capturedDialogVm);
        Assert.True(capturedDialogVm!.PaymentsAreBsSOnly);
        Assert.Equal(new[] { local, pagoMovil }, capturedDialogVm.Methods);
        Assert.Equal(100m, capturedDialogVm.TotalChangeBsS);
        Assert.Equal(2m, capturedDialogVm.TotalChangeUsd);
        Assert.Equal(Rate, capturedDialogVm.ExchangeRate);

        Assert.NotNull(capturedLegs);
        var leg = Assert.Single(capturedLegs!);
        Assert.Equal(local.Id, leg.PaymentMethodId);
        Assert.Equal(100m, leg.Amount);
        Assert.Equal("10010", leg.ReferenceNumber);
        dialog.Verify(d => d.CloseCurrentModal(401), Times.Once);
    }

    [Fact]
    public async Task Checkout_UsdTender_AutoEnabledWithChange_OpensModal_AndCancelAbortsWithoutCompleting()
    {
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var local = MakeMethod(1, "Efectivo Bs.S", true, "VES");
        var usd = MakeMethod(2, "Efectivo USD", true, "USD");
        ChangeDistributionViewModel? capturedDialogVm = null;
        dialog.Setup(d => d.ShowChangeDistributionDialogAsync(It.IsAny<ChangeDistributionViewModel>()))
            .Callback<ChangeDistributionViewModel>(modalVm => capturedDialogVm = modalVm)
            .Returns(() => Task.FromResult<IReadOnlyList<ChangeLegRequestDto>?>(null));

        using var vm = CreateCheckout(
            sales, dialog, new[] { local, usd }, totalUsd: 10m, changeDueBsS: 100m, autoBsSChangeEnabled: true);
        await AwaitPreviewAsync(vm);
        AddPayment(vm, usd, "10");
        await AwaitPreviewAsync(vm);

        Assert.True(vm.HasChange);
        Assert.False(vm.PaymentsAreBsSOnly);
        Assert.True(vm.CanFinalize);

        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        sales.Verify(s => s.CompleteSaleAsync(
            It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<IEnumerable<SalePaymentDto>>(),
            It.IsAny<decimal>(), It.IsAny<int?>(), It.IsAny<bool>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<ChangeLegRequestDto>?>()), Times.Never);
        dialog.Verify(d => d.CloseCurrentModal(It.IsAny<object?>()), Times.Never);
        Assert.NotNull(capturedDialogVm);
        Assert.False(capturedDialogVm!.PaymentsAreBsSOnly);
        Assert.Contains(capturedDialogVm.Methods, method => method.Id == usd.Id);
        Assert.Contains(capturedDialogVm.Methods, method => method.Id == local.Id);
        Assert.False(vm.IsProcessing);
        Assert.True(vm.HasChange);
        Assert.True(vm.CanFinalize);
        Assert.True(vm.FinalizeSaleCommand.CanExecute(null));
        Assert.Single(vm.Payments);
    }

    [Fact]
    public async Task Checkout_UsdTender_WithLegs_CompletesWithLegs_AndSamePayloadRetryReusesIdempotencyKey()
    {
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var local = MakeMethod(1, "Efectivo Bs.S", true, "VES");
        var usd = MakeMethod(2, "Efectivo USD", true, "USD");
        var legs = new List<ChangeLegRequestDto>
        {
            new() { PaymentMethodId = usd.Id, Amount = 1m, ReferenceNumber = null },
            new() { PaymentMethodId = local.Id, Amount = 50m, ReferenceNumber = "50050" }
        };
        int dialogCalls = 0;
        dialog.Setup(d => d.ShowChangeDistributionDialogAsync(It.IsAny<ChangeDistributionViewModel>()))
            .Callback<ChangeDistributionViewModel>(_ => dialogCalls++)
            .Returns(() => Task.FromResult<IReadOnlyList<ChangeLegRequestDto>?>(legs));
        var keys = new List<string?>();
        var capturedLegs = new List<IReadOnlyList<ChangeLegRequestDto>?>();
        int completeCalls = 0;
        sales.Setup(s => s.CompleteSaleAsync(
                It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<IEnumerable<SalePaymentDto>>(),
                It.IsAny<decimal>(), It.IsAny<int?>(), It.IsAny<bool>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<ChangeLegRequestDto>?>()))
            .Callback<int, decimal, IEnumerable<SalePaymentDto>, decimal, int?, bool, string?, CancellationToken, IReadOnlyList<ChangeLegRequestDto>?>(
                (_, _, _, _, _, _, key, _, changeLegs) =>
                {
                    completeCalls++;
                    keys.Add(key);
                    capturedLegs.Add(changeLegs);
                    if (completeCalls == 1)
                    {
                        throw new HttpRequestException("network");
                    }
                })
            .ReturnsAsync(77);
        sales.Setup(s => s.GetSaleAsync(It.IsAny<int>()))
            .ReturnsAsync(new SaleDto { Id = 42, Status = "Pending" });

        using var vm = CreateCheckout(
            sales, dialog, new[] { local, usd }, totalUsd: 10m, changeDueBsS: 100m, autoBsSChangeEnabled: true);
        await AwaitPreviewAsync(vm);
        AddPayment(vm, usd, "10");
        await AwaitPreviewAsync(vm);

        await vm.FinalizeSaleCommand.ExecuteAsync(null);
        Assert.Single(keys);
        dialog.Verify(d => d.CloseCurrentModal(It.IsAny<object?>()), Times.Never);

        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        Assert.Equal(2, dialogCalls);
        Assert.Equal(2, completeCalls);
        Assert.False(string.IsNullOrWhiteSpace(keys[0]));
        Assert.Equal(keys[0], keys[1]);
        Assert.All(capturedLegs, captured => Assert.Same(legs, captured!));
        dialog.Verify(d => d.CloseCurrentModal(77), Times.Once);
    }

    [Fact]
    public async Task Checkout_UsdTender_ChangingChangeLegs_RotatesIdempotencyKey()
    {
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var local = MakeMethod(1, "Efectivo Bs.S", true, "VES");
        var usd = MakeMethod(2, "Efectivo USD", true, "USD");
        var legsA = new List<ChangeLegRequestDto>
        {
            new() { PaymentMethodId = local.Id, Amount = 100m, ReferenceNumber = "11111" }
        };
        var legsB = new List<ChangeLegRequestDto>
        {
            new() { PaymentMethodId = local.Id, Amount = 100m, ReferenceNumber = "22222" }
        };
        var batches = new Queue<IReadOnlyList<ChangeLegRequestDto>>(new IReadOnlyList<ChangeLegRequestDto>[] { legsA, legsB });
        dialog.Setup(d => d.ShowChangeDistributionDialogAsync(It.IsAny<ChangeDistributionViewModel>()))
            .Returns(() => Task.FromResult<IReadOnlyList<ChangeLegRequestDto>?>(batches.Dequeue()));
        var keys = new List<string?>();
        int completeCalls = 0;
        sales.Setup(s => s.CompleteSaleAsync(
                It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<IEnumerable<SalePaymentDto>>(),
                It.IsAny<decimal>(), It.IsAny<int?>(), It.IsAny<bool>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<ChangeLegRequestDto>?>()))
            .Callback<int, decimal, IEnumerable<SalePaymentDto>, decimal, int?, bool, string?, CancellationToken, IReadOnlyList<ChangeLegRequestDto>?>(
                (_, _, _, _, _, _, key, _, _) =>
                {
                    completeCalls++;
                    keys.Add(key);
                    if (completeCalls == 1)
                    {
                        throw new HttpRequestException("network");
                    }
                })
            .ReturnsAsync(78);
        sales.Setup(s => s.GetSaleAsync(It.IsAny<int>()))
            .ReturnsAsync(new SaleDto { Id = 42, Status = "Pending" });

        using var vm = CreateCheckout(
            sales, dialog, new[] { local, usd }, totalUsd: 10m, changeDueBsS: 100m, autoBsSChangeEnabled: true);
        await AwaitPreviewAsync(vm);
        AddPayment(vm, usd, "10");
        await AwaitPreviewAsync(vm);

        await vm.FinalizeSaleCommand.ExecuteAsync(null);
        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        Assert.Equal(2, keys.Count);
        Assert.False(string.IsNullOrWhiteSpace(keys[0]));
        Assert.NotEqual(keys[0], keys[1]);
        dialog.Verify(d => d.CloseCurrentModal(78), Times.Once);
    }

    [Fact]
    public async Task Checkout_DuringChangeModal_BlocksDoubleConfirm()
    {
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var local = MakeMethod(1, "Efectivo Bs.S", true, "VES");
        var modalStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var modalResult = new TaskCompletionSource<IReadOnlyList<ChangeLegRequestDto>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.Setup(d => d.ShowChangeDistributionDialogAsync(It.IsAny<ChangeDistributionViewModel>()))
            .Callback<ChangeDistributionViewModel>(_ => modalStarted.TrySetResult(true))
            .Returns(() => modalResult.Task);
        sales.Setup(s => s.CompleteSaleAsync(
                It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<IEnumerable<SalePaymentDto>>(),
                It.IsAny<decimal>(), It.IsAny<int?>(), It.IsAny<bool>(), It.IsAny<string?>(),
                It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<ChangeLegRequestDto>?>()))
            .ReturnsAsync(79);

        using var vm = CreateCheckout(
            sales, dialog, new[] { local }, totalUsd: 10m, changeDueBsS: 100m, autoBsSChangeEnabled: false);
        await AwaitPreviewAsync(vm);
        AddPayment(vm, local, "500");
        await AwaitPreviewAsync(vm);

        Task finalize = vm.FinalizeSaleCommand.ExecuteAsync(null);
        await modalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(vm.IsProcessing);
        Assert.False(vm.FinalizeSaleCommand.CanExecute(null));

        modalResult.SetResult(new List<ChangeLegRequestDto>
        {
            new() { PaymentMethodId = local.Id, Amount = 100m, ReferenceNumber = null }
        });
        await finalize;

        Assert.False(vm.IsProcessing);
        sales.Verify(s => s.CompleteSaleAsync(
            It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<IEnumerable<SalePaymentDto>>(),
            It.IsAny<decimal>(), It.IsAny<int?>(), It.IsAny<bool>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<ChangeLegRequestDto>?>()), Times.Once);
        dialog.Verify(d => d.CloseCurrentModal(79), Times.Once);
    }

    // ── Contratos HTTP / payload / DTO ─────────────────────────────────────

    [Fact]
    public async Task SalesService_CompleteSaleAsync_SerializesChangeLegsCamelCaseInPayload()
    {
        var handler = new StubHttpHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("123")
        }));
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var service = new SalesService(client);

        int invoice = await service.CompleteSaleAsync(
            42,
            36.5m,
            new[] { new SalePaymentDto(1, 10m, 365m, null) },
            roundingAdjustment: 0.35m,
            cashierId: 7,
            isPendingPickup: false,
            idempotencyKey: "key-1",
            changeLegs: new[]
            {
                new ChangeLegRequestDto { PaymentMethodId = 3, Amount = 512.34m, ReferenceNumber = "123456" }
            });

        Assert.Equal(123, invoice);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/api/sales/42/complete", request.PathAndQuery);
        Assert.Equal("key-1", request.IdempotencyKey);
        Assert.NotNull(request.Body);
        using var doc = JsonDocument.Parse(request.Body!);
        var root = doc.RootElement;
        Assert.True(root.TryGetProperty("payments", out _));
        Assert.True(root.TryGetProperty("exchangeRate", out _));
        var changeLegs = root.GetProperty("changeLegs");
        Assert.Equal(JsonValueKind.Array, changeLegs.ValueKind);
        var leg = changeLegs[0];
        Assert.Equal(3, leg.GetProperty("paymentMethodId").GetInt32());
        Assert.Equal(512.34m, leg.GetProperty("amount").GetDecimal());
        Assert.Equal("123456", leg.GetProperty("referenceNumber").GetString());
    }

    [Fact]
    public async Task SettingsService_AutoBsSChangeEndpoints_UseExpectedRoutesAndCamelCaseJson()
    {
        var responses = new Queue<HttpResponseMessage>(new[]
        {
            JsonResponse("""{"autoBsSChangeEnabled":false}"""),
            JsonResponse("{}"),
            JsonResponse("""{"autoBsSChangeEnabled":true}""")
        });
        var handler = new StubHttpHandler(_ => Task.FromResult(responses.Dequeue()));
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var service = new SettingsService(client);

        Assert.False(await service.GetAutoBsSChangeEnabledAsync());
        Assert.True(await service.GetAutoBsSChangeEnabledAsync());
        await service.SetAutoBsSChangeEnabledAsync(true);

        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Equal("/api/settings/auto-bss-change-enabled", handler.Requests[0].PathAndQuery);
        Assert.Equal(HttpMethod.Get, handler.Requests[1].Method);
        Assert.Equal("/api/settings/auto-bss-change-enabled", handler.Requests[1].PathAndQuery);
        Assert.Equal(HttpMethod.Put, handler.Requests[2].Method);
        Assert.Equal("/api/settings/auto-bss-change-enabled", handler.Requests[2].PathAndQuery);
        Assert.NotNull(handler.Requests[2].Body);
        using var doc = JsonDocument.Parse(handler.Requests[2].Body!);
        Assert.True(doc.RootElement.GetProperty("autoBsSChangeEnabled").GetBoolean());
    }

    [Fact]
    public async Task SalesService_CompleteSaleAsync_On400ProblemDetails_SurfacesDetailMessage()
    {
        const string detail = "Los pagos en Bs.S solo permiten entregar vuelto en métodos en Bs.S.";
        var handler = new StubHttpHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                $$"""{"title":"Bad Request","status":400,"detail":"{{detail}}"}""",
                Encoding.UTF8,
                "application/problem+json")
        }));
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var service = new SalesService(client);

        var ex = await Assert.ThrowsAsync<SaleCheckoutUnprocessableException>(() =>
            service.CompleteSaleAsync(42, 36.5m, Array.Empty<SalePaymentDto>(), idempotencyKey: "key-400"));

        Assert.Equal(detail, ex.Message);
    }

    [Fact]
    public void CheckoutPreviewClientDto_DefaultsAutoBsSChangeEnabledToTrue_AndAcceptsFalse()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var defaults = JsonSerializer.Deserialize<CheckoutPreviewClientDto>("{}", options);
        var disabled = JsonSerializer.Deserialize<CheckoutPreviewClientDto>("""{"autoBsSChangeEnabled":false}""", options);

        Assert.True(defaults!.AutoBsSChangeEnabled);
        Assert.False(disabled!.AutoBsSChangeEnabled);
    }

    [Fact]
    public void SaleHistoryDto_DeserializesChangeBreakdownContractCamelCase()
    {
        const string json = """
        {
          "id": 7,
          "changeLegs": [
            { "methodName": "Efectivo USD", "currencyCode": "USD", "amountBsS": 50.00, "amountUSD": 1.00, "reference": "R-1", "isCash": true }
          ],
          "totalChangeBsS": 50.00,
          "totalChangeUSD": 1.00
        }
        """;

        var dto = JsonSerializer.Deserialize<SaleHistoryDto>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.NotNull(dto);
        var leg = Assert.Single(dto!.ChangeLegs);
        Assert.Equal("Efectivo USD", leg.MethodName);
        Assert.Equal("USD", leg.CurrencyCode);
        Assert.Equal(50m, leg.AmountBsS);
        Assert.Equal(1m, leg.AmountUSD);
        Assert.Equal("R-1", leg.Reference);
        Assert.True(leg.IsCash);
        Assert.Equal(50m, dto.TotalChangeBsS);
        Assert.Equal(1m, dto.TotalChangeUSD);
    }

    // ── Ajustes: ViewModel ─────────────────────────────────────────────────

    [Fact]
    public async Task SettingsViewModel_LoadsAndTogglesAutoBsSChange_AndRevertsOnErrorAndResetsOnLogout()
    {
        var previousFormat = CurrencyDisplay.Current;
        try
        {
            var payments = new Mock<IPaymentService>();
            payments.Setup(p => p.GetAllMethodsAsync()).ReturnsAsync(new List<PaymentMethodDto>());
            var settings = new Mock<ISettingsService>();
            settings.Setup(s => s.GetTimeZoneAsync()).ReturnsAsync(string.Empty);
            settings.Setup(s => s.GetCurrencyFormatAsync()).ReturnsAsync("Venezuelan");
            settings.Setup(s => s.GetAllowNegativeStockAsync()).ReturnsAsync(false);
            settings.Setup(s => s.GetAutoBsSChangeEnabledAsync()).ReturnsAsync(false);
            settings.Setup(s => s.GetManualPriceOverridePolicyAsync()).ReturnsAsync(new ManualPriceOverridePolicyDto());
            settings.Setup(s => s.GetPricingPoliciesAsync()).ReturnsAsync(new PricingPoliciesDto());
            settings.Setup(s => s.GetCashAdvanceCommissionAsync()).ReturnsAsync(new CashAdvanceCommissionSettingsDto());
            settings.Setup(s => s.GetAdvanceExpirationDaysAsync()).ReturnsAsync(0);
            settings.Setup(s => s.GetReturnWindowDaysAsync()).ReturnsAsync(0);
            var dialog = new Mock<IDialogService>();
            using var vm = new SettingsViewModel(payments.Object, settings.Object, dialogService: dialog.Object);

            await vm.EnsureLoadedAsync();
            Assert.False(vm.AutoBsSChangeEnabled);
            settings.Verify(s => s.GetAutoBsSChangeEnabledAsync(), Times.Once);

            vm.AutoBsSChangeEnabled = true;
            await vm.ToggleAutoBsSChangeEnabledCommand.ExecuteAsync(null);
            settings.Verify(s => s.SetAutoBsSChangeEnabledAsync(true), Times.Once);
            Assert.True(vm.AutoBsSChangeEnabled);

            vm.AutoBsSChangeEnabled = false;
            settings.Setup(s => s.SetAutoBsSChangeEnabledAsync(false)).ThrowsAsync(new HttpRequestException("sin conexión"));
            await vm.ToggleAutoBsSChangeEnabledCommand.ExecuteAsync(null);
            Assert.True(vm.AutoBsSChangeEnabled);
            dialog.Verify(d => d.ShowError("Vuelto Bs.S", It.IsAny<string>()), Times.Once);

            vm.AutoBsSChangeEnabled = false;
            vm.ResetForLogout();
            Assert.True(vm.AutoBsSChangeEnabled);
        }
        finally
        {
            CurrencyDisplay.Current = previousFormat;
        }
    }

    // ── Historial: proyección y detalle ────────────────────────────────────

    [Fact]
    public void OrderDetailProjection_MapsChangeLegsAndTotals_ForSharedDrawer()
    {
        WithDualProfile(() =>
        {
            var sale = new SaleHistoryDto
            {
                Id = 5,
                InvoiceNumber = 5,
                Status = "Completed",
                AppliedRate = Rate,
                TotalUSD = 10m,
                TotalBsS = 500m,
                ChangeLegs = new List<SaleChangeLegDto>
                {
                    new() { MethodName = "Efectivo USD", CurrencyCode = "USD", AmountBsS = 50m, AmountUSD = 1m, IsCash = true },
                    new() { MethodName = "Pago Móvil", CurrencyCode = "VES", AmountBsS = 50m, AmountUSD = 1m, Reference = " 31313 ", IsCash = false }
                },
                TotalChangeBsS = 100m,
                TotalChangeUSD = 2m
            };

            var model = OrderDetailProjection.FromCompletedSale(sale);

            Assert.True(model.HasChangeBreakdown);
            Assert.Equal("Recibido", model.PaymentsSectionTitle);
            Assert.Equal("Total Factura", model.PrimaryTotalLabel);
            Assert.Equal("Bs.S 100,00", model.ChangeTotalFormatted);
            Assert.Equal("$ 2,00", model.ChangeTotalUsdFormatted);
            Assert.Equal(2, model.ChangeLegs.Count);
            Assert.Equal("$ 1,00", model.ChangeLegs[0].AmountFormatted);
            Assert.Equal("Efectivo", model.ChangeLegs[0].MethodTypeLabel);
            Assert.Null(model.ChangeLegs[0].Reference);
            Assert.Equal("Bs.S 50,00", model.ChangeLegs[1].AmountFormatted);
            Assert.Equal("31313", model.ChangeLegs[1].Reference);
            Assert.Equal("Electrónico", model.ChangeLegs[1].MethodTypeLabel);

            var plain = OrderDetailProjection.FromCompletedSale(new SaleHistoryDto { Status = "Completed" });
            Assert.False(plain.HasChangeBreakdown);
            Assert.Equal("Desglose de pagos", plain.PaymentsSectionTitle);
        });
    }

    [Fact]
    public async Task SalesHistoryViewModel_DetailChangeLegs_AreExposedAndProjectedIntoDetailModel()
    {
        var sales = new Mock<ISalesService>();
        var detail = new SaleHistoryDto
        {
            Id = 55,
            InvoiceNumber = 1055,
            Status = "Completed",
            Date = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc),
            AppliedRate = Rate,
            TotalUSD = 10m,
            TotalBsS = 500m,
            Payments = new List<PaymentDetailDto>
            {
                new() { MethodName = "Efectivo USD", AmountBsS = 600m, Reference = "44444" }
            },
            ChangeLegs = new List<SaleChangeLegDto>
            {
                new() { MethodName = "Efectivo USD", CurrencyCode = "USD", AmountBsS = 50m, AmountUSD = 1m, IsCash = true },
                new() { MethodName = "Pago Móvil", CurrencyCode = "VES", AmountBsS = 50m, AmountUSD = 1m, Reference = "31313", IsCash = false }
            },
            TotalChangeBsS = 100m,
            TotalChangeUSD = 2m
        };
        sales.Setup(s => s.GetSaleHistoryDetailAsync(55, It.IsAny<CancellationToken>()))
            .ReturnsAsync(detail);

        using var vm = new SalesHistoryViewModel(sales.Object, act => act());
        vm.SelectedSale = new SaleHistoryDto
        {
            Id = 55,
            InvoiceNumber = 1055,
            Status = "Completed",
            AppliedRate = Rate,
            TotalUSD = 10m,
            TotalBsS = 500m
        };

        for (int i = 0; i < 150 && vm.DetailModel is not { HasChangeBreakdown: true }; i++)
        {
            await Task.Delay(20);
        }

        Assert.Equal(100m, vm.DetailTotalChangeBsS);
        Assert.Equal(2m, vm.DetailTotalChangeUSD);
        Assert.Equal(2, vm.SelectedSaleChangeLegs.Count);
        var model = vm.DetailModel;
        Assert.NotNull(model);
        Assert.True(model!.HasChangeBreakdown);
        Assert.Equal("Recibido", model.PaymentsSectionTitle);
        Assert.Equal(2, model.ChangeLegs.Count);
        Assert.Equal("Efectivo USD", model.ChangeLegs[0].MethodName);
        Assert.Equal("Efectivo", model.ChangeLegs[0].MethodTypeLabel);
        Assert.Equal("Pago Móvil", model.ChangeLegs[1].MethodName);
        Assert.Equal("31313", model.ChangeLegs[1].Reference);
        Assert.Equal("Electrónico", model.ChangeLegs[1].MethodTypeLabel);
    }

    [Fact]
    public void SharedDetailControl_AndSettingsView_ExposeChangeBreakdownAndToggleCopy()
    {
        var controlXaml = ReadRepoFile("Desktop.Client", "Views", "Shared", "OrderDetailSlideOverControl.xaml");
        Assert.Contains("ChangeBreakdownSection", controlXaml, StringComparison.Ordinal);
        Assert.Contains("Vuelto entregado", controlXaml, StringComparison.Ordinal);
        Assert.Contains("PaymentsSectionTitle", controlXaml, StringComparison.Ordinal);
        Assert.Contains("Total Factura", controlXaml, StringComparison.Ordinal);

        var settingsXaml = ReadRepoFile("Desktop.Client", "Views", "SettingsView.xaml");
        Assert.Contains("Automatizar vuelto para pagos en Bs.S", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("Los pagos que involucren USD siempre abrirán el modal de vuelto.", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("ToggleAutoBsSChangeEnabledCommand", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("AutoBsSChangeEnabled", settingsXaml, StringComparison.Ordinal);

        var dialogXaml = ReadRepoFile("Desktop.Client", "Views", "ChangeDistributionDialog.xaml");
        Assert.Contains("Confirmar vuelto y finalizar", dialogXaml, StringComparison.Ordinal);
        Assert.Contains("TOTAL VUELTO", dialogXaml, StringComparison.Ordinal);
        Assert.Contains("ASIGNADO", dialogXaml, StringComparison.Ordinal);
        Assert.Contains("RESTANTE", dialogXaml, StringComparison.Ordinal);
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _handler;

        public StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        public List<CapturedHttpRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            string? idempotencyKey = request.Headers.TryGetValues("Idempotency-Key", out var values)
                ? values.FirstOrDefault()
                : null;
            Requests.Add(new CapturedHttpRequest(
                request.Method,
                request.RequestUri?.PathAndQuery ?? string.Empty,
                body,
                idempotencyKey));
            return await _handler(request);
        }
    }

    private sealed record CapturedHttpRequest(
        HttpMethod Method,
        string PathAndQuery,
        string? Body,
        string? IdempotencyKey);
}
