using System;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;

namespace Desktop.Client.ViewModels;

public partial class EditableSaleItemVm : ObservableObject
{
    public int SaleItemId { get; set; }
    public int ProductId { get; set; }
    public string SKU { get; set; } = string.Empty;
    public string ProductName { get; set; } = string.Empty;
    public bool IsFractional { get; set; }
    public UnitOfMeasureType UnitOfMeasure { get; set; } = UnitOfMeasureType.Und;
    public bool IsNew => SaleItemId == 0;
    public decimal UnitPriceRetailUSD { get; set; }
    public decimal UnitPriceWholesaleUSD { get; set; }
    public decimal MinWholesaleQuantity { get; set; }
    public bool HasWholesale { get; set; }
    public bool IsWholesaleSale { get; set; }

    // Línea con precio manual aprobado: conserva su monto al cambiar la cantidad.
    public bool IsCustomPrice { get; set; }
    public decimal ManualUnitPrice { get; set; }

    /// <summary>
    /// Línea con precio manual autorizado: cantidad y precio bloqueados; solo se permite
    /// eliminar la fila. El indicador es explícito para las vistas y los tests.
    /// </summary>
    public bool IsManualPrice => IsCustomPrice;

    public bool IsQuantityLocked => IsManualPrice;

    /// <summary>Cantidad fija que reemplaza al stepper cuando la línea está bloqueada.</summary>
    public string LockedQuantityText => Validation.QuantityInputParser.Format(Quantity);

    public decimal ExchangeRate { get; set; } = 1m;

    // Regla cash del artículo (snapshot de la línea) y toggle vigente: el Bs.S mostrado en el
    // editor debe coincidir con el que persistirá el backend al re-guardar el pedido.
    public RoundingRuleType? RoundingRuleCashBs { get; set; }
    public bool NeverRoundDownCashBs { get; set; } = true;

    public string DisplaySubtitle
    {
        get
        {
            var sku = string.IsNullOrWhiteSpace(SKU) ? null : $"SKU: {SKU}";
            var unit = UnitOfMeasure == UnitOfMeasureType.Und ? null : UnitOfMeasure.ToString();
            return string.Join(" · ", new[] { sku, unit }.Where(part => !string.IsNullOrWhiteSpace(part)));
        }
    }

    public decimal StepAmount => UnitOfMeasure switch
    {
        UnitOfMeasureType.Und => 1.0m,
        UnitOfMeasureType.Kg => 0.100m,
        UnitOfMeasureType.Lt => 0.100m,
        UnitOfMeasureType.Grs => 100.0m,
        UnitOfMeasureType.Ml => 100.0m,
        UnitOfMeasureType.Lb => 0.250m,
        UnitOfMeasureType.Oz => 1.0m,
        _ => 1.0m
    };

    private decimal _quantity = 1m;
    public decimal Quantity
    {
        get => _quantity;
        set
        {
            if (value < 0.01m && value != 0m) value = 0.01m;
            if (SetProperty(ref _quantity, value))
            {
                OnPropertyChanged(nameof(UnitPrice));
                OnPropertyChanged(nameof(UnitPriceBsS));
                OnPropertyChanged(nameof(Subtotal));
                OnPropertyChanged(nameof(SubtotalBsS));
                OnPropertyChanged(nameof(CanDecrease));
                OnPropertyChanged(nameof(ShowsRetailFallback));
                OnPropertyChanged(nameof(RetailFallbackHint));
                OnPropertyChanged(nameof(LockedQuantityText));
                OnQuantityChangedAction?.Invoke();
            }
        }
    }

    public bool CanDecrease => Quantity > StepAmount;

    public Action? OnQuantityChangedAction { get; set; }
    public Action? OnRemoveAction { get; set; }

    public decimal UnitPrice
    {
        get
        {
            if (IsCustomPrice)
            {
                return ManualUnitPrice;
            }

            if (IsWholesaleSale && HasWholesale && MinWholesaleQuantity > 0 && Quantity >= MinWholesaleQuantity && UnitPriceWholesaleUSD > 0)
            {
                return UnitPriceWholesaleUSD;
            }
            return UnitPriceRetailUSD;
        }
    }

    /// <summary>
    /// La línea al mayor quedó bajo el mínimo exigido y se le aplicó Detal: el indicador compacto
    /// de la fila explica por qué el precio unitario bajó de tarifa.
    /// </summary>
    public bool ShowsRetailFallback => IsWholesaleSale
        && HasWholesale
        && !IsCustomPrice
        && MinWholesaleQuantity > 0
        && Quantity < MinWholesaleQuantity;

    public string RetailFallbackHint => ShowsRetailFallback
        ? $"Aplicó Detal · mín. mayor: {Validation.QuantityInputParser.Format(MinWholesaleQuantity)}"
        : string.Empty;

    public decimal UnitPriceBsS => IsManualPrice
        // Precio manual autorizado: el helper de redondeo de efectivo (enteros/psicológicos) no
        // aplica; se respeta el valor exacto USD × tasa a 2dp de la vista previa al guardado.
        ? PricingCalculator.RoundToDigital(UnitPrice * ExchangeRate)
        : Helpers.EffectivePriceVesHelper.EffectiveBsS(
            UnitPrice,
            ExchangeRate,
            RoundingRuleCashBs,
            NeverRoundDownCashBs);
    public decimal Subtotal => Quantity * UnitPrice;
    public decimal SubtotalBsS => PricingCalculator.RoundToDigital(Quantity * UnitPriceBsS);

    public IRelayCommand IncreaseQuantityCommand { get; }
    public IRelayCommand DecreaseQuantityCommand { get; }
    public IRelayCommand RemoveItemCommand { get; }

    public EditableSaleItemVm()
    {
        IncreaseQuantityCommand = new RelayCommand(() =>
        {
            if (!IsQuantityLocked)
            {
                Quantity += StepAmount;
            }
        });
        DecreaseQuantityCommand = new RelayCommand(() =>
        {
            if (!IsQuantityLocked && CanDecrease)
            {
                Quantity -= StepAmount;
            }
        });
        RemoveItemCommand = new RelayCommand(() => OnRemoveAction?.Invoke());
    }
}