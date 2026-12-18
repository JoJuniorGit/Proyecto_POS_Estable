using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.Logging;
using Desktop.Client.Messages;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

/// <summary>
/// S9/S10: live operational lock banners for the POS. Sales lock freezes starting/holding/
/// checkout actions; cash lock keeps the POS usable for electronic payments while Checkout
/// removes physical cash tenders. State is loaded on session init and pushed by SignalR.
/// </summary>
public partial class PosViewModel
{
    private readonly IDailyClosureClientService? _lockService;
    private bool _isSalesLocked;
    private bool _isCashOperationsLocked;
    private bool _operationalLockMessageLogged;

    public bool IsSalesLocked => _isSalesLocked;

    public bool IsCashOperationsLocked => _isCashOperationsLocked;

    public bool ShowSalesLockedBanner => IsSalesLocked;

    public bool ShowCashOperationsLockedBanner => IsCashOperationsLocked;

    public string SalesLockedBannerText => "Ventas cerradas desde Cierre";

    public string SalesLockedBannerDetail => ShiftOperationalLockConstants.SalesLockedMessage;

    public string CashOperationsLockedBannerText =>
        "Operaciones en efectivo bloqueadas desde Cierre — solo pagos electrónicos";

    public string CashOperationsLockedBannerDetail => ShiftOperationalLockConstants.CashOperationsLockedMessage;

    private void RegisterOperationalLocksMessaging()
    {
        WeakReferenceMessenger.Default.Register<ShiftOperationalLocksChangedMessage>(this, (recipient, message) =>
        {
            var vm = (PosViewModel)recipient;
            _dispatcherInvoker.Invoke(() =>
                vm.ApplyOperationalLockFlags(message.IsCashOperationsLocked, message.IsSalesLocked));
        });
    }

    /// <summary>
    /// S9/S10: authoritative snapshot from GET /api/shifts/current/locks. Called on POS
    /// initialization and manual refresh; unavailable lock client leaves the POS unlocked.
    /// </summary>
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
                    $"[POS] No se pudo consultar el estado de bloqueos operativos: {ex.Message}",
                    nameof(PosViewModel));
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
        NotifyOperationalLockStateChanged();
    }

    private void ResetOperationalLocksState()
    {
        _operationalLockMessageLogged = false;
        _isCashOperationsLocked = false;
        _isSalesLocked = false;
        NotifyOperationalLockStateChanged();
    }

    private void NotifyOperationalLockStateChanged()
    {
        OnPropertyChanged(nameof(IsSalesLocked));
        OnPropertyChanged(nameof(IsCashOperationsLocked));
        OnPropertyChanged(nameof(ShowSalesLockedBanner));
        OnPropertyChanged(nameof(ShowCashOperationsLockedBanner));
    }
}
