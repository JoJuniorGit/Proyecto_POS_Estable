using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Core.Logging;
using Desktop.Client.Messages;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

/// <summary>
/// S9/S10: "Cerrar ventas" operational locks panel inside Daily Closure. Both toggles are
/// independent; locking is allowed for closure-authorized roles and unlocking is Admin-only
/// with a mandatory reason. A SignalR message updates the badges immediately and Daily Closure
/// refreshes the snapshot on load and after closing (the rollover shift starts unlocked).
/// </summary>
public partial class DailyClosureViewModel
{
    private bool _isSalesLocked;
    private bool _isCashOperationsLocked;
    private DateTime? _salesLockedAtUtc;
    private DateTime? _cashLockedAtUtc;
    private string? _salesLockedByName;
    private string? _cashLockedByName;
    private bool _isOperationalLocksBusy;
    private string? _operationalLocksMessage;
    private bool _isOperationalLocksError;

    public bool IsSalesLocked => _isSalesLocked;

    public bool IsCashOperationsLocked => _isCashOperationsLocked;

    public DateTime? SalesLockedAtUtc => _salesLockedAtUtc;

    public DateTime? CashLockedAtUtc => _cashLockedAtUtc;

    public string? SalesLockedByName => _salesLockedByName;

    public string? CashLockedByName => _cashLockedByName;

    public bool IsOperationalLocksBusy
    {
        get => _isOperationalLocksBusy;
        private set => SetProperty(ref _isOperationalLocksBusy, value);
    }

    public string? OperationalLocksMessage
    {
        get => _operationalLocksMessage;
        private set
        {
            if (SetProperty(ref _operationalLocksMessage, value))
            {
                OnPropertyChanged(nameof(HasOperationalLocksMessage));
            }
        }
    }

    public bool HasOperationalLocksMessage => !string.IsNullOrWhiteSpace(_operationalLocksMessage);

    public bool IsOperationalLocksError
    {
        get => _isOperationalLocksError;
        private set
        {
            if (SetProperty(ref _isOperationalLocksError, value))
            {
                OnPropertyChanged(nameof(OperationalLocksMessageColor));
            }
        }
    }

    public string OperationalLocksMessageColor => IsOperationalLocksError ? "#B91C1C" : "#15803D";

    public bool IsAdminSession => UserSession?.IsAdmin == true;

    public bool CanManageOperationalLocks => HasDailyClosurePermission;

    public bool CanToggleSalesLock => HasDailyClosurePermission
        && !IsOperationalLocksBusy
        && (!IsSalesLocked || IsAdminSession);

    public bool CanToggleCashOperationsLock => HasDailyClosurePermission
        && !IsOperationalLocksBusy
        && (!IsCashOperationsLocked || IsAdminSession);

    public string SalesLockBadgeText => IsSalesLocked ? "Ventas cerradas" : "Ventas abiertas";

    public string CashOperationsLockBadgeText => IsCashOperationsLocked ? "Efectivo bloqueado" : "Efectivo operativo";

    public string SalesLockActionText => IsSalesLocked ? "Desbloquear" : "Bloquear ventas del sistema";

    public string CashOperationsLockActionText => IsCashOperationsLocked ? "Desbloquear" : "Bloquear operaciones en efectivo";

    public string OperationalLocksHelperText =>
        "Ambos bloqueos se desactivan automáticamente al completar el Cierre Diario y abrir el siguiente turno.";

    public string AdminOnlyUnlockNotice => ShiftOperationalLockConstants.AdminOnlyUnlockNotice;

    public bool ShowSalesAdminOnlyUnlockNotice => IsSalesLocked && !IsAdminSession && HasDailyClosurePermission;

    public bool ShowCashAdminOnlyUnlockNotice => IsCashOperationsLocked && !IsAdminSession && HasDailyClosurePermission;

    public bool ShowAdminOnlyUnlockNotice => ShowSalesAdminOnlyUnlockNotice || ShowCashAdminOnlyUnlockNotice;

    public string SalesLockMetaDisplay => FormatLockMetaDisplay(IsSalesLocked, SalesLockedByName, SalesLockedAtUtc);

    public string CashOperationsLockMetaDisplay => FormatLockMetaDisplay(IsCashOperationsLocked, CashLockedByName, CashLockedAtUtc);

    private static string FormatLockMetaDisplay(bool locked, string? lockedByName, DateTime? lockedAtUtc)
    {
        if (!locked)
        {
            return string.Empty;
        }

        string actor = string.IsNullOrWhiteSpace(lockedByName) ? "Administrador" : lockedByName!.Trim();
        return lockedAtUtc.HasValue
            ? $"Bloqueado por {actor} · {lockedAtUtc.Value.ToLocalTime():dd/MM/yyyy HH:mm}"
            : $"Bloqueado por {actor}";
    }

