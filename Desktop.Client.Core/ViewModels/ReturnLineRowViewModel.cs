using System;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Helpers;

namespace Desktop.Client.ViewModels;

public enum ReturnLineRowKind
{
    Delivered,
    Custody
}

/// <summary>
/// Fila visual del modal de devoluciones: una línea de factura se parte en dos filas cuando tiene
/// unidades entregadas y en custodia. Comparte el estado con <see cref="ReturnLineEntryViewModel"/>
/// para que el payload se consolide por SaleItemId sin duplicar registros.
/// </summary>
public sealed class ReturnLineRowViewModel : ObservableObject, IDisposable
{
    private readonly ReturnLineEntryViewModel _line;
    private bool _disposed;

    public ReturnLineRowViewModel(ReturnLineEntryViewModel line, ReturnLineRowKind kind)
    {
        _line = line ?? throw new ArgumentNullException(nameof(line));
        Kind = kind;

        IncreaseMainCommand = new RelayCommand(() =>
        {
            if (IsCustody) _line.IncrementCustodyCommand.Execute(null);
            else _line.IncrementGoodConditionCommand.Execute(null);
        });
        DecreaseMainCommand = new RelayCommand(() =>
        {
            if (IsCustody) _line.DecrementCustodyCommand.Execute(null);
            else _line.DecrementGoodConditionCommand.Execute(null);
        });
        IncreaseMermaCommand = new RelayCommand(() => _line.IncrementDamagedMermaCommand.Execute(null));
        DecreaseMermaCommand = new RelayCommand(() => _line.DecrementDamagedMermaCommand.Execute(null));
        FillMaxCommand = new RelayCommand(() =>
        {
            if (IsCustody)
            {
                _line.CustodyReleasedQtyText = _line.FormatQuantity(_line.AvailableCustodyQuantity);
                return;
            }

            decimal maxGood = Math.Max(0m, _line.AvailableDeliveredQuantity - _line.DamagedMermaQty);
            _line.GoodConditionQtyText = _line.FormatQuantity(maxGood);
        });

        _line.PropertyChanged += OnLinePropertyChanged;
    }

    public ReturnLineEntryViewModel Line => _line;
    public ReturnLineRowKind Kind { get; }
    public bool IsCustody => Kind == ReturnLineRowKind.Custody;
    public bool IsDelivered => Kind == ReturnLineRowKind.Delivered;

    public string ProductName => _line.ProductName;
    public string ProductKey => $"{_line.OriginalOrderItemId}-{Kind}";
    public string OriginalUnitPriceDisplay => _line.OriginalUnitPriceDisplay;
    public bool IsFractional => _line.IsFractional;

    public bool HasMixedAvailability => _line.HasDeliveredAvailable && _line.HasCustodyAvailable;
    public bool ShowOriginPill => IsCustody || HasMixedAvailability;
    public bool ShowDeliveredPill => IsDelivered && HasMixedAvailability;
    public string OriginLabel => IsCustody ? "En custodia · sin +stock" : "Entregado";
    public string MermaUnavailableTooltip => "No aplica merma a mercancía en custodia";

    public decimal AvailableQuantity => IsCustody ? _line.AvailableCustodyQuantity : _line.AvailableDeliveredQuantity;
    public bool HasAvailable => AvailableQuantity > 0m;
    public string AvailableDisplay => _line.FormatQuantity(AvailableQuantity);

    public decimal MainQuantity => IsCustody ? _line.CustodyReleasedQty : _line.GoodConditionQty;
    public decimal MermaQuantity => IsCustody ? 0m : _line.DamagedMermaQty;
    public decimal SelectedQuantity => IsCustody ? MainQuantity : MainQuantity + MermaQuantity;
    public bool HasQuantity => SelectedQuantity > 0m;
    public bool HasMermaQuantity => MermaQuantity > 0m;

    public bool MermaEnabled => !IsCustody;
    public bool CanDecreaseMain => MainQuantity > 0m;
    public bool CanDecreaseMerma => MermaQuantity > 0m;

    public string MainQtyText
    {
        get => IsCustody ? _line.CustodyReleasedQtyText : _line.GoodConditionQtyText;
        set
        {
            if (IsCustody) _line.CustodyReleasedQtyText = value;
            else _line.GoodConditionQtyText = value;
        }
    }

    public string MermaQtyText
    {
        get => IsCustody ? "0" : _line.DamagedMermaQtyText;
        set
        {
            if (!IsCustody) _line.DamagedMermaQtyText = value;
        }
    }

    public decimal LineSubtotalBsS => PricingCalculator.RoundToDigital(SelectedQuantity * _line.OriginalUnitPriceBsS);
    public string LineSubtotalDisplay => $"Bs.S {LineSubtotalBsS:N2}";

    public string? LineError => IsCustody ? _line.CustodyLineError : _line.DeliveredLineError;
    public bool HasLineError => !string.IsNullOrWhiteSpace(LineError);

    public IRelayCommand IncreaseMainCommand { get; }
    public IRelayCommand DecreaseMainCommand { get; }
    public IRelayCommand IncreaseMermaCommand { get; }
    public IRelayCommand DecreaseMermaCommand { get; }
    public IRelayCommand FillMaxCommand { get; }

    private void OnLinePropertyChanged(object? sender, PropertyChangedEventArgs e) => RaiseComputed();

    private void RaiseComputed()
    {
        OnPropertyChanged(nameof(HasMixedAvailability));
        OnPropertyChanged(nameof(ShowOriginPill));
        OnPropertyChanged(nameof(ShowDeliveredPill));
        OnPropertyChanged(nameof(AvailableQuantity));
        OnPropertyChanged(nameof(HasAvailable));
        OnPropertyChanged(nameof(AvailableDisplay));
        OnPropertyChanged(nameof(MainQuantity));
        OnPropertyChanged(nameof(MermaQuantity));
        OnPropertyChanged(nameof(SelectedQuantity));
        OnPropertyChanged(nameof(HasQuantity));
        OnPropertyChanged(nameof(HasMermaQuantity));
        OnPropertyChanged(nameof(CanDecreaseMain));
        OnPropertyChanged(nameof(CanDecreaseMerma));
        OnPropertyChanged(nameof(MainQtyText));
        OnPropertyChanged(nameof(MermaQtyText));
        OnPropertyChanged(nameof(LineSubtotalBsS));
        OnPropertyChanged(nameof(LineSubtotalDisplay));
        OnPropertyChanged(nameof(LineError));
        OnPropertyChanged(nameof(HasLineError));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _line.PropertyChanged -= OnLinePropertyChanged;
    }
}
