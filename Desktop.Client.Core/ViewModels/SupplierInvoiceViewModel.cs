using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Common;
using Core.DTOs;
using Core.Interfaces;
using Core.Logging;
using Desktop.Client.Services;
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ClientSupplierInvoiceService = Desktop.Client.Services.ISupplierInvoiceService;

namespace Desktop.Client.ViewModels;

public partial class SupplierInvoiceViewModel : ObservableObject, IDisposable
{
    public const string UnifiedInvoiceFileFilter =
        "Todos los formatos de factura soportados (*.xlsx;*.xls;*.csv;*.xml;*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.tiff;*.tif;*.pdf)|" +
        "*.xlsx;*.xls;*.csv;*.xml;*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.tiff;*.tif;*.pdf|" +
        "Formatos estructurados (*.xlsx;*.xls;*.csv;*.xml)|" +
        "*.xlsx;*.xls;*.csv;*.xml|" +
        "Imágenes y PDF (*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.tiff;*.tif;*.pdf)|" +
        "*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.tiff;*.tif;*.pdf|" +
        "Todos los archivos (*.*)|*.*";

    private readonly ClientSupplierInvoiceService _invoiceService;
    private readonly IDialogService _dialogService;
    private readonly IFilePickerDialog _filePicker;
    private readonly IExchangeRateService _exchangeRateService;
    private readonly ISettingsService? _settingsService;
    private readonly IProductService? _productService;
    private readonly Desktop.Client.Services.ICategoryService? _categoryService;

    // 8.211-T4c2b4d3b (S9): snapshot of the active presentation profile taken when the surface is
    // opened. The combo, labels, rate gating and line propagation resolve from these values instead
    // of the legacy hardcoded USD/Bs.S pair.
    private readonly bool _hasSecondaryCurrency;
    private readonly string _primaryCurrencyOption;
    private readonly string _localCurrencyOption;
    private int _disposed;
    private bool _isCreatingProduct;
    private bool _isUpdatingBulkApproval;
    private bool _isUpdatingBulkVat;
    private bool _isPropagatingLinkedGroup;

    /// <summary>
    /// 8.184-T4 (S7): política USD global vigente; inicializa el combo del confirm y el selector
    /// del modal de resolución (el mapeo VES → ExactMath se aplica al usar, nunca al leer).
    /// </summary>
    private RoundingRuleType _globalUsdRoundingRule = RoundingRuleType.ExactMath;

    /// <summary>8.244: ganancia por defecto (Detal/Mayor) para líneas nuevas o sin producto.</summary>
    private decimal _defaultProfitMarginPercent = PricingPoliciesDto.DefaultProfitMarginFallback;

    /// <summary>Tarea de la lectura de políticas globales al abrir la superficie (awaitable en pruebas).</summary>
    public Task PricingPoliciesLoadTask { get; private set; } = Task.CompletedTask;

    public UserSession UserSession { get; }
    public bool CanMutateCatalog => UserSession.CanMutateCatalog;
    public ObservableCollection<SupplierInvoiceColumnMappingItem> ColumnMappings { get; } = new();
    public ObservableCollection<SupplierInvoiceLineViewModel> Lines { get; } = new();
    public IReadOnlyList<string> CurrencyOptions { get; }

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusMessage = "Seleccione un archivo de factura para comenzar.";

    [ObservableProperty]
    private string _selectedFilePath = string.Empty;

    [ObservableProperty]
    private string? _invoiceNumber;

    [ObservableProperty]
    private string _supplierRifOrNit = string.Empty;

    [ObservableProperty]
    private string _supplierCommercialName = string.Empty;

    [ObservableProperty]
    private ObservableCollection<SupplierSummaryDto> _suppliers = new();

    [ObservableProperty]
    private SupplierSummaryDto? _selectedSupplier;

    [ObservableProperty]
    private SupplierInvoiceDetailDto? _stagedInvoice;

    [ObservableProperty]
    private string _selectedCurrency = CurrencyCodes.Usd;

    [ObservableProperty]
    private string _appliedRateText = string.Empty;

    // 8.178: distingue una edición manual de la tasa (el OCR no debe pisarla) de una escritura
    // programática (detección OCR, prefill de tasa vigente, carga de factura).
    private bool _isRateManuallyEdited;
    private bool _isApplyingProgrammaticRate;

    /// <summary>
    /// 8.178: escribe la tasa por código sin marcarla como corrección manual del revisor; junto a
    /// <see cref="_isRateManuallyEdited"/> protege la corrección manual de ser reemplazada por la
    /// tasa detectada por el OCR en cambios de moneda.
    /// </summary>
    private void SetAppliedRateTextProgrammatically(string text)
    {
        _isApplyingProgrammaticRate = true;
        try
        {
            AppliedRateText = text;
        }
        finally
        {
            _isApplyingProgrammaticRate = false;
        }
    }

    // 8.182-T3 (S7): regla de redondeo de los precios recalculados por el confirm (nivel factura,
    // supuesto v1). ExactMath (default) conserva el flujo vigente; el selector solo ofrece ExactMath
    // y Psicológico USD porque el backend rechaza las reglas VES en este flujo (operan sobre Bs.S).
    public IReadOnlyList<SupplierInvoiceRoundingRuleOption> RoundingRuleOptions { get; } = new[]
    {
        new SupplierInvoiceRoundingRuleOption(RoundingRuleType.ExactMath, "Sin redondeo (exacto)"),
        new SupplierInvoiceRoundingRuleOption(RoundingRuleType.UsdPsychological, "Psicológico USD (.99/.95/.75/.50/.25)")
    };

