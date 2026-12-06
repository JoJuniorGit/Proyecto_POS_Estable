using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Desktop.Client.Messages;
using Desktop.Client.Services;
using System;
using System.Threading.Tasks;

namespace Desktop.Client.ViewModels;

public partial class PosViewModel
{
    private ISalesReturnClientService? _salesReturnService;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsExchangeMode))]
    [NotifyPropertyChangedFor(nameof(ExchangeBannerHeadline))]
    [NotifyPropertyChangedFor(nameof(ExchangeBannerDetail))]
    [NotifyPropertyChangedFor(nameof(ExchangeCreditRemainingDisplay))]
    private PendingExchangeContext? _activeExchangeContext;

    public bool IsExchangeMode => ActiveExchangeContext != null;

    public string ExchangeBannerHeadline => ActiveExchangeContext != null
        ? $"MODO CAMBIO POR MERCANCÍA · {ActiveExchangeContext.InvoiceLabel}"
        : string.Empty;

    public string ExchangeBannerDetail => ActiveExchangeContext != null
        ? $"Crédito por devolución disponible: Bs.S {ActiveExchangeContext.AvailableCreditBsS:N2} · {ActiveExchangeContext.CustomerName}"
        : string.Empty;

    public string ExchangeCreditRemainingDisplay
    {
        get
        {
            if (ActiveExchangeContext == null) return string.Empty;
            decimal diff = Cart.TotalAmountLocal - ActiveExchangeContext.AvailableCreditBsS;
            if (diff > 0.01m)
                return $"Diferencia a cobrar: Bs.S {diff:N2}";
            if (diff < -0.01m)
                return $"Excedente a Bolsillo Bs.S: Bs.S {Math.Abs(diff):N2}";
            return "Cambio exacto (Bs.S 0,00 diferencia)";
        }
    }

    internal void AttachSalesReturnService(ISalesReturnClientService? salesReturnService)
    {
        _salesReturnService = salesReturnService;
    }

    public async Task EnterExchangeModeAsync(PendingExchangeContext context)
    {
        ActiveExchangeContext = context ?? throw new ArgumentNullException(nameof(context));

        await StartNewSaleAsync();

        if (Cart.CurrentSale != null
            && context.CustomerId.HasValue
            && context.CustomerId.Value > 0
            && Cart.CurrentSale.CustomerId != context.CustomerId.Value)
        {
            try
            {
                Cart.CurrentSale = await _salesService.UpdateSaleCustomerAsync(Cart.CurrentSale.Id, context.CustomerId.Value);
            }
            catch (Exception ex)
            {
                Core.Logging.ClientStateLogger.LogWarning($"No se pudo preasignar cliente al cambio: {ex.Message}", nameof(PosViewModel));
            }
        }

        OnPropertyChanged(nameof(ExchangeCreditRemainingDisplay));
    }

    [RelayCommand]
    public void CancelExchangeMode()
    {
        ActiveExchangeContext = null;
    }
}
