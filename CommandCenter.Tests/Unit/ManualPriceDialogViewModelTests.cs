using Desktop.Client.ViewModels;
using Core.Entities;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// 8.151 (W4, R8/design D7): dialogo de precio manual del POS. Valida al menos un monto positivo,
/// rechaza negativos/cero/invalidos y deriva la moneda faltante con la tasa vigente.
/// Depende de MonetaryProfilePresenter.Instance (estado global CurrencyDisplay), así que se
/// serializa con la colección que aísla ese estado.
/// </summary>
[Xunit.Collection(CommandCenter.Tests.CurrencyDisplayStateCollection.Name)]
public class ManualPriceDialogViewModelTests
{
    private const decimal Rate = 50m;

    private static ManualPriceDialogViewModel CreateViewModel(decimal rate = Rate)
        => new(rate);

    [Fact]
    public void Accept_WithBothAmounts_UsesEnteredValuesWithoutDerivation()
    {
        var vm = CreateViewModel();
        vm.UnitPriceUsdText = "10";
        vm.UnitPriceBsText = "512.34";

        vm.AcceptCommand.Execute(null);

        Assert.NotNull(vm.Result);
        Assert.Equal(10m, vm.Result!.UnitPriceUsd);
        Assert.Equal(512.34m, vm.Result.UnitPriceLocal);
        Assert.Equal(string.Empty, vm.ErrorMessage);
        Assert.False(vm.HasError);
    }

    [Fact]
    public void Accept_WithOnlyUsd_DerivesLocalWithCeilingRounding()
    {
        var vm = CreateViewModel(804.63m);
        vm.UnitPriceUsdText = "0.81";

        vm.AcceptCommand.Execute(null);

        Assert.NotNull(vm.Result);
        Assert.Equal(0.81m, vm.Result!.UnitPriceUsd);
        Assert.Equal(651.76m, vm.Result.UnitPriceLocal);
    }

    [Fact]
    public void Accept_WithOnlyLocal_DerivesUsdRoundedAwayFromZero()
    {
        var vm = CreateViewModel(50m);
        vm.UnitPriceBsText = "125.55";

        vm.AcceptCommand.Execute(null);

        Assert.NotNull(vm.Result);
        Assert.Equal(2.51m, vm.Result!.UnitPriceUsd);
        Assert.Equal(125.55m, vm.Result.UnitPriceLocal);
    }

    [Theory]
    [InlineData("0", "")]
    [InlineData("-5", "")]
    [InlineData("abc", "")]
    [InlineData("", "0")]
    [InlineData("", "-3.5")]
    [InlineData("", "xyz")]
    public void Accept_WithZeroNegativeOrInvalidAmount_RejectsWithInlineError(string usd, string bs)
    {
        var vm = CreateViewModel();
        vm.UnitPriceUsdText = usd;
        vm.UnitPriceBsText = bs;

        vm.AcceptCommand.Execute(null);

        Assert.Null(vm.Result);
        Assert.Equal(ManualPriceDialogViewModel.InvalidAmountMessage, vm.ErrorMessage);
        Assert.True(vm.HasError);
    }

    [Fact]
    public void Accept_WithBothEmpty_ShowsMissingAmountError()
    {
        var vm = CreateViewModel();

        vm.AcceptCommand.Execute(null);

        Assert.Null(vm.Result);
        Assert.Equal(ManualPriceDialogViewModel.MissingAmountMessage, vm.ErrorMessage);
    }

    [Fact]
    public void Accept_WithWhitespaceOnlyFields_TreatsThemAsOmitted()
    {
        var vm = CreateViewModel();
        vm.UnitPriceUsdText = "  10  ";
        vm.UnitPriceBsText = "   ";

        vm.AcceptCommand.Execute(null);

        Assert.NotNull(vm.Result);
        Assert.Equal(500m, vm.Result!.UnitPriceLocal);
    }

    [Fact]
    public void Accept_WithSingleCurrencyWithoutValidRate_ShowsRateError()
    {
        var vm = CreateViewModel(0m);
        vm.UnitPriceUsdText = "10";

        vm.AcceptCommand.Execute(null);

        Assert.Null(vm.Result);
        Assert.Equal(ManualPriceDialogViewModel.MissingRateMessage, vm.ErrorMessage);
    }

    [Fact]
    public void Accept_WithBothAmountsWithoutValidRate_SucceedsWithoutDerivation()
    {
        var vm = CreateViewModel(0m);
        vm.UnitPriceUsdText = "10";
        vm.UnitPriceBsText = "500";

        vm.AcceptCommand.Execute(null);

        Assert.NotNull(vm.Result);
        Assert.Equal(10m, vm.Result!.UnitPriceUsd);
        Assert.Equal(500m, vm.Result.UnitPriceLocal);
    }

    [Fact]
    public void Accept_WithCommaDecimalSeparator_ParsesValue()
    {
        var vm = CreateViewModel(10m);
        vm.UnitPriceUsdText = "1,5";

        vm.AcceptCommand.Execute(null);

        Assert.NotNull(vm.Result);
        Assert.Equal(1.5m, vm.Result!.UnitPriceUsd);
        Assert.Equal(15m, vm.Result.UnitPriceLocal);
    }