    [ObservableProperty]
    private RoundingRuleType _roundingRule = RoundingRuleType.ExactMath;

    /// <summary>8.211-T4c2b4d3b (S9): true only in Dual with a distinct secondary currency.</summary>
    public bool HasSecondaryCurrency => _hasSecondaryCurrency;

    /// <summary>Primary currency offered by the profile (identity rate in Single and Dual).</summary>
    public string PrimaryCurrencyOption => _primaryCurrencyOption;

    /// <summary>
    /// Local-currency option shown in the combo: the secondary in Dual (VES keeps its legacy
    /// <c>Bs.S</c> presentation) and the primary in Single.
    /// </summary>
    public string LocalCurrencyOption => _localCurrencyOption;

    /// <summary>
    /// 8.176/8.211-T4c2b4d3b: the live header selection is the profile local secondary. VES/BsS/Bs.S
    /// aliases compare as the same currency; Single never counts as a secondary.
    /// </summary>
    public bool IsLocalSecondaryCurrency => _hasSecondaryCurrency && CurrencyEquals(SelectedCurrency, _localCurrencyOption);

    /// <summary>Compatibility alias kept for the existing Dual USD/VES review flows.</summary>
    public bool IsBsSCurrency => IsLocalSecondaryCurrency;

    /// <summary>The staged invoice was interpreted with the profile local secondary currency.</summary>
    public bool IsLocalSecondaryInvoice => _hasSecondaryCurrency && CurrencyEquals(StagedInvoice?.Currency, _localCurrencyOption);

    /// <summary>Compatibility alias kept for the existing supplier/OCR review flows.</summary>
    public bool IsBsSInvoice => IsLocalSecondaryInvoice;

    /// <summary>8.164/8.176: encabezado del costo de factura editable; acompaña la moneda viva de la cabecera.</summary>
    public string DocumentCostHeader => $"Costo factura ({DisplayCurrencyCode(SelectedCurrency)})";

    /// <summary>8.211-T4c2b4d3b (S9): primary cost column header derived from the profile primary code.</summary>
    public string PrimaryCostHeader => $"Costo {PrimaryCurrencyOption}";

    /// <summary>8.211-T4c2b4d3b (S9): rate label for the profile local currency (hidden in Single).</summary>
    public string AppliedRateLabel => $"Tasa aplicada ({DisplayCurrencyCode(LocalCurrencyOption)})";

    /// <summary>8.211-T4c2b4d3b (S9): validation copy names the local currency instead of Bs.S.</summary>
    public string RateValidationMessage =>
        $"Indique una tasa mayor que cero para facturas en {DisplayCurrencyCode(LocalCurrencyOption)}.";

    /// <summary>8.211-T4c2b4d3b (S9): the rate input only exists when a secondary currency is configured.</summary>
    public bool ShowRateInput => HasSecondaryCurrency;

    /// <summary>8.168: oculta el campo de ruta de archivo cuando está vacío o en flujo OCR.</summary>
    public bool HasSelectedFilePath => !string.IsNullOrWhiteSpace(SelectedFilePath) && !IsOcrSource;

    public string IngestionSourceBadge =>
        IsOcrSource
            ? "Lectura OCR"
            : (HasSelectedFilePath ? "Excel / XML" : string.Empty);

    public string DisplayInvoiceNumber =>
        IsOcrSource
            ? (!string.IsNullOrWhiteSpace(OcrDetectedInvoiceNumber) ? OcrDetectedInvoiceNumber : "No detectado")
            : (!string.IsNullOrWhiteSpace(InvoiceNumber) ? InvoiceNumber : "No asignado");

    partial void OnInvoiceNumberChanged(string? value)
    {
        OnPropertyChanged(nameof(DisplayInvoiceNumber));
    }

    public int LinesToUpdateCount => Lines.Count(l => l.ResolvedProductId != null);
    public int LinesToCreateCount => Lines.Count(l => l.ResolvedProductId == null);
    public string SummaryMetricsText => Lines.Count == 0
        ? string.Empty
        : $"{Lines.Count} líneas · {LinesToUpdateCount} por actualizar · {LinesToCreateCount} por crear";
    public bool HasSummaryMetrics => !string.IsNullOrEmpty(SummaryMetricsText);

    private void NotifyMetricsChanged()
    {
        OnPropertyChanged(nameof(LinesToUpdateCount));
        OnPropertyChanged(nameof(LinesToCreateCount));
        OnPropertyChanged(nameof(SummaryMetricsText));
        OnPropertyChanged(nameof(HasSummaryMetrics));
    }

    /// <summary>
    /// 8.240: en la vista previa OCR/manual (sin staging) todas las filas locales se pueden
    /// marcar con el maestro; ya staged solo las resolubles (<see cref="SupplierInvoiceLineViewModel.CanApprove"/>).
    /// </summary>
    private bool IsApprovalPreviewMode => IsOcrSource && StagedInvoice is null;

    private bool CanToggleBulkApproval(SupplierInvoiceLineViewModel line) =>
        IsApprovalPreviewMode || line.CanApprove;

    /// <summary>8.168/8.240: indica si existen líneas que pueden aprobarse masivamente.</summary>
    public bool HasApprovableLines => Lines.Any(CanToggleBulkApproval);

