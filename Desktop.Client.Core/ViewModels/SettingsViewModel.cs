using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Desktop.Client.Services;
using Core.DTOs;
using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Linq;
using Core.Common;
using Core.Diagnostics;

namespace Desktop.Client.ViewModels;

public partial class SettingsViewModel : ObservableObject, IDisposable, ISessionResettable
{
    private readonly IPaymentService _paymentService;
    private readonly ISettingsService _settingsService;
    private readonly IProfitabilityClientService? _profitabilityService;
    private readonly IConnectionManager? _connectionManager;
    private EventHandler<ConnectionStatusEventArgs>? _connectionStatusHandler;
    private bool _isDialogOpen;
    private bool _disposed;

    private bool _isLoading;
    public bool IsLoading
    {
        get => _isLoading;
        set => SetProperty(ref _isLoading, value);
    }

    private string _errorMessage = string.Empty;
    public string ErrorMessage
    {
        get => _errorMessage;
        set => SetProperty(ref _errorMessage, value);
    }

    [ObservableProperty]
    private string _currentServerAddress = "https://localhost:5001/";

    [ObservableProperty]
    private string _connectionStatusText = "Conectado";

    [ObservableProperty]
    private string _connectionStatusColor = "#27AE60";

    [ObservableProperty]
    private bool _allowNegativeStock;

    [ObservableProperty]
    private bool _autoBsSChangeEnabled = true;

    public bool ManualPriceAdminAllowed => true;

    [ObservableProperty]
    private bool _manualPriceManagerAllowed = true;

    [ObservableProperty]
    private bool _manualPriceCashierAllowed;

    [ObservableProperty]
    private string _manualPricePolicyStatus = string.Empty;

    [ObservableProperty]
    private string _timeZoneAutoSaveStatus = "✓ Guardado";

    [ObservableProperty]
    private string _selectedTimeZoneCurrentTimeDisplay = DateTime.Now.ToString("dd/MM/yyyy hh:mm tt", Core.Helpers.MoneyFormat.Culture);

    // S1/S9: apartado activo de Configuración. Es estado de presentación puro: el setter no
    // dispara cargas ni persiste nada; EnsureLoadedAsync sigue siendo la única fuente de carga.
    [ObservableProperty]
    private int _selectedSettingsSectionIndex;

    public ObservableCollection<PaymentMethodDto> PaymentMethods { get; } = new();
    public ObservableCollection<TimeZoneInfo> AvailableTimeZones { get; } = new();

    private TimeZoneInfo? _selectedTimeZone;
    public TimeZoneInfo? SelectedTimeZone
    {
        get => _selectedTimeZone;
        set
        {
            if (SetProperty(ref _selectedTimeZone, value))
            {
                UpdateTimeZonePreview(value);
                RefreshBackupOverviewDisplayForTimeZone();
                OnSelectedTimeZoneChangedAsync(value).SafeFireAndForget("Settings.TimeZoneChanged");
            }
        }
    }

    private readonly IDialogService? _dialogService;
    private readonly IDispatcherInvoker _dispatcherInvoker;

    public SettingsViewModel(
        IPaymentService paymentService,
        ISettingsService settingsService,
        UserSession? userSession = null,
        IDialogService? dialogService = null,
        IConnectionManager? connectionManager = null,
        IDispatcherInvoker? dispatcherInvoker = null,
        IProfitabilityClientService? profitabilityService = null,
        IBackupClientService? backupService = null)
    {
        _paymentService = paymentService;
        _settingsService = settingsService;
        _profitabilityService = profitabilityService;
        _backupService = backupService;
        UserSession = userSession;
        _dialogService = dialogService;
        _connectionManager = connectionManager;
        _dispatcherInvoker = dispatcherInvoker ?? new InlineDispatcherInvoker();

        if (_connectionManager != null)
        {
            CurrentServerAddress = _connectionManager.CurrentServerAddress;
            UpdateConnectionStatusDisplay(_connectionManager.Status);

            _connectionStatusHandler = OnConnectionStatusChanged;
            _connectionManager.ConnectionStatusChanged += _connectionStatusHandler;
        }

        // 8.5-W4: El constructor NO dispara fetch. EnsureLoadedAsync() es la única fuente de carga
        // (idempotente) y evita fetches duplicados en navegación al VM.
    }