    [Fact]
    public void Accept_AfterInvalidAttempt_ClearsPreviousErrorWhenValid()
    {
        var vm = CreateViewModel();
        vm.UnitPriceUsdText = "abc";
        vm.AcceptCommand.Execute(null);
        Assert.True(vm.HasError);

        vm.UnitPriceUsdText = "10";
        vm.AcceptCommand.Execute(null);

        Assert.NotNull(vm.Result);
        Assert.Equal(string.Empty, vm.ErrorMessage);
        Assert.False(vm.HasError);
    }

    [Fact]
    public void Cancel_LeavesResultNullWithoutValidating()
    {
        var vm = CreateViewModel();
        vm.UnitPriceUsdText = "not-a-number";

        vm.CancelCommand.Execute(null);

        Assert.Null(vm.Result);
        Assert.Equal(string.Empty, vm.ErrorMessage);
    }

    [Theory]
    [InlineData("1", "936.36", 1, 936.36)]
    [InlineData("1.5", "1404.54", 1.5, 1404.54)]
    [InlineData("1,5", "1404.54", 1.5, 1404.54)]
    public void PriceUsdText_ReactivelyUpdatesPriceLocalText_DesiredAndLineTotal(
        string usdInput, string expectedLocalText, decimal expectedUsd, decimal expectedLocal)
    {
        var product = new Core.DTOs.ProductQuickInfoDto
        {
            Id = 10,
            Name = "Harina Mary",
            SKU = "7591473005393",
            PriceUSD = 2m,
            PriceBsS = 1872.72m
        };
        var vm = new ManualPriceDialogViewModel(936.36m, product, isSingleMode: false);
        vm.QuantityText = "2";
        vm.PriceUsdText = usdInput;

        Assert.Equal(usdInput, vm.PriceUsdText);
        Assert.Equal(expectedLocalText, vm.PriceLocalText);
        Assert.Equal(expectedUsd, vm.DesiredUnitPriceUsd);
        Assert.Equal(expectedLocal, vm.DesiredUnitPriceLocal);
        Assert.Equal(expectedUsd * 2m, vm.LineTotalUsd);
        Assert.Equal(expectedLocal * 2m, vm.LineTotalLocal);
        Assert.Equal(ManualPriceDeltaTone.Discount, vm.DeltaTone);
        Assert.True(vm.CanConfirm);
    }

    [Fact]
    public void PriceLocalText_ReactivelyUpdatesPriceUsdText_WithoutOverwritingRawLocalText()
    {
        var vm = new ManualPriceDialogViewModel(936.36m, isSingleMode: false);
        vm.PriceLocalText = "1000,5";

        Assert.Equal("1000,5", vm.PriceLocalText);
        Assert.Equal("1.0685", vm.PriceUsdText);
        Assert.Equal("VES", vm.LastEditedCurrency);
        Assert.True(vm.CanConfirm);
    }

    [Fact]
    public void ClearingPriceField_ClearsOppositeAndDisablesConfirmCommand()
    {
        var vm = new ManualPriceDialogViewModel(50m, isSingleMode: false);
        vm.PriceUsdText = "5";
        Assert.Equal("250.00", vm.PriceLocalText);
        Assert.True(vm.ConfirmCommand.CanExecute(null));

        vm.PriceUsdText = "";
        Assert.Equal(string.Empty, vm.PriceLocalText);
        Assert.False(vm.CanConfirm);
        Assert.False(vm.ConfirmCommand.CanExecute(null));
    }

    [Fact]
    public void ComparisonPanel_ExposesBaseDesiredVariationTonesAndLineTotal()
    {
        var product = new Core.DTOs.ProductQuickInfoDto
        {
            Id = 10,
            Name = "Harina",
            SKU = "SKU-1",
            PriceUSD = 10m,
            PriceBsS = 500m
        };
        var vm = new ManualPriceDialogViewModel(50m, product, isSingleMode: false);
        Assert.Equal(10m, vm.BaseUnitPriceUsd);
        Assert.Equal(500m, vm.BaseUnitPriceLocal);

        vm.QuantityText = "3";
        vm.PriceUsdText = "8";
        Assert.Equal(ManualPriceDeltaTone.Discount, vm.DeltaTone);
        Assert.Contains("-", vm.DeltaText);
        Assert.Equal(24m, vm.LineTotalUsd);
        Assert.Equal(1200m, vm.LineTotalLocal);

        vm.PriceUsdText = "12";
        Assert.Equal(ManualPriceDeltaTone.Increase, vm.DeltaTone);
        Assert.Contains("+", vm.DeltaText);

        vm.PriceUsdText = "10";
        Assert.Equal(ManualPriceDeltaTone.Neutral, vm.DeltaTone);
        Assert.Equal("Sin cambio", vm.DeltaText);
    }

