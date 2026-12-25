using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.DTOs;
using Desktop.Client.Helpers;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

/// <summary>Fila de producto de la nueva deuda CxC (cantidad editable; el precio lo calcula el servidor).</summary>
public partial class NewCreditDebtProductRow : ObservableObject
{
    public NewCreditDebtProductRow(int productId, string sku, string name, decimal quantity = 1m)
    {
        ProductId = productId;
        Sku = sku;
        Name = name;
        _quantity = quantity;
    }

    public int ProductId { get; }
    public string Sku { get; }
    public string Name { get; }
    public string Subtitle => string.IsNullOrWhiteSpace(Sku) ? Name : $"{Sku} · {Name}";

    [ObservableProperty]
    private decimal _quantity;
}

/// <summary>
/// 8.254 (S2): alta de deuda de crédito desde Cuentas por Cobrar. Dos modos excluyentes: productos
/// del inventario (descuenta stock al registrar) o monto manual + concepto. La deuda no emite
/// factura ni aparece en historial de ventas; el deudor se busca por nombre entre los existentes
/// o se crea uno nuevo si no existe, y las deudas del mismo deudor se acumulan.
/// </summary>
public partial class NewCreditDebtDialogViewModel : ObservableObject, IDisposable
{
    private readonly ISalesService _salesService;
    private readonly IDialogService _dialogService;
    private readonly IProductService _productService;
    private readonly ICategoryService? _categoryService;
    private readonly IExchangeRateService? _exchangeRateService;
    private string? _pendingIdempotencyKey;
    private CancellationTokenSource? _customerSearchCts;
    private bool _isSettingCustomerInput;

    public NewCreditDebtDialogViewModel(
        ISalesService salesService,
        IDialogService dialogService,
        IProductService productService,
        ICategoryService? categoryService = null,
        IExchangeRateService? exchangeRateService = null,
        CreditFrequentDebtorClientDto? debtor = null)
    {
        _salesService = salesService ?? throw new ArgumentNullException(nameof(salesService));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
        _productService = productService ?? throw new ArgumentNullException(nameof(productService));
        _categoryService = categoryService;
        _exchangeRateService = exchangeRateService;

        if (debtor != null)
        {
            _isSettingCustomerInput = true;
            try
            {
                CustomerNameInput = debtor.CustomerName ?? string.Empty;
            }
            finally
            {
                _isSettingCustomerInput = false;
            }

            CustomerId = debtor.CustomerId;
            CustomerName = debtor.CustomerName ?? string.Empty;
            CustomerCedulaOrRif = debtor.CustomerCedulaOrRif ?? string.Empty;
        }
    }

    public ObservableCollection<NewCreditDebtProductRow> Products { get; } = new();

    public ObservableCollection<CustomerDto> CustomerSuggestions { get; } = new();

    [ObservableProperty]
    private int? _customerId;

    [ObservableProperty]
    private string _customerName = string.Empty;

    [ObservableProperty]
    private string _customerCedulaOrRif = string.Empty;

    /// <summary>Nombre/cédula escrita por el operador: filtra deudores existentes o crea uno nuevo.</summary>
    [ObservableProperty]
    private string _customerNameInput = string.Empty;

    [ObservableProperty]
    private bool _isSearchingCustomers;

    [ObservableProperty]
    private bool _isProductMode = true;

    [ObservableProperty]
    private string _concept = string.Empty;

    [ObservableProperty]
    private string _amountText = string.Empty;

    private bool _isAmountInBsS;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private bool _isProcessing;

    public bool HasCustomer => CustomerId.HasValue && CustomerId.Value > 0;
    public bool HasCustomerSuggestions => CustomerSuggestions.Count > 0;
    public bool IsManualMode => !IsProductMode;
    public bool HasProducts => Products.Count > 0;
    public string ProductsCountLabel => Products.Count == 1 ? "1 producto" : $"{Products.Count} productos";
    public string CustomerDisplay => HasCustomer
        ? $"{CustomerName}{(string.IsNullOrWhiteSpace(CustomerCedulaOrRif) ? string.Empty : $" · {CustomerCedulaOrRif}")}"
        : "Sin cliente seleccionado";

    public string NewCustomerHint
    {
        get
        {
            if (HasCustomer) return string.Empty;
            string typed = CustomerNameInput?.Trim() ?? string.Empty;
            if (typed.Length < 2) return "Escriba al menos 2 caracteres para buscar deudores existentes.";
            if (IsSearchingCustomers) return "Buscando deudores existentes...";
            if (CustomerSuggestions.Count > 0) return "Seleccione un deudor existente o continúe para crear uno nuevo con ese nombre.";
            return $"No existe un deudor con ese nombre: se creará uno nuevo (\"{typed}\").";
        }
    }

    public string ModeHint => IsProductMode
        ? "Los productos salen del inventario al registrar la deuda (sin factura ni historial de ventas)."
        : "Monto manual sin productos ni movimiento de inventario (sin factura ni historial de ventas).";

