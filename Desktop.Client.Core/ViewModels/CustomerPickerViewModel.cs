using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Desktop.Client.Helpers;
using Desktop.Client.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Core.Common;

namespace Desktop.Client.ViewModels;

public partial class CustomerPickerViewModel : ObservableObject, IDisposable
{
    private readonly ISalesService _salesService;
    private CancellationTokenSource? _searchCts;
    private bool _hasAttemptedCreate;

    private static readonly HashSet<string> ValidRifPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "V", "E", "J", "G", "P"
    };

    private static readonly HashSet<string> ValidPhonePrefixes = new()
    {
        "0412", "0414", "0424", "0416", "0426", "0212", "0241", "0242", "0243", "0244", "0245", "0251", "0276", "0261"
    };

    public IReadOnlyList<string> RifPrefixes { get; } = new[] { "V", "E", "J", "G", "P" };

    /// <summary>Cliente ya asignado a la venta: alimenta la cápsula "Actual" de la lista.</summary>
    public int CurrentCustomerId { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearchTab))]
    [NotifyPropertyChangedFor(nameof(IsCreateTab))]
    [NotifyPropertyChangedFor(nameof(PrimaryActionLabel))]
    [NotifyPropertyChangedFor(nameof(CanExecutePrimaryAction))]
    [NotifyPropertyChangedFor(nameof(FooterSummary))]
    private string _activeTab = "search"; // "search" | "create"

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoResults))]
    [NotifyPropertyChangedFor(nameof(ShowQuickCreate))]
    [NotifyPropertyChangedFor(nameof(FooterSummary))]
    private bool _isSearching;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExecutePrimaryAction))]
    private bool _isCreating;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConfirm))]
    [NotifyPropertyChangedFor(nameof(CanExecutePrimaryAction))]
    [NotifyPropertyChangedFor(nameof(FooterSummary))]
    private CustomerDto? _selectedCustomer;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FooterSummary))]
    private int _resultCount;

    public bool IsSearchTab => ActiveTab == "search";
    public bool IsCreateTab => ActiveTab == "create";
    public bool CanConfirm => SelectedCustomer != null;
    public bool HasNoResults => !IsSearching && Customers.Count == 0;
    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(SearchQuery);

    /// <summary>El CTA del pie cambia de copy y de habilitación según la pestaña activa.</summary>
    public string PrimaryActionLabel => IsCreateTab ? "Guardar y Seleccionar" : "Confirmar Cliente";

    /// <summary>
    /// En Nuevo Cliente el CTA permanece habilitado para que el operador reciba validaciones
    /// inline al intentar guardar; solo se bloquea mientras la petición está en vuelo.
    /// </summary>
    public bool CanExecutePrimaryAction => IsCreateTab ? !IsCreating : CanConfirm;

    public bool ShowQuickCreate => HasNoResults && HasSearchQuery;

    public string QuickCreateLabel
    {
        get
        {
            string query = (SearchQuery ?? string.Empty).Trim();
            return string.IsNullOrEmpty(query)
                ? "+ Registrar nuevo cliente"
                : $"+ Registrar \"{query}\" como nuevo cliente";
        }
    }

    public string FooterSummary
    {
        get
        {
            if (IsCreateTab)
                return "El cliente se asignará automáticamente al guardarlo.";

            if (IsSearching)
                return "Buscando clientes...";

            if (SelectedCustomer is { } selected)
                return $"Seleccionado: {selected.Name}";

            if (ResultCount == 0)
                return "Sin coincidencias. Registra el cliente sin salir del modal.";

            return ResultCount == 1
                ? "1 cliente encontrado · Doble clic o Enter para confirmar"
                : $"{ResultCount} clientes encontrados · Doble clic o Enter para confirmar";
        }
    }

    public ObservableCollection<CustomerDto> Customers { get; } = new();

    // Create form fields
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NewCedula))]
    private string _rifPrefix = "V";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NewCedula))]
    private string _cedulaDigits = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NewNameLength))]
    [NotifyPropertyChangedFor(nameof(IsNewNameNearLimit))]
    private string _newName = string.Empty;

    [ObservableProperty] private string _newPhone = string.Empty;
    [ObservableProperty] private string _newAddress = string.Empty;
    [ObservableProperty] private string _newCreditLimitText = "0.00";

    // Dynamic Validation Indicators & Length Tracking
    [ObservableProperty] private bool _isNewCedulaValid;
    [ObservableProperty] private bool _isNewPhoneValid;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCreateValidationErrors))]
    private string? _cedulaError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCreateValidationErrors))]
    private string? _nameError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCreateValidationErrors))]
    private string? _phoneError;

    public string NewCedula => string.IsNullOrEmpty(CedulaDigits) ? string.Empty : $"{RifPrefix}-{CedulaDigits}";

    public int NewNameLength => NewName?.Length ?? 0;
    public bool IsNewNameNearLimit => NewNameLength >= 42;
    public bool HasCreateValidationErrors => CedulaError != null || NameError != null || PhoneError != null;

    /// <summary>Campo que debe recibir el foco tras "Registrar como nuevo cliente".</summary>
    public string? PrefillTarget { get; private set; }

    private string _searchQuery = string.Empty;
    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (!SetProperty(ref _searchQuery, value ?? string.Empty))
                return;

            // Una consulta nueva invalida la selección anterior: Enter nunca confirma un cliente
            // que dejó de corresponder al texto visible.
            SelectedCustomer = null;

            OnPropertyChanged(nameof(HasSearchQuery));
            OnPropertyChanged(nameof(QuickCreateLabel));
            OnPropertyChanged(nameof(ShowQuickCreate));
            StartDebouncedSearch(_searchQuery);
        }
    }

    public CustomerPickerViewModel(ISalesService salesService, int? currentCustomerId = null)
    {
        _salesService = salesService;
        CurrentCustomerId = currentCustomerId ?? 0;
        Customers.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasNoResults));
            OnPropertyChanged(nameof(ShowQuickCreate));
            OnPropertyChanged(nameof(FooterSummary));
        };
    }

    // ── Controlled Input: Cédula / RIF (prefix V/E/J/G/P + 7-8 digits) ──
    partial void OnRifPrefixChanged(string value)
    {
        string normalized = NormalizeRifPrefix(value);
        if (!string.Equals(normalized, value, StringComparison.Ordinal))
        {
            RifPrefix = normalized;
            return;
        }

        RefreshCedulaState();
    }

    partial void OnCedulaDigitsChanged(string value)
    {
        string digits = Regex.Replace(value ?? string.Empty, @"\D", string.Empty);
        if (digits.Length > 8)
            digits = digits[..8];

        if (!string.Equals(digits, value, StringComparison.Ordinal))
        {
            CedulaDigits = digits;
            return;
        }

        RefreshCedulaState();
    }

    private static string NormalizeRifPrefix(string? value)
    {
        string candidate = (value ?? string.Empty).Trim().ToUpperInvariant();
        return ValidRifPrefixes.Contains(candidate) ? candidate : "V";
    }

    private void RefreshCedulaState()
    {
        IsNewCedulaValid = CedulaDigits.Length is 7 or 8;

        if (_hasAttemptedCreate || CedulaError != null)
            CedulaError = ValidateCedula();
    }

    // ── Controlled Input: Phone (11 digits with operator hyphen separator) ──
    partial void OnNewPhoneChanged(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            IsNewPhoneValid = false;
            RefreshPhoneError();
            return;
        }

        string digits = Regex.Replace(value, @"\D", "");

        if (digits.Length > 11)
            digits = digits[..11];

        // Immediate Operator Prefix Check at 4th digit:
        if (digits.Length >= 4)
        {
            string prefix4 = digits[..4];
            if (!ValidPhonePrefixes.Contains(prefix4))
            {
                // Revert 4th digit to stop visual advance and force operator correction
                digits = digits[..3];
            }
        }

        // Format with hyphen after operator prefix (e.g. 0412-1234567)
        string formatted = digits.Length > 4 ? $"{digits[..4]}-{digits[4..]}" : digits;

        if (formatted != value)
        {
            NewPhone = formatted;
            return;
        }

        IsNewPhoneValid = digits.Length == 11 && ValidPhonePrefixes.Contains(digits[..4]);
        RefreshPhoneError();
    }

    private void RefreshPhoneError()
    {
        if (_hasAttemptedCreate || PhoneError != null)
            PhoneError = ValidatePhone();
    }

    partial void OnNewNameChanged(string value)
    {
        if (_hasAttemptedCreate || NameError != null)
            NameError = ValidateName();
    }

    // ── Field validators: se conservan los textos y reglas previas del modal ──
    private string? ValidateCedula()
    {
        if (string.IsNullOrEmpty(NewCedula))
            return "La Cédula o RIF es obligatoria.";

        return IsNewCedulaValid
            ? null
            : "La Cédula o RIF debe tener el formato oficial (ej. V-12345678 con 7 u 8 dígitos).";
    }

    private string? ValidateName()
    {
        if (string.IsNullOrWhiteSpace(NewName))
            return "El Nombre o Razón Social es obligatorio.";

        int length = NewName.Trim().Length;
        if (length > 50)
            return "El Nombre o Razón Social no puede exceder los 50 caracteres.";
        if (length < 2)
            return "El Nombre o Razón Social debe tener entre 2 y 50 caracteres.";

        return null;
    }

    private string? ValidatePhone()
    {
        if (string.IsNullOrWhiteSpace(NewPhone))
            return null;

        return IsNewPhoneValid
            ? null
            : "El teléfono debe tener 11 dígitos y una operadora válida (ej. 0412-1234567).";
    }

    private bool ValidateCreateForm()
    {
        CedulaError = ValidateCedula();
        NameError = ValidateName();
        PhoneError = ValidatePhone();
        return !HasCreateValidationErrors;
    }

    private void ClearCreateValidationErrors()
    {
        CedulaError = null;
        NameError = null;
        PhoneError = null;
    }

    // ── Controlled Input: Credit Limit (ATM / Cashier Shift Effect 0.0x) ──
    partial void OnNewCreditLimitTextChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value == "0" || value == "0.00")
        {
            if (value != "0.00") NewCreditLimitText = "0.00";
            return;
        }

        // Extract digits and trim leading zeroes so typing '1' becomes '0.01'
        string digits = Regex.Replace(value, @"\D", "").TrimStart('0');

        if (string.IsNullOrEmpty(digits))
        {
            if (value != "0.00") NewCreditLimitText = "0.00";
            return;
        }

        if (long.TryParse(digits, out long cents))
        {
            decimal dollars = cents / 100.00m;
            string formatted = dollars.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);

            if (value != formatted)
            {
                NewCreditLimitText = formatted;
            }
        }
    }

    public async Task InitializeAsync()
    {
        await SearchAsync(string.Empty);
    }

    private void StartDebouncedSearch(string query)
    {
        var newCts = new CancellationTokenSource();
        var oldCts = Interlocked.Exchange(ref _searchCts, newCts);
        try
        {
            oldCts?.Cancel();
            oldCts?.Dispose();
        }
        catch (ObjectDisposedException) { }

        StartDebouncedSearchAsync(query, newCts.Token).SafeFireAndForget("CustomerPicker.DebouncedSearch");
    }

    private async Task StartDebouncedSearchAsync(string query, CancellationToken token)
    {
        try
        {
            await Task.Delay(300, token);
            if (!token.IsCancellationRequested)
                await SearchAsync(query);
        }
        catch (OperationCanceledException) { }
    }

    public async Task SearchAsync(string query)
    {
        IsSearching = true;
        try
        {
            var (results, totalCount) = await _salesService.GetCustomersAsync(query, page: 1, pageSize: 20, recentOnly: string.IsNullOrWhiteSpace(query));
            Customers.Clear();
            foreach (var c in results)
                Customers.Add(c);

            ResultCount = totalCount;
            ReconcileSelection();
        }
        catch (OperationCanceledException)
        {
            // Cancelación cooperativa del debounce: no es un error de búsqueda.
        }
        catch (Exception ex)
        {
            ErrorMessage = "No se pudieron cargar los clientes. Verifique la conexión.";
            Core.Logging.ClientStateLogger.LogError(
                $"Error al buscar clientes: {ex.Message}",
                nameof(CustomerPickerViewModel));
        }
        finally
        {
            IsSearching = false;
        }
    }

    private void ReconcileSelection()
    {
        if (SelectedCustomer is null)
            return;

        // La búsqueda devuelve instancias nuevas: se re-resuelve por Id para conservar la selección.
        SelectedCustomer = Customers.FirstOrDefault(customer => customer.Id == SelectedCustomer.Id);
    }

    public void SwitchToSearch()
    {
        ErrorMessage = null;
        ActiveTab = "search";
    }

    public void SwitchToCreate()
    {
        ErrorMessage = null;
        ActiveTab = "create";
    }

    [RelayCommand]
    private void ClearSearch() => SearchQuery = string.Empty;

    /// <summary>
    /// Acceso rápido del estado vacío: precarga el texto buscado como documento (dígitos o
    /// prefijo válido) o como nombre, y cambia a la pestaña Nuevo Cliente.
    /// </summary>
    [RelayCommand]
    private void StartCreateFromSearch()
    {
        ErrorMessage = null;
        _hasAttemptedCreate = false;
        ClearCreateValidationErrors();

        string query = (SearchQuery ?? string.Empty).Trim();
        if (TryParseDocument(query, out string prefix, out string digits))
        {
            RifPrefix = prefix;
            CedulaDigits = digits;
            PrefillTarget = "cedula";
        }
        else
        {
            NewName = query.Length > 50 ? query[..50] : query;
            PrefillTarget = "name";
        }

        ActiveTab = "create";
    }

    private static bool TryParseDocument(string text, out string prefix, out string digits)
    {
        prefix = "V";
        digits = string.Empty;

        if (string.IsNullOrWhiteSpace(text))
            return false;

        if (Regex.IsMatch(text, @"^\d+$"))
        {
            digits = text.Length > 8 ? text[..8] : text;
            return true;
        }

        var match = Regex.Match(text, @"^([VJEGPvjegp])-?(\d+)$");
        if (!match.Success)
            return false;

        prefix = match.Groups[1].Value.ToUpperInvariant();
        string rawDigits = match.Groups[2].Value;
        digits = rawDigits.Length > 8 ? rawDigits[..8] : rawDigits;
        return true;
    }

    [RelayCommand]
    private async Task CreateCustomerAsync()
    {
        ErrorMessage = null;
        _hasAttemptedCreate = true;

        if (!ValidateCreateForm())
            return;

        decimal creditLimit = DesktopMoneyParser.ParseOrZero(NewCreditLimitText);

        IsCreating = true;
        try
        {
            var created = await _salesService.CreateCustomerAsync(new CreateCustomerDto
            {
                CedulaOrRif = NewCedula,
                Name = NewName.Trim(),
                Phone = NewPhone.Trim(),
                Address = string.IsNullOrWhiteSpace(NewAddress) ? null : NewAddress.Trim(),
                CreditLimitUSD = creditLimit
            });

            // 1. Refresh list with the new customer's cedula so it appears highlighted
            await SearchAsync(created.CedulaOrRif);

            // 2. Auto-select the newly created customer (or the refreshed instance)
            SelectedCustomer = Customers.FirstOrDefault(customer => customer.Id == created.Id) ?? created;

            // 3. Switch back to search tab; el host cierra el modal reutilizando esta selección
            ActiveTab = "search";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Error al crear cliente: {ex.Message}";
        }
        finally
        {
            IsCreating = false;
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
