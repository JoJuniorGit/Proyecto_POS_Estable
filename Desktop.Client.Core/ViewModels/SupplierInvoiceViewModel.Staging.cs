using CommunityToolkit.Mvvm.ComponentModel;
using Core.Common;
using Core.DTOs;
using Core.Helpers;
using Desktop.Client.Services;
using System;
using System.Globalization;
using System.Linq;

namespace Desktop.Client.ViewModels;

public enum CostChangeKind
{
    NewProduct,
    Decreased,
    Unchanged,
    IncreasedDrastic,
    IncreasedModerate
}

public sealed partial class SupplierInvoiceLineViewModel : ObservableObject
{
    private const string BandNone = "None";
    private const string BandYellow = "Yellow";
    private const string BandRed = "Red";

    private readonly SupplierInvoiceLineDto _source;
    private readonly string _initialInvoiceCurrency;
    private readonly decimal _initialAppliedRate;
    private string _invoiceCurrency;
    private decimal _appliedRate;
    private bool _isSyncingText;
    private bool _hasInvalidConversionFactorInput;
    private bool _isConversionFactorExplicit;
    private string _editQuantityText = string.Empty;
    private string _editUnitCostDocumentText = string.Empty;
    private string _conversionFactorText = string.Empty;

    public int LineId => _source.Id;
    public string? SupplierCode => _source.SupplierCode;
    public string? Barcode => _source.Barcode;
    public string? Name => _source.Name;
    public decimal Quantity => _source.Quantity;
    public string InvoiceCurrency => _invoiceCurrency;
    public decimal AppliedRate => _appliedRate;

    /// <summary>
    /// 8.168/8.172: costo unitario normalizado en USD reactivo en vivo ante cambios de
    /// <see cref="EditUnitCostDocument"/>, <see cref="ConversionFactor"/> y <see cref="AppliedRate"/>.
    /// </summary>
    /// <summary>8.247/8.248: multiplicador de IVA general venezolano (16% adicional al costo final).</summary>
    public const decimal VatMultiplier = 1.16m;

    public decimal UnitCostUSD => CalculateUnitCostUsd();

    public decimal UnitCostDocument => _source.UnitCostDocument;

    /// <summary>
    /// 8.247/8.248: costo de la línea usado para staging/confirm. Si HasVat está marcado, se suma
    /// un 16% extra al costo final (costo de factura * 1,16).
    /// </summary>
    public decimal EffectiveUnitCostDocument => HasVat
        ? Math.Round(EditUnitCostDocument * VatMultiplier, 4, MidpointRounding.AwayFromZero)
        : EditUnitCostDocument;
    public string Status => _source.Status;
    public string StatusLabel => ResolvedProductId is null ? "[NUEVO]" : GetStatusLabel(Status);
    public int? ResolvedProductId => _source.ResolvedProductId;
    public decimal? OldCostPriceUSD => _source.OldCostPriceUSD ?? LinkedProductOldCostUsd;

    /// <summary>8.241: la fila es una vista previa local (OCR/manual, aún sin staging).</summary>
    public bool IsLocalPreviewLine => LineId == 0;

    /// <summary>8.241: producto efectivo del catálogo (staged o elegido en la vista previa).</summary>
    public int? EffectiveProductId => ResolvedProductId ?? LinkedProductId;

    /// <summary>8.241: en preview el vínculo se muestra solo si no se marca "Crear producto".</summary>
    public bool ShowProductLink => !CreateProduct;

    public bool HasLinkedProduct => LinkedProductId is not null;

    public string LinkedProductSummary
    {
        get
        {
            if (LinkedProductId is null)
            {
                return "Sin producto vinculado: use Cambiar o marque Crear producto.";
            }

            var sku = string.IsNullOrWhiteSpace(LinkedProductSku) ? string.Empty : $" · SKU {LinkedProductSku}";
            var cost = LinkedProductOldCostUsd is decimal oldCost
                ? $" · Costo {CurrencyDisplay.PrimaryCurrencySymbol}{oldCost:N2}"
                : string.Empty;
            var stock = LinkedProductOldStockQuantity is decimal oldStock
                ? $" · Stock {oldStock:N3}"
                : string.Empty;
            return $"{LinkedProductName}{sku}{cost}{stock}";
        }
    }

