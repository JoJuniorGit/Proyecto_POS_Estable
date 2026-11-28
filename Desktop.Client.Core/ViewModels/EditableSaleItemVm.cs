using System;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.DTOs;
using Core.Entities;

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
    public bool IsWholesaleSale { get; set; }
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
            if (IsWholesaleSale && MinWholesaleQuantity > 0 && Quantity >= MinWholesaleQuantity && UnitPriceWholesaleUSD > 0)
            {
                return UnitPriceWholesaleUSD;
            }
            return UnitPriceRetailUSD;
        }
    }

    public decimal UnitPriceBsS => Helpers.EffectivePriceVesHelper.EffectiveBsS(
        UnitPrice,
        ExchangeRate,
        RoundingRuleCashBs,
        NeverRoundDownCashBs);
    public decimal Subtotal => Quantity * UnitPrice;
    public decimal SubtotalBsS => Helpers.PricingHelper.RoundToDigital(Quantity * UnitPriceBsS);

    public IRelayCommand IncreaseQuantityCommand { get; }
    public IRelayCommand DecreaseQuantityCommand { get; }
    public IRelayCommand RemoveItemCommand { get; }

    public EditableSaleItemVm()
    {
        IncreaseQuantityCommand = new RelayCommand(() => Quantity += StepAmount);
        DecreaseQuantityCommand = new RelayCommand(() =>
        {
            if (CanDecrease) Quantity -= StepAmount;
        });
        RemoveItemCommand = new RelayCommand(() => OnRemoveAction?.Invoke());
    }
}