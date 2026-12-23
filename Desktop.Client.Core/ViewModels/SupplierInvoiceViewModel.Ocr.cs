using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Common;
using Core.DTOs;
using Core.Helpers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Desktop.Client.ViewModels;

public partial class SupplierInvoiceViewModel
{
    /// <summary>
    /// 8.147-S6/L8: el staging backend descarta las filas sin código, barras ni nombre
    /// (<c>IsReadableLine</c>). En la vista previa OCR se advierte y se permite completar a mano;
    /// la validación bloqueante se aplica al preparar la factura.
    /// </summary>
    public const string OcrMissingIdentifierMessage =
        "Hay filas OCR sin nombre ni código; complete al menos un identificador antes de cargar.";

    public const string OcrFileFilter =
        "Facturas escaneadas (*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.tif;*.tiff;*.pdf)|" +
        "*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.tif;*.tiff;*.pdf|" +
        "Imágenes (*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.tif;*.tiff)|" +
        "*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.tif;*.tiff|PDF (*.pdf)|*.pdf";

    private string? _lastScannedOcrFilePath;

    [ObservableProperty]
    private bool _isOcrSource;

    [ObservableProperty]
    private string? _ocrDetectedRif;

    [ObservableProperty]
    private string? _ocrDetectedSupplierName;

    /// <summary>8.160-S2: número de factura best-effort detectado por el OCR; null si no aparece.</summary>
    [ObservableProperty]
    private string? _ocrDetectedInvoiceNumber;

    partial void OnOcrDetectedInvoiceNumberChanged(string? value)
    {
        OnPropertyChanged(nameof(DisplayInvoiceNumber));
    }

    /// <summary>8.172: tasa de cambio best-effort detectada por el OCR; null si no aparece o es &lt;= 0.</summary>
    [ObservableProperty]
    private decimal? _ocrDetectedExchangeRate;

    /// <summary>8.212 (S3): el OCR de imagen/PDF ya no exige proveedor seleccionado.</summary>
    public bool CanScanInvoice => CanMutateCatalog && !IsBusy;
    public bool CanConfigureOcrScanner => CanMutateCatalog && !IsBusy && SelectedSupplier is not null;

    /// <summary>8.212 (S4): solo la vista previa OCR/manual (antes del staging) admite líneas manuales.</summary>
    public bool CanAddManualLine => CanMutateCatalog && !IsBusy && IsOcrSource && StagedInvoice is null;

    /// <summary>8.212 (S1/S3): la imagen cargada se muestra en la vista previa OCR mientras se editan líneas.</summary>
    public bool HasOcrImagePreview => IsOcrSource && IsPreviewableImagePath(SelectedFilePath);
    public string? OcrImagePreviewPath => HasOcrImagePreview ? SelectedFilePath : null;
    public bool ShowOcrImageUnavailableHint =>
        IsOcrSource && !string.IsNullOrWhiteSpace(SelectedFilePath) && !HasOcrImagePreview;

