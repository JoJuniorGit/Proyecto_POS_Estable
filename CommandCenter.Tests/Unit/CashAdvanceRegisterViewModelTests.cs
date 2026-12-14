using System.Collections.Generic;
using Core.DTOs;
using Core.Helpers;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Presentación del resumen financiero y del pie del registro de avances: fallback local sin
/// comisión y guía neutra mientras no hay un error real de validación.
/// </summary>
[Xunit.Collection(CommandCenter.Tests.CurrencyDisplayStateCollection.Name)]
public class CashAdvanceRegisterViewModelTests
{
    private static List<PaymentMethodDto> ElectronicMethods() => new()
    {
        new PaymentMethodDto { Id = 1, Name = "Pago Móvil", IsCash = false, DisplayOrder = 1 }
    };

    private static void ApplyDualProfile()
    {
        CurrencyDisplay.SetMonetaryProfile(new MonetaryProfileDto
        {
            Mode = MonetaryMode.Dual,
            PrimaryCurrencyCode = "USD",
            PrimaryCurrencySymbol = "$",
            SecondaryCurrencyCode = "VES",
            SecondaryCurrencySymbol = "Bs.S",
            IsConfigured = true
        });
    }

    [Fact]
    public void InitialState_ShowsNeutralGuideAndZeroLocalDisplays()
    {
        var previousFormat = CurrencyDisplay.Current;

        try
        {
            CurrencyDisplay.Current = MoneyDisplayFormat.Venezuelan;
            ApplyDualProfile();

            var vm = new CashAdvanceRegisterViewModel(ElectronicMethods(), availableCashLocal: 7500m, exchangeRate: 50m);

            Assert.Equal("+ Bs.S 0,00", vm.CommissionAmountDisplay);
            Assert.Equal("Bs.S 0,00", vm.TotalToChargeLocalDisplay);
            Assert.Equal("Guide", vm.FooterStatusState);
            Assert.Equal("Ingrese un monto mayor a cero.", vm.FooterStatusText);
            Assert.False(vm.HasError);
            Assert.Equal(string.Empty, vm.ErrorMessage);
        }
        finally
        {
            CurrencyDisplay.Current = previousFormat;
            CurrencyDisplay.SetMonetaryProfile(null);
        }
    }

    [Fact]
    public void AmountAboveAvailableCash_SetsErrorFooterAndMessage()
    {
        var vm = new CashAdvanceRegisterViewModel(ElectronicMethods(), availableCashLocal: 1000m, exchangeRate: 50m);

        vm.RequestedAmountBsS = 1500m;

        Assert.Equal("Error", vm.FooterStatusState);
        Assert.True(vm.HasError);
        Assert.False(string.IsNullOrWhiteSpace(vm.ErrorMessage));
        Assert.Equal(vm.ErrorMessage, vm.FooterStatusText);
    }
}