    private bool _hasLoaded;

    public async Task EnsureLoadedAsync()
    {
        if (_hasLoaded) return;
        if (UserSession == null || UserSession.IsLoggedIn)
        {
            StartupTimeline.Mark("Wpf.Settings.Load.Start");
            await Task.WhenAll(
                LoadMethodsAsync(),
                LoadTimeZonesAsync(),
                LoadCurrencyFormatAsync(),
                LoadAllowNegativeStockAsync(),
                LoadAutoBsSChangeEnabledAsync(),
                LoadManualPriceOverridePolicyAsync(),
                // 8.184-T4 (S2): pol�ticas globales de precios y redondeo (fallback silencioso a defaults).
                LoadPricingPoliciesAsync(),
                // Comisiones del adelanto de efectivo (lectura Admin/Manager; escritura solo Admin).
                LoadCashAdvanceCommissionAsync(),
                // F4-WU1: reglas de comisi�n de medios de pago (Admin-only, misma pol�tica del endpoint F3).
                LoadPaymentMethodFeeRulesAsync());
            await LoadAdvanceExpirationDaysAsync();
            await LoadReturnWindowDaysAsync();
            await LoadCheckoutTolerancesAsync();
            await LoadBackupOverviewAsync();
            _hasLoaded = true;
            StartupTimeline.Mark("Wpf.Settings.Load.Done");
        }
    }

    public UserSession? UserSession { get; }

    private async Task LoadAllowNegativeStockAsync()
    {
        AllowNegativeStock = await _settingsService.GetAllowNegativeStockAsync();
    }

    private async Task LoadAutoBsSChangeEnabledAsync()
    {
        AutoBsSChangeEnabled = await _settingsService.GetAutoBsSChangeEnabledAsync();
    }

    private async Task LoadManualPriceOverridePolicyAsync()
    {
        var policy = await _settingsService.GetManualPriceOverridePolicyAsync();
        var roles = policy?.AllowedRoles ?? new System.Collections.Generic.List<string> { "Admin", "Manager" };
        ManualPriceManagerAllowed = roles.Any(r => string.Equals(r, "Manager", StringComparison.OrdinalIgnoreCase));
        ManualPriceCashierAllowed = roles.Any(r => string.Equals(r, "Cashier", StringComparison.OrdinalIgnoreCase));
        ManualPricePolicyStatus = string.Empty;
    }

    [RelayCommand]
    private async Task SaveManualPriceOverridePolicyAsync()
    {
        if (UserSession?.CanMutateSettings != true)
        {
            return;
        }

        var roles = new System.Collections.Generic.List<string> { "Admin" };
        if (ManualPriceManagerAllowed) roles.Add("Manager");
        if (ManualPriceCashierAllowed) roles.Add("Cashier");

        try
        {
            var updated = await _settingsService.SetManualPriceOverridePolicyAsync(roles);
            ManualPriceManagerAllowed = updated.AllowedRoles.Any(r => string.Equals(r, "Manager", StringComparison.OrdinalIgnoreCase));
            ManualPriceCashierAllowed = updated.AllowedRoles.Any(r => string.Equals(r, "Cashier", StringComparison.OrdinalIgnoreCase));
            ManualPricePolicyStatus = "✓ Guardado";
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError($"Error al guardar permisos de precio manual: {ex.Message}", nameof(SettingsViewModel));
            ManualPricePolicyStatus = string.Empty;
            await LoadManualPriceOverridePolicyAsync();
            _dialogService?.ShowError("Permisos de Precio Manual", "No se pudo guardar la configuración de roles. Intente nuevamente.");
        }
    }