    public bool IsAmountInBsS
    {
        get => _isAmountInBsS;
        set
        {
            if (_isAmountInBsS == value) return;

            decimal rate = CurrentRate;
            if (TryParseAmount(AmountText, out decimal amount) && amount > 0m && rate > 0m)
            {
                decimal converted = value
                    ? PricingHelper.ToBsS(amount, rate)
                    : PricingHelper.ToUSD(amount, rate);
                _isAmountInBsS = value;
                AmountText = FormatAmount(converted);
            }
            else
            {
                _isAmountInBsS = value;
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(AmountCurrencyLabel));
            OnPropertyChanged(nameof(AmountConversionDisplay));
        }
    }

    public decimal CurrentRate => _exchangeRateService?.CurrentRate ?? 0m;

    public string AmountCurrencyLabel => IsAmountInBsS ? "Bs.S" : "USD";

    public string AmountConversionDisplay
    {
        get
        {
            if (!IsManualMode) return string.Empty;
            decimal rate = CurrentRate;
            if (rate <= 0m) return "No hay tasa de cambio vigente; actualícela antes de registrar.";
            if (!TryParseAmount(AmountText, out decimal amount) || amount <= 0m) return string.Empty;
            return IsAmountInBsS
                ? $"Equivale a {CurrencyDisplay.FormatPrimary(PricingHelper.ToUSD(amount, rate))}"
                : $"Equivale a {CurrencyDisplay.FormatSecondary(PricingHelper.ToBsS(amount, rate))}";
        }
    }

    public bool CanSubmit => !IsProcessing;

    partial void OnIsProductModeChanged(bool value)
    {
        OnPropertyChanged(nameof(IsManualMode));
        OnPropertyChanged(nameof(ModeHint));
        OnPropertyChanged(nameof(AmountConversionDisplay));
        ErrorMessage = null;
    }

    partial void OnConceptChanged(string value) => ErrorMessage = null;
    partial void OnAmountTextChanged(string value)
    {
        ErrorMessage = null;
        OnPropertyChanged(nameof(AmountConversionDisplay));
    }

