using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.Logging;
using Desktop.Client.Messages;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

/// <summary>
/// S9/S10: live operational lock state for Caja. Cash operations (cash in/out, advance and petty
/// cash) are disabled while the cash lock is active; sales lock only informs the banner. The
/// state is loaded from /api/shifts/current/locks (with active-session fallback) and updated by
/// the SignalR bridge message.
/// </summary>
public partial class CashDrawerViewModel
{
    private readonly IDailyClosureClientService? _lockService;
    private bool _isCashOperationsLocked;
    private bool _isSalesLocked;
    private bool _operationalLockMessageLogged;

    public bool IsCashOperationsLocked => _isCashOperationsLocked;

    public bool IsSalesLocked => _isSalesLocked;

    public bool ShowCashOperationsLockedBanner => IsCashOperationsLocked;

    public bool ShowSalesLockedBanner => IsSalesLocked;

    public bool ShowOperationalLockBanners => IsCashOperationsLocked || IsSalesLocked;

    public string CashOperationsLockedBannerTitle => "Operaciones en efectivo bloqueadas desde Cierre";

    public string CashOperationsLockedBannerDetail => ShiftOperationalLockConstants.CashOperationsLockedMessage;

    public string SalesLockedBannerTitle => "Ventas cerradas desde Cierre";

    public string SalesLockedBannerDetail => ShiftOperationalLockConstants.SalesLockedMessage;

    public bool CanProcessCashIn => IsAdmin && !IsCashOperationsLocked;

    public bool CanProcessCashOut => IsAdmin && !IsCashOperationsLocked;

    public bool CanProcessCashAdvance => IsSessionActive && !IsCashOperationsLocked;

    private void RegisterOperationalLocksMessaging()
    {
        WeakReferenceMessenger.Default.Register<ShiftOperationalLocksChangedMessage>(this, (recipient, message) =>
        {
            var vm = (CashDrawerViewModel)recipient;
            _dispatcherInvoker.Invoke(() =>
                vm.ApplyOperationalLockFlags(message.IsCashOperationsLocked, message.IsSalesLocked));
        });
    }

    /// <summary>
    /// S9/S10: authoritative lock snapshot from GET /api/shifts/current/locks. Without the
    /// lock client (legacy headless doubles) the active-session snapshot remains the fallback.
    /// </summary>
    public async Task RefreshOperationalLocksAsync()
    {
        if (_lockService is null)
        {
            ApplyOperationalLocksFromSession(ActiveSession);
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
                ApplyOperationalLocksDto(dto);
            }
        }
        catch (Exception ex)
        {
            if (!_operationalLockMessageLogged)
            {
                _operationalLockMessageLogged = true;
                ClientStateLogger.LogWarning(
                    $"[CASH_DRAWER] No se pudo consultar el estado de bloqueos operativos: {ex.Message}",
                    nameof(CashDrawerViewModel));
            }
        }
    }

    private void ApplyOperationalLocksFromSession(CashDrawerSessionDto? session)
    {
        ApplyOperationalLockFlags(
            session?.IsCashOperationsLocked == true,
            session?.IsSalesLocked == true);
    }

    private void ApplyOperationalLocksDto(ShiftOperationalLocksClientDto dto)
    {
        ApplyOperationalLockFlags(dto.IsCashOperationsLocked, dto.IsSalesLocked);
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
        OnPropertyChanged(nameof(IsCashOperationsLocked));
        OnPropertyChanged(nameof(IsSalesLocked));
        OnPropertyChanged(nameof(ShowCashOperationsLockedBanner));
        OnPropertyChanged(nameof(ShowSalesLockedBanner));
        OnPropertyChanged(nameof(ShowOperationalLockBanners));
        OnPropertyChanged(nameof(CanProcessCashIn));
        OnPropertyChanged(nameof(CanProcessCashOut));
        OnPropertyChanged(nameof(CanProcessCashAdvance));
        OnPropertyChanged(nameof(CanUsePettyCash));
        OnPropertyChanged(nameof(CanNavigateToDailyClosure));
        OnPropertyChanged(nameof(ShowNavigateToDailyClosureAction));
    }

    private void NotifyOperationalLockPermissionsChanged()
    {
        OnPropertyChanged(nameof(CanProcessCashIn));
        OnPropertyChanged(nameof(CanProcessCashOut));
        OnPropertyChanged(nameof(CanProcessCashAdvance));
        OnPropertyChanged(nameof(CanNavigateToDailyClosure));
        OnPropertyChanged(nameof(ShowNavigateToDailyClosureAction));
    }
}