    [Fact]
    public void SingleMode_HidesSecondaryCurrency_AndConfirmsValidly()
    {
        var product = new Core.DTOs.ProductQuickInfoDto
        {
            Id = 11,
            Name = "Café",
            SKU = "CAF-1",
            PriceUSD = 4m,
            IsFractional = true
        };
        var vm = new ManualPriceDialogViewModel(0m, product, isSingleMode: true, primarySymbol: "$");
        Assert.True(vm.IsSingleMode);
        Assert.False(vm.IsDualMode);
        Assert.False(vm.ShowRateChip);

        vm.QuantityText = "1.5";
        vm.PriceUsdText = "5.25";
        Assert.True(vm.CanConfirm);

        vm.ConfirmCommand.Execute(null);
        Assert.NotNull(vm.Result);
        Assert.Equal(5.25m, vm.Result!.UnitPriceUsd);
        Assert.Equal(1.5m, vm.Result.Quantity);
    }

    [Fact]
    public void NonFractionalProduct_RejectsDecimalQuantityAndKeepsConfirmDisabled()
    {
        var product = new Core.DTOs.ProductQuickInfoDto
        {
            Id = 12,
            Name = "Harina PAN",
            IsFractional = false
        };
        var vm = new ManualPriceDialogViewModel(50m, product, isSingleMode: true);
        vm.PriceUsdText = "10";

        vm.QuantityText = "1.5";

        Assert.False(vm.CanConfirm);
        Assert.False(vm.ConfirmCommand.CanExecute(null));
        Assert.Equal(ManualPriceDialogViewModel.NonIntegerQuantityMessage, vm.ErrorMessage);
        Assert.Equal("Cantidad * (entera)", vm.QuantityLabel);

        vm.AcceptCommand.Execute(null);
        Assert.Null(vm.Result);
    }

    [Fact]
    public void NonFractionalProduct_AcceptsIntegerQuantity()
    {
        var product = new Core.DTOs.ProductQuickInfoDto
        {
            Id = 13,
            Name = "Galletas",
            IsFractional = false
        };
        var vm = new ManualPriceDialogViewModel(50m, product, isSingleMode: true);
        vm.PriceUsdText = "10";
        vm.QuantityText = "3";

        Assert.True(vm.CanConfirm);
        vm.ConfirmCommand.Execute(null);

        Assert.NotNull(vm.Result);
        Assert.Equal(3m, vm.Result!.Quantity);
    }

    [Theory]
    [InlineData("0.5", 0.5, 5, 250)]
    [InlineData("0,5", 0.5, 5, 250)]
    [InlineData("0.750", 0.75, 7.5, 375)]
    [InlineData("1,250", 1.25, 12.5, 625)]
    public void FractionalProduct_AcceptsDotAndComma_AndRecomputesLineTotals(
        string quantityText, decimal expectedQty, decimal expectedUsd, decimal expectedLocal)
    {
        var product = new Core.DTOs.ProductQuickInfoDto
        {
            Id = 14,
            Name = "Queso Gouda",
            IsFractional = true,
            UnitOfMeasure = UnitOfMeasureType.Kg
        };
        var vm = new ManualPriceDialogViewModel(50m, product, isSingleMode: true);
        vm.PriceUsdText = "10";

        vm.QuantityText = quantityText;

        Assert.True(vm.CanConfirm);
        Assert.Equal(expectedQty, vm.ParsedQuantity);
        Assert.Equal(expectedUsd, vm.LineTotalUsd);
        Assert.Equal(expectedLocal, vm.LineTotalLocal);
        Assert.Contains("peso / decimal", vm.QuantityLabel);
        Assert.Contains("Kg", vm.QuantityLabel);
    }

    [Fact]
    public void FractionalProduct_RejectsMoreThanThreeDecimals()
    {
        var product = new Core.DTOs.ProductQuickInfoDto
        {
            Id = 15,
            Name = "Carne Molida",
            IsFractional = true,
            UnitOfMeasure = UnitOfMeasureType.Kg
        };
        var vm = new ManualPriceDialogViewModel(50m, product, isSingleMode: true);
        vm.PriceUsdText = "10";

        vm.QuantityText = "1.2345";

        Assert.False(vm.CanConfirm);
        Assert.Equal(ManualPriceDialogViewModel.TooManyDecimalsMessage, vm.ErrorMessage);
    }

    [Fact]
    public void FractionalProduct_PreloadsDecimalQuantityWithoutTruncating()
    {
        var product = new Core.DTOs.ProductQuickInfoDto
        {
            Id = 16,
            Name = "Jamon",
            IsFractional = true,
            UnitOfMeasure = UnitOfMeasureType.Kg
        };
        var vm = new ManualPriceDialogViewModel(50m, product, isSingleMode: true, initialQuantity: 0.750m);

        Assert.Equal("0.750", vm.QuantityText);
        Assert.Equal(0.750m, vm.ParsedQuantity);

        vm.PriceUsdText = "10";
        Assert.True(vm.CanConfirm);
        vm.ConfirmCommand.Execute(null);

        Assert.NotNull(vm.Result);
        Assert.Equal(0.750m, vm.Result!.Quantity);
    }
}