    /// <summary>
    /// 8.168: estado tri-estado del selector maestro "Aprobar todas" en el encabezado de la columna
    /// (true = todas las aprobables marcadas, false = ninguna o sin aprobables, null = selección parcial).
    /// </summary>
    public bool? AreAllApprovableLinesApproved
    {
        get
        {
            var approvableCount = 0;
            var approvedCount = 0;
            foreach (var line in Lines)
            {
                if (!CanToggleBulkApproval(line))
                {
                    continue;
                }

                approvableCount++;
                if (line.IsApproved)
                {
                    approvedCount++;
                }
            }

            if (approvableCount == 0 || approvedCount == 0)
            {
                return false;
            }

            return approvedCount == approvableCount ? true : null;
        }
        set
        {
            var shouldApprove = value == true;
            _isUpdatingBulkApproval = true;
            try
            {
                foreach (var line in Lines)
                {
                    if (CanToggleBulkApproval(line))
                    {
                        line.IsApproved = shouldApprove;
                    }
                }
            }
            finally
            {
                _isUpdatingBulkApproval = false;
            }

            OnPropertyChanged(nameof(AreAllApprovableLinesApproved));
            OnPropertyChanged(nameof(CanConfirmInvoice));
            ConfirmInvoiceCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>8.247: hay líneas para marcar/desmarcar IVA masivamente.</summary>
    public bool HasVatLines => Lines.Count > 0;

    /// <summary>
    /// 8.247: estado tri-estado del selector maestro "IVA 16%" (true = todas marcadas,
    /// false = ninguna/vacío, null = selección parcial).
    /// </summary>
    public bool? AreAllLinesVat
    {
        get
        {
            if (Lines.Count == 0)
            {
                return false;
            }

            var vatCount = Lines.Count(line => line.HasVat);
            if (vatCount == 0)
            {
                return false;
            }

            return vatCount == Lines.Count ? true : null;
        }
        set
        {
            var shouldMark = value == true;
            _isUpdatingBulkVat = true;
            try
            {
                foreach (var line in Lines)
                {
                    line.HasVat = shouldMark;
                }
            }
            finally
            {
                _isUpdatingBulkVat = false;
            }

            OnPropertyChanged(nameof(AreAllLinesVat));
        }
    }

    /// <summary>8.211-T4c2b4d3b: only the profile local secondary requires a positive rate; the primary is identity (rate 1).</summary>
    public bool HasValidAppliedRate => !IsLocalSecondaryCurrency || (TryParseAppliedRate(AppliedRateText, out var rate) && rate > 0m);

    public bool ShowRateValidationHint => IsLocalSecondaryCurrency && !HasValidAppliedRate;
    public bool IsCurrencyInputEnabled => CanMutateCatalog && !IsBusy;
    public bool IsRateInputEnabled => IsCurrencyInputEnabled && IsLocalSecondaryCurrency;
    public bool IsRoundingRuleInputEnabled => CanMutateCatalog && !IsBusy;

    public bool CanLoadInvoice => CanMutateCatalog && !IsBusy;
    public bool CanSelectFile => CanMutateCatalog && !IsBusy;

    /// <summary>8.161: el alta de proveedor vive en un modal; el boton solo exige permiso y no estar ocupado.</summary>
    public bool CanOpenRegisterSupplier => CanMutateCatalog && !IsBusy;

    /// <summary>
    /// 8.212 (S3/S4): la ruta tabular exige mapeo de columnas; la vista previa OCR/manual se stagea
    /// con las líneas editadas y los campos editables de proveedor (RIF/nombre), resolviendo o
    /// creando el proveedor recién al preparar la factura.
    /// </summary>
    public bool CanStageInvoice => CanMutateCatalog && !IsBusy &&
        !string.IsNullOrWhiteSpace(SelectedFilePath) && HasValidAppliedRate &&
        (IsOcrSource
            ? StagedInvoice is null && Lines.Count > 0 && HasUsableSupplierFields
            : SelectedSupplier is not null && HasFileHeaders && HasValidColumnMapping());
    public bool CanConfirmInvoice => CanMutateCatalog && !IsBusy && HasValidAppliedRate &&
        (StagedInvoice is not null
            ? Lines.Any(line => line.IsApproved && line.CanApprove)
            : IsOcrSource && Lines.Count > 0 && Lines.Any(line => line.IsApproved));

    public SupplierInvoiceViewModel(
        ClientSupplierInvoiceService invoiceService,
        UserSession userSession,
        IDialogService dialogService,
        IFilePickerDialog filePicker,
        IExchangeRateService exchangeRateService,
        ISettingsService? settingsService = null,
        IProductService? productService = null,
        Desktop.Client.Services.ICategoryService? categoryService = null)
    {
        ArgumentNullException.ThrowIfNull(invoiceService);
        ArgumentNullException.ThrowIfNull(userSession);
        ArgumentNullException.ThrowIfNull(dialogService);
        ArgumentNullException.ThrowIfNull(filePicker);
        ArgumentNullException.ThrowIfNull(exchangeRateService);

        _invoiceService = invoiceService;
        UserSession = userSession;
        _dialogService = dialogService;
        _filePicker = filePicker;
        _exchangeRateService = exchangeRateService;
        _productService = productService;
        _categoryService = categoryService;

        // 8.211-T4c2b4d3b (S9): the combo and labels are resolved once from the active profile.
        // Single offers exactly the primary; Dual always offers USD (identity) plus the secondary.
        _hasSecondaryCurrency = CurrencyDisplay.Mode == MonetaryMode.Dual
            && !string.IsNullOrWhiteSpace(CurrencyDisplay.SecondaryCurrencyCode)
            && !CurrencyEquals(CurrencyDisplay.SecondaryCurrencyCode, CurrencyCodes.Usd);
        _primaryCurrencyOption = CurrencyDisplay.PrimaryCurrencyCode;
        _localCurrencyOption = _hasSecondaryCurrency
            ? ToCurrencyOption(CurrencyDisplay.SecondaryCurrencyCode)
            : _primaryCurrencyOption;
        CurrencyOptions = BuildCurrencyOptions();
        SelectedCurrency = _hasSecondaryCurrency ? CurrencyCodes.Usd : _primaryCurrencyOption;

        UserSession.PropertyChanged += OnUserSessionPropertyChanged;
        Lines.CollectionChanged += (_, _) =>
        {
            NotifyMetricsChanged();
            RefreshCommandStates();
        };

        // 8.184-T4 (S7): lectura única al abrir la superficie (molde allow-negative-stock, sin
        // SignalR v1); el combo del confirm y el selector del modal de resolución arrancan desde
        // la política global vigente. El fallo es silencioso: rigen los defaults.
        _settingsService = settingsService;
        PricingPoliciesLoadTask = LoadPricingPoliciesAsync();
        PricingPoliciesLoadTask.SafeFireAndForget("SupplierInvoiceViewModel.LoadPricingPolicies");
    }

    /// <summary>
    /// 8.184-T4 (S7): lee la política global de redondeo y la refleja en el combo de confirmación
    /// (opciones ExactMath/Psicológico; una regla VES se mapea a ExactMath). El selector del modal
    /// de resolución consume la misma regla cruda vía <c>_globalUsdRoundingRule</c>.
    /// </summary>
    public async Task LoadPricingPoliciesAsync()
    {
        if (_settingsService is null)
        {
            return;
        }

        PricingPoliciesDto policies;
        try
        {
            policies = await _settingsService.GetPricingPoliciesAsync() ?? new PricingPoliciesDto();
        }
        catch (Exception ex)
        {
            // Fallback silencioso: rigen los defaults (ExactMath / sin piso).
            ClientStateLogger.LogError(
                $"Fallo al cargar las políticas globales de precios y redondeo: {ex.Message}",
                nameof(SupplierInvoiceViewModel));
            return;
        }

        _globalUsdRoundingRule = policies.UsdRoundingRule;
        _defaultProfitMarginPercent = NormalizeDefaultProfitMargin(policies.DefaultProfitMarginPercent);
        RoundingRule = MapGlobalUsdRoundingRule(policies.UsdRoundingRule);
    }

    private static decimal NormalizeDefaultProfitMargin(decimal value) =>
        value is >= 0m and <= PricingPoliciesDto.MaxProfitMarginPercent
            ? decimal.Round(value, 2, MidpointRounding.AwayFromZero)
            : PricingPoliciesDto.DefaultProfitMarginFallback;

    /// <summary>8.184-T4 (S7): el canal USD del confirm solo admite ExactMath o Psicológico; el resto (VES) cae a ExactMath.</summary>
    private static RoundingRuleType MapGlobalUsdRoundingRule(RoundingRuleType rule) =>
        rule == RoundingRuleType.UsdPsychological ? RoundingRuleType.UsdPsychological : RoundingRuleType.ExactMath;

    partial void OnIsBusyChanged(bool value)
    {
        RefreshCommandStates();
    }

    partial void OnSelectedFilePathChanged(string value)
    {
        OnPropertyChanged(nameof(HasSelectedFilePath));
        OnPropertyChanged(nameof(IngestionSourceBadge));
        OnPropertyChanged(nameof(HasOcrImagePreview));
        OnPropertyChanged(nameof(OcrImagePreviewPath));
        OnPropertyChanged(nameof(ShowOcrImageUnavailableHint));
        RefreshCommandStates();
    }

    partial void OnStagedInvoiceChanged(SupplierInvoiceDetailDto? value)
    {
        OnPropertyChanged(nameof(CanConfirmInvoice));
        OnPropertyChanged(nameof(CanStageInvoice));
        OnPropertyChanged(nameof(CanAddManualLine));
        OnPropertyChanged(nameof(IsLocalSecondaryInvoice));
        OnPropertyChanged(nameof(IsBsSInvoice));
        OnPropertyChanged(nameof(DocumentCostHeader));
        StageInvoiceCommand.NotifyCanExecuteChanged();
        AddManualLineCommand.NotifyCanExecuteChanged();
        ConfirmInvoiceCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanLoadInvoice))]
    private async Task LoadInvoiceAsync(CancellationToken cancellationToken)
    {
        if (!CanMutateCatalog)
        {
            ShowAccessDenied();
            return;
        }

        var filePath = _filePicker.PickFilePath("Cargar factura de proveedor", UnifiedInvoiceFileFilter);
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            await ProcessFileAsync(filePath, cancellationToken);
        }
    }

    [RelayCommand(CanExecute = nameof(CanSelectFile))]
    private async Task SelectFileAsync(CancellationToken cancellationToken)
    {
        if (!CanMutateCatalog)
        {
            ShowAccessDenied();
            return;
        }

        var filePath = _filePicker.PickFilePath(
            "Seleccionar factura de proveedor",
            "Facturas compatibles (*.xlsx;*.csv;*.xml)|*.xlsx;*.csv;*.xml|Excel (*.xlsx)|*.xlsx|CSV (*.csv)|*.csv|XML (*.xml)|*.xml");
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            await ProcessFileAsync(filePath, cancellationToken);
        }
    }

    public async Task ProcessFileAsync(string filePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        if (!CanMutateCatalog)
        {
            ShowAccessDenied();
            return;
        }

        var extension = System.IO.Path.GetExtension(filePath);
        if (string.Equals(extension, ".xlsx", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(extension, ".xls", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(extension, ".csv", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(extension, ".xml", StringComparison.OrdinalIgnoreCase))
        {
            await LoadFileAsync(filePath, cancellationToken);
            return;
        }

        if (string.Equals(extension, ".png", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(extension, ".jpg", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(extension, ".jpeg", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(extension, ".webp", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(extension, ".bmp", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(extension, ".tif", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(extension, ".tiff", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(extension, ".pdf", StringComparison.OrdinalIgnoreCase))
        {
            // 8.212 (S3): cargar imagen/PDF ya no exige proveedor; el OCR corre sin proveedor y
            // el proveedor se resuelve/crea desde las pistas detectadas.
            await ScanOcrFileAsync(filePath, cancellationToken);
            return;
        }

        _dialogService.ShowMessage("Formato no compatible", $"El formato '{extension}' no es compatible con el importador de facturas.");
    }

    public async Task LoadFileAsync(string filePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (!CanMutateCatalog)
        {
            ShowAccessDenied();
            return;
        }

        IsBusy = true;
        SelectedFilePath = filePath;
        ClearOcrReviewState();
        StagedInvoice = null;
        ClearLines();
        StatusMessage = "Leyendo encabezados del archivo...";

        try
        {
            var headers = await _invoiceService.ReadHeadersAsync(filePath, cancellationToken);
            if (headers.Count == 0)
            {
                throw new InvalidOperationException("El archivo no contiene encabezados legibles.");
            }

            StatusMessage = "Revise la asignación de columnas antes de preparar la factura.";
            SetFileHeaders(headers);
        }
        catch (Exception exception)
        {
            SetFileHeaders([]);
            StatusMessage = $"No se pudo leer el archivo: {exception.Message}";
            _dialogService.ShowError("Error de lectura", StatusMessage);
        }
        finally
        {
            IsBusy = false;
            RefreshCommandStates();
        }
    }

    [RelayCommand(CanExecute = nameof(CanStageInvoice))]
    private async Task StageInvoiceAsync(CancellationToken cancellationToken)
    {
        if (!CanMutateCatalog)
        {
            ShowAccessDenied();
            return;
        }

        if (!CanStageInvoice || string.IsNullOrWhiteSpace(SelectedFilePath))
        {
            return;
        }

        if (IsOcrSource)
        {
            // 8.212 (S3/S4): la vista previa OCR/manual se valida y recién entonces se stagea con las
            // líneas editadas/agregadas por el operador (sin mapeo de plantilla). El proveedor se
            // resuelve/crea a partir de los campos editables de cabecera, no de un SelectedSupplier
            // previo.
            if (Lines.Count == 0)
            {
                StatusMessage = "Agregue al menos una línea con nombre o código antes de preparar la factura.";
                _dialogService.ShowWarning("Sin líneas", StatusMessage);
                return;
            }

            if (Lines.Any(line => !line.HasReadableIdentifier))
            {
                StatusMessage = OcrMissingIdentifierMessage;
                _dialogService.ShowWarning("Filas OCR incompletas", OcrMissingIdentifierMessage);
                return;
            }

            IsBusy = true;
            StatusMessage = "Preparando las líneas revisadas para revisión...";
            try
            {
                var supplier = await ResolveSupplierForStagingAsync(cancellationToken);
                if (supplier is null)
                {
                    return;
                }

                SelectedSupplier = supplier;
                if (!HasValidAppliedRate)
                {
                    StatusMessage = RateValidationMessage;
                    _dialogService.ShowWarning("Tasa requerida", StatusMessage);
                    return;
                }

                var previewApprovals = Lines.Select(line => line.IsApproved).ToArray();
                var previewLines = Lines.Select(line => line.ToStageLine()).ToArray();
                await StagePreparedLinesAsync(
                    previewLines,
                    columnMapping: null,
                    ocrSourced: true,
                    cancellationToken,
                    supplierOverride: supplier,
                    previewApprovals: previewApprovals);
            }
            catch (Exception exception)
            {
                StatusMessage = $"No se pudo preparar la factura: {exception.Message}";
                _dialogService.ShowError("Error al preparar la factura", StatusMessage);
            }
            finally
            {
                IsBusy = false;
                RefreshCommandStates();
            }

            return;
        }

        if (SelectedSupplier is null)
        {
            return;
        }

        IsBusy = true;
        StatusMessage = "Leyendo y preparando las líneas para revisión...";
        try
        {
            var columnMapping = BuildColumnMapping();
            var lines = await _invoiceService.ParseFileWithMappingAsync(
                SelectedFilePath,
                columnMapping,
                cancellationToken);
            await StagePreparedLinesAsync(lines, columnMapping, ocrSourced: false, cancellationToken);
        }
        catch (Exception exception)
        {
            StatusMessage = $"No se pudo preparar la factura: {exception.Message}";
            _dialogService.ShowError("Error al preparar la factura", StatusMessage);
        }
        finally
        {
            IsBusy = false;
            RefreshCommandStates();
        }
    }

    /// <summary>
    /// Núcleo de staging compartido por la ruta tabular (mapping + OcrSourced false) y la ruta
    /// OCR (mapping null + OcrSourced true, D11). El cache local de plantilla solo se actualiza
    /// cuando hay mapping; la extracción OCR no debe borrar la plantilla guardada.
    /// </summary>
    private async Task StagePreparedLinesAsync(
        IReadOnlyList<StageLineDto> lines,
        SupplierColumnMappingDto? columnMapping,
        bool ocrSourced,
        CancellationToken cancellationToken,
        SupplierSummaryDto? supplierOverride = null,
        IReadOnlyList<bool>? previewApprovals = null)
    {
        var supplier = supplierOverride
            ?? SelectedSupplier
            ?? throw new InvalidOperationException("Seleccione un proveedor antes de preparar la factura.");
        var appliedRate = IsLocalSecondaryCurrency
            ? (TryParseAppliedRate(AppliedRateText, out var parsedRate) ? parsedRate : 0m)
            : 1m;
        var request = new StageSupplierInvoiceRequestDto(
            supplier.Id,
            supplier.RifOrNit,
            supplier.CommercialName,
            columnMapping,
            lines,
            SelectedCurrency,
            appliedRate,
            ocrSourced);
        var invoice = await _invoiceService.StageAsync(request, cancellationToken);

        if (columnMapping is not null)
        {
            var updatedSupplier = supplier with { ColumnMapping = columnMapping };
            var supplierIndex = Suppliers.IndexOf(supplier);
            if (supplierIndex >= 0)
            {
                Suppliers[supplierIndex] = updatedSupplier;
            }

            SelectedSupplier = updatedSupplier;
        }

        LoadStagedInvoice(invoice);
        if (previewApprovals is not null)
        {
            ApplyPreviewApprovals(previewApprovals);
        }

        StatusMessage = $"Factura #{invoice.Id} preparada. Revise las líneas antes de confirmar.";
    }

    /// <summary>
    /// 8.240: conserva las aprobaciones marcadas en la vista previa OCR/manual sobre las líneas
    /// que el staging dejó resolubles (las nuevas sin resolver no se aprueban automáticamente).
    /// </summary>
    private void ApplyPreviewApprovals(IReadOnlyList<bool> previewApprovals)
    {
        if (previewApprovals.Count != Lines.Count)
        {
            return;
        }

        for (var index = 0; index < Lines.Count; index++)
        {
            if (previewApprovals[index] && Lines[index].CanApprove && !Lines[index].IsApproved)
            {
                Lines[index].IsApproved = true;
            }
        }

        OnPropertyChanged(nameof(HasApprovableLines));
        OnPropertyChanged(nameof(AreAllApprovableLinesApproved));
        OnPropertyChanged(nameof(CanConfirmInvoice));
        ConfirmInvoiceCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanConfirmInvoice))]
    public async Task ConfirmInvoiceAsync(CancellationToken cancellationToken = default)
    {
        if (!CanMutateCatalog)
        {
            ShowAccessDenied();
            return;
        }

        if (StagedInvoice is null && IsOcrSource)
        {
            await ConfirmOcrPreviewAsync(cancellationToken);
            return;
        }

        if (!CanConfirmInvoice || StagedInvoice is null)
        {
            return;
        }

        if (Lines.Any(line => line.CanCreateProduct && line.IsApproved))
        {
            StatusMessage = "Resuelva (vincule o cree) los productos nuevos marcados con Aprobar, o desmarque su casilla Aprobar para omitirlos.";
            _dialogService.ShowWarning(
                "Productos nuevos sin resolver",
                StatusMessage);
            return;
        }

        var approvedLines = Lines
            .Where(line => line.IsApproved && line.CanApprove)
            .ToArray();
        if (approvedLines.Length == 0)
        {
            _dialogService.ShowWarning("Sin líneas aprobadas", "Apruebe al menos una línea válida antes de procesar la factura.");
            return;
        }


        if (!_dialogService.ShowConfirm(
                "Confirmar factura",
                $"¿Confirma el procesamiento de {approvedLines.Length} línea(s) aprobada(s)? Esta acción actualizará costos, márgenes y existencias."))
        {
            return;
        }

        IsBusy = true;
        StatusMessage = "Procesando la factura aprobada...";
        try
        {
            // 8.172/8.176: el confirm transporta la tasa ajustada (secundaria) y la moneda viva de la
            // cabecera para que el backend procese exactamente la interpretación que muestra la tabla.
            // 8.211-T4c2b4d3b: the primary/Single channel is identity, so it always sends rate 1.
            decimal? confirmAppliedRate = IsLocalSecondaryCurrency
                ? (TryParseAppliedRate(AppliedRateText, out var parsedConfirmRate)
                    && parsedConfirmRate > 0m
                    ? Math.Round(parsedConfirmRate, 4, MidpointRounding.AwayFromZero)
                    : null)
                : 1m;
            var request = new ConfirmSupplierInvoiceRequestDto(
                approvedLines.Select(line => line.ToConfirmLine()).ToArray(),
                confirmAppliedRate,
                SelectedCurrency,
                RoundingRule);
            var result = await _invoiceService.ConfirmAsync(StagedInvoice.Id, request, cancellationToken);
            LoadStagedInvoice(result);
            ClearOcrReviewState();
            StatusMessage = string.Equals(result.Status, "PendingSync", StringComparison.OrdinalIgnoreCase)
                ? $"Factura #{result.Id} guardada localmente; se confirmará al sincronizar con el hub."
                : $"Factura #{result.Id} procesada correctamente.";
            _dialogService.ShowInfo("Factura procesada", StatusMessage);
        }
        catch (Exception exception)
        {
            StatusMessage = $"No se pudo procesar la factura: {exception.Message}";
            _dialogService.ShowError("Error al procesar la factura", StatusMessage);
        }
        finally
        {
            IsBusy = false;
            RefreshCommandStates();
        }
    }

    public void LoadStagedInvoice(SupplierInvoiceDetailDto invoice)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        StagedInvoice = invoice;
        ClearLines();
        // 8.178: la cabecera (Moneda/Tasa) pertenece al revisor y NUNCA se re-asigna al cargar o
        // recargar la factura (aislamiento del flujo "Actualizar"); la interpretación viva se
        // propaga a las filas y al snapshot al final de la carga.

        if (IsLocalSecondaryCurrency && string.IsNullOrWhiteSpace(AppliedRateText) && invoice.AppliedRate > 0m)
        {
            SetAppliedRateTextProgrammatically(FormatAppliedRateText(invoice.AppliedRate));
        }

        var effectiveRate = (IsLocalSecondaryCurrency || IsLocalSecondaryInvoice)
            && TryParseAppliedRate(AppliedRateText, out var parsedRate)
            && parsedRate > 0m
            ? Math.Round(parsedRate, 4, MidpointRounding.AwayFromZero)
            : invoice.AppliedRate;
        foreach (var line in invoice.Lines)
        {
            var viewModel = new SupplierInvoiceLineViewModel(line, invoice.Currency, invoice.AppliedRate)
            {
                // 8.147-S5/S6 (T7): las líneas OCR y los productos inexistentes permiten editar sus campos.
                IsEditorEnabled = IsOcrSource || line.ResolvedProductId is null
            };
            if (line.ResolvedProductId is null &&
                line.MarginRetailOverride is null &&
                line.MarginWholesaleOverride is null)
            {
                viewModel.MarginRetailOverride = _defaultProfitMarginPercent;
                viewModel.MarginWholesaleOverride = _defaultProfitMarginPercent;
            }

            if (effectiveRate != invoice.AppliedRate && effectiveRate > 0m)
            {
                viewModel.UpdateCurrencyAndRate(invoice.Currency, effectiveRate);
            }

            viewModel.PropertyChanged += OnLinePropertyChanged;
            Lines.Add(viewModel);
        }

        AssignExpandedLinkedGroups();

        OnPropertyChanged(nameof(HasApprovableLines));
        OnPropertyChanged(nameof(AreAllApprovableLinesApproved));
        OnPropertyChanged(nameof(CanConfirmInvoice));
        NotifyMetricsChanged();
        RefreshCommandStates();

        // 8.178: inyecta el estado VIVO de la cabecera (moneda/tasa corregida por el revisor) en
        // las filas recién cargadas y en el snapshot local; con la secundaria local sin tasa válida
        // las filas quedan en (secundaria, 0) y el confirm permanece bloqueado.
        PropagateCurrencyAndRateToLines();
    }

    private void AssignExpandedLinkedGroups()
    {
        for (var index = 0; index < Lines.Count; index++)
        {
            var candidate = Lines[index];
            if (candidate.ResolvedProductId is null
                || !string.Equals(candidate.MatchMethod, "SupplierCode", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var groupEnd = index;
            while (groupEnd + 1 < Lines.Count)
            {
                var next = Lines[groupEnd + 1];
                if (next.ResolvedProductId is not null
                    && string.Equals(next.MatchMethod, "SupplierCode", StringComparison.OrdinalIgnoreCase)
                    && next.Quantity == 0m
                    && next.UnitCostDocument == candidate.UnitCostDocument
                    && string.Equals(next.SupplierCode, candidate.SupplierCode, StringComparison.OrdinalIgnoreCase))
                {
                    groupEnd++;
                    continue;
                }

                break;
            }

            if (groupEnd > index)
            {
                var groupKey = $"group-{candidate.LineId}";
                for (var memberIndex = index; memberIndex <= groupEnd; memberIndex++)
                {
                    Lines[memberIndex].LinkedGroupKey = groupKey;
                    Lines[memberIndex].IsEditorEnabled = true;
                }

                index = groupEnd;
            }
        }
    }

    [RelayCommand]
    private void ClearInvoice()
    {
        SelectedFilePath = string.Empty;
        StagedInvoice = null;
        ClearLines();
        SetFileHeaders([]);
        ClearOcrReviewState();
        StatusMessage = "Seleccione un archivo de factura para comenzar.";
        RefreshCommandStates();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        UserSession.PropertyChanged -= OnUserSessionPropertyChanged;
        ClearLines();
        foreach (var mapping in ColumnMappings)
        {
            mapping.PropertyChanged -= OnColumnMappingChanged;
        }

        ColumnMappings.Clear();
    }

    private void OnUserSessionPropertyChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName is nameof(UserSession.CurrentUser) or nameof(UserSession.CanMutateCatalog))
        {
            OnPropertyChanged(nameof(CanMutateCatalog));
            RefreshCommandStates();
        }
    }

    private void OnLinePropertyChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (_isUpdatingBulkApproval)
        {
            return;
        }

        if (eventArgs.PropertyName == nameof(SupplierInvoiceLineViewModel.IsApproved))
        {
            OnPropertyChanged(nameof(AreAllApprovableLinesApproved));
            OnPropertyChanged(nameof(CanConfirmInvoice));
            ConfirmInvoiceCommand.NotifyCanExecuteChanged();
            return;
        }

        if (eventArgs.PropertyName == nameof(SupplierInvoiceLineViewModel.HasVat))
        {
            if (!_isUpdatingBulkVat)
            {
                OnPropertyChanged(nameof(AreAllLinesVat));
            }

            return;
        }

        if (eventArgs.PropertyName is nameof(SupplierInvoiceLineViewModel.CreateProduct)
            or nameof(SupplierInvoiceLineViewModel.LinkedProductId))
        {
            RefreshCommandStates();
            return;
        }

        if (eventArgs.PropertyName is nameof(SupplierInvoiceLineViewModel.ResolvedProductId)
            or nameof(SupplierInvoiceLineViewModel.CanCreateProduct))
        {
            NotifyMetricsChanged();
            return;
        }

        if (_isPropagatingLinkedGroup
            || sender is not SupplierInvoiceLineViewModel changedLine
            || string.IsNullOrWhiteSpace(changedLine.LinkedGroupKey))
        {
            return;
        }

        if (eventArgs.PropertyName is nameof(SupplierInvoiceLineViewModel.EditUnitCostDocument)
            or nameof(SupplierInvoiceLineViewModel.ConversionFactor))
        {
            _isPropagatingLinkedGroup = true;
            try
            {
                foreach (var sibling in Lines)
                {
                    if (ReferenceEquals(sibling, changedLine)
                        || !string.Equals(sibling.LinkedGroupKey, changedLine.LinkedGroupKey, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (eventArgs.PropertyName == nameof(SupplierInvoiceLineViewModel.EditUnitCostDocument))
                    {
                        sibling.EditUnitCostDocument = changedLine.EditUnitCostDocument;
                    }
                    else if (eventArgs.PropertyName == nameof(SupplierInvoiceLineViewModel.ConversionFactor))
                    {
                        sibling.ConversionFactor = changedLine.ConversionFactor;
                    }
                }
            }
            finally
            {
                _isPropagatingLinkedGroup = false;
            }
        }
    }

    private void ClearLines()
    {
        foreach (var line in Lines)
        {
            line.PropertyChanged -= OnLinePropertyChanged;
        }

        Lines.Clear();
        OnPropertyChanged(nameof(HasApprovableLines));
        OnPropertyChanged(nameof(AreAllApprovableLinesApproved));
        OnPropertyChanged(nameof(HasVatLines));
        OnPropertyChanged(nameof(AreAllLinesVat));
        NotifyMetricsChanged();
    }

    private void RefreshCommandStates()
    {
        OnPropertyChanged(nameof(HasApprovableLines));
        OnPropertyChanged(nameof(AreAllApprovableLinesApproved));
        OnPropertyChanged(nameof(HasVatLines));
        OnPropertyChanged(nameof(AreAllLinesVat));
        OnPropertyChanged(nameof(CanLoadInvoice));
        OnPropertyChanged(nameof(CanSelectFile));
        OnPropertyChanged(nameof(CanOpenRegisterSupplier));
        OnPropertyChanged(nameof(CanStageInvoice));
        OnPropertyChanged(nameof(CanAddManualLine));
        OnPropertyChanged(nameof(CanConfirmInvoice));
        OnPropertyChanged(nameof(CanScanInvoice));
        OnPropertyChanged(nameof(CanConfigureOcrScanner));
        OnPropertyChanged(nameof(IsCurrencyInputEnabled));
        OnPropertyChanged(nameof(IsRateInputEnabled));
        OnPropertyChanged(nameof(IsRoundingRuleInputEnabled));
        LoadInvoiceCommand.NotifyCanExecuteChanged();
        SelectFileCommand.NotifyCanExecuteChanged();
        OpenRegisterSupplierCommand.NotifyCanExecuteChanged();
        StageInvoiceCommand.NotifyCanExecuteChanged();
        AddManualLineCommand.NotifyCanExecuteChanged();
        ConfirmInvoiceCommand.NotifyCanExecuteChanged();
        ChangeLinkedProductCommand.NotifyCanExecuteChanged();
        UpdateLinkedProductCommand.NotifyCanExecuteChanged();
        ScanInvoiceCommand.NotifyCanExecuteChanged();
        ConfigureOcrScannerCommand.NotifyCanExecuteChanged();
    }

    private void ShowAccessDenied() =>
        _dialogService.ShowWarning("Acceso denegado", "El rol actual no puede modificar el catálogo de productos.");

    private IReadOnlyList<string> BuildCurrencyOptions()
    {
        if (!_hasSecondaryCurrency)
        {
            return new[] { _primaryCurrencyOption };
        }

        var options = new List<string>(2) { CurrencyCodes.Usd };
        if (!string.Equals(_localCurrencyOption, CurrencyCodes.Usd, StringComparison.Ordinal))
        {
            options.Add(_localCurrencyOption);
        }

        return options;
    }

    /// <summary>
    /// 8.211-T4c2b4d3b (S9): VES keeps the legacy <c>Bs.S</c> presentation in the invoice surface;
    /// any other profile code is shown as its ISO code.
    /// </summary>
    private static string ToCurrencyOption(string? code)
    {
        if (IsVesCurrency(code))
        {
            return CurrencyCodes.BsS;
        }

        return string.IsNullOrWhiteSpace(code)
            ? CurrencyCodes.Usd
            : code.Trim().ToUpperInvariant();
    }

    internal static string DisplayCurrencyCode(string? code) => ToCurrencyOption(code);

    internal static bool IsVesCurrency(string? code) =>
        !string.IsNullOrWhiteSpace(code)
        && (code.Trim().Equals("VES", StringComparison.OrdinalIgnoreCase)
            || code.Trim().Equals("BsS", StringComparison.OrdinalIgnoreCase)
            || code.Trim().Equals(CurrencyCodes.BsS, StringComparison.OrdinalIgnoreCase));

    private static bool CurrencyEquals(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        return string.Equals(
            NormalizeCurrencyAlias(left),
            NormalizeCurrencyAlias(right),
            StringComparison.Ordinal);
    }

    private static string NormalizeCurrencyAlias(string code) =>
        IsVesCurrency(code) ? CurrencyCodes.BsS : code.Trim().ToUpperInvariant();

    private static string? NormalizeInput(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

// 8.182-T3 (S7): opción del selector de regla de redondeo del confirm (label ES para la UI; el valor
// viaja como entero en el DTO, convención de serialización del repo).
public sealed record SupplierInvoiceRoundingRuleOption(RoundingRuleType Rule, string Label)
{
    public override string ToString() => Label;
}
