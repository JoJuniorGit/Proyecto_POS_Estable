using System.Linq;
using Core.DTOs;
using Core.Helpers;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Rediseño enterprise de los modales de caja chica (24-gasto / 23-anular): la píldora de sesión,
/// los contadores visibles, la franja de equivalencia y la segunda moneda dependen del estado
/// presentacional del ViewModel y del perfil monetario vigente.
/// </summary>
[Collection(CurrencyDisplayStateCollection.Name)]
public class PettyCashDialogRedesignTests
{
    private const string DualPrimaryCode = "USD";
    private const string DualPrimarySymbol = "$";
    private const string DualSecondaryCode = "VES";
    private const string DualSecondarySymbol = "Bs.S";

    private static PettyCashExpenseDialogViewModel NewExpenseDialog(
        int sessionId = 14,
        decimal exchangeRate = 50m) =>
        new(
            new Mock<ICashDrawerService>().Object,
            new Mock<IDialogService>().Object,
            sessionId,
            exchangeRate);

    private static PettyCashCancelDialogViewModel NewCancelDialog() =>
        new(
            new Mock<ICashDrawerService>().Object,
            new Mock<IDialogService>().Object,
            new PettyCashExpenseClientDto
            {
                Id = 7,
                VoucherNumber = 14,
                SessionId = 3,
                Currency = PettyCashCurrencyClient.BsS,
                Category = PettyCashCategoryClient.MantenimientoReparaciones,
                AmountBsS = 350m,
                AmountUsd = 7m,
                Concept = "Reparación de vitrina",
                Beneficiary = "Ferretería Central",
                ReferenceNumber = "FAC-0091"
            });

    private static void UseDualProfile() => CurrencyDisplay.SetMonetaryProfile(new MonetaryProfileDto
    {
        Mode = MonetaryMode.Dual,
        PrimaryCurrencyCode = DualPrimaryCode,
        PrimaryCurrencySymbol = DualPrimarySymbol,
        SecondaryCurrencyCode = DualSecondaryCode,
        SecondaryCurrencySymbol = DualSecondarySymbol,
        IsConfigured = true
    });

    private static void UseSingleProfile() => CurrencyDisplay.SetMonetaryProfile(new MonetaryProfileDto
    {
        Mode = MonetaryMode.Single,
        PrimaryCurrencyCode = "EUR",
        PrimaryCurrencySymbol = "€",
        SecondaryCurrencyCode = null,
        SecondaryCurrencySymbol = null,
        IsConfigured = true
    });

    [Fact]
    public void ExpenseDialog_SessionLabelAndCounters_UseTheExactFormats()
    {
        var vm = NewExpenseDialog(sessionId: 14);

        Assert.Equal("Sesión #14", vm.SessionLabel);
        Assert.Equal("0 / 500", vm.ConceptCounterDisplay);
        Assert.Equal("0 / 150", vm.BeneficiaryCounterDisplay);
        Assert.Equal("0 / 100", vm.ReferenceCounterDisplay);

        vm.Concept = "abc";
        vm.Beneficiary = "Proveedor";
        vm.ReferenceNumber = "FAC-1";

        Assert.Equal("3 / 500", vm.ConceptCounterDisplay);
        Assert.Equal("9 / 150", vm.BeneficiaryCounterDisplay);
        Assert.Equal("5 / 100", vm.ReferenceCounterDisplay);
    }

    [Fact]
    public void CurrencyAndCategoryOptions_ToString_ReturnReadableLabels()
    {
        var currency = new PettyCashCurrencyOption(PettyCashCurrencyClient.BsS, "Bs.S (bolívares)");
        var category = new PettyCashCategoryOption(PettyCashCategoryClient.InsumosLimpieza, "Insumos y Limpieza");

        Assert.Equal("Bs.S (bolívares)", currency.ToString());
        Assert.Equal("Insumos y Limpieza", category.ToString());
    }

    [Fact]
    public void ExpenseDialog_EquivalentStrip_FollowsTheMonetaryProfileAndHidesInSingle()
    {
        var previousFormat = CurrencyDisplay.Current;
        try
        {
            UseDualProfile();
            CurrencyDisplay.Current = MoneyDisplayFormat.Venezuelan;
            var vm = NewExpenseDialog(exchangeRate: 50m);
            var bsS = vm.CurrencyOptions.Single(option => option.Value == PettyCashCurrencyClient.BsS);
            var usd = vm.CurrencyOptions.Single(option => option.Value == PettyCashCurrencyClient.Usd);

            Assert.Equal("50,00", vm.ExchangeRateDisplay);
            Assert.True(vm.ShowEquivalentStrip);
            Assert.False(vm.HasPositiveEquivalent);
            Assert.Equal("≈ $ 0,00", vm.EquivalentDisplay);

            vm.SelectedCurrency = bsS;
            vm.AmountText = "350";
            Assert.Equal("Bs.S", vm.AmountCurrencySymbol);
            Assert.True(vm.HasPositiveEquivalent);
            Assert.Equal("≈ $ 7,00", vm.EquivalentDisplay);

            vm.SelectedCurrency = usd;
            vm.AmountText = "7";
            Assert.Equal(DualPrimarySymbol, vm.AmountCurrencySymbol);
            Assert.Equal("≈ Bs.S 350,00", vm.EquivalentDisplay);

            vm.AmountText = "0";
            Assert.False(vm.HasPositiveEquivalent);
            Assert.Equal("≈ Bs.S 0,00", vm.EquivalentDisplay);

            UseSingleProfile();
            Assert.False(vm.ShowEquivalentStrip);
            vm.SelectedCurrency = bsS;
            Assert.Equal("€", vm.AmountCurrencySymbol);
        }
        finally
        {
            CurrencyDisplay.Current = previousFormat;
            CurrencyDisplay.SetMonetaryProfile(null);
        }
    }

    [Fact]
    public void ExpenseDialog_CurrencyOptions_PrintTheirReadableLabel()
    {
        var vm = NewExpenseDialog();

        Assert.All(vm.CurrencyOptions, option => Assert.Equal(option.Label, option.ToString()));
    }

    [Fact]
    public void CancelDialog_SummaryLabelsAndReasonCounter_AreExact()
    {
        var vm = NewCancelDialog();

        Assert.Equal("VCC-000014", vm.VoucherCode);
        Assert.Equal("Mantenimiento y Reparaciones", vm.CategoryLabel);
        Assert.Equal("0 / 500", vm.ReasonCounterDisplay);

        vm.Reason = "Gasto duplicado";

        Assert.Equal("15 / 500", vm.ReasonCounterDisplay);
    }

    [Fact]
    public void CancelDialog_DualAmounts_HideInSingleProfile()
    {
        var previousFormat = CurrencyDisplay.Current;
        try
        {
            UseDualProfile();
            var vm = NewCancelDialog();
            Assert.True(vm.ShowDualAmounts);

            UseSingleProfile();
            Assert.False(vm.ShowDualAmounts);
        }
        finally
        {
            CurrencyDisplay.Current = previousFormat;
            CurrencyDisplay.SetMonetaryProfile(null);
        }
    }
}