    private static bool IsPreviewableImagePath(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        return System.IO.Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".png" or ".jpg" or ".jpeg" or ".bmp" or ".tif" or ".tiff" => true,
            _ => false
        };
    }

    /// <summary>8.147-S5/S6: el origen OCR propaga el editor a las líneas ya cargadas sin deshabilitar productos inexistentes.</summary>
    partial void OnIsOcrSourceChanged(bool value)
    {
        OnPropertyChanged(nameof(HasSelectedFilePath));
        OnPropertyChanged(nameof(IngestionSourceBadge));
        OnPropertyChanged(nameof(DisplayInvoiceNumber));
        OnPropertyChanged(nameof(HasOcrImagePreview));
        OnPropertyChanged(nameof(OcrImagePreviewPath));
        OnPropertyChanged(nameof(ShowOcrImageUnavailableHint));
        foreach (var line in Lines)
        {
            line.IsEditorEnabled = value || line.CanCreateProduct || line.WasUnresolved;
        }

        RefreshCommandStates();
    }

    [RelayCommand(CanExecute = nameof(CanConfigureOcrScanner))]
    private async Task ConfigureOcrScannerAsync(CancellationToken cancellationToken)
    {
        if (!CanMutateCatalog)
        {
            ShowAccessDenied();
            return;
        }

        if (SelectedSupplier is null)
        {
            _dialogService.ShowWarning("Datos incompletos", "Seleccione un proveedor antes de configurar el escáner OCR.");
            return;
        }

        SupplierOcrTemplateDto? initialTemplate = SelectedSupplier.OcrTemplate;
        try
        {
            var fetched = await _invoiceService.GetSupplierOcrTemplateAsync(SelectedSupplier.Id, cancellationToken);
            if (fetched is not null)
            {
                initialTemplate = fetched;
            }
        }
        catch
        {
            // Usa la plantilla en memoria si la consulta previa no estuvo disponible.
        }

        var dialogVm = new OcrScannerConfigDialogViewModel(
            SelectedSupplier.Id,
            SelectedSupplier.CommercialName,
            SelectedSupplier.ColumnMapping,
            initialTemplate,
            _invoiceService,
            _filePicker,
            _lastScannedOcrFilePath);

        _dialogService.ShowOcrScannerConfigDialog(dialogVm);

        if (dialogVm.SavedTemplate is not null && SelectedSupplier is not null)
        {
            var updatedSupplier = SelectedSupplier with { OcrTemplate = dialogVm.SavedTemplate };
            var index = Suppliers.IndexOf(SelectedSupplier);
            if (index >= 0)
            {
                Suppliers[index] = updatedSupplier;
            }

            SelectedSupplier = updatedSupplier;
            StatusMessage = $"Plantilla OCR actualizada para {updatedSupplier.CommercialName}.";
        }

        if (dialogVm.ApplyResultToStaging && dialogVm.LastExtractionResult is not null)
        {
            IsBusy = true;
            ClearOcrReviewState();
            ClearLines();
            ClearFileHeaders();
            StagedInvoice = null;
            if (!string.IsNullOrWhiteSpace(dialogVm.SampleFilePath))
            {
                SelectedFilePath = dialogVm.SampleFilePath;
            }

            try
            {
                ProcessOcrExtractionResult(dialogVm.LastExtractionResult);
                await ApplyOcrPreviewMatchesAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                StatusMessage = $"No se pudo aplicar el resultado OCR: {ex.Message}";
                _dialogService.ShowError("Error al aplicar OCR", StatusMessage);
            }
            finally
            {
                IsBusy = false;
                RefreshCommandStates();
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanScanInvoice))]
    private async Task ScanInvoiceAsync(CancellationToken cancellationToken)
    {
        if (!CanMutateCatalog)
        {
            ShowAccessDenied();
            return;
        }

        var filePath = _filePicker.PickFilePath("Escanear factura (OCR)", OcrFileFilter);
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        await ScanOcrFileAsync(filePath, cancellationToken);
    }

    /// <summary>
    /// Extrae las líneas del archivo escaneado a una vista previa editable. Único punto de
    /// entrada del flujo de captura por archivo (L4: la carga de imagen no depende de cámara).
    /// 8.212 (S3/S4): el OCR corre sin proveedor; el detectado se auto-selecciona si existe o queda
    /// en los campos editables (se resuelve/crea recién al stagear) y las líneas quedan editables
    /// (sin staging automático) hasta que el operador las revise.
    /// </summary>
    public async Task ScanOcrFileAsync(string filePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (!CanMutateCatalog)
        {
            ShowAccessDenied();
            return;
        }

        _lastScannedOcrFilePath = filePath;
        IsBusy = true;
        ClearOcrReviewState();
        ClearLines();
        ClearFileHeaders();
        StagedInvoice = null;
        SelectedFilePath = filePath;
        StatusMessage = "Extrayendo el texto de la factura escaneada...";
        try
        {
            // 8.212 (S3): sin proveedor/plantilla/mapping; el parser genérico y las pistas
            // DetectedRif/DetectedSupplierName resuelven el proveedor después.
            var result = await _invoiceService.ExtractOcrAsync(
                filePath,
                supplierId: null,
                columnMapping: null,
                cancellationToken: cancellationToken);

            ProcessOcrExtractionResult(result);
            await ApplyOcrPreviewMatchesAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            // Camino A: un OCR fallido no bloquea la captura; se conserva el archivo cargado y se
            // habilita la carga manual de líneas.
            IsOcrSource = true;
            StatusMessage = $"No se pudo leer la factura escaneada: {exception.Message}";
            _dialogService.ShowError("Error al escanear la factura", StatusMessage);
        }
        finally
        {
            IsBusy = false;
            RefreshCommandStates();
        }
    }

    /// <summary>8.212 (S4): agrega una línea en blanco editable a la vista previa OCR/manual.</summary>
    [RelayCommand(CanExecute = nameof(CanAddManualLine))]
    private void AddManualLine()
    {
        if (!CanMutateCatalog)
        {
            ShowAccessDenied();
            return;
        }

        if (!CanAddManualLine)
        {
            return;
        }

        Lines.Add(CreatePreviewLine(CreateBlankLineDto()));
        StatusMessage = "Línea manual agregada. Complete nombre, cantidad y costo antes de preparar la factura.";
        RefreshCommandStates();
    }

    private void ProcessOcrExtractionResult(OcrExtractionResultDto result)
    {
        // 8.211-T4c2b4d3b: a printed rate only switches the document to the profile local secondary.
        // Single has no secondary, so it never invents one.
        var currencyAdjustedForDetectedRate = result.DetectedExchangeRate is > 0m
            && HasSecondaryCurrency
            && !IsLocalSecondaryCurrency;
        ApplyOcrReviewState(result);

        // 8.212 (S3): auto-match contra proveedores existentes (RIF normalizado, luego nombre) o
        // prefill de los campos editables; NO se crea el proveedor en el OCR (eso ocurre al stagear
        // con los valores que el operador haya corregido).
        ApplyDetectedSupplier(OcrDetectedRif, OcrDetectedSupplierName);

        // 8.212 (S4): las líneas OCR (aunque sean 0 o estén incompletas) pasan a la grilla editable
        // en lugar de bloquear o stagear automáticamente.
        StagedInvoice = null;
        LoadOcrPreviewLines(result.Lines ?? Array.Empty<OcrExtractedLineDto>());

        if (Lines.Count == 0)
        {
            StatusMessage = "El OCR no detectó líneas legibles en la factura. Verifique el enfoque y la iluminación de la foto o agregue las líneas manualmente.";
            _dialogService.ShowWarning("Sin líneas OCR", StatusMessage);
        }
        else if (Lines.Any(line => !line.HasReadableIdentifier))
        {
            StatusMessage = OcrMissingIdentifierMessage;
            _dialogService.ShowWarning("Filas OCR incompletas", OcrMissingIdentifierMessage);
        }
        else
        {
            StatusMessage = $"OCR detectó {Lines.Count} línea(s). Revise las líneas, elija el producto vinculado o marque Crear producto, y confirme la factura.";
        }

        if (currencyAdjustedForDetectedRate)
        {
            StatusMessage += $" Moneda ajustada a {DisplayCurrencyCode(LocalCurrencyOption)} por la tasa detectada en la factura.";
        }

        RefreshCommandStates();
    }

    private void LoadOcrPreviewLines(IReadOnlyList<OcrExtractedLineDto> sourceLines)
    {
        ClearLines();
        var currency = SelectedCurrency;
        var rate = CurrentPreviewRate();
        foreach (var source in sourceLines)
        {
            Lines.Add(CreatePreviewLine(BuildOcrPreviewLineDto(source, currency, rate)));
        }
    }

    private SupplierInvoiceLineViewModel CreatePreviewLine(SupplierInvoiceLineDto source)
    {
        var viewModel = new SupplierInvoiceLineViewModel(source, SelectedCurrency, CurrentPreviewRate())
        {
            IsEditorEnabled = true
        };
        if (viewModel.IsLocalPreviewLine &&
            source.ResolvedProductId is null &&
            source.MarginRetailOverride is null &&
            source.MarginWholesaleOverride is null)
        {
            viewModel.MarginRetailOverride = _defaultProfitMarginPercent;
            viewModel.MarginWholesaleOverride = _defaultProfitMarginPercent;
        }

        viewModel.PropertyChanged += OnLinePropertyChanged;
        return viewModel;
    }

    private SupplierInvoiceLineDto BuildOcrPreviewLineDto(
        OcrExtractedLineDto line,
        string currency,
        decimal rate)
    {
        var quantity = line.Quantity ?? 0m;
        var unitCostDocument = line.UnitCost ?? 0m;
        var unitCostUsd = PricingCalculator.CalculateInvoiceUnitCostUsd(unitCostDocument, 1m, currency, rate);
        return new SupplierInvoiceLineDto(
            Id: 0,
            SupplierCode: line.SupplierCode,
            Barcode: line.Barcode,
            Name: OcrConfidence.SanitizeProductName(line.Name),
            Quantity: quantity,
            UnitCostDocument: unitCostDocument,
            UnitCostUSD: unitCostUsd,
            Status: "New",
            ResolvedProductId: null,
            OldCostPriceUSD: null,
            OldProfitMarginRetail: null,
            OldProfitMarginWholesale: null,
            OldStockQuantity: null,
            MarginRetailOverride: null,
            MarginWholesaleOverride: null,
            SuggestedRetailPriceUSD: null,
            SuggestedWholesalePriceUSD: null,
            IsApproved: false,
            MatchMethod: "None",
            OcrNameConfidence: line.NameConfidence,
            OcrQuantityConfidence: line.QuantityConfidence,
            OcrUnitCostConfidence: line.UnitCostConfidence,
            ConversionFactor: line.ExtractedConversionFactor is > 0m ? line.ExtractedConversionFactor.Value : 1m);
    }

    private static SupplierInvoiceLineDto CreateBlankLineDto() => new(
        Id: 0,
        SupplierCode: null,
        Barcode: null,
        Name: null,
        Quantity: 0m,
        UnitCostDocument: 0m,
        UnitCostUSD: 0m,
        Status: "New",
        ResolvedProductId: null,
        OldCostPriceUSD: null,
        OldProfitMarginRetail: null,
        OldProfitMarginWholesale: null,
        OldStockQuantity: null,
        MarginRetailOverride: null,
        MarginWholesaleOverride: null,
        SuggestedRetailPriceUSD: null,
        SuggestedWholesalePriceUSD: null,
        IsApproved: false,
        MatchMethod: "None",
        OcrNameConfidence: null,
        OcrQuantityConfidence: null,
        OcrUnitCostConfidence: null);

    private decimal CurrentPreviewRate()
    {
        if (!IsLocalSecondaryCurrency)
        {
            return 1m;
        }

        return TryParseAppliedRate(AppliedRateText, out var parsedRate) && parsedRate > 0m
            ? Math.Round(parsedRate, 4, MidpointRounding.AwayFromZero)
            : 0m;
    }

    private void ApplyOcrReviewState(OcrExtractionResultDto result)
    {
        OcrDetectedRif = NormalizeOcrHint(result.DetectedRif);
        OcrDetectedSupplierName = NormalizeOcrHint(result.DetectedSupplierName);
        OcrDetectedInvoiceNumber = NormalizeOcrHint(result.DetectedInvoiceNumber);
        OcrDetectedExchangeRate = result.DetectedExchangeRate is decimal rate && rate > 0m
            ? Math.Round(rate, 4, MidpointRounding.AwayFromZero)
            : null;
        IsOcrSource = true;

        // 8.174/8.211-T4c2b4d3b: la tasa impresa en el documento es evidencia de una factura en la
        // moneda local del perfil (secundaria en Dual). Si el selector aún no está en esa moneda, se
        // ajusta para que la tasa quede aplicada y editable al terminar el escaneo; toda corrección
        // posterior de la tasa recalcula los montos de la grilla en vivo (PropagateCurrencyAndRateToLines).
        if (OcrDetectedExchangeRate is decimal detectedRate)
        {
            // 8.178: una nueva detección OCR re-basa la tasa del documento; una corrección manual
            // previa deja de protegerse (el escaneo más reciente es la referencia).
            _isRateManuallyEdited = false;

            if (HasSecondaryCurrency)
            {
                if (!IsLocalSecondaryCurrency)
                {
                    SelectedCurrency = LocalCurrencyOption;
                }

                SetAppliedRateTextProgrammatically(FormatAppliedRateText(detectedRate));
            }
        }

        // Sugerencia best-effort: solo pistas utilizables y nunca pisa un valor ya escrito.
        if (OcrDetectedRif is not null
            && NormalizeSupplierRif(OcrDetectedRif).Length > 0
            && string.IsNullOrWhiteSpace(SupplierRifOrNit))
        {
            SupplierRifOrNit = OcrDetectedRif;
        }

        if (OcrDetectedSupplierName is not null
            && NormalizeSupplierName(OcrDetectedSupplierName).Length > 0
            && string.IsNullOrWhiteSpace(SupplierCommercialName))
        {
            SupplierCommercialName = OcrDetectedSupplierName;
        }
    }

    private void ClearOcrReviewState()
    {
        IsOcrSource = false;
        OcrDetectedRif = null;
        OcrDetectedSupplierName = null;
        OcrDetectedInvoiceNumber = null;
        OcrDetectedExchangeRate = null;
        _isRateManuallyEdited = false; // 8.178
    }

    private static string? NormalizeOcrHint(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