    /// <summary>
    /// Clasificación semántica de la variación de costo contra el catálogo.
    /// </summary>
    public CostChangeKind CostChangeKind
    {
        get
        {
            if (EffectiveProductId is null || CanCreateProduct || !OldCostPriceUSD.HasValue)
            {
                return CostChangeKind.NewProduct;
            }

            if (Math.Round(UnitCostUSD, 2, MidpointRounding.AwayFromZero) == Math.Round(OldCostPriceUSD.Value, 2, MidpointRounding.AwayFromZero))
            {
                return CostChangeKind.Unchanged;
            }

            if (UnitCostUSD < OldCostPriceUSD.Value)
            {
                return CostChangeKind.Decreased;
            }

            if (OldCostPriceUSD.Value > 0m && (UnitCostUSD / OldCostPriceUSD.Value) >= 1.5m)
            {
                return CostChangeKind.IncreasedDrastic;
            }

            return CostChangeKind.IncreasedModerate;
        }
    }

    /// <summary>
    /// Texto formateado para el pill semántico de comparación de costos.
    /// </summary>
    public string CostComparisonPillText => CostChangeKind switch
    {
        CostChangeKind.Decreased => $"{CurrencyDisplay.PrimaryCurrencySymbol}{OldCostPriceUSD!.Value:N2} → {UnitCostUSD:N2}",
        CostChangeKind.Unchanged => $"Sin cambio · {UnitCostUSD:N2}",
        CostChangeKind.IncreasedDrastic => $"{CurrencyDisplay.PrimaryCurrencySymbol}{OldCostPriceUSD!.Value:N2} → {UnitCostUSD:N2}",
        CostChangeKind.IncreasedModerate => $"{CurrencyDisplay.PrimaryCurrencySymbol}{OldCostPriceUSD!.Value:N2} → {UnitCostUSD:N2}",
        CostChangeKind.NewProduct => $"Nuevo: {UnitCostUSD:N2}",
        _ => UnitCostUSD.ToString("N2")
    };

    /// <summary>
    /// 8.168: comparación reactiva del costo anterior contra el nuevo costo unitario en USD.
    /// </summary>
    public string CostComparison => OldCostPriceUSD.HasValue
        && (string.Equals(Status, "Update", StringComparison.OrdinalIgnoreCase)
            || Math.Round(OldCostPriceUSD.Value, 2, MidpointRounding.AwayFromZero) != Math.Round(UnitCostUSD, 2, MidpointRounding.AwayFromZero))
        ? $"{OldCostPriceUSD.Value:N2} → {UnitCostUSD:N2}"
        : UnitCostUSD.ToString("N2");

    /// <summary>8.168: precio sugerido detal en USD recalculado en vivo con costo unitario y margen.</summary>
    public decimal SuggestedRetailPriceUSD =>
        PricingCalculator.RoundPriceUp(UnitCostUSD * (1m + (MarginRetailOverride / 100m)));

    /// <summary>8.168: precio sugerido mayor en USD recalculado en vivo con costo unitario y margen.</summary>
    public decimal SuggestedWholesalePriceUSD =>
        PricingCalculator.RoundPriceUp(UnitCostUSD * (1m + (MarginWholesaleOverride / 100m)));

    /// <summary>8.172: precio sugerido detal en Bs.S reactivo en base a la tasa aplicada a la factura.</summary>
    public decimal SuggestedRetailPriceBsS =>
        PricingCalculator.ToBsSCeiling(SuggestedRetailPriceUSD, _appliedRate > 0m ? _appliedRate : 0m);

    /// <summary>8.172: precio sugerido mayor en Bs.S reactivo en base a la tasa aplicada a la factura.</summary>
    public decimal SuggestedWholesalePriceBsS =>
        PricingCalculator.ToBsSCeiling(SuggestedWholesalePriceUSD, _appliedRate > 0m ? _appliedRate : 0m);

    /// <summary>8.168: factor efectivo (> 0); usa 1 como fallback seguro ante entradas vacías o &lt;= 0.</summary>
    public decimal EffectiveConversionFactor => ConversionFactor > 0m ? ConversionFactor : 1m;

    /// <summary>8.249: true cuando el usuario editó C/U; prevalece sobre el factor recordado del producto.</summary>
    public bool HasExplicitConversionFactor => _isConversionFactorExplicit;

    /// <summary>8.168: indica si el factor ingresado es inválido (&lt;= 0 o no numérico) sin bloquear filas vecinas.</summary>
    public bool HasInvalidConversionFactor => ConversionFactor <= 0m || _hasInvalidConversionFactorInput;

    public bool CanApprove => ResolvedProductId is not null;

    /// <summary>8.241: en preview manda la casilla Crear producto; en staging, la falta de resolución.</summary>
    public bool CanCreateProduct => IsLocalPreviewLine ? CreateProduct : ResolvedProductId is null;

    /// <summary>8.212 (S2/S4): la acción "Crear Producto" solo aplica a líneas ya staged (con Id real).</summary>
    public bool ShowCreateProductAction => CanCreateProduct && LineId > 0;

