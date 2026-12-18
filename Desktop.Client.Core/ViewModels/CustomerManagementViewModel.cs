using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Helpers;
using Desktop.Client.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Core.Common;

namespace Desktop.Client.ViewModels;

public partial class CustomerManagementViewModel : ObservableObject, IDisposable
{
    private readonly ISalesService _salesService;
    private readonly UserSession _userSession;
    private readonly IDialogService _dialogService;
    private CancellationTokenSource? _searchCts;

    private static readonly HashSet<string> ValidRifPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "V", "E", "J", "G", "P"
    };

    private static readonly HashSet<string> ValidPhonePrefixes = new()
    {
        "0412", "0414", "0424", "0416", "0426", "0212", "0241", "0242", "0243", "0244", "0245", "0251", "0276", "0261"
    };

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string? _statusMessage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditing))]
    [NotifyPropertyChangedFor(nameof(IsDefaultCustomer))]
    [NotifyPropertyChangedFor(nameof(CanViewCreditProfile))]
    [NotifyPropertyChangedFor(nameof(CanEditCreditProfile))]
    [NotifyPropertyChangedFor(nameof(CustomerModalTitle))]
    [NotifyPropertyChangedFor(nameof(CustomerModalSubtitle))]
    [NotifyPropertyChangedFor(nameof(CanEditCustomerContact))]
    [NotifyPropertyChangedFor(nameof(IsCustomerSaveEnabled))]
    private CustomerDto? _selectedCustomer;

    public bool IsEditing => SelectedCustomer != null;
    public bool IsDefaultCustomer => SelectedCustomer?.IsDefault == true || SelectedCustomer?.CedulaOrRif.Equals("V-00000000", StringComparison.OrdinalIgnoreCase) == true;

    // RBAC: las operaciones administrativas del cliente (activación/eliminación) y la escritura
    // del perfil crediticio son exclusivas de Admin/Manager.
    public bool CanMutate => _userSession.CurrentUser != null && _userSession.CurrentUser.Role != UserRole.Cashier;

    /// <summary>
    /// 8.188 (segregación de funciones): el cajero puede crear clientes y actualizar sus datos de
    /// contacto (cédula/RIF, nombre, teléfono); el crédito y la activación/eliminación siguen
    /// reservados a Admin/Manager. Driver queda fuera por su bloqueo operativo.
    /// </summary>
    public bool CanManageCustomerContact => _userSession.CurrentUser != null
        && _userSession.CurrentUser.Role != UserRole.Driver;

    /// <summary>El cliente general del sistema conserva su identidad y no se edita desde el modal.</summary>
    public bool CanEditCustomerContact => CanManageCustomerContact && !IsDefaultCustomer;

    /// <summary>
    /// 8.188: visibilidad del panel crediticio. El cajero nunca ve los parámetros de crédito (el
    /// panel se oculta por completo, no solo se deshabilita); Admin/Manager conservan la lectura
    /// del perfil, incluido el estado suspendido por mora donde la edición queda deshabilitada
    /// aparte por <see cref="CanEditCreditProfile"/>.
    /// </summary>
    public bool CanViewCreditProfile => CanMutate && IsEditing;

    public ObservableCollection<CustomerDto> Customers { get; } = new();

    // Form fields
    [ObservableProperty] private string _cedulaOrRif = string.Empty;
    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _phone = string.Empty;
    [ObservableProperty] private string _address = string.Empty;
    [ObservableProperty] private string _creditLimitText = "0.00";
    [ObservableProperty] private bool _isActive = true;

    // ── Perfil crediticio (Paso 11, S1/S4) ──
    [ObservableProperty] private bool _isCreditEnabled;
    [ObservableProperty] private string _paymentTermDaysText = "30";
    [ObservableProperty] private string _creditGraceDaysText = "0";
    [ObservableProperty] private string _creditNotes = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditCreditProfile))]
    [NotifyPropertyChangedFor(nameof(CreditStatusLabel))]
    [NotifyPropertyChangedFor(nameof(IsManuallyBlocked))]
    private Core.Entities.CreditStatus _creditStatus = Core.Entities.CreditStatus.Active;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCreditProfile))]
    [NotifyPropertyChangedFor(nameof(CanEditCreditProfile))]
    [NotifyPropertyChangedFor(nameof(HasOpenPortfolio))]
    [NotifyPropertyChangedFor(nameof(CanDeleteCustomer))]
    [NotifyPropertyChangedFor(nameof(CreditStatusLabel))]
    private CreditProfileClientDto? _creditProfile;

    [ObservableProperty] private bool _isCreditProfileLoading;
    [ObservableProperty] private string? _creditProfileError;

    /// <summary>Seam determinista de tests: última carga del perfil crediticio del cliente.</summary>
    public Task? PendingCreditProfile { get; private set; }

    private int _creditProfileVersion;

    public bool HasCreditProfile => CreditProfile != null;

    /// <summary>
    /// 8.188: cartera abierta conocida por el VM (deuda vigente del perfil cargado, umbral de
    /// polvo decimal 0.005 USD). El bloqueo definitivo —incluido el historial ya pagado y los
    /// abonos— vive en el servidor: este indicador solo adelanta la inhabilitación visual.
    /// </summary>
    public bool HasOpenPortfolio => CreditProfile != null && CreditProfile.CurrentDebtUSD > 0.005m;

    /// <summary>Eliminación física reservada a Admin/Manager y deshabilitada con cartera abierta conocida.</summary>
    public bool CanDeleteCustomer => CanMutate && !HasOpenPortfolio;

    public bool IsManuallyBlocked => CreditStatus == Core.Entities.CreditStatus.ManuallyBlocked;

    public string CreditStatusLabel => CreditStatus switch
    {
        Core.Entities.CreditStatus.Active => "Activo",
        Core.Entities.CreditStatus.SuspendedByMora => "Suspendido por Mora",
        Core.Entities.CreditStatus.ManuallyBlocked => "Bloqueado Manualmente",
        _ => "Sin perfil"
    };

    /// <summary>
    /// Solo Admin/Manager pueden editar el perfil. Un cliente suspendido por mora no admite
    /// escritura manual de estado (el sistema lo administra); el bloqueo manual sí es reversible.
    /// </summary>
    public bool CanEditCreditProfile => CanMutate
        && IsEditing
        && !IsDefaultCustomer
        && CreditProfile != null
        && CreditStatus != Core.Entities.CreditStatus.SuspendedByMora;

    // Dynamic Validation Indicators & Length Tracking
    [ObservableProperty] private bool _isCedulaValid;
    [ObservableProperty] private bool _isPhoneValid;

    public int NameLength => Name?.Length ?? 0;
    public bool IsNameNearLimit => NameLength >= 42;

    private string _searchQuery = string.Empty;
    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetProperty(ref _searchQuery, value))
            {
                var newCts = new CancellationTokenSource();
                var oldCts = Interlocked.Exchange(ref _searchCts, newCts);
                try
                {
                    oldCts?.Cancel();
                    oldCts?.Dispose();
                }
                catch (ObjectDisposedException) { }

                StartDebouncedSearchAsync(value, newCts.Token).SafeFireAndForget("CustomerManagement.DebouncedSearch");
            }
        }
    }

    public IReadOnlyList<CustomerStatusFilterOption> CustomerStatusFilters { get; } = new[]
    {
        new CustomerStatusFilterOption("Todos", null),
        new CustomerStatusFilterOption("Activos", true),
        new CustomerStatusFilterOption("Inactivos", false)
    };

    [ObservableProperty]
    private CustomerStatusFilterOption? _selectedCustomerStatusFilter;

    private bool _suppressStatusFilterReload = true;

    partial void OnSelectedCustomerStatusFilterChanged(CustomerStatusFilterOption? value)
    {
        if (_suppressStatusFilterReload) return;
        CurrentPage = 1;
        LoadCustomersAsync().SafeFireAndForget("CustomerManagement.StatusFilter");
    }

    public CustomerManagementViewModel(
        ISalesService salesService,
        UserSession userSession,
        IDialogService dialogService)
    {
        _salesService = salesService;
        _userSession = userSession;
        _dialogService = dialogService;
        SelectedCustomerStatusFilter = CustomerStatusFilters[0];
        _suppressStatusFilterReload = false;
    }

    public async Task InitializeAsync()
    {
        await LoadCustomersAsync();
    }

    partial void OnSelectedCustomerChanged(CustomerDto? value)
    {
        if (value != null)
        {
            CedulaOrRif = value.CedulaOrRif;
            Name = value.Name;
            Phone = value.Phone;
            Address = value.Address ?? string.Empty;
            CreditLimitText = value.CreditLimitUSD.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
            IsActive = value.IsActive;

            // El perfil crediticio llega por GET aparte; se limpia cualquier estado del cliente
            // anterior antes de consultar el nuevo para no mostrar métricas cruzadas.
            ClearCreditProfileFields();
            if (!IsDefaultCustomer)
            {
                TriggerCreditProfileFetch(value.Id);
            }
        }
        else
        {
            ResetForm();
        }
    }

    // ── Controlled Input: Cédula / RIF (V or E + 7-8 digits) ──
    partial void OnCedulaOrRifChanged(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            IsCedulaValid = false;
            return;
        }

        string formatted = FormatCedulaRifInput(value);
        if (formatted != value)
        {
            CedulaOrRif = formatted;
            return;
        }

        IsCedulaValid = formatted[0] is 'V' or 'E'
            ? Regex.IsMatch(formatted, @"^[VE]-\d{7,8}$", RegexOptions.IgnoreCase)
            : Regex.IsMatch(formatted, @"^[JGP]-\d{6,9}(?:-\d)?$", RegexOptions.IgnoreCase);
    }

    private static string FormatCedulaRifInput(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;

        input = input.Trim().ToUpperInvariant();

        if (char.IsDigit(input[0]))
        {
            input = "V-" + input;
        }

        string firstChar = input.Substring(0, 1);
        if (!ValidRifPrefixes.Contains(firstChar))
        {
            return string.Empty;
        }

        string digits = Regex.Replace(input.Substring(1), @"\D", "");

        // Cédula venezolana: V/E + 7-8 dígitos. RIF jurídico: J/G/P + hasta 9 dígitos
        // y un dígito verificador opcional (ej. J-12345678-9).
        if (firstChar is "V" or "E")
        {
            if (digits.Length > 8)
            {
                digits = digits.Substring(0, 8);
            }

            return $"{firstChar}-{digits}";
        }

        if (digits.Length > 9)
        {
            digits = digits.Substring(0, 9);
        }

        return digits.Length > 8
            ? $"{firstChar}-{digits.Substring(0, 8)}-{digits.Substring(8, 1)}"
            : $"{firstChar}-{digits}";
    }

    // ── Controlled Input: Phone (11 digits with operator hyphen) ──
    partial void OnPhoneChanged(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            IsPhoneValid = false;
            return;
        }

        string digits = Regex.Replace(value, @"\D", "");
        if (digits.Length > 11)
        {
            digits = digits.Substring(0, 11);
        }

        if (digits.Length >= 4)
        {
            string prefix4 = digits.Substring(0, 4);
            if (!ValidPhonePrefixes.Contains(prefix4))
            {
                digits = digits.Substring(0, 3);
            }
        }

        string formatted = digits;
        if (digits.Length > 4)
        {
            formatted = $"{digits.Substring(0, 4)}-{digits.Substring(4)}";
        }

        if (formatted != value)
        {
            Phone = formatted;
            return;
        }

        IsPhoneValid = digits.Length == 11 && ValidPhonePrefixes.Contains(digits.Substring(0, 4));
    }

    partial void OnNameChanged(string value)
    {
        OnPropertyChanged(nameof(NameLength));
        OnPropertyChanged(nameof(IsNameNearLimit));
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PageSummary))]
    [NotifyPropertyChangedFor(nameof(CanGoToFirstPage))]
    [NotifyPropertyChangedFor(nameof(CanGoToPreviousPage))]
    [NotifyPropertyChangedFor(nameof(CanGoToNextPage))]
    [NotifyPropertyChangedFor(nameof(CanGoToLastPage))]
    private int _currentPage = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PageSummary))]
    [NotifyPropertyChangedFor(nameof(CanGoToFirstPage))]
    [NotifyPropertyChangedFor(nameof(CanGoToPreviousPage))]
    [NotifyPropertyChangedFor(nameof(CanGoToNextPage))]
    [NotifyPropertyChangedFor(nameof(CanGoToLastPage))]
    private int _totalPages = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PageSummary))]
    private int _totalCount = 0;

    [ObservableProperty] private int _pageSize = 25;

    public string PageSummary => TotalCount == 0
        ? "Página 0 de 0 (0 clientes)"
        : $"Página {CurrentPage} de {TotalPages} ({TotalCount} clientes)";

    public bool CanGoToFirstPage => CurrentPage > 1 && TotalPages > 1;
    public bool CanGoToPreviousPage => CurrentPage > 1 && TotalPages > 1;
    public bool CanGoToNextPage => CurrentPage < TotalPages && TotalPages > 1;
    public bool CanGoToLastPage => CurrentPage < TotalPages && TotalPages > 1;

    private async Task StartDebouncedSearchAsync(string query, CancellationToken token)
    {
        try
        {
            await Task.Delay(300, token);
            if (!token.IsCancellationRequested)
            {
                CurrentPage = 1;
                await LoadCustomersAsync(query);
            }
        }
        catch (OperationCanceledException) { }
    }

    [RelayCommand]
    public async Task LoadCustomersAsync(string? query = null)
    {
        IsLoading = true;
        StatusMessage = "Cargando clientes...";
        try
        {
            var (items, total) = await _salesService.GetCustomersAsync(
                query ?? SearchQuery,
                CurrentPage,
                PageSize,
                recentOnly: false,
                isActive: SelectedCustomerStatusFilter?.IsActive);
            TotalCount = total;
            TotalPages = total > 0 ? (int)Math.Ceiling((double)total / PageSize) : 0;

            bool pageWasOutOfRange = total > 0 && CurrentPage > TotalPages;
            if (total == 0)
            {
                CurrentPage = 0;
            }
            else
            {
                if (CurrentPage <= 0) CurrentPage = 1;
                if (CurrentPage > TotalPages) CurrentPage = TotalPages;
            }

            if (pageWasOutOfRange)
            {
                await LoadCustomersAsync(query);
                return;
            }

            Customers.Clear();
            foreach (var c in items)
            {
                Customers.Add(c);
            }
            UpdatePageNumbers();
            StatusMessage = $"Mostrando {Customers.Count} de {TotalCount} clientes";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error al cargar clientes: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    public async Task PreviousPageAsync()
    {
        if (CanGoToPreviousPage)
        {
            CurrentPage--;
            await LoadCustomersAsync();
        }
    }

    [RelayCommand]
    public async Task NextPageAsync()
    {
        if (CanGoToNextPage)
        {
            CurrentPage++;
            await LoadCustomersAsync();
        }
    }

    // ── Perfil crediticio (Paso 11, S1/S4) ──

    private void ClearCreditProfileFields()
    {
        _creditProfileVersion++;
        PendingCreditProfile = Task.CompletedTask;
        CreditProfile = null;
        CreditProfileError = null;
        IsCreditProfileLoading = false;
        IsCreditEnabled = false;
        PaymentTermDaysText = "30";
        CreditGraceDaysText = "0";
        CreditNotes = string.Empty;
        CreditStatus = Core.Entities.CreditStatus.Active;
    }

    private void TriggerCreditProfileFetch(int customerId)
    {
        int version = ++_creditProfileVersion;
        PendingCreditProfile = LoadCreditProfileAsync(customerId, version);
    }

    private async Task LoadCreditProfileAsync(int customerId, int version)
    {
        IsCreditProfileLoading = true;
        CreditProfileError = null;

        try
        {
            var profile = await _salesService.GetCreditProfileAsync(customerId);
            if (version != _creditProfileVersion || SelectedCustomer?.Id != customerId) return;

            ApplyCreditProfile(profile);
        }
        catch (Exception ex)
        {
            if (version != _creditProfileVersion || SelectedCustomer?.Id != customerId) return;

            CreditProfile = null;
            CreditProfileError = $"No se pudo cargar el perfil crediticio: {ex.Message}";
        }
        finally
        {
            if (version == _creditProfileVersion && SelectedCustomer?.Id == customerId)
            {
                IsCreditProfileLoading = false;
            }
        }
    }

    private void ApplyCreditProfile(CreditProfileClientDto profile)
    {
        CreditProfile = profile;
        IsCreditEnabled = profile.IsCreditEnabled;
        CreditLimitText = profile.CreditLimitUSD.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
        PaymentTermDaysText = profile.PaymentTermDays.ToString(System.Globalization.CultureInfo.InvariantCulture);
        CreditGraceDaysText = profile.CreditGraceDays.ToString(System.Globalization.CultureInfo.InvariantCulture);
        CreditNotes = profile.CreditNotes ?? string.Empty;
        CreditStatus = profile.Status;
    }

    /// <summary>
    /// Valida y construye el contrato de escritura. El estado manual nunca envía
    /// SuspendedByMora: ese estado pertenece al job de mora del servidor.
    /// </summary>
    private bool TryBuildCreditProfileRequest(out CreditProfileUpdateClientDto request)
    {
        request = new CreditProfileUpdateClientDto();

        if (!DesktopMoneyParser.TryParse(CreditLimitText, out decimal creditLimit)
            || creditLimit < 0m)
        {
            _dialogService.ShowWarning("Perfil Crediticio", "El límite de crédito debe ser un monto no negativo.");
            return false;
        }

        if (!int.TryParse(PaymentTermDaysText, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out int paymentTermDays)
            || paymentTermDays < 1 || paymentTermDays > 365)
        {
            _dialogService.ShowWarning("Perfil Crediticio", "El plazo de pago debe estar entre 1 y 365 días continuos.");
            return false;
        }

        if (!int.TryParse(CreditGraceDaysText, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out int graceDays)
            || graceDays < 0)
        {
            _dialogService.ShowWarning("Perfil Crediticio", "Los días de gracia no pueden ser negativos.");
            return false;
        }

        string? notes = string.IsNullOrWhiteSpace(CreditNotes) ? null : CreditNotes.Trim();
        if (notes is { Length: > 1000 })
        {
            _dialogService.ShowWarning("Perfil Crediticio", "Las notas crediticias no pueden exceder 1000 caracteres.");
            return false;
        }

        request = new CreditProfileUpdateClientDto
        {
            IsCreditEnabled = IsCreditEnabled,
            CreditLimitUSD = creditLimit,
            PaymentTermDays = paymentTermDays,
            CreditGraceDays = graceDays,
            CreditNotes = notes,
            Status = IsManuallyBlocked
                ? Core.Entities.CreditStatus.ManuallyBlocked
                : Core.Entities.CreditStatus.Active
        };
        return true;
    }

    [RelayCommand]
    public async Task SaveCreditProfileAsync()
    {
        if (SelectedCustomer == null || CreditProfile == null)
        {
            _dialogService.ShowWarning("Perfil Crediticio", "Seleccione un cliente para editar su perfil crediticio.");
            return;
        }

        if (!CanMutate)
        {
            _dialogService.ShowWarning("Acceso Denegado", "Los cajeros no tienen permisos para modificar el perfil crediticio.");
            return;
        }

        if (CreditStatus == Core.Entities.CreditStatus.SuspendedByMora)
        {
            _dialogService.ShowWarning("Perfil Crediticio", "El crédito está suspendido por mora y es administrado por el sistema. Regularice la deuda para rehabilitar la línea.");
            return;
        }

        if (!TryBuildCreditProfileRequest(out var request)) return;

        IsLoading = true;
        try
        {
            var updated = await _salesService.UpdateCreditProfileAsync(SelectedCustomer.Id, request);
            ApplyCreditProfile(updated);
            _dialogService.ShowSuccessDialog("Perfil crediticio actualizado correctamente.");
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Perfil Crediticio", ex.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    public async Task ToggleCreditBlockAsync()
    {
        if (SelectedCustomer == null || CreditProfile == null)
        {
            _dialogService.ShowWarning("Perfil Crediticio", "Seleccione un cliente para modificar su bloqueo crediticio.");
            return;
        }

        if (!CanMutate)
        {
            _dialogService.ShowWarning("Acceso Denegado", "Los cajeros no tienen permisos para bloquear o desbloquear el crédito.");
            return;
        }

        if (CreditStatus == Core.Entities.CreditStatus.SuspendedByMora)
        {
            _dialogService.ShowWarning("Perfil Crediticio", "El crédito está suspendido por mora y es administrado por el sistema. Regularice la deuda para rehabilitar la línea.");
            return;
        }

        if (IsDefaultCustomer)
        {
            _dialogService.ShowWarning("Operación No Permitida", "No se puede configurar crédito para el cliente Consumidor Final.");
            return;
        }

        bool blocking = !IsManuallyBlocked;
        bool confirmed = _dialogService.ShowConfirm(
            blocking ? "Bloquear Crédito" : "Desbloquear Crédito",
            blocking
                ? $"¿Desea bloquear manualmente el crédito del cliente '{Name}'? El historial se conserva."
                : $"¿Desea desbloquear manualmente el crédito del cliente '{Name}'?");
        if (!confirmed) return;

        if (!TryBuildCreditProfileRequest(out var request)) return;
        request.Status = blocking
            ? Core.Entities.CreditStatus.ManuallyBlocked
            : Core.Entities.CreditStatus.Active;

        IsLoading = true;
        try
        {
            var updated = await _salesService.UpdateCreditProfileAsync(SelectedCustomer.Id, request);
            ApplyCreditProfile(updated);
            _dialogService.ShowSuccessDialog(blocking
                ? "Crédito bloqueado manualmente. El historial del cliente se conserva."
                : "Crédito desbloqueado correctamente.");
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Perfil Crediticio", ex.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }

    public void Dispose()
    {
        var oldCts = Interlocked.Exchange(ref _searchCts, null);
        try
        {
            oldCts?.Cancel();
            oldCts?.Dispose();
        }
        catch (ObjectDisposedException) { }

        WeakReferenceMessenger.Default.UnregisterAll(this);
    }
}
