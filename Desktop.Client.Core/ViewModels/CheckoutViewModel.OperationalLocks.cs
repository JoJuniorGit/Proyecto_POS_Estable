using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.Logging;
using Desktop.Client.Messages;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

/// <summary>
/// S9/S10: operational lock handling for the checkout modal. A sales lock freezes the finalize
/// gate; a cash-operations lock removes physical cash tenders/change methods while keeping
/// electronic payments usable. Server lock rejections surface the exact Spanish message.
/// </summary>
public partial class CheckoutViewModel
{
    private readonly IDailyClosureClientService? _lockService;
    private bool _isSalesLocked;
    private bool _isCashOperationsLocked;
    private bool _operationalLockMessageLogged;

    public Task? PendingOperationalLocksRefresh { get; private set; }

    public bool IsSalesLocked => _isSalesLocked;

    public bool IsCashOperationsLocked => _isCashOperationsLocked;

    public bool ShowSalesLockedBanner => IsSalesLocked;

    public bool ShowCashOperationsLockedBanner => IsCashOperationsLocked;

    public string SalesLockedBannerText => "Ventas cerradas desde Cierre";

    public string SalesLockedBannerDetail => ShiftOperationalLockConstants.SalesLockedMessage;

    public string CashOperationsLockedBannerText =>
        "Operaciones en efectivo bloqueadas desde Cierre — solo pagos electrónicos";

    public string CashOperationsLockedBannerDetail => ShiftOperationalLockConstants.CashOperationsLockedMessage;

    /// <summary>
    /// S10: cash methods disappear from the payment-method picker while the cash lock is active;
    /// electronic methods stay available.
    /// </summary>
    public bool HasCashPaymentsWhileLocked => IsCashOperationsLocked && Payments.Any(payment => payment.IsCash);

    public IEnumerable<PaymentMethodDto> SelectablePaymentMethods => IsCashOperationsLocked
        ? AvailableMethods.Where(method => !method.IsCash)
        : AvailableMethods;

    private void InitializeOperationalLocks()
    {
        WeakReferenceMessenger.Default.Register<ShiftOperationalLocksChangedMessage>(this, (recipient, message) =>
        {
            ((CheckoutViewModel)recipient).ApplyOperationalLockFlags(
                message.IsCashOperationsLocked,
                message.IsSalesLocked);
        });

        if (_lockService is not null)
        {
            PendingOperationalLocksRefresh = RefreshOperationalLocksAsync();
        }
    }

    public async Task RefreshOperationalLocksAsync()
    {
        if (_lockService is null)
        {
            return;
        }

        try
        {
            var request = _lockService.GetCurrentOperationalLocksAsync();
            if (request is null)
            {
                return;
            }

            var dto = await request;
            if (dto is not null)
            {
                ApplyOperationalLockFlags(dto.IsCashOperationsLocked, dto.IsSalesLocked);
            }
        }
        catch (Exception ex)
        {
            if (!_operationalLockMessageLogged)
            {
                _operationalLockMessageLogged = true;
                ClientStateLogger.LogWarning(
                    $"[CHECKOUT] No se pudo consultar el estado de bloqueos operativos: {ex.Message}",
                    nameof(CheckoutViewModel));
            }
        }
    }

    private void ApplyOperationalLockFlags(bool isCashOperationsLocked, bool isSalesLocked)
    {
        if (_isCashOperationsLocked == isCashOperationsLocked && _isSalesLocked == isSalesLocked)
        {
            return;
        }

        _isCashOperationsLocked = isCashOperationsLocked;
        _isSalesLocked = isSalesLocked;
        if (isCashOperationsLocked && SelectedMethod?.IsCash == true)
        {
            SelectedMethod = null;
        }

        OnPropertyChanged(nameof(IsSalesLocked));
        OnPropertyChanged(nameof(IsCashOperationsLocked));
        OnPropertyChanged(nameof(ShowSalesLockedBanner));
        OnPropertyChanged(nameof(ShowCashOperationsLockedBanner));
        OnPropertyChanged(nameof(HasCashPaymentsWhileLocked));
        OnPropertyChanged(nameof(SelectablePaymentMethods));
        OnPropertyChanged(nameof(CanAddPayment));
        OnPropertyChanged(nameof(CanFinalize));
        OnPropertyChanged(nameof(CanCompleteCreditSale));
        OnPropertyChanged(nameof(ValidationHelperMessage));
        AddPaymentCommand.NotifyCanExecuteChanged();
        FinalizeSaleCommand.NotifyCanExecuteChanged();
    }

    private static bool IsOperationalLockRejection(Exception exception)
    {
        if (exception is HttpRequestException { StatusCode: HttpStatusCode.Locked or HttpStatusCode.Conflict })
        {
            return true;
        }

        string? message = exception.Message;
        return !string.IsNullOrWhiteSpace(message)
            && (message.Contains("Las ventas están cerradas temporalmente", StringComparison.OrdinalIgnoreCase)
                || message.Contains("Las operaciones en efectivo están bloqueadas", StringComparison.OrdinalIgnoreCase));
    }
}
