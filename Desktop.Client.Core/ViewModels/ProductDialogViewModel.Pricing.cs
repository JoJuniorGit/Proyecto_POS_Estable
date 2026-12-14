using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.ComponentModel.DataAnnotations;
using Core.Helpers;

namespace Desktop.Client.ViewModels;

public partial class ProductDialogViewModel
{
    [ObservableProperty]
    [Range(typeof(decimal), "0", "79228162514264337593543950335", ErrorMessage = "Price must be non-negative")]
    private decimal _price; // Retail Price USD

    [ObservableProperty]
    [Range(typeof(decimal), "0", "79228162514264337593543950335", ErrorMessage = "Cost must be non-negative")]
    private decimal _cost; // Gross cost USD

    [ObservableProperty]
    [Range(typeof(decimal), "0", "79228162514264337593543950335", ErrorMessage = "Profit % must be non-negative")]
    private decimal _profitPercentage;

    [ObservableProperty]
    [Range(typeof(decimal), "0", "79228162514264337593543950335", ErrorMessage = "Costo base debe ser positivo")]
    private decimal _costPriceUSD;

    [ObservableProperty]
    [Range(typeof(decimal), "0", "79228162514264337593543950335", ErrorMessage = "Margen detal debe ser positivo")]
    private decimal _profitMarginRetail;

    [ObservableProperty]
    [Range(typeof(decimal), "0", "79228162514264337593543950335", ErrorMessage = "Precio detal debe ser positivo")]
    private decimal _priceRetailUSD;

    [ObservableProperty]
    private decimal _priceRetailBsS;

    [ObservableProperty]
    [Range(typeof(decimal), "0", "79228162514264337593543950335", ErrorMessage = "Margen mayor debe ser positivo")]
    private decimal _profitMarginWholesale;

    [ObservableProperty]
    [Range(typeof(decimal), "0", "79228162514264337593543950335", ErrorMessage = "Precio mayor debe ser positivo")]
    private decimal _priceWholesaleUSD;

    [ObservableProperty]
    private decimal _priceWholesaleBsS;

    [ObservableProperty]
    private decimal _minWholesaleQuantity = 6.000m;

    [ObservableProperty]
    private bool _hasWholesale;

    [ObservableProperty]
    private bool _isSellingAtLoss;

    [ObservableProperty]
    private decimal _priceBsS;

    private bool _isUpdatingPrices;

    public bool IsInheritingPricing => SelectedParentProduct != null && SelectedParentProduct.Id > 0 && !SelectedParentProduct.HasIndependentPricing;
    public bool ShowPricingInputs => IsVariantMode
        ? !VariantContext!.InheritPrices
        : !IsCashAdvance && !(IsGroupHeader && HasIndependentPricing);
    public bool ShowIndependentPricingNotice => !IsCashAdvance && IsGroupHeader && HasIndependentPricing;
    public bool CanEditPricing => IsVariantMode
        ? !VariantContext!.InheritPrices
        : !IsInheritingPricing && !(IsGroupHeader && HasIndependentPricing);
    public bool CanEditWholesale => IsVariantMode
        ? HasWholesale && !VariantContext!.InheritPrices
        : HasWholesale && !IsInheritingPricing && !(IsGroupHeader && HasIndependentPricing);

    // Frente 1: tarjeta de solo lectura con los precios heredados. La conversión Bs.S es
    // exclusivamente de presentación (mismo techo fiscal 8.104 del resto del diálogo).
    public decimal VariantInheritedRetailBsS => VariantContext is null
        ? 0m
        : Desktop.Client.Helpers.PricingHelper.ToBsSCeiling(VariantContext.ParentRetailPrice, _exchangeRateService.CurrentRate);
    public decimal VariantInheritedWholesaleBsS => VariantContext is null
        ? 0m
        : Desktop.Client.Helpers.PricingHelper.ToBsSCeiling(VariantContext.ParentWholesalePrice, _exchangeRateService.CurrentRate);

    // Snapshot fields for restoring manual pricing when switching back to "Ninguno"
    private decimal _origCostPriceUSD;
    private decimal _origProfitMarginRetail;
    private decimal _origPriceRetailUSD;
    private bool _origHasWholesale;
    private decimal _origProfitMarginWholesale;
    private decimal _origPriceWholesaleUSD;
    private decimal _origMinWholesaleQuantity;
    private bool _origIsFractional;
    private Core.Entities.UnitOfMeasureType _origUnitOfMeasureType;