    [RelayCommand]
    private async Task ToggleAllowNegativeStockAsync()
    {
        try
        {
            await _settingsService.SetAllowNegativeStockAsync(AllowNegativeStock);
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError($"Error al guardar la configuración de stock negativo: {ex.Message}", nameof(SettingsViewModel));
            _dialogService?.ShowError("Stock Negativo", "No se pudo guardar la configuración. Intente nuevamente.");
        }
    }

    [RelayCommand]
    private async Task ToggleAutoBsSChangeEnabledAsync()
    {
        bool desired = AutoBsSChangeEnabled;
        try
        {
            await _settingsService.SetAutoBsSChangeEnabledAsync(desired);
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError($"Error al guardar la configuración de vuelto automático en Bs.S: {ex.Message}", nameof(SettingsViewModel));
            AutoBsSChangeEnabled = !desired;
            _dialogService?.ShowError("Vuelto Bs.S", "No se pudo guardar la configuración. Intente nuevamente.");
        }
    }

    [RelayCommand]
    private async Task LoadMethodsAsync()
    {
        if (UserSession != null && !UserSession.IsLoggedIn) return;

        IsLoading = true;
        ErrorMessage = string.Empty;
        PaymentMethods.Clear();

        try
        {
            var methods = await _paymentService.GetAllMethodsAsync();
            foreach (var m in methods)
            {
                PaymentMethods.Add(m);
            }

            SyncFeeEligiblePaymentMethods();
            RefreshPaymentMethodOrderFlags();
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError($"Error al cargar métodos de pago: {ex.Message}", nameof(SettingsViewModel));
            ErrorMessage = "No se pudieron cargar los métodos de pago. Verifique la conexión con el servidor e intente nuevamente.";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void RefreshPaymentMethodOrderFlags()
    {
        for (int i = 0; i < PaymentMethods.Count; i++)
        {
            PaymentMethods[i].IsFirst = i == 0;
            PaymentMethods[i].IsLast = i == PaymentMethods.Count - 1;
        }
    }

    [RelayCommand]
    private async Task SetActiveStatusAsync(PaymentMethodDto method)
    {
        try
        {
            await _paymentService.UpdateAsync(method);
            RefreshPaymentMethodOrderFlags();
            WeakReferenceMessenger.Default.Send(new PaymentMethodsChangedMessage());
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError($"Error al actualizar el estado del método de pago: {ex.Message}", nameof(SettingsViewModel));
            if (_dialogService != null) _dialogService.ShowError("Error", "No se pudo actualizar el estado del método de pago. Intente nuevamente.");
            method.IsActive = !method.IsActive; // Revert
            OnPropertyChanged(nameof(PaymentMethods));
        }
    }

    [RelayCommand]
    private async Task UpdateReferenceRequirementAsync(PaymentMethodDto method)
    {
        try
        {
            await _paymentService.UpdateAsync(method);
            RefreshPaymentMethodOrderFlags();
            WeakReferenceMessenger.Default.Send(new PaymentMethodsChangedMessage());
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError($"Error al actualizar la regla del método de pago: {ex.Message}", nameof(SettingsViewModel));
            if (_dialogService != null) _dialogService.ShowError("Error", "No se pudo actualizar la regla del método de pago. Intente nuevamente.");
            method.RequiresReference = !method.RequiresReference; // Revert
            OnPropertyChanged(nameof(PaymentMethods));
        }
    }

    [RelayCommand]
    private async Task UpdateRefundPayoutRequirementAsync(PaymentMethodDto method)
    {
        // Wave 2 Money Refund: the checkbox already flipped AllowsRefundPayout; persist or revert.
        try
        {
            await _paymentService.UpdateAsync(method);
            RefreshPaymentMethodOrderFlags();
            WeakReferenceMessenger.Default.Send(new PaymentMethodsChangedMessage());
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError($"Error al actualizar el uso en devoluciones del método de pago: {ex.Message}", nameof(SettingsViewModel));
            if (_dialogService != null) _dialogService.ShowError("Error", "No se pudo actualizar el uso en devoluciones de dinero del método de pago. Intente nuevamente.");
            method.AllowsRefundPayout = !method.AllowsRefundPayout; // Revert
            OnPropertyChanged(nameof(PaymentMethods));
        }
    }

    [RelayCommand]
    private async Task UpdateAllowForChangeAsync(PaymentMethodDto method)
    {
        // S7: the pill already flipped AllowForChange; persist or revert like the other toggles.
        try
        {
            await _paymentService.UpdateAsync(method);
            RefreshPaymentMethodOrderFlags();
            WeakReferenceMessenger.Default.Send(new PaymentMethodsChangedMessage());
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError($"Error al actualizar el uso en vueltos del método de pago: {ex.Message}", nameof(SettingsViewModel));
            if (_dialogService != null) _dialogService.ShowError("Error", "No se pudo actualizar el uso en vueltos del método de pago. Intente nuevamente.");
            method.AllowForChange = !method.AllowForChange; // Revert
            OnPropertyChanged(nameof(PaymentMethods));
        }
    }

    [RelayCommand]
    private async Task UpdateAllowForRefundAsync(PaymentMethodDto method)
    {
        // S7: the pill already flipped AllowForRefund; persist or revert like the other toggles.
        try
        {
            await _paymentService.UpdateAsync(method);
            RefreshPaymentMethodOrderFlags();
            WeakReferenceMessenger.Default.Send(new PaymentMethodsChangedMessage());
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError($"Error al actualizar el uso en devoluciones del método de pago: {ex.Message}", nameof(SettingsViewModel));
            if (_dialogService != null) _dialogService.ShowError("Error", "No se pudo actualizar el uso en devoluciones del método de pago. Intente nuevamente.");
            method.AllowForRefund = !method.AllowForRefund; // Revert
            OnPropertyChanged(nameof(PaymentMethods));
        }
    }

    [RelayCommand]
    private async Task TogglePaymentTypeAsync(PaymentMethodDto method)
    {
        if (method == null) return;
        var original = method.IsCash;
        try
        {
            method.IsCash = !method.IsCash;
            var updated = await _paymentService.UpdateAsync(method);
            var index = PaymentMethods.IndexOf(method);
            if (index >= 0)
            {
                PaymentMethods[index] = new PaymentMethodDto
                {
                    Id = updated.Id,
                    Name = updated.Name,
                    IsActive = updated.IsActive,
                    RequiresReference = updated.RequiresReference,
                    IsCash = updated.IsCash,
                    Currency = updated.Currency,
                    DisplayOrder = updated.DisplayOrder,
                    IsDeleted = updated.IsDeleted,
                    AllowsRefundPayout = updated.AllowsRefundPayout,
                    AllowForChange = updated.AllowForChange,
                    AllowForRefund = updated.AllowForRefund
                };
            }
            RefreshPaymentMethodOrderFlags();
            WeakReferenceMessenger.Default.Send(new PaymentMethodsChangedMessage());
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError($"Error al cambiar el tipo de método de pago: {ex.Message}", nameof(SettingsViewModel));
            method.IsCash = original;
            if (_dialogService != null) _dialogService.ShowError("Error", "No se pudo cambiar el tipo del método de pago. Intente nuevamente.");
            await LoadMethodsAsync();
        }
    }

    [RelayCommand]
    private async Task AddNewMethodAsync()
    {
        if (_dialogService == null) return;
        var method = await _dialogService.ShowPaymentMethodCreationDialogAsync();
        if (method == null) return;

        var newName = method.Name.Trim();
        if (string.IsNullOrWhiteSpace(newName)) return;

        if (PaymentMethods.Any(p => p.Name.Equals(newName, StringComparison.OrdinalIgnoreCase)))
        {
            _dialogService.ShowWarning("Validación", "Ya existe un método de pago con ese nombre.");
            return;
        }

        try
        {
            method.Name = newName;
            method.IsActive = true;
            var created = await _paymentService.CreateAsync(method);
            PaymentMethods.Add(created);
            RefreshPaymentMethodOrderFlags();
            WeakReferenceMessenger.Default.Send(new PaymentMethodsChangedMessage());

            if (CanEditPaymentMethodFeeRules)
            {
                await LoadPaymentMethodFeeRulesAsync();
            }
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError($"Error al crear el método de pago: {ex.Message}", nameof(SettingsViewModel));
            _dialogService.ShowError("Error", "No se pudo crear el método de pago. Intente nuevamente.");
            await LoadMethodsAsync();
        }
    }

    [RelayCommand]
    private async Task RenameMethodAsync(PaymentMethodDto method)
    {
        if (method == null) return;
        string? newName = null;
        if (_dialogService != null)
        {
            newName = await _dialogService.ShowTextInputAsync(
                $"Ingrese el nuevo nombre para el método de pago '{method.Name}':",
                "Nombre del Método de Pago");
        }

        if (string.IsNullOrWhiteSpace(newName) || newName.Trim().Equals(method.Name, StringComparison.OrdinalIgnoreCase)) return;

        var cleanName = newName.Trim();
        if (PaymentMethods.Any(p => p.Id != method.Id && p.Name.Equals(cleanName, StringComparison.OrdinalIgnoreCase)))
        {
            if (_dialogService != null) _dialogService.ShowWarning("Validación", "Ya existe un método de pago con ese nombre.");
            return;
        }

        try
        {
            method.Name = cleanName;
            var updated = await _paymentService.UpdateAsync(method);
            var index = PaymentMethods.IndexOf(method);
            if (index >= 0)
            {
                PaymentMethods[index] = new PaymentMethodDto
                {
                    Id = updated.Id,
                    Name = updated.Name,
                    IsActive = updated.IsActive,
                    RequiresReference = updated.RequiresReference,
                    IsCash = updated.IsCash,
                    Currency = updated.Currency,
                    DisplayOrder = updated.DisplayOrder,
                    IsDeleted = updated.IsDeleted,
                    AllowsRefundPayout = updated.AllowsRefundPayout,
                    AllowForChange = updated.AllowForChange,
                    AllowForRefund = updated.AllowForRefund
                };
            }
            RefreshPaymentMethodOrderFlags();
            WeakReferenceMessenger.Default.Send(new PaymentMethodsChangedMessage());
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError($"Error al renombrar el método de pago: {ex.Message}", nameof(SettingsViewModel));
            if (_dialogService != null) _dialogService.ShowError("Error", "No se pudo renombrar el método de pago. Intente nuevamente.");
        }
    }

    [RelayCommand]
    private async Task MoveUpAsync(PaymentMethodDto method)
    {
        if (method == null) return;
        var index = PaymentMethods.IndexOf(method);
        if (index <= 0) return; // Already at top

        var previousMethod = PaymentMethods[index - 1];
        
        // Swap positions in collection
        PaymentMethods.Move(index, index - 1);

        // Update DisplayOrder
        for (int i = 0; i < PaymentMethods.Count; i++)
        {
            PaymentMethods[i].DisplayOrder = i;
        }

        try
        {
            await _paymentService.UpdateAsync(PaymentMethods[index - 1]);
            await _paymentService.UpdateAsync(PaymentMethods[index]);
            RefreshPaymentMethodOrderFlags();
            WeakReferenceMessenger.Default.Send(new PaymentMethodsChangedMessage());
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError($"Error al reordenar los métodos de pago: {ex.Message}", nameof(SettingsViewModel));
            if (_dialogService != null) _dialogService.ShowError("Error", "No se pudo reordenar los métodos de pago. Intente nuevamente.");
        }
    }

    [RelayCommand]
    private async Task MoveDownAsync(PaymentMethodDto method)
    {
        if (method == null) return;
        var index = PaymentMethods.IndexOf(method);
        if (index < 0 || index >= PaymentMethods.Count - 1) return; // Already at bottom

        var nextMethod = PaymentMethods[index + 1];

        // Swap positions in collection
        PaymentMethods.Move(index, index + 1);

        // Update DisplayOrder
        for (int i = 0; i < PaymentMethods.Count; i++)
        {
            PaymentMethods[i].DisplayOrder = i;
        }

        try
        {
            await _paymentService.UpdateAsync(PaymentMethods[index]);
            await _paymentService.UpdateAsync(PaymentMethods[index + 1]);
            RefreshPaymentMethodOrderFlags();
            WeakReferenceMessenger.Default.Send(new PaymentMethodsChangedMessage());
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError($"Error al reordenar los métodos de pago: {ex.Message}", nameof(SettingsViewModel));
            if (_dialogService != null) _dialogService.ShowError("Error", "No se pudo reordenar los métodos de pago. Intente nuevamente.");
        }
    }

    [RelayCommand]
    private async Task DeleteMethodAsync(PaymentMethodDto method)
    {
        if (method == null) return;
        bool confirmed = _dialogService != null
            ? _dialogService.ShowConfirm(
                "Confirmar Eliminación",
                $"¿Está seguro de eliminar el método de pago '{method.Name}'?\n\nSi el método tiene transacciones históricas registradas, será archivado de forma segura sin afectar las ventas ni auditorías.")
            : false;

        if (confirmed)
        {
            try
            {
                await _paymentService.DeleteAsync(method.Id);
                PaymentMethods.Remove(method);
                RefreshPaymentMethodOrderFlags();
            WeakReferenceMessenger.Default.Send(new PaymentMethodsChangedMessage());
            }
            catch (Exception ex)
            {
                Core.Logging.ClientStateLogger.LogError($"Error al eliminar el método de pago: {ex.Message}", nameof(SettingsViewModel));
                if (_dialogService != null) _dialogService.ShowError("Error", "No se pudo eliminar el método de pago. Intente nuevamente.");
                await LoadMethodsAsync();
            }
        }
    }

    private async Task LoadTimeZonesAsync()
    {
        AvailableTimeZones.Clear();
        foreach (var tz in TimeZoneInfo.GetSystemTimeZones())
        {
            AvailableTimeZones.Add(tz);
        }

        var savedTzId = await _settingsService.GetTimeZoneAsync();
        if (!string.IsNullOrEmpty(savedTzId))
        {
            SelectedTimeZone = AvailableTimeZones.FirstOrDefault(t => t.Id == savedTzId);
        }
        else
        {
            _selectedTimeZone = AvailableTimeZones.FirstOrDefault(t => t.Id == TimeZoneInfo.Local.Id)
                                ?? AvailableTimeZones.FirstOrDefault();
            OnPropertyChanged(nameof(SelectedTimeZone));
            UpdateTimeZonePreview(_selectedTimeZone);
        }
    }

    private void UpdateTimeZonePreview(TimeZoneInfo? value)
    {
        var zone = value ?? TimeZoneInfo.Local;
        var localNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone);
        SelectedTimeZoneCurrentTimeDisplay =
            localNow.ToString("hh:mm tt", Core.Helpers.MoneyFormat.Culture).Replace('\u00A0', ' ');
    }

    private async Task OnSelectedTimeZoneChangedAsync(TimeZoneInfo? value)
    {
        if (value == null) return;
        TimeZoneAutoSaveStatus = "Auto-guardado";
        try
        {
            await _settingsService.SetTimeZoneAsync(value.Id);
            WeakReferenceMessenger.Default.Send(new TimeZoneChangedMessage());
            TimeZoneAutoSaveStatus = "✓ Guardado";
        }
        catch (Exception ex)
        {
            TimeZoneAutoSaveStatus = "Auto-guardado";
            Core.Logging.ClientStateLogger.LogError($"Error al guardar la zona horaria: {ex.Message}", nameof(SettingsViewModel));
            if (_dialogService != null) _dialogService.ShowError("Error", "No se pudo guardar la zona horaria. Intente nuevamente.");
        }
    }

    [RelayCommand]
    private async Task OpenServerConnectionAsync()
    {
        if (_dialogService == null || _isDialogOpen) return;

        _isDialogOpen = true;
        try
        {
            var saved = await _dialogService.ShowServerConnectionDialogAsync();
            if (saved && _connectionManager != null)
            {
                CurrentServerAddress = _connectionManager.CurrentServerAddress;
                UpdateConnectionStatusDisplay(_connectionManager.Status);
            }
        }
        finally
        {
            _isDialogOpen = false;
        }
    }

    [RelayCommand]
    private async Task OpenPairingQrAsync()
    {
        if (_dialogService == null || _isDialogOpen) return;

        _isDialogOpen = true;
        try
        {
            await _dialogService.ShowPairingQrDialogAsync();
        }
        finally
        {
            _isDialogOpen = false;
        }
    }

    private void OnConnectionStatusChanged(object? sender, ConnectionStatusEventArgs e)
    {
        void Apply()
        {
            CurrentServerAddress = e.ServerAddress;
            UpdateConnectionStatusDisplay(e.Status);
        }

        if (!_dispatcherInvoker.CheckAccess())
        {
            _dispatcherInvoker.BeginInvoke(Apply);
        }
        else
        {
            Apply();
        }
    }

    public void ResetForLogout()
    {
        _hasLoaded = false;
        IsLoading = false;
        ErrorMessage = string.Empty;

        PaymentMethods.Clear();
        AvailableTimeZones.Clear();
        _selectedTimeZone = null;
        OnPropertyChanged(nameof(SelectedTimeZone));

        _selectedCurrencyFormat = null;
        OnPropertyChanged(nameof(SelectedCurrencyFormat));
        CurrencyFormatPreviewBsS = "Bs.S 172.786,94";
        CurrencyFormatPreviewUSD = "$ 1.250,50";
        CurrencyFormatAutoSaveStatus = "Auto-guardado";

        AllowNegativeStock = false;
        AutoBsSChangeEnabled = true;
        ManualPriceManagerAllowed = true;
        ManualPriceCashierAllowed = false;
        ManualPricePolicyStatus = string.Empty;
        TimeZoneAutoSaveStatus = "✓ Guardado";
        SelectedTimeZoneCurrentTimeDisplay = DateTime.Now.ToString("dd/MM/yyyy hh:mm tt", Core.Helpers.MoneyFormat.Culture);
        SelectedSettingsSectionIndex = 0;

        ResetBackupState();
        ResetCashAdvanceSettingsState();
        ResetPricingPoliciesState();
        ResetPaymentMethodFeeState();
        ResetReturnWindowState();

        IsRestarting = false;

        RefreshSessionPermissions();
    }

    public void RefreshSessionPermissions()
    {
        OnPropertyChanged(nameof(ManualPriceAdminAllowed));
        OnPropertyChanged(nameof(CanEditCashAdvanceCommission));
        OnPropertyChanged(nameof(CanSaveCashAdvanceCommission));
        OnPropertyChanged(nameof(CanEditPaymentMethodFeeRules));
        OnPropertyChanged(nameof(CanSaveFeeRule));
        SaveCashAdvanceCommissionCommand.NotifyCanExecuteChanged();
        SaveFeeRuleCommand.NotifyCanExecuteChanged();
    }

    private void ResetBackupState()
    {
        _lastBackupOverview = null;
        _isBackupHistoryLoading = false;
        BackupEnabled = true;
        BackupDirectory = @"C:\ProgramData\CommandCenterPOS\Backups";
        BackupIntervalHours = 24;
        BackupPreferredLocalTime = "23:30";
        BackupRetentionDays = 90;
        BackupWeeklyVerifyDay = nameof(DayOfWeek.Sunday);
        BackupWeeklyVerifyLocalTime = "03:00";
        IsBackupBusy = false;
        IsBackupHealthy = true;
        HasBackupAlert = false;
        BackupAlertBannerText = string.Empty;
        BackupLastRunDisplay = "Sin copias";
        BackupLastVerifyDisplay = "Sin verificar";
        BackupNextRunDisplay = "Pendiente";
        BackupStorageSummary = "0 copias · 0 KB";
        BackupStorageDetail = "Historial de 90 días";
        BackupScheduleSummary = "Programación: pendiente de configurar";
        BackupHealthStatusText = "● Protegido";
        BackupFolderTooltip = string.Empty;
        HasBackupVerify = false;
        IsBackupAdvancedExpanded = false;
        BackupFeedbackMessage = string.Empty;
        BackupErrorMessage = string.Empty;
        BackupHistory.Clear();
        BackupHistoryPageNumbers.Clear();
        BackupHistoryTotalCount = 0;
        BackupHistoryTotalPages = 0;
        BackupHistoryPage = 0;
        BackupHistoryPageSummary = PaginationSupport.BuildPageSummary(0, 0, 0, "registro", "registros");
        BackupHistoryTargetPageInput = "0";
    }

    private void ResetCashAdvanceSettingsState()
    {
        TransferCommissionText = "0";
        CashCommissionText = "0";
        TransferCommissionError = string.Empty;
        CashCommissionError = string.Empty;
        IsCashAdvanceCommissionSaving = false;
        CashAdvanceCommissionStatus = string.Empty;
        IsCashAdvanceCommissionSaved = false;
    }

    private void ResetPricingPoliciesState()
    {
        _isApplyingPricingPolicies = true;
        try
        {
            _selectedUsdRoundingRule = null;
            _selectedCashBsRoundingRule = null;
            OnPropertyChanged(nameof(SelectedUsdRoundingRule));
            OnPropertyChanged(nameof(SelectedCashBsRoundingRule));
            EnforceMinimumMarginFloor = true;
            OnPropertyChanged(nameof(EnforceMinimumMarginFloor));
            _appliedPricingPolicies = new PricingPoliciesDto();
            PricingPoliciesAutoSaveStatus = "Auto-guardado";
            PricingPoliciesSaveTask = Task.CompletedTask;
        }
        finally
        {
            _isApplyingPricingPolicies = false;
        }
    }

    private void ResetPaymentMethodFeeState()
    {
        PaymentMethodFeeRules.Clear();
        FeeEligiblePaymentMethods.Clear();
        FeeMethodSuggestions.Clear();
        FeeCurrencyOptions.Clear();
        IsFeeRuleLoading = false;
        IsFeeRuleSaving = false;
        IsFeeRuleFormVisible = false;
        FeeRuleStatus = string.Empty;
        EditingFeeRuleId = null;
        SelectedFeePaymentMethod = null;
        FeePaymentMethodName = string.Empty;
        SelectedFeeTypeOption = null;
        FeePercentageText = string.Empty;
        FeeFixedAmountText = string.Empty;
        FeeCurrencyCode = "USD";
        FeeEffectiveFromDate = DateTime.Today;
        FeeEffectiveToDate = null;
        IsFeeRuleActive = true;
        FeeRuleValidationMessage = string.Empty;
        FeeMethodNameHasError = false;
        FeeValueHasError = false;
        FeeDateHasError = false;
    }

    private void ResetReturnWindowState()
    {
        ReturnWindowDays = 0;
        ReturnWindowDaysText = "0";
        ReturnWindowStatus = "Sin límite de días (0 = siempre elegible)";
        AdvanceExpirationDays = 0;
        AdvanceExpirationDaysText = "0";
        AdvanceExpirationStatus = "Sin vencimiento (0 días)";
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
                if (_connectionManager != null && _connectionStatusHandler != null)
                {
                    _connectionManager.ConnectionStatusChanged -= _connectionStatusHandler;
                    _connectionStatusHandler = null;
                }
            }
            _disposed = true;
        }
    }
}