    private void RegisterOperationalLocksMessaging()
    {
        WeakReferenceMessenger.Default.Register<ShiftOperationalLocksChangedMessage>(this, (recipient, message) =>
        {
            ((DailyClosureViewModel)recipient).ApplyOperationalLockFlags(
                message.IsCashOperationsLocked,
                message.IsSalesLocked);
        });
    }

    /// <summary>
    /// S9/S10: authoritative snapshot load from GET /api/shifts/current/locks. Background
    /// failures are logged without blocking the closure form; explicit toggles surface errors.
    /// </summary>
    public async Task RefreshOperationalLocksAsync()
    {
        if (!HasDailyClosurePermission)
        {
            ClearOperationalLocksState();
            return;
        }

        try
        {
            var request = _closureService.GetCurrentOperationalLocksAsync();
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
            ClientStateLogger.LogWarning(
                $"[DAILY_CLOSURE] No se pudo consultar el estado de bloqueos operativos: {ex.Message}",
                nameof(DailyClosureViewModel));
        }
    }

    private void ApplyOperationalLocksDto(ShiftOperationalLocksClientDto dto)
    {
        _isSalesLocked = dto.IsSalesLocked;
        _isCashOperationsLocked = dto.IsCashOperationsLocked;
        _salesLockedAtUtc = dto.SalesLockedAtUtc;
        _salesLockedByName = dto.SalesLockedByName;
        _cashLockedAtUtc = dto.CashLockedAtUtc;
        _cashLockedByName = dto.CashLockedByName;
        NotifyOperationalLockStateChanged();
    }

    private void ApplyOperationalLockFlags(bool isCashOperationsLocked, bool isSalesLocked)
    {
        _isCashOperationsLocked = isCashOperationsLocked;
        _isSalesLocked = isSalesLocked;
        if (!isSalesLocked)
        {
            _salesLockedAtUtc = null;
            _salesLockedByName = null;
        }

        if (!isCashOperationsLocked)
        {
            _cashLockedAtUtc = null;
            _cashLockedByName = null;
        }

        NotifyOperationalLockStateChanged();
    }

    [RelayCommand(CanExecute = nameof(CanToggleSalesLock))]
    private async Task ToggleSalesLockAsync()
    {
        if (!CanToggleSalesLock)
        {
            return;
        }

        if (IsSalesLocked)
        {
            await UnlockWithReasonAsync(ShiftOperationalLockConstants.LockTypeSales);
            return;
        }

        await ApplyOperationalLockAsync(ShiftOperationalLockConstants.LockTypeSales, locked: true, reason: null);
    }

    [RelayCommand(CanExecute = nameof(CanToggleCashOperationsLock))]
    private async Task ToggleCashOperationsLockAsync()
    {
        if (!CanToggleCashOperationsLock)
        {
            return;
        }

        if (IsCashOperationsLocked)
        {
            await UnlockWithReasonAsync(ShiftOperationalLockConstants.LockTypeCash);
            return;
        }

        await ApplyOperationalLockAsync(ShiftOperationalLockConstants.LockTypeCash, locked: true, reason: null);
    }

    private async Task UnlockWithReasonAsync(string lockType)
    {
        if (!IsAdminSession)
        {
            SetOperationalLocksError(ShiftOperationalLockConstants.AdminOnlyUnlockMessage);
            _dialogService.ShowWarning("Desbloqueo Restringido", ShiftOperationalLockConstants.AdminOnlyUnlockMessage);
            return;
        }

        string prompt = lockType == ShiftOperationalLockConstants.LockTypeSales
            ? "Motivo para desbloquear ventas"
            : "Motivo para desbloquear operaciones en efectivo";
        string? reason = await _dialogService.ShowTextInputAsync(
            prompt,
            "Indique el motivo del desbloqueo manual (obligatorio)");
        if (reason is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            SetOperationalLocksError(ShiftOperationalLockConstants.UnlockReasonRequiredMessage);
            _dialogService.ShowWarning("Motivo Obligatorio", ShiftOperationalLockConstants.UnlockReasonRequiredMessage);
            return;
        }

        await ApplyOperationalLockAsync(lockType, locked: false, reason: reason.Trim());
    }