    partial void OnIsProcessingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSubmit));
    }

    partial void OnCustomerIdChanged(int? value)
    {
        OnPropertyChanged(nameof(HasCustomer));
        OnPropertyChanged(nameof(CustomerDisplay));
        OnPropertyChanged(nameof(NewCustomerHint));
        ErrorMessage = null;
    }

    partial void OnCustomerNameChanged(string value) => OnPropertyChanged(nameof(CustomerDisplay));
    partial void OnCustomerCedulaOrRifChanged(string value) => OnPropertyChanged(nameof(CustomerDisplay));

    partial void OnCustomerNameInputChanged(string value)
    {
        if (_isSettingCustomerInput) return;

        // Al editar el nombre se deselecciona cualquier deudor previo: la coincidencia exacta o
        // el alta nueva se resuelven al confirmar (el backend reutiliza por nombre o crea).
        CustomerId = null;
        CustomerName = value?.Trim() ?? string.Empty;
        CustomerCedulaOrRif = string.Empty;
        OnPropertyChanged(nameof(CustomerDisplay));
        OnPropertyChanged(nameof(NewCustomerHint));
        ErrorMessage = null;
        _ = SearchCustomersAsync(value);
    }

    partial void OnIsSearchingCustomersChanged(bool value)
    {
        OnPropertyChanged(nameof(NewCustomerHint));
    }

    private async Task SearchCustomersAsync(string? term)
    {
        _customerSearchCts?.Cancel();
        _customerSearchCts?.Dispose();
        _customerSearchCts = null;

        string query = term?.Trim() ?? string.Empty;
        if (query.Length < 2)
        {
            CustomerSuggestions.Clear();
            OnPropertyChanged(nameof(HasCustomerSuggestions));
            OnPropertyChanged(nameof(NewCustomerHint));
            return;
        }

        var cts = new CancellationTokenSource();
        _customerSearchCts = cts;
        try
        {
            await Task.Delay(200, cts.Token);
            IsSearchingCustomers = true;
            var result = await _salesService.GetCustomersAsync(
                query,
                page: 1,
                pageSize: 8,
                recentOnly: false,
                isActive: true);
            if (cts.IsCancellationRequested) return;

            CustomerSuggestions.Clear();
            foreach (var item in result.Items ?? Enumerable.Empty<CustomerDto>())
            {
                if (item.Id > 0 && !item.IsDefault)
                {
                    CustomerSuggestions.Add(item);
                }
            }

            OnPropertyChanged(nameof(HasCustomerSuggestions));
            OnPropertyChanged(nameof(NewCustomerHint));
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            if (!cts.IsCancellationRequested)
            {
                CustomerSuggestions.Clear();
                OnPropertyChanged(nameof(HasCustomerSuggestions));
                OnPropertyChanged(nameof(NewCustomerHint));
            }
        }
        finally
        {
            if (ReferenceEquals(_customerSearchCts, cts))
            {
                _customerSearchCts = null;
                IsSearchingCustomers = false;
                OnPropertyChanged(nameof(NewCustomerHint));
            }

            cts.Dispose();
        }
    }

    private void NotifyProductsChanged()
    {
        OnPropertyChanged(nameof(HasProducts));
        OnPropertyChanged(nameof(ProductsCountLabel));
    }

    [RelayCommand]
    private void SelectProductMode() => IsProductMode = true;

    [RelayCommand]
    private void SelectManualMode() => IsProductMode = false;

    [RelayCommand]
    private void ToggleAmountCurrency() => IsAmountInBsS = !IsAmountInBsS;

    [RelayCommand]
    private void SelectCustomerSuggestion(CustomerDto? customer)
    {
        if (customer == null) return;

        _isSettingCustomerInput = true;
        try
        {
            CustomerNameInput = customer.Name ?? string.Empty;
        }
        finally
        {
            _isSettingCustomerInput = false;
        }

        CustomerId = customer.Id;
        CustomerName = customer.Name ?? string.Empty;
        CustomerCedulaOrRif = customer.CedulaOrRif ?? string.Empty;
        CustomerSuggestions.Clear();
        OnPropertyChanged(nameof(HasCustomerSuggestions));
        OnPropertyChanged(nameof(NewCustomerHint));
        OnPropertyChanged(nameof(CustomerDisplay));
        ErrorMessage = null;
    }

    [RelayCommand]
    private void AddProducts()
    {
        var preselected = Products
            .Select(row => new ProductPickerSelection(row.ProductId, row.Sku, row.Name))
            .ToList();
        var picker = new ProductPickerDialogViewModel(_productService, _categoryService, preselected);
        try
        {
            if (!_dialogService.ShowProductPickerDialog(picker))
            {
                return;
            }

            var selected = picker.SelectedProducts.ToList();
            var existingQty = Products.ToDictionary(row => row.ProductId, row => row.Quantity);
            Products.Clear();
            foreach (var selection in selected)
            {
                decimal quantity = existingQty.TryGetValue(selection.Id, out decimal previous) && previous > 0m
                    ? previous
                    : 1m;
                Products.Add(new NewCreditDebtProductRow(selection.Id, selection.Sku, selection.Name, quantity));
            }

            NotifyProductsChanged();
            ErrorMessage = null;
        }
        finally
        {
            picker.Dispose();
        }
    }

    [RelayCommand]
    private void RemoveProduct(NewCreditDebtProductRow? row)
    {
        if (row == null) return;
        if (Products.Remove(row))
        {
            NotifyProductsChanged();
        }
    }

    [RelayCommand]
    private async Task SubmitAsync()
    {
        if (IsProcessing) return;

        ErrorMessage = ValidateLocal(out CreateCreditDebtRequestClientDto? request);
        if (ErrorMessage != null || request == null) return;

        // La misma clave se conserva mientras el reintento sea del mismo intento logico.
        request.IdempotencyKey ??= _pendingIdempotencyKey ??= Guid.NewGuid().ToString("N");
        _pendingIdempotencyKey = request.IdempotencyKey;
        IsProcessing = true;
        try
        {
            var result = await _salesService.CreateCreditDebtAsync(request);
            _pendingIdempotencyKey = null;
            _dialogService.CloseCurrentModal(result);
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

    private string? ValidateLocal(out CreateCreditDebtRequestClientDto? request)
    {
        request = null;

        bool hasSelectedCustomer = CustomerId is > 0;
        string typedName = CustomerNameInput?.Trim() ?? string.Empty;
        if (!hasSelectedCustomer && typedName.Length < 2)
        {
            return "Escriba el nombre del deudor o seleccione uno existente.";
        }

        decimal rate = CurrentRate;
        if (rate <= 0m)
        {
            return "No hay una tasa de cambio vigente. Actualícela antes de registrar la deuda.";
        }

        var dto = new CreateCreditDebtRequestClientDto
        {
            CustomerId = hasSelectedCustomer ? CustomerId!.Value : 0,
            NewCustomerName = hasSelectedCustomer ? null : typedName,
            ExchangeRate = rate,
            Concept = string.IsNullOrWhiteSpace(Concept) ? null : Concept.Trim()
        };

        if (IsProductMode)
        {
            if (Products.Count == 0)
            {
                return "Agregue al menos un producto a la deuda.";
            }

            if (Products.Any(row => row.Quantity <= 0m))
            {
                return "La cantidad de cada producto debe ser mayor a cero.";
            }

            dto.Items = Products
                .Select(row => new CreateCreditDebtItemClientDto
                {
                    ProductId = row.ProductId,
                    Quantity = row.Quantity
                })
                .ToList();
        }
        else
        {
            if (string.IsNullOrWhiteSpace(dto.Concept))
            {
                return "El concepto es obligatorio para una deuda de monto manual.";
            }

            if (!TryParseAmount(AmountText, out decimal amount) || amount <= 0m)
            {
                return "Ingrese un monto de deuda mayor a cero.";
            }

            if (IsAmountInBsS)
            {
                dto.AmountBsS = amount;
            }
            else
            {
                dto.AmountUSD = amount;
            }
        }

        request = dto;
        return null;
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

    private static string FormatAmount(decimal amount)
        => Math.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);

    public void Dispose()
    {
        _customerSearchCts?.Cancel();
        _customerSearchCts?.Dispose();
        _customerSearchCts = null;
    }
}