    /// <summary>
    /// 8.212 (S4): los identificadores (código de proveedor / código de barras) solo se editan en
    /// la vista previa local (Id 0); una vez staged viajan en el staging y el confirm no los corrige.
    /// </summary>
    public bool CanEditIdentifiers => IsEditorEnabled && LineId == 0;

    /// <summary>8.175: fila resuelta con coincidencia de catálogo ([ACTUALIZAR]) → habilita la edición del vínculo.</summary>
    public bool CanUpdateLink => ResolvedProductId is not null
        && string.Equals(Status, "Update", StringComparison.OrdinalIgnoreCase);

    /// <summary>8.175: el badge estático de estado solo se muestra cuando la fila no ofrece edición de vínculo.</summary>
    public bool ShowStaticStatusBadge => ResolvedProductId is not null && !CanUpdateLink;

    public string MatchMethod => _source.MatchMethod;
    public string? LinkedGroupKey { get; set; }
    public bool IsLinkedGroupMember => !string.IsNullOrWhiteSpace(LinkedGroupKey);

    /// <summary>
    /// Indica si la línea nació sin producto resuelto ([NUEVO]), manteniendo habilitada la edición
    /// incluso después de asociar/crear el producto durante la sesión de revisión.
    /// </summary>
    public bool WasUnresolved { get; private set; }

    [ObservableProperty]
    private bool _isApproved;

    /// <summary>8.247/8.248: suma 16% de IVA extra al costo final de la línea.</summary>
    [ObservableProperty]
    private bool _hasVat;

    /// <summary>8.241: vínculo de catálogo elegido/sugerido para la línea (vista previa OCR).</summary>
    [ObservableProperty]
    private int? _linkedProductId;

    [ObservableProperty]
    private string? _linkedProductName;

    [ObservableProperty]
    private string? _linkedProductSku;

    [ObservableProperty]
    private decimal? _linkedProductOldCostUsd;

    [ObservableProperty]
    private decimal? _linkedProductOldStockQuantity;

    [ObservableProperty]
    private string? _linkedProductMatchMethod;

    /// <summary>8.241: casilla "Crear producto" de la vista previa; oculta el vínculo existente.</summary>
    [ObservableProperty]
    private bool _createProduct;

    [ObservableProperty]
    private decimal _marginRetailOverride;

    [ObservableProperty]
    private decimal _marginWholesaleOverride;

    private string _marginRetailText = "0";
    private string _marginWholesaleText = "0";
    private bool _isSyncingMarginText;

    [ObservableProperty]
    private bool _hasInvalidMarginRetailInput;

    [ObservableProperty]
    private bool _hasInvalidMarginWholesaleInput;

    /// <summary>8.165: divisor de conversión caja→unidad editable por línea (1 = sin conversión).</summary>
    [ObservableProperty]
    private decimal _conversionFactor;

    /// <summary>
    /// 8.147-S5/S6 (T7): edición de los campos de la línea en revisión (habilitada para origen OCR
    /// y para productos inexistentes/nuevos).
    /// </summary>
    [ObservableProperty]
    private bool _isEditorEnabled;

    [ObservableProperty]
    private string? _editName;

    /// <summary>8.212 (S4): código de proveedor editable en la vista previa OCR/manual.</summary>
    [ObservableProperty]
    private string? _editSupplierCode;

    /// <summary>8.212 (S4): código de barras opcional editable en la vista previa OCR/manual.</summary>
    [ObservableProperty]
    private string? _editBarcode;

    [ObservableProperty]
    private decimal _editQuantity;

    [ObservableProperty]
    private decimal _editUnitCostDocument;

    /// <summary>
    /// 8.168: buffer textual de cantidad que preserva estados transitorios ("10.", ".5") y acepta coma o punto.
    /// </summary>
    public string EditQuantityText
    {
        get => _editQuantityText;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(_editQuantityText, next, StringComparison.Ordinal))
            {
                return;
            }

            _editQuantityText = next;
            OnPropertyChanged();

            if (_isSyncingText)
            {
                return;
            }