    private async Task ApplyOperationalLockAsync(string lockType, bool locked, string? reason)
    {
        if (!HasDailyClosurePermission || IsOperationalLocksBusy)
        {
            return;
        }

        IsOperationalLocksBusy = true;
        NotifyOperationalLockStateChanged();
        try
        {
            var request = _closureService.SetOperationalLockAsync(lockType, locked, reason);
            var dto = request is null ? null : await request;
            if (dto is not null)
            {
                ApplyOperationalLocksDto(dto);
            }
            else
            {
                ApplyOperationalLockFlags(
                    lockType == ShiftOperationalLockConstants.LockTypeCash ? locked : IsCashOperationsLocked,
                    lockType == ShiftOperationalLockConstants.LockTypeSales ? locked : IsSalesLocked);
            }

            SetOperationalLocksMessage(BuildOperationalLockSuccessMessage(lockType, locked), isError: false);
        }
        catch (Exception ex)
        {
            SetOperationalLocksError(ex.Message);
            _dialogService.ShowError("Cerrar ventas", ex.Message);
        }
        finally
        {
            IsOperationalLocksBusy = false;
            NotifyOperationalLockStateChanged();
        }
    }

    private static string BuildOperationalLockSuccessMessage(string lockType, bool locked)
    {
        if (lockType == ShiftOperationalLockConstants.LockTypeSales)
        {
            return locked ? "Ventas del sistema bloqueadas." : "Ventas del sistema desbloqueadas.";
        }

        return locked ? "Operaciones en efectivo bloqueadas." : "Operaciones en efectivo desbloqueadas.";
    }

    private void SetOperationalLocksMessage(string message, bool isError)
    {
        IsOperationalLocksError = isError;
        OperationalLocksMessage = message;
    }

    private void SetOperationalLocksError(string message)
    {
        SetOperationalLocksMessage(message, isError: true);
    }

    private void NotifyOperationalLockStateChanged()
    {
        OnPropertyChanged(nameof(IsSalesLocked));
        OnPropertyChanged(nameof(IsCashOperationsLocked));
        OnPropertyChanged(nameof(SalesLockedAtUtc));
        OnPropertyChanged(nameof(CashLockedAtUtc));
        OnPropertyChanged(nameof(SalesLockedByName));
        OnPropertyChanged(nameof(CashLockedByName));
        OnPropertyChanged(nameof(IsOperationalLocksBusy));
        OnPropertyChanged(nameof(IsAdminSession));
        OnPropertyChanged(nameof(CanManageOperationalLocks));
        OnPropertyChanged(nameof(CanToggleSalesLock));
        OnPropertyChanged(nameof(CanToggleCashOperationsLock));
        OnPropertyChanged(nameof(SalesLockBadgeText));
        OnPropertyChanged(nameof(CashOperationsLockBadgeText));
        OnPropertyChanged(nameof(SalesLockActionText));
        OnPropertyChanged(nameof(CashOperationsLockActionText));
        OnPropertyChanged(nameof(ShowSalesAdminOnlyUnlockNotice));
        OnPropertyChanged(nameof(ShowCashAdminOnlyUnlockNotice));
        OnPropertyChanged(nameof(ShowAdminOnlyUnlockNotice));
        OnPropertyChanged(nameof(SalesLockMetaDisplay));
        OnPropertyChanged(nameof(CashOperationsLockMetaDisplay));
        ToggleSalesLockCommand.NotifyCanExecuteChanged();
        ToggleCashOperationsLockCommand.NotifyCanExecuteChanged();
    }

    private void NotifyOperationalLockPermissionsChanged()
    {
        OnPropertyChanged(nameof(IsAdminSession));
        OnPropertyChanged(nameof(CanManageOperationalLocks));
        OnPropertyChanged(nameof(CanToggleSalesLock));
        OnPropertyChanged(nameof(CanToggleCashOperationsLock));
        OnPropertyChanged(nameof(ShowSalesAdminOnlyUnlockNotice));
        OnPropertyChanged(nameof(ShowCashAdminOnlyUnlockNotice));
        OnPropertyChanged(nameof(ShowAdminOnlyUnlockNotice));
        ToggleSalesLockCommand.NotifyCanExecuteChanged();
        ToggleCashOperationsLockCommand.NotifyCanExecuteChanged();
    }

    private void ClearOperationalLocksState()
    {
        _isSalesLocked = false;
        _isCashOperationsLocked = false;
        _salesLockedAtUtc = null;
        _cashLockedAtUtc = null;
        _salesLockedByName = null;
        _cashLockedByName = null;
        _isOperationalLocksBusy = false;
        _operationalLocksMessage = null;
        _isOperationalLocksError = false;
        OnPropertyChanged(nameof(OperationalLocksMessage));
        OnPropertyChanged(nameof(HasOperationalLocksMessage));
        OnPropertyChanged(nameof(OperationalLocksMessageColor));
        NotifyOperationalLockStateChanged();
    }
}
