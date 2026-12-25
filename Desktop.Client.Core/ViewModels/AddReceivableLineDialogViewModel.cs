using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.DTOs;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

/// <summary>
/// 8.254 (S4): elegir una deuda abierta del cliente y el monto (total o parcial) para agregarla
/// como línea cobrable del carrito. El cobro se imputa al completar la venta (cada cobro entra
/// como venta con factura); la línea no descuenta stock.
/// </summary>
public partial class AddReceivableLineDialogViewModel : ObservableObject
{
    private const decimal BalanceTolerance = 0.005m;

    private readonly ISalesService _salesService;
    private readonly IDialogService _dialogService;

    public AddReceivableLineDialogViewModel(
        ISalesService salesService,
        IDialogService dialogService,
        int saleId,
        int customerId,
        string customerName,
        decimal exchangeRate,
        IEnumerable<CreditReceivableClientItemDto> openReceivables)
    {
        _salesService = salesService ?? throw new ArgumentNullException(nameof(salesService));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        SaleId = saleId;
        CustomerId = customerId;
        CustomerName = string.IsNullOrWhiteSpace(customerName) ? "Cliente" : customerName;
        ExchangeRate = exchangeRate;
        OpenReceivables = new ObservableCollection<CreditReceivableClientItemDto>(
            (openReceivables ?? Enumerable.Empty<CreditReceivableClientItemDto>()).Where(item => item.IsOpen));

        SelectedReceivable = OpenReceivables.FirstOrDefault();
    }

    public int SaleId { get; }
    public int CustomerId { get; }
    public string CustomerName { get; }
    public decimal ExchangeRate { get; }
    public ObservableCollection<CreditReceivableClientItemDto> OpenReceivables { get; }

    [ObservableProperty]
    private CreditReceivableClientItemDto? _selectedReceivable;

    [ObservableProperty]
    private string _amountText = string.Empty;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private bool _isProcessing;

    public string CustomerDisplay => $"Cliente: {CustomerName}";

    public bool HasSelectedReceivable => SelectedReceivable != null;

    public string SelectedBalanceDisplay => SelectedReceivable == null
        ? string.Empty
        : $"Saldo pendiente: {SelectedReceivable.BalanceDisplay} · vence {SelectedReceivable.DueDateDisplay}";

    public decimal ParsedAmount => TryParseAmount(AmountText, out decimal amount) ? amount : 0m;

    public string AmountHint
    {
        get
        {
            if (SelectedReceivable == null) return "Seleccione una deuda abierta.";
            decimal amount = ParsedAmount;
            if (amount <= 0m) return "Ingrese un monto mayor a cero (puede ser total o parcial).";
            if (amount > SelectedReceivable.BalanceUSD + BalanceTolerance)
            {
                return $"El monto excede el saldo pendiente ({SelectedReceivable.BalanceDisplay}).";
            }

            decimal remaining = Math.Max(0m, SelectedReceivable.BalanceUSD - amount);
            return remaining <= BalanceTolerance
                ? "Cobrará la deuda completa con esta venta."
                : $"Saldo restante de la deuda: $ {remaining:N2}.";
        }
    }

    public bool CanSubmit => !IsProcessing
        && SelectedReceivable != null
        && ParsedAmount > 0m
        && ParsedAmount <= SelectedReceivable.BalanceUSD + BalanceTolerance;

    partial void OnSelectedReceivableChanged(CreditReceivableClientItemDto? value)
    {
        if (value != null)
        {
            AmountText = value.BalanceUSD.ToString("0.####", CultureInfo.InvariantCulture);
        }

        OnPropertyChanged(nameof(HasSelectedReceivable));
        OnPropertyChanged(nameof(SelectedBalanceDisplay));
        NotifyAmountChanged();
    }

    partial void OnAmountTextChanged(string value)
    {
        ErrorMessage = null;
        NotifyAmountChanged();
    }

    partial void OnIsProcessingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSubmit));
    }

    private void NotifyAmountChanged()
    {
        OnPropertyChanged(nameof(ParsedAmount));
        OnPropertyChanged(nameof(AmountHint));
        OnPropertyChanged(nameof(CanSubmit));
    }

    [RelayCommand]
    private async Task ConfirmAsync()
    {
        if (!CanSubmit || SelectedReceivable == null) return;

        int receivableId = SelectedReceivable.ReceivableId;
        decimal amount = Math.Round(ParsedAmount, 4, MidpointRounding.AwayFromZero);
        IsProcessing = true;
        ErrorMessage = null;
        try
        {
            var sale = await _salesService.AddReceivableCollectionItemAsync(
                SaleId,
                receivableId,
                amount,
                ExchangeRate);
            _dialogService.CloseCurrentModal(sale);
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsProcessing = false;
        }
    }

    [RelayCommand]
    private void Close()
    {
        if (IsProcessing) return;
        _dialogService.CloseCurrentModal(null);
    }

    private static bool TryParseAmount(string text, out decimal amount)
    {
        if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.CurrentCulture, out amount)) return true;
        return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out amount);
    }
}