            _isSyncingText = true;
            try
            {
                if (TryParseFlexibleDecimal(_editQuantityText, out var parsed) && parsed >= 0m)
                {
                    EditQuantity = parsed;
                }
                else if (string.IsNullOrWhiteSpace(_editQuantityText))
                {
                    EditQuantity = 0m;
                }
            }
            finally
            {
                _isSyncingText = false;
            }
        }
    }

    /// <summary>
    /// 8.168: buffer textual de costo documental (2 a 4 decimales, coma o punto, sin validación intrusiva).
    /// </summary>
    public string EditUnitCostDocumentText
    {
        get => _editUnitCostDocumentText;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(_editUnitCostDocumentText, next, StringComparison.Ordinal))
            {
                return;
            }

            _editUnitCostDocumentText = next;
            OnPropertyChanged();

            if (_isSyncingText)
            {
                return;
            }

            _isSyncingText = true;
            try
            {
                if (TryParseFlexibleDecimal(_editUnitCostDocumentText, out var parsed) && parsed >= 0m)
                {
                    EditUnitCostDocument = parsed;
                }
                else if (string.IsNullOrWhiteSpace(_editUnitCostDocumentText))
                {
                    EditUnitCostDocument = 0m;
                }
            }
            finally
            {
                _isSyncingText = false;
            }
        }
    }

    /// <summary>
    /// 8.168: buffer textual del factor caja→unidad (acepta coma o punto y protege contra división por cero).
    /// </summary>
    public string ConversionFactorText
    {
        get => _conversionFactorText;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(_conversionFactorText, next, StringComparison.Ordinal))
            {
                return;
            }

            _conversionFactorText = next;
            OnPropertyChanged();

            if (_isSyncingText)
            {
                return;
            }

            _isSyncingText = true;
            try
            {
                if (TryParseFlexibleDecimal(_conversionFactorText, out var parsed))
                {
                    _hasInvalidConversionFactorInput = parsed <= 0m;
                    if (parsed > 0m)
                    {
                        _isConversionFactorExplicit = true;
                    }

                    ConversionFactor = parsed;
                }
                else
                {
                    _hasInvalidConversionFactorInput = true;
                    ConversionFactor = 0m;
                }
            }
            finally
            {
                _isSyncingText = false;
            }

            OnPropertyChanged(nameof(EffectiveConversionFactor));
            OnPropertyChanged(nameof(HasInvalidConversionFactor));
            NotifyPricingChanged();
        }
    }

    /// <summary>
    /// 8.147-S6: banda de resaltado por campo (None/Yellow/Red). Un campo editado por el revisor
    /// deja de resaltarse (valor verificado a mano); al revertir vuelve la banda original.
    /// </summary>
    public string NameConfidenceBand => IsEdited(EditName, _source.Name) ? BandNone : MapBand(_source.OcrNameConfidence);
    public string QuantityConfidenceBand => EditQuantity != _source.Quantity ? BandNone : MapBand(_source.OcrQuantityConfidence);
    public string UnitCostConfidenceBand => EditUnitCostDocument != _source.UnitCostDocument ? BandNone : MapBand(_source.OcrUnitCostConfidence);

    public SupplierInvoiceLineViewModel(
        SupplierInvoiceLineDto source,
        string invoiceCurrency = CurrencyCodes.Usd,
        decimal appliedRate = 0m)
    {
        ArgumentNullException.ThrowIfNull(source);
        _source = source;
        _initialInvoiceCurrency = string.IsNullOrWhiteSpace(invoiceCurrency) ? CurrencyCodes.Usd : invoiceCurrency;
        _initialAppliedRate = appliedRate;
        _invoiceCurrency = _initialInvoiceCurrency;
        _appliedRate = _initialAppliedRate;
        WasUnresolved = source.ResolvedProductId is null;
        _isEditorEnabled = WasUnresolved;
        _isApproved = source.IsApproved;
        _linkedProductId = source.ResolvedProductId;
        _linkedProductOldCostUsd = source.OldCostPriceUSD;
        _linkedProductOldStockQuantity = source.OldStockQuantity;
        _createProduct = source.ResolvedProductId is null;
        _marginRetailOverride = source.MarginRetailOverride ?? source.OldProfitMarginRetail ?? 0m;
        _marginWholesaleOverride = source.MarginWholesaleOverride ?? source.OldProfitMarginWholesale ?? _marginRetailOverride;
        _marginRetailText = FormatEditableDecimal(_marginRetailOverride);
        _marginWholesaleText = FormatEditableDecimal(_marginWholesaleOverride);
        _conversionFactor = source.ConversionFactor <= 0m ? 1m : source.ConversionFactor;
        _isConversionFactorExplicit = false;
        _editName = source.Name;
        _editSupplierCode = source.SupplierCode;
        _editBarcode = source.Barcode;
        _editQuantity = source.Quantity;
        _editUnitCostDocument = source.UnitCostDocument;
        _editQuantityText = FormatQuantityText(_editQuantity);
        _editUnitCostDocumentText = FormatDocumentCostText(_editUnitCostDocument);
        _conversionFactorText = FormatFactorText(_conversionFactor);
    }

    /// <summary>
    /// Preserva las ediciones en memoria del revisor (nombre, cantidad, costo documental, factor y
    /// márgenes) cuando la factura se recarga tras crear un producto inexistente desde una línea.
    /// </summary>
    public void PreserveEditsFrom(SupplierInvoiceLineViewModel previous, string? createdProductName = null)
    {
        ArgumentNullException.ThrowIfNull(previous);

        LinkedGroupKey = previous.LinkedGroupKey;
        WasUnresolved = previous.WasUnresolved || CanCreateProduct;
        IsEditorEnabled = previous.IsEditorEnabled || WasUnresolved || IsLinkedGroupMember;
        EditName = !string.IsNullOrWhiteSpace(createdProductName) ? createdProductName : previous.EditName;
        EditQuantity = previous.EditQuantity;
        EditUnitCostDocument = previous.EditUnitCostDocument;
        ConversionFactor = previous.ConversionFactor;
        _isConversionFactorExplicit = previous._isConversionFactorExplicit;
        MarginRetailOverride = previous.MarginRetailOverride;
        MarginWholesaleOverride = previous.MarginWholesaleOverride;
        if (CanApprove && createdProductName is not null)
        {
            IsApproved = true;
        }
        else if (CanApprove)
        {
            IsApproved = previous.IsApproved;
        }
    }

    /// <summary>
    /// Preserva las ediciones en memoria (cantidad, costo documental, factor y márgenes editados)
    /// tras vincular manualmente un ítem escaneado con un producto existente del catálogo, manteniendo
    /// el Costo anterior cargado desde la base de datos y recalculando la comparativa de costos en vivo.
    /// </summary>
    public void PreserveEditsAfterLinkFrom(SupplierInvoiceLineViewModel previous) =>
        PreserveEditsAfterMultiLinkFrom(previous, isPrimaryLine: true);

    public void PreserveEditsAfterMultiLinkFrom(SupplierInvoiceLineViewModel previous, bool isPrimaryLine)
    {
        ArgumentNullException.ThrowIfNull(previous);

        WasUnresolved = true;
        IsEditorEnabled = previous.IsEditorEnabled || WasUnresolved || IsLinkedGroupMember;
        EditName = _source.Name;
        EditQuantity = isPrimaryLine ? previous.EditQuantity : 0m;
        EditUnitCostDocument = previous.EditUnitCostDocument;
        if (previous.ConversionFactor > 0m && previous.ConversionFactor != 1m)
        {
            ConversionFactor = previous.ConversionFactor;
        }

        _isConversionFactorExplicit = previous._isConversionFactorExplicit;

        if (isPrimaryLine && previous.MarginRetailOverride > 0m)
        {
            MarginRetailOverride = previous.MarginRetailOverride;
        }

        if (isPrimaryLine && previous.MarginWholesaleOverride > 0m)
        {
            MarginWholesaleOverride = previous.MarginWholesaleOverride;
        }

        IsApproved = true;
        NotifyPricingChanged();
    }


    /// <summary>
    /// 8.172: actualiza en vivo la moneda y la tasa aplicada a la factura y recalcula costos y
    /// precios sugeridos de la línea de forma reactiva.
    /// </summary>
    public void UpdateCurrencyAndRate(string invoiceCurrency, decimal appliedRate)
    {
        var normalizedCurrency = string.IsNullOrWhiteSpace(invoiceCurrency) ? CurrencyCodes.Usd : invoiceCurrency;
        var currencyChanged = !string.Equals(_invoiceCurrency, normalizedCurrency, StringComparison.OrdinalIgnoreCase);
        var rateChanged = _appliedRate != appliedRate;
        if (!currencyChanged && !rateChanged)
        {
            return;
        }

        _invoiceCurrency = normalizedCurrency;
        _appliedRate = appliedRate;
        if (currencyChanged)
        {
            OnPropertyChanged(nameof(InvoiceCurrency));
        }

        if (rateChanged)
        {
            OnPropertyChanged(nameof(AppliedRate));
        }

        NotifyPricingChanged();
    }

    partial void OnEditNameChanged(string? value) => OnPropertyChanged(nameof(NameConfidenceBand));

    partial void OnCreateProductChanged(bool value) => NotifyProductLinkChanged();

    partial void OnHasVatChanged(bool value) => NotifyPricingChanged();

    partial void OnLinkedProductIdChanged(int? value) => NotifyProductLinkChanged();

    partial void OnLinkedProductNameChanged(string? value) => NotifyProductLinkChanged();

    partial void OnLinkedProductSkuChanged(string? value) => NotifyProductLinkChanged();

    partial void OnLinkedProductOldCostUsdChanged(decimal? value) => NotifyProductLinkChanged();

    partial void OnLinkedProductOldStockQuantityChanged(decimal? value) => NotifyProductLinkChanged();

    /// <summary>8.241: aplica la coincidencia sugerida por el hub a la línea de la vista previa.</summary>
    public void ApplyPreviewMatch(Core.DTOs.SupplierInvoiceLineMatchPreviewDto match)
    {
        ArgumentNullException.ThrowIfNull(match);
        if (match.ProductId is int productId)
        {
            LinkedProductId = productId;
            LinkedProductName = match.ProductName;
            LinkedProductSku = match.ProductSku;
            LinkedProductOldCostUsd = match.OldCostPriceUSD;
            LinkedProductOldStockQuantity = match.OldStockQuantity;
            LinkedProductMatchMethod = match.MatchMethod;
            if (match.ConversionFactor is > 0m)
            {
                _isConversionFactorExplicit = false;
                ConversionFactor = match.ConversionFactor.Value;
            }

            if (match.OldProfitMarginRetail is not null || match.OldProfitMarginWholesale is not null)
            {
                MarginRetailOverride = decimal.Round(Math.Max(0m, match.OldProfitMarginRetail ?? 0m), 2, MidpointRounding.AwayFromZero);
                MarginWholesaleOverride = decimal.Round(
                    Math.Max(0m, match.OldProfitMarginWholesale ?? match.OldProfitMarginRetail ?? 0m),
                    2,
                    MidpointRounding.AwayFromZero);
            }

            CreateProduct = false;
            return;
        }

        LinkedProductId = null;
        LinkedProductName = null;
        LinkedProductSku = null;
        LinkedProductOldCostUsd = null;
        LinkedProductOldStockQuantity = null;
        LinkedProductMatchMethod = match.MatchMethod;
        CreateProduct = true;
    }

    /// <summary>8.241/8.243: vínculo manual elegido desde el selector de productos.</summary>
    public void ApplyLinkedProduct(
        Core.DTOs.ProductDto product,
        decimal? marginRetailOverride = null,
        decimal? marginWholesaleOverride = null,
        decimal? conversionFactor = null)
    {
        ArgumentNullException.ThrowIfNull(product);
        LinkedProductId = product.Id;
        LinkedProductName = product.Name;
        LinkedProductSku = product.SKU;
        LinkedProductOldCostUsd = product.CostPriceUSD;
        LinkedProductOldStockQuantity = product.StockQuantity;
        LinkedProductMatchMethod = "Manual";
        CreateProduct = false;
        _isConversionFactorExplicit = false;
        ConversionFactor = conversionFactor is > 0m ? conversionFactor.Value : 1m;

        var retail = marginRetailOverride ??
                     (product.ProfitMarginRetail == 0m && product.ProfitPercentage > 0m
                         ? product.ProfitPercentage
                         : product.ProfitMarginRetail);
        var wholesale = marginWholesaleOverride ??
                        (product.HasWholesale || product.ProfitMarginWholesale > 0m
                            ? product.ProfitMarginWholesale
                            : retail);
        MarginRetailOverride = decimal.Round(Math.Max(0m, retail), 2, MidpointRounding.AwayFromZero);
        MarginWholesaleOverride = decimal.Round(Math.Max(0m, wholesale), 2, MidpointRounding.AwayFromZero);
    }

    private void NotifyProductLinkChanged()
    {
        OnPropertyChanged(nameof(ShowProductLink));
        OnPropertyChanged(nameof(HasLinkedProduct));
        OnPropertyChanged(nameof(LinkedProductSummary));
        OnPropertyChanged(nameof(EffectiveProductId));
        OnPropertyChanged(nameof(CanCreateProduct));
        OnPropertyChanged(nameof(OldCostPriceUSD));
        NotifyPricingChanged();
    }

    partial void OnIsEditorEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(CanEditIdentifiers));
    }

    partial void OnEditQuantityChanged(decimal value)
    {
        if (!_isSyncingText)
        {
            _isSyncingText = true;
            try
            {
                _editQuantityText = FormatQuantityText(value);
                OnPropertyChanged(nameof(EditQuantityText));
            }
            finally
            {
                _isSyncingText = false;
            }
        }

        OnPropertyChanged(nameof(QuantityConfidenceBand));
    }

    partial void OnEditUnitCostDocumentChanged(decimal value)
    {
        if (!_isSyncingText)
        {
            _isSyncingText = true;
            try
            {
                _editUnitCostDocumentText = FormatDocumentCostText(value);
                OnPropertyChanged(nameof(EditUnitCostDocumentText));
            }
            finally
            {
                _isSyncingText = false;
            }
        }

        OnPropertyChanged(nameof(UnitCostConfidenceBand));
        NotifyPricingChanged();
    }

    partial void OnConversionFactorChanged(decimal value)
    {
        if (!_isSyncingText)
        {
            _isSyncingText = true;
            try
            {
                _hasInvalidConversionFactorInput = value <= 0m;
                _conversionFactorText = FormatFactorText(value);
                OnPropertyChanged(nameof(ConversionFactorText));
            }
            finally
            {
                _isSyncingText = false;
            }
        }

        OnPropertyChanged(nameof(EffectiveConversionFactor));
        OnPropertyChanged(nameof(HasInvalidConversionFactor));
        NotifyPricingChanged();
    }

    partial void OnMarginRetailOverrideChanged(decimal value)
    {
        if (!_isSyncingMarginText)
        {
            SyncMarginText(value, ref _marginRetailText, nameof(MarginRetailText), nameof(HasInvalidMarginRetailInput));
            HasInvalidMarginRetailInput = false;
        }

        OnPropertyChanged(nameof(SuggestedRetailPriceUSD));
        OnPropertyChanged(nameof(SuggestedRetailPriceBsS));
    }

    partial void OnMarginWholesaleOverrideChanged(decimal value)
    {
        if (!_isSyncingMarginText)
        {
            SyncMarginText(value, ref _marginWholesaleText, nameof(MarginWholesaleText), nameof(HasInvalidMarginWholesaleInput));
            HasInvalidMarginWholesaleInput = false;
        }

        OnPropertyChanged(nameof(SuggestedWholesalePriceUSD));
        OnPropertyChanged(nameof(SuggestedWholesalePriceBsS));
    }

    private void SyncMarginText(decimal value, ref string backingField, string propertyName, string invalidPropertyName)
    {
        var formatted = FormatEditableDecimal(value);
        if (!string.Equals(backingField, formatted, StringComparison.Ordinal))
        {
            backingField = formatted;
            OnPropertyChanged(propertyName);
        }

        OnPropertyChanged(invalidPropertyName);
    }

    /// <summary>8.243: porcentaje de ganancia Detal editable en la grilla (acepta coma o punto).</summary>
    public string MarginRetailText
    {
        get => _marginRetailText;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(_marginRetailText, next, StringComparison.Ordinal))
            {
                return;
            }

            _marginRetailText = next;
            OnPropertyChanged();
            ApplyMarginText(
                next,
                value => MarginRetailOverride = value,
                nameof(MarginRetailOverride),
                nameof(HasInvalidMarginRetailInput));
        }
    }

    /// <summary>8.243: porcentaje de ganancia Mayor editable en la grilla (acepta coma o punto).</summary>
    public string MarginWholesaleText
    {
        get => _marginWholesaleText;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(_marginWholesaleText, next, StringComparison.Ordinal))
            {
                return;
            }

            _marginWholesaleText = next;
            OnPropertyChanged();
            ApplyMarginText(
                next,
                value => MarginWholesaleOverride = value,
                nameof(MarginWholesaleOverride),
                nameof(HasInvalidMarginWholesaleInput));
        }
    }

    private void ApplyMarginText(
        string raw,
        Action<decimal> applyValue,
        string valuePropertyName,
        string invalidPropertyName)
    {
        if (TryParseFlexibleDecimal(raw, out var parsed) && parsed >= 0m && parsed <= 100_000m)
        {
            SetInvalidMarginFlag(invalidPropertyName, false);
            var normalized = decimal.Round(parsed, 2, MidpointRounding.AwayFromZero);
            _isSyncingMarginText = true;
            try
            {
                applyValue(normalized);
            }
            finally
            {
                _isSyncingMarginText = false;
            }
        }
        else
        {
            SetInvalidMarginFlag(invalidPropertyName, !string.IsNullOrWhiteSpace(raw));
        }
    }

    private void SetInvalidMarginFlag(string propertyName, bool value)
    {
        if (propertyName == nameof(HasInvalidMarginRetailInput))
        {
            if (HasInvalidMarginRetailInput != value)
            {
                HasInvalidMarginRetailInput = value;
            }
        }
        else if (HasInvalidMarginWholesaleInput != value)
        {
            HasInvalidMarginWholesaleInput = value;
        }
    }

    /// <summary>8.212 (S4): la fila tiene nombre, código de proveedor o código de barras utilizable.</summary>
    public bool HasReadableIdentifier =>
        !string.IsNullOrWhiteSpace(EditSupplierCode) ||
        !string.IsNullOrWhiteSpace(EditBarcode) ||
        !string.IsNullOrWhiteSpace(EditName);

    /// <summary>
    /// 8.212 (S4): proyección de la línea editable (vista previa OCR/manual) al contrato de staging.
    /// Las confianzas OCR de un campo corregido a mano dejan de viajar.
    /// </summary>
    public StageLineDto ToStageLine()
    {
        var supplierCode = string.IsNullOrWhiteSpace(EditSupplierCode) ? null : EditSupplierCode.Trim();
        var barcode = string.IsNullOrWhiteSpace(EditBarcode) ? null : EditBarcode.Trim();
        var name = string.IsNullOrWhiteSpace(EditName) ? null : EditName.Trim();
        var explicitFactor = HasExplicitConversionFactor && EffectiveConversionFactor > 0m;
        decimal? stageFactor = explicitFactor
            ? EffectiveConversionFactor
            : ConversionFactor > 1m
                ? ConversionFactor
                : null;
        return new StageLineDto(
            supplierCode,
            barcode,
            name,
            EditQuantity,
            EffectiveUnitCostDocument,
            IsEdited(EditName, _source.Name) ? null : _source.OcrNameConfidence,
            EditQuantity != _source.Quantity ? null : _source.OcrQuantityConfidence,
            EditUnitCostDocument != _source.UnitCostDocument || HasVat ? null : _source.OcrUnitCostConfidence,
            stageFactor,
            ExplicitConversionFactor: explicitFactor);
    }

    /// <summary>
    /// 8.147-S6/T7b: proyección al confirm con SOLO las correcciones efectivas de campos OCR
    /// (editor habilitado = origen OCR). Un campo sin cambios viaja null.
    /// </summary>
    public ConfirmLineDto ToConfirmLine()
    {
        var effectiveDocumentCost = EffectiveUnitCostDocument;
        var costCorrection = HasVat ||
                             (IsEditorEnabled && effectiveDocumentCost != _source.UnitCostDocument)
            ? effectiveDocumentCost
            : (decimal?)null;

        return new ConfirmLineDto(
            LineId,
            IsApproved,
            MarginRetailOverride,
            MarginWholesaleOverride,
            IsEditorEnabled && IsEdited(EditName, _source.Name) ? EditName : null,
            IsEditorEnabled && EditQuantity != _source.Quantity ? EditQuantity : null,
            costCorrection,
            EffectiveConversionFactor);
    }

    public static string GetStatusLabel(string? status) => status?.Trim().ToUpperInvariant() switch
    {
        "NEW" => "[NUEVO]",
        "UPDATE" => "[ACTUALIZAR]",
        "UNCHANGED" => "[UNCHANGED]",
        "CONFLICT" => "[CONFLICT]",
        _ => "[CONFLICT]"
    };

    /// <summary>
    /// 8.168: parseo decimal permisivo para edición interactiva (acepta coma o punto, ".5", "10.").
    /// </summary>
    public static bool TryParseFlexibleDecimal(string? raw, out decimal result)
        => FlexibleDecimalParser.TryParse(raw, out result);

    private decimal CalculateUnitCostUsd()
    {
        if (!string.Equals(_invoiceCurrency, CurrencyCodes.Usd, StringComparison.OrdinalIgnoreCase)
            && _appliedRate <= 0m)
        {
            // 8.176/8.211-T4c2b4d3b: without a positive rate a non-USD document (VES/COP/MXN/EUR)
            // has no normalized cost. Rows show 0,00 (never NaN/Infinity) and the confirm stays blocked.
            return 0m;
        }

        if (!HasVat
            && EditUnitCostDocument == _source.UnitCostDocument
            && EffectiveConversionFactor == 1m
            && _appliedRate == _initialAppliedRate
            && string.Equals(_invoiceCurrency, _initialInvoiceCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return _source.UnitCostUSD;
        }

        // The canonical calculator keeps rate 1 as identity (Single primary) and divides a secondary
        // document cost by the applied-rate snapshot.
        return PricingCalculator.CalculateInvoiceUnitCostUsd(
            EffectiveUnitCostDocument,
            EffectiveConversionFactor,
            _invoiceCurrency,
            _appliedRate);
    }

    private void NotifyPricingChanged()
    {
        OnPropertyChanged(nameof(UnitCostUSD));
        OnPropertyChanged(nameof(CostComparison));
        OnPropertyChanged(nameof(CostChangeKind));
        OnPropertyChanged(nameof(CostComparisonPillText));
        OnPropertyChanged(nameof(SuggestedRetailPriceUSD));
        OnPropertyChanged(nameof(SuggestedWholesalePriceUSD));
        OnPropertyChanged(nameof(SuggestedRetailPriceBsS));
        OnPropertyChanged(nameof(SuggestedWholesalePriceBsS));
    }

    public static string FormatEditableDecimal(decimal value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture);

    private static string FormatDocumentCostText(decimal value) =>
        value.ToString("0.00##", CultureInfo.InvariantCulture);

    private static string FormatQuantityText(decimal value) =>
        value.ToString("0.###", CultureInfo.InvariantCulture);

    private static string FormatFactorText(decimal value) =>
        value.ToString("0.####", CultureInfo.InvariantCulture);

    private static bool IsEdited(string? value, string? source) =>
        !string.Equals(value, source, StringComparison.Ordinal);

    private static string MapBand(decimal? confidence) => confidence switch
    {
        null => BandNone,
        < OcrConfidence.RedBelow => BandRed,
        < OcrConfidence.YellowBelow => BandYellow,
        _ => BandNone
    };
}