    private void CaptureManualPricingSnapshot()
    {
        _origCostPriceUSD = CostPriceUSD;
        _origProfitMarginRetail = ProfitMarginRetail;
        _origPriceRetailUSD = PriceRetailUSD;
        _origHasWholesale = HasWholesale;
        _origProfitMarginWholesale = ProfitMarginWholesale;
        _origPriceWholesaleUSD = PriceWholesaleUSD;
        _origMinWholesaleQuantity = MinWholesaleQuantity > 0m ? MinWholesaleQuantity : 6.000m;
        _origIsFractional = IsFractional;
        _origUnitOfMeasureType = UnitOfMeasureType;
    }

    private void RestoreManualPricingSnapshot()
    {
        _isUpdatingPrices = true;
        try
        {
            CostPriceUSD = _origCostPriceUSD;
            ProfitMarginRetail = _origProfitMarginRetail;
            PriceRetailUSD = _origPriceRetailUSD;
            HasWholesale = _origHasWholesale;
            ProfitMarginWholesale = _origProfitMarginWholesale;
            PriceWholesaleUSD = _origPriceWholesaleUSD;
            MinWholesaleQuantity = _origMinWholesaleQuantity;
            IsFractional = _origIsFractional;
            UnitOfMeasureType = _origUnitOfMeasureType;
        }
        finally
        {
            _isUpdatingPrices = false;
        }
        CalculatePricing("Cost");
    }

    [RelayCommand]
    public void RecalculatePricing(string trigger)
    {
        CalculatePricing(string.IsNullOrEmpty(trigger) ? "Cost" : trigger);
    }

    partial void OnHasWholesaleChanged(bool value)
    {
        OnPropertyChanged(nameof(CanEditWholesale));
        if (!value)
        {
            ProfitMarginWholesale = ProfitMarginRetail;
            PriceWholesaleUSD = PriceRetailUSD;
            PriceWholesaleBsS = PriceRetailBsS;
        }
        CalculatePricing("Cost");
    }

    private void CalculatePricing(string trigger)
    {
        if (_isUpdatingPrices) return;
        _isUpdatingPrices = true;

        try
        {
            if (trigger == "Cost" || trigger == "MarginRetail")
            {
                PriceRetailUSD = PricingCalculator.RoundPriceUp(CostPriceUSD * (1m + (ProfitMarginRetail / 100m)));
            }
            else if (trigger == "PriceRetail")
            {
                if (CostPriceUSD > 0)
                {
                    decimal calculatedProfit = ((PriceRetailUSD / CostPriceUSD) - 1m) * 100m;
                    ProfitMarginRetail = calculatedProfit < 0 ? 0 : Math.Round(calculatedProfit, 2, MidpointRounding.AwayFromZero);
                }
                else
                {
                    ProfitMarginRetail = 100m;
                }
            }

            if (!HasWholesale)
            {
                ProfitMarginWholesale = ProfitMarginRetail;
                PriceWholesaleUSD = PriceRetailUSD;
            }
            else
            {
                if (trigger == "Cost" || trigger == "MarginWholesale")
                {
                    PriceWholesaleUSD = PricingCalculator.RoundPriceUp(CostPriceUSD * (1m + (ProfitMarginWholesale / 100m)));
                }
                else if (trigger == "PriceWholesale")
                {
                    if (CostPriceUSD > 0)
                    {
                        decimal calculatedProfit = ((PriceWholesaleUSD / CostPriceUSD) - 1m) * 100m;
                        ProfitMarginWholesale = calculatedProfit < 0 ? 0 : Math.Round(calculatedProfit, 2, MidpointRounding.AwayFromZero);
                    }
                    else
                    {
                        ProfitMarginWholesale = 100m;
                    }
                }
            }

            Price = PriceRetailUSD;
            Cost = CostPriceUSD;
            ProfitPercentage = ProfitMarginRetail;

            PriceRetailBsS = Desktop.Client.Helpers.PricingHelper.ToBsSCeiling(PriceRetailUSD, _exchangeRateService.CurrentRate);
            PriceWholesaleBsS = Desktop.Client.Helpers.PricingHelper.ToBsSCeiling(PriceWholesaleUSD, _exchangeRateService.CurrentRate);
            PriceBsS = PriceRetailBsS;

            IsSellingAtLoss = PriceRetailUSD > 0 && PriceRetailUSD < CostPriceUSD;

            // 8.184-T3 (S4): redondeo inteligente post-matemática (regla USD efectiva artículo ??
            // global, piso = margen objetivo del canal, toggle global) + proyección Bs.S en caliente.
            // Con ExactMath (default) no altera ningún valor: comportamiento previo intacto.
            ApplyRoundingRules(trigger);
        }
        finally
        {
            _isUpdatingPrices = false;
        }
    }
}
