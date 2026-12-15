using CommunityToolkit.Mvvm.ComponentModel;
using Core.DTOs;
using Core.Helpers;
using Desktop.Client.Helpers;
using Desktop.Client.Validation;
using System;

namespace Desktop.Client.ViewModels;

public partial class CartItemViewModel : ObservableObject
{
    private readonly SaleItemDto _saleItem;
    private readonly Action _onQuantityChanged;
    private readonly Func<int, decimal, Task>? _onCommitQuantity;
    private decimal _currentExchangeRate;
    private readonly bool _isHistorical;
    private readonly decimal _initialQuantity;
    private bool _wasEdited;

    // 8.185-T5 (S1/S4): toggle nunca-hacia-abajo vigente (política global del carrito). Afecta
    // solo a las líneas cash vivas; las históricas conservan su snapshot sin recálculo.
    private bool _neverRoundDownCashBs;

    public bool IsQuantityDirty => _wasEdited || _saleItem.Quantity != _initialQuantity;

    private string _quantityText;
    public string QuantityText
    {
        get => _quantityText;
        set
        {
            if (SetProperty(ref _quantityText, value))
            {
                OnQuantityTextChanged(value);
                NotifyRecalculation();
            }
        }
    }

    public CartItemViewModel(SaleItemDto saleItem, Action onQuantityChanged, decimal currentRate, bool isHistorical, Func<int, decimal, Task>? onCommitQuantity = null, bool neverRoundDown = true)
    {
        _saleItem = saleItem;
        _onQuantityChanged = onQuantityChanged;
        _onCommitQuantity = onCommitQuantity;
        _currentExchangeRate = currentRate;
        _isHistorical = isHistorical;
        _initialQuantity = saleItem.Quantity;
        _neverRoundDownCashBs = neverRoundDown;
        
        // Initialize the safe string with current value
        _quantityText = _saleItem.Quantity % 1m == 0m ? $"{_saleItem.Quantity:0.###}" : _saleItem.Quantity.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture);
    }

    public void UpdateExchangeRate(decimal newRate)
    {
        _currentExchangeRate = newRate;
        NotifyRecalculation();
    }

    /// <summary>
    /// 8.185-T5 (S2): aplica el toggle de piso recién guardado en Ajustes y re-deriva el Bs.S
    /// efectivo de la línea en memoria (0 consultas). La regla cash por línea es el snapshot
    /// resuelto por el servidor al agregar: las políticas globales no la reescriben.
    /// </summary>
    public void UpdateRoundingPolicy(bool neverRoundDown)
    {
        _neverRoundDownCashBs = neverRoundDown;
        NotifyRecalculation();
    }

    public void NotifyRecalculation()
    {
        OnPropertyChanged(nameof(Subtotal));
        OnPropertyChanged(nameof(UnitPriceBsS));
        OnPropertyChanged(nameof(SubtotalBsS));
        OnPropertyChanged(nameof(CanDecrease));
    }

    public SaleItemDto Model => _saleItem;

    // Passthrough properties for display
    public int Id => _saleItem.Id;
    public string ProductName => _saleItem.ProductName;
    public string DisplayProductName => _saleItem.UnitOfMeasure != Core.Entities.UnitOfMeasureType.Und
        ? $"{_saleItem.ProductName} ({_saleItem.UnitOfMeasure})"
        : _saleItem.ProductName;
    public bool IsWholesaleApplied => _saleItem.IsWholesaleApplied;
    public bool IsFractional => _saleItem.IsFractional;
    public decimal UnitPrice => _saleItem.UnitPrice;

    /// <summary>
    /// 8.185-T5 (S1/S4): precio efectivo unitario en Bs.S del carrito — mismo punto único de
    /// cálculo que Catálogo/Modal/POS (helper del cliente sobre USD × tasa vigente), con la regla
    /// cash snapshot de la línea y el toggle vigente. Las líneas con precio manual usan el Bs.S
    /// aprobado persistido (guard del backend); una línea manual sin snapshot cae al techo 8.104.
    /// Las líneas históricas muestran el valor persistido (inmutabilidad post-8.183).
    /// </summary>
    public decimal UnitPriceBsS => _isHistorical 
        ? _saleItem.UnitPriceBsS 
        : _saleItem.IsCustomPrice && _saleItem.UnitPriceBsS > 0m
            ? PricingCalculator.RoundToDigital(_saleItem.UnitPriceBsS)
            : EffectivePriceVesHelper.EffectiveBsS(
                _saleItem.UnitPrice,
                _currentExchangeRate,
                _saleItem.IsCustomPrice ? null : _saleItem.RoundingRuleCashBs,
                _neverRoundDownCashBs);
    public string SKU => "-";

    public string QuantityDisplay => _saleItem.Quantity % 1m == 0m
        ? $"{_saleItem.Quantity:0.###}"
        : $"{_saleItem.Quantity:0.000}";

    /// <summary>
    /// Paridad con el carrito web: la resta se bloquea cuando la linea esta en el piso de un
    /// paso (1 en Und, 0.100 en Kg/Lt, 100 en Grs/Ml, etc.). Eliminar es decision explicita
    /// del operador (🗑 de la fila o tecla Supr), nunca consecuencia de restar.
    /// </summary>
    public bool CanDecrease => _saleItem.Quantity > StepAmount;

    public decimal StepAmount => _saleItem.UnitOfMeasure switch
    {
        Core.Entities.UnitOfMeasureType.Und => 1.0m,
        Core.Entities.UnitOfMeasureType.Kg => 0.100m,
        Core.Entities.UnitOfMeasureType.Lt => 0.100m,
        Core.Entities.UnitOfMeasureType.Grs => 100.0m,
        Core.Entities.UnitOfMeasureType.Ml => 100.0m,
        Core.Entities.UnitOfMeasureType.Lb => 0.250m,
        Core.Entities.UnitOfMeasureType.Oz => 1.0m,
        _ => 1.0m
    };

    public decimal Step => StepAmount;

    private void OnQuantityTextChanged(string value)
    {
        _wasEdited = true;
        bool allowDecimals = _saleItem.IsFractional || _saleItem.UnitOfMeasure != Core.Entities.UnitOfMeasureType.Und;
        if (QuantityInputParser.TryParse(value?.Trim(), allowDecimals, QuantityInputParser.DefaultMaxDecimalPlaces, out decimal q, out _))
        {
            _saleItem.Quantity = Math.Round(q, 3, MidpointRounding.AwayFromZero);
        }
        else
        {
            _saleItem.Quantity = 0m;
        }

        _saleItem.Subtotal = _saleItem.Quantity * _saleItem.UnitPrice;
        _saleItem.UnitPriceBsS = UnitPriceBsS;
        _saleItem.SubtotalBsS = SubtotalBsS;

        _onQuantityChanged?.Invoke();
    }

    public void IncrementQuantity()
    {
        decimal newQty = Math.Round(_saleItem.Quantity + StepAmount, 3, MidpointRounding.AwayFromZero);
        QuantityText = newQty % 1m == 0m ? $"{newQty:0.###}" : newQty.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture);
    }

    public void DecrementQuantity()
    {
        decimal newQty = Math.Round(_saleItem.Quantity - StepAmount, 3, MidpointRounding.AwayFromZero);

        // Piso de cantidad: por debajo de un paso la resta se ignora (antes forzaba 0.001,
        // que no es un piso valido del catalogo).
        if (newQty < StepAmount) return;

        QuantityText = newQty % 1m == 0m ? $"{newQty:0.###}" : newQty.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture);
    }

    // Dynamic calculated wrappers
    public decimal Subtotal => _saleItem.Quantity * _saleItem.UnitPrice;
    public decimal SubtotalBsS => _isHistorical 
        ? _saleItem.SubtotalBsS 
        : PricingCalculator.RoundToDigital(_saleItem.Quantity * UnitPriceBsS);
}
