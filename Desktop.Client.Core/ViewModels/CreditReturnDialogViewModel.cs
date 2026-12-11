using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.DTOs;
using Desktop.Client.Helpers;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

/// <summary>
/// T4 (F3, S5/S7): devolución total o parcial de una venta a crédito. Las cantidades se validan
/// contra lo vendido; el valor devuelto y el reembolso del excedente pagado los calcula el servidor
/// sobre la base efectiva. La caja solo reintegra el monto efectivamente cobrado.
/// </summary>
public partial class CreditReturnDialogViewModel : ObservableObject, IDisposable
{
    private readonly ISalesService _salesService;
    private readonly IDialogService _dialogService;
    private readonly CreditReceivableClientItemDto _receivable;
    private readonly Guid? _claimToken;
    private readonly IdempotentAttemptKey _attemptKey = new();

    public ClaimConflictException? LostClaimConflict { get; private set; }

    public CreditReturnDialogViewModel(
        ISalesService salesService,
        IDialogService dialogService,
        CreditReceivableClientItemDto receivable,
        SaleDto sale,
        Guid? claimToken = null)
    {
        _salesService = salesService ?? throw new ArgumentNullException(nameof(salesService));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        _receivable = receivable ?? throw new ArgumentNullException(nameof(receivable));
        _claimToken = claimToken;

        CustomerName = string.IsNullOrWhiteSpace(receivable.CustomerName) ? "Cliente" : receivable.CustomerName;
        InvoiceDisplay = receivable.InvoiceDisplay;
        BalanceUSD = receivable.BalanceUSD;

        Lines = new ObservableCollection<CreditReturnLineViewModel>(
            (sale?.Items ?? new List<SaleItemDto>()).Select(item => new CreditReturnLineViewModel(item)));

        foreach (var line in Lines)
        {
            line.PropertyChanged += OnLinePropertyChanged;
        }
    }

    public string CustomerName { get; }

    public string InvoiceDisplay { get; }

    public decimal BalanceUSD { get; }

    public ObservableCollection<CreditReturnLineViewModel> Lines { get; }

    [ObservableProperty] private string _reason = string.Empty;
    [ObservableProperty] private bool _isProcessing;
    [ObservableProperty] private CreditReturnClientResultDto? _result;

    public decimal RequestedReturnUSD => Lines.Sum(line => line.SubtotalUSD);

    public string RequestedReturnDisplay => CurrencyDisplay.FormatPrimary(RequestedReturnUSD);

    public int ReasonLength => Reason.Length;

    public string ReasonCounterDisplay => $"{ReasonLength} / 500";

    public bool CanConfirm => !IsProcessing && RequestedReturnUSD > 0m;

    partial void OnIsProcessingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanConfirm));
        ConfirmCommand.NotifyCanExecuteChanged();
    }

    partial void OnReasonChanged(string value)
    {
        OnPropertyChanged(nameof(ReasonLength));
        OnPropertyChanged(nameof(ReasonCounterDisplay));
    }

    private void OnLinePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(CreditReturnLineViewModel.SubtotalUSD))
        {
            return;
        }

        OnPropertyChanged(nameof(RequestedReturnUSD));
        OnPropertyChanged(nameof(RequestedReturnDisplay));
        OnPropertyChanged(nameof(CanConfirm));
        ConfirmCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private async Task ConfirmAsync()
    {
        if (IsProcessing) return;

        var requested = Lines.Where(line => line.Quantity > 0m).ToList();
        if (requested.Count == 0)
        {
            _dialogService.ShowWarning("Devolución CxC", "Seleccione al menos una línea y su cantidad a devolver.");
            return;
        }

        var invalid = requested.FirstOrDefault(line => line.Quantity > line.MaxQuantity);
        if (invalid != null)
        {
            _dialogService.ShowWarning(
                "Devolución CxC",
                $"La cantidad a devolver de '{invalid.ProductName}' excede la cantidad vendida ({invalid.MaxQuantity:0.###}).");
            return;
        }

        if (Reason.Trim().Length > 500)
        {
            _dialogService.ShowWarning("Devolución CxC", "El motivo de la devolución no puede exceder 500 caracteres.");
            return;
        }

        if (!CanConfirm) return;

        IsProcessing = true;
        try
        {
            var items = requested.Select(line => new CreditReturnItemClientRequestDto
            {
                SaleItemId = line.SaleItemId,
                Quantity = line.Quantity
            }).ToList();
            string? reason = string.IsNullOrWhiteSpace(Reason) ? null : Reason.Trim();
            string signature = IdempotentAttemptSignature.Build(new
            {
                SaleId = _receivable.SaleId,
                Items = items,
                Reason = reason
            });

            var request = new CreditReturnRequestClientDto
            {
                Items = items,
                Reason = reason,
                IdempotencyKey = _attemptKey.GetOrCreate(signature)
            };

            Result = _claimToken.HasValue
                ? await _salesService.RegisterCreditReturnAsync(_receivable.SaleId, request, _claimToken)
                : await _salesService.RegisterCreditReturnAsync(_receivable.SaleId, request);
            _attemptKey.Reset();
            _dialogService.CloseCurrentModal(Result);
        }
        catch (ClaimConflictException ex)
        {
            LostClaimConflict = ex;
            _dialogService.ShowError("Conflicto de gestión", ex.Message);
            _dialogService.CloseCurrentModal(null);
        }
        catch (System.Net.Http.HttpRequestException)
        {
            _dialogService.ShowError("Devolución CxC", RecoverableOperationMessage.ConnectionInterrupted);
        }
        catch (System.Threading.Tasks.TaskCanceledException)
        {
            _dialogService.ShowError("Devolución CxC", RecoverableOperationMessage.ConnectionInterrupted);
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Devolución CxC", $"No se pudo registrar la devolución: {ex.Message}");
        }
        finally
        {
            IsProcessing = false;
        }
    }

    [RelayCommand]
    private void Close()
    {
        _attemptKey.Reset();
        _dialogService.CloseCurrentModal(null);
    }

    public void Dispose()
    {
        foreach (var line in Lines)
        {
            line.PropertyChanged -= OnLinePropertyChanged;
        }

        _attemptKey.Reset();
    }
}

/// <summary>Línea de la venta a crédito con la cantidad solicitada (tope = cantidad vendida).</summary>
public partial class CreditReturnLineViewModel : ObservableObject
{
    public CreditReturnLineViewModel(SaleItemDto item)
    {
        Item = item ?? throw new ArgumentNullException(nameof(item));
    }

    public SaleItemDto Item { get; }

    public int SaleItemId => Item.Id;

    public string ProductName => string.IsNullOrWhiteSpace(Item.ProductName) ? "Producto" : Item.ProductName;

    public decimal MaxQuantity => Item.Quantity;

    public bool IsFractional => Item.IsFractional;

    public decimal UnitPriceUSD => Item.UnitPrice;

    [RelayCommand]
    private void UseMax() => QuantityText = MaxQuantity.ToString("0.###", CultureInfo.InvariantCulture);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Quantity))]
    [NotifyPropertyChangedFor(nameof(SubtotalUSD))]
    private string _quantityText = "0";

    public decimal Quantity => CheckoutViewModel.ParseAmount(QuantityText);

    public decimal SubtotalUSD => Math.Round(Quantity * UnitPriceUSD, 2, MidpointRounding.AwayFromZero);
}

