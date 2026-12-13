using System;
using System.Globalization;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Desktop.Client.Helpers;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

/// <summary>8.151 (W4, R8/design D7): resultado aceptado del dialogo de precio manual.</summary>
public sealed record ManualPriceDialogResult(decimal UnitPriceUsd, decimal UnitPriceLocal, decimal Quantity = 1m);

public enum ManualPriceDeltaTone
{
    Neutral = 0,
    Discount = 1,
    Increase = 2
}

/// <summary>
/// 8.151 (W4, R8/design D7) + Rediseño Enterprise 1:1 con Web POS:
/// captura de precio manual con reactividad bidireccional USD &lt;-&gt; Bs.S sin saltos de cursor,
/// comparativa Precio Base vs. Precio Manual Deseado, variación dinámica y total de línea.
/// </summary>
public partial class ManualPriceDialogViewModel : ObservableObject
{
    public const string InvalidAmountMessage = "Ingrese un monto válido mayor a 0.";
    public const string MissingAmountMessage = "Ingrese al menos un precio en dólares o bolívares.";
    public const string MissingRateMessage = "No hay una tasa de cambio válida para calcular la moneda faltante.";
    public const string InvalidQuantityMessage = "Ingrese una cantidad válida mayor a 0.";
    public const string NonIntegerQuantityMessage = "Este producto solo admite cantidades enteras.";
    public const string TooManyDecimalsMessage = "La cantidad admite hasta 3 decimales.";
    public const int MaxQuantityDecimalPlaces = 3;

    private readonly decimal _exchangeRate;
    private readonly bool _isSingleMode;
    private bool _isSyncingPrices;

    public string ProductName { get; }
    public string ProductSku { get; }
    public bool HasProductInfo => !string.IsNullOrWhiteSpace(ProductName);
    public bool HasProductSku => !string.IsNullOrWhiteSpace(ProductSku);
    public bool IsFractional { get; }
    public UnitOfMeasureType UnitOfMeasure { get; }
    public bool IsSingleMode => _isSingleMode;
    public bool IsDualMode => !_isSingleMode;
    public decimal ExchangeRate => _exchangeRate;
    public string PrimaryCurrencySymbol { get; }
    public string SecondaryCurrencySymbol { get; }
    public bool ShowRateChip => IsDualMode && _exchangeRate > 0m;
    public string RateChipText => $"Tasa: {SecondaryCurrencySymbol} {FormatAmount(_exchangeRate)}";
    public string QuantityLabel => IsFractional
        ? $"Cantidad * (peso / decimal{(UnitOfMeasure != UnitOfMeasureType.Und ? $" · {UnitOfMeasure}" : string.Empty)})"
        : "Cantidad * (entera)";

    public decimal BaseUnitPriceUsd { get; }
    public decimal BaseUnitPriceLocal { get; }
    public string BaseUnitPriceUsdDisplay => $"{PrimaryCurrencySymbol} {FormatAmount(BaseUnitPriceUsd)}";
    public string BaseUnitPriceLocalDisplay => $"{SecondaryCurrencySymbol} {FormatAmount(BaseUnitPriceLocal)}";

    public string? LastEditedCurrency { get; private set; }

    // Legacy non-overwriting text properties preserved for existing unit tests.
    [ObservableProperty]
    private string _unitPriceUsdText = string.Empty;

    [ObservableProperty]
    private string _unitPriceBsText = string.Empty;

    // Reactive bidirectional text properties bound by ManualPriceDialog.xaml.
    [ObservableProperty]
    private string _priceUsdText = string.Empty;

    [ObservableProperty]
    private string _priceLocalText = string.Empty;

    [ObservableProperty]
    private string _quantityText = "1";

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private decimal? _desiredUnitPriceUsd;

    [ObservableProperty]
    private decimal? _desiredUnitPriceLocal;

    [ObservableProperty]
    private string _deltaText = "Ingrese un precio";

    [ObservableProperty]
    private ManualPriceDeltaTone _deltaTone = ManualPriceDeltaTone.Neutral;

    [ObservableProperty]
    private decimal _lineTotalUsd;

    [ObservableProperty]
    private decimal _lineTotalLocal;

    [ObservableProperty]
    private decimal _parsedQuantity = 1m;

    [ObservableProperty]
    private bool _canConfirm;

    public ManualPriceDialogResult? Result { get; private set; }

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);
    public bool HasDesiredPrice => DesiredUnitPriceUsd.HasValue && DesiredUnitPriceLocal.HasValue;
    public string DesiredUnitPriceUsdDisplay => DesiredUnitPriceUsd.HasValue ? $"{PrimaryCurrencySymbol} {FormatAmount(DesiredUnitPriceUsd.Value)}" : string.Empty;
    public string DesiredUnitPriceLocalDisplay => DesiredUnitPriceLocal.HasValue ? $"{SecondaryCurrencySymbol} {FormatAmount(DesiredUnitPriceLocal.Value)}" : string.Empty;
    public string LineTotalHeader => $"Total línea (Cant: {FormatQuantity(ParsedQuantity)})";
    public string LineTotalUsdDisplay => $"{PrimaryCurrencySymbol} {FormatAmount(LineTotalUsd)}";
    public string LineTotalLocalDisplay => $"{SecondaryCurrencySymbol} {FormatAmount(LineTotalLocal)}";
    public bool IsDiscountTone => DeltaTone == ManualPriceDeltaTone.Discount;
    public bool IsIncreaseTone => DeltaTone == ManualPriceDeltaTone.Increase;
    public bool IsNeutralTone => DeltaTone == ManualPriceDeltaTone.Neutral;

    public ManualPriceDialogViewModel(
        decimal exchangeRate,
        ProductQuickInfoDto? product = null,
        bool? isSingleMode = null,
        string? primarySymbol = null,
        string? secondarySymbol = null,
        decimal? initialQuantity = null)
    {
        _exchangeRate = exchangeRate;
        var presenter = MonetaryProfilePresenter.Instance;
        _isSingleMode = isSingleMode ?? presenter.IsSingle;
        PrimaryCurrencySymbol = string.IsNullOrWhiteSpace(primarySymbol)
            ? (string.IsNullOrWhiteSpace(presenter.PrimaryCurrencySymbol) ? "$" : presenter.PrimaryCurrencySymbol)
            : primarySymbol;
        SecondaryCurrencySymbol = string.IsNullOrWhiteSpace(secondarySymbol)
            ? (string.IsNullOrWhiteSpace(presenter.LocalCurrencySymbol) ? "Bs.S" : presenter.LocalCurrencySymbol)
            : secondarySymbol;

        ProductName = product?.Name?.Trim() ?? string.Empty;
        ProductSku = product?.SKU?.Trim() ?? string.Empty;
        IsFractional = product?.IsFractional ?? false;
        UnitOfMeasure = product?.UnitOfMeasure ?? UnitOfMeasureType.Und;

        BaseUnitPriceUsd = product is { PriceUSD: > 0m } ? Math.Round(product.PriceUSD, 4) : 0m;
        BaseUnitPriceLocal = product is { PriceBsS: > 0m }
            ? Math.Round(product.PriceBsS, 2)
            : (IsDualMode && BaseUnitPriceUsd > 0m && _exchangeRate > 0m
                ? PricingHelper.ToBsSCeiling(BaseUnitPriceUsd, _exchangeRate)
                : BaseUnitPriceUsd);

        // Reemplazo de una línea del carrito: precargar la cantidad actual (nunca resetear a 1).
        if (initialQuantity is > 0m)
        {
            var qty = initialQuantity.Value;
            QuantityText = qty % 1m == 0m
                ? qty.ToString("0.###", CultureInfo.InvariantCulture)
                : qty.ToString("0.000", CultureInfo.InvariantCulture);
            ParsedQuantity = qty;
        }

        RecomputePreview();
    }

    partial void OnErrorMessageChanged(string value) => OnPropertyChanged(nameof(HasError));

    partial void OnDesiredUnitPriceUsdChanged(decimal? value)
    {
        OnPropertyChanged(nameof(HasDesiredPrice));
        OnPropertyChanged(nameof(DesiredUnitPriceUsdDisplay));
    }

    partial void OnDesiredUnitPriceLocalChanged(decimal? value)
    {
        OnPropertyChanged(nameof(HasDesiredPrice));
        OnPropertyChanged(nameof(DesiredUnitPriceLocalDisplay));
    }

    partial void OnDeltaToneChanged(ManualPriceDeltaTone value)
    {
        OnPropertyChanged(nameof(IsDiscountTone));
        OnPropertyChanged(nameof(IsIncreaseTone));
        OnPropertyChanged(nameof(IsNeutralTone));
    }

    partial void OnLineTotalUsdChanged(decimal value) => OnPropertyChanged(nameof(LineTotalUsdDisplay));
    partial void OnLineTotalLocalChanged(decimal value) => OnPropertyChanged(nameof(LineTotalLocalDisplay));
    partial void OnParsedQuantityChanged(decimal value) => OnPropertyChanged(nameof(LineTotalHeader));
    partial void OnCanConfirmChanged(bool value) => ConfirmCommand.NotifyCanExecuteChanged();

    partial void OnPriceUsdTextChanged(string value)
    {
        if (_isSyncingPrices) return;

        _isSyncingPrices = true;
        try
        {
            _unitPriceUsdText = value ?? string.Empty;
            OnPropertyChanged(nameof(UnitPriceUsdText));

            var trimmed = value?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(trimmed))
            {
                LastEditedCurrency = null;
                PriceLocalText = string.Empty;
                _unitPriceBsText = string.Empty;
                OnPropertyChanged(nameof(UnitPriceBsText));
            }
            else
            {
                LastEditedCurrency = "USD";
                if (!IsSingleMode && TryParseAmount(trimmed, out var usd) && usd is > 0m && _exchangeRate > 0m)
                {
                    var derivedLocal = PricingHelper.ToBsSCeiling(usd.Value, _exchangeRate);
                    var formattedLocal = derivedLocal.ToString("0.00", CultureInfo.InvariantCulture);
                    PriceLocalText = formattedLocal;
                    _unitPriceBsText = formattedLocal;
                    OnPropertyChanged(nameof(UnitPriceBsText));
                }
                else
                {
                    PriceLocalText = string.Empty;
                    _unitPriceBsText = string.Empty;
                    OnPropertyChanged(nameof(UnitPriceBsText));
                }
            }
        }
        finally
        {
            _isSyncingPrices = false;
        }

        RecomputePreview();
    }

    partial void OnPriceLocalTextChanged(string value)
    {
        if (_isSyncingPrices) return;

        _isSyncingPrices = true;
        try
        {
            _unitPriceBsText = value ?? string.Empty;
            OnPropertyChanged(nameof(UnitPriceBsText));

            var trimmed = value?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(trimmed))
            {
                LastEditedCurrency = null;
                PriceUsdText = string.Empty;
                _unitPriceUsdText = string.Empty;
                OnPropertyChanged(nameof(UnitPriceUsdText));
            }
            else
            {
                LastEditedCurrency = "VES";
                if (TryParseAmount(trimmed, out var local) && local is > 0m && _exchangeRate > 0m)
                {
                    var derivedUsd = Math.Round(local.Value / _exchangeRate, 4, MidpointRounding.AwayFromZero);
                    var formattedUsd = FormatDerivedUsd(derivedUsd);
                    PriceUsdText = formattedUsd;
                    _unitPriceUsdText = formattedUsd;
                    OnPropertyChanged(nameof(UnitPriceUsdText));
                }
                else
                {
                    PriceUsdText = string.Empty;
                    _unitPriceUsdText = string.Empty;
                    OnPropertyChanged(nameof(UnitPriceUsdText));
                }
            }
        }
        finally
        {
            _isSyncingPrices = false;
        }

        RecomputePreview();
    }

    partial void OnUnitPriceUsdTextChanged(string value)
    {
        if (_isSyncingPrices) return;
        _isSyncingPrices = true;
        try
        {
            PriceUsdText = value ?? string.Empty;
        }
        finally
        {
            _isSyncingPrices = false;
        }
        RecomputePreview();
    }

    partial void OnUnitPriceBsTextChanged(string value)
    {
        if (_isSyncingPrices) return;
        _isSyncingPrices = true;
        try
        {
            PriceLocalText = value ?? string.Empty;
        }
        finally
        {
            _isSyncingPrices = false;
        }
        RecomputePreview();
    }

    partial void OnQuantityTextChanged(string value) => RecomputePreview();

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private void Confirm() => Accept();

    [RelayCommand]
    private void Accept()
    {
        ErrorMessage = string.Empty;
        Result = null;

        if (!TryValidateQuantity(QuantityText, IsFractional, out var qty, out var qtyError))
        {
            ErrorMessage = qtyError!;
            return;
        }

        if (!TryParseAmount(UnitPriceUsdText, out var usd) || (!IsSingleMode && !TryParseAmount(UnitPriceBsText, out var local)))
        {
            ErrorMessage = InvalidAmountMessage;
            return;
        }

        decimal? effectiveLocal = IsSingleMode ? null : ParseOrNull(UnitPriceBsText);

        if (usd is null && effectiveLocal is null)
        {
            ErrorMessage = MissingAmountMessage;
            return;
        }

        if ((usd.HasValue && usd.Value <= 0m) || (effectiveLocal.HasValue && effectiveLocal.Value <= 0m))
        {
            ErrorMessage = InvalidAmountMessage;
            return;
        }

        if (IsSingleMode)
        {
            var singleUsd = Math.Round(usd!.Value, 4, MidpointRounding.AwayFromZero);
            var singleLocal = _exchangeRate > 0m ? PricingHelper.ToBsSCeiling(singleUsd, _exchangeRate) : singleUsd;
            Result = new ManualPriceDialogResult(singleUsd, singleLocal, qty);
            return;
        }

        if (usd.HasValue && effectiveLocal.HasValue)
        {
            Result = new ManualPriceDialogResult(usd.Value, effectiveLocal.Value, qty);
            return;
        }

        if (_exchangeRate <= 0m)
        {
            ErrorMessage = MissingRateMessage;
            return;
        }

        if (usd.HasValue)
        {
            Result = new ManualPriceDialogResult(usd.Value, PricingHelper.ToBsSCeiling(usd.Value, _exchangeRate), qty);
            return;
        }

        var localValue = effectiveLocal!.Value;
        Result = new ManualPriceDialogResult(PricingHelper.ToUSD(localValue, _exchangeRate), localValue, qty);
    }

    [RelayCommand]
    private void Cancel() => Result = null;

    private void RecomputePreview()
    {
        ErrorMessage = string.Empty;

        if (!TryValidateQuantity(QuantityText, IsFractional, out var qty, out var qtyError))
        {
            ParsedQuantity = 1m;
            ErrorMessage = qtyError!;
            ResetComparison("Ingrese una cantidad válida");
            return;
        }

        ParsedQuantity = qty;

        bool usdOk = TryParseAmount(UnitPriceUsdText, out var usd);
        bool localOk = IsSingleMode || TryParseAmount(UnitPriceBsText, out _);
        decimal? local = IsSingleMode ? null : ParseOrNull(UnitPriceBsText);

        if (!usdOk || !localOk || (usd.HasValue && usd.Value <= 0m) || (local.HasValue && local.Value <= 0m))
        {
            ResetComparison("Ingrese un precio");
            return;
        }

        if (usd is null && local is null)
        {
            ResetComparison("Ingrese un precio");
            return;
        }

        decimal resolvedUsd;
        decimal resolvedLocal;

        if (IsSingleMode)
        {
            resolvedUsd = Math.Round(usd!.Value, 4, MidpointRounding.AwayFromZero);
            resolvedLocal = _exchangeRate > 0m ? PricingHelper.ToBsSCeiling(resolvedUsd, _exchangeRate) : resolvedUsd;
        }
        else if (usd.HasValue && local.HasValue)
        {
            resolvedUsd = usd.Value;
            resolvedLocal = local.Value;
        }
        else if (_exchangeRate <= 0m)
        {
            ResetComparison("Tasa requerida");
            return;
        }
        else if (usd.HasValue)
        {
            resolvedUsd = usd.Value;
            resolvedLocal = PricingHelper.ToBsSCeiling(usd.Value, _exchangeRate);
        }
        else
        {
            resolvedLocal = local!.Value;
            resolvedUsd = PricingHelper.ToUSD(resolvedLocal, _exchangeRate);
        }

        DesiredUnitPriceUsd = resolvedUsd;
        DesiredUnitPriceLocal = resolvedLocal;
        LineTotalUsd = Math.Round(resolvedUsd * qty, 4, MidpointRounding.AwayFromZero);
        LineTotalLocal = Math.Round(resolvedLocal * qty, 2, MidpointRounding.AwayFromZero);
        CanConfirm = true;

        if (BaseUnitPriceUsd <= 0m)
        {
            DeltaTone = ManualPriceDeltaTone.Neutral;
            DeltaText = "Sin cambio";
            return;
        }

        var deltaUsd = Math.Round(resolvedUsd - BaseUnitPriceUsd, 4, MidpointRounding.AwayFromZero);
        if (Math.Abs(deltaUsd) < 0.0001m)
        {
            DeltaTone = ManualPriceDeltaTone.Neutral;
            DeltaText = "Sin cambio";
            return;
        }

        var deltaPct = ((resolvedUsd - BaseUnitPriceUsd) / BaseUnitPriceUsd) * 100m;
        var sign = deltaUsd > 0m ? "+" : "-";
        var absPct = Math.Abs(deltaPct).ToString("N1", MoneyFormat.Culture);
        var absUsd = FormatAmount(Math.Abs(deltaUsd));
        DeltaTone = deltaUsd > 0m ? ManualPriceDeltaTone.Increase : ManualPriceDeltaTone.Discount;
        DeltaText = $"{sign}{absPct}% · {sign}{PrimaryCurrencySymbol} {absUsd}";
    }

    private void ResetComparison(string neutralText)
    {
        DesiredUnitPriceUsd = null;
        DesiredUnitPriceLocal = null;
        LineTotalUsd = 0m;
        LineTotalLocal = 0m;
        DeltaTone = ManualPriceDeltaTone.Neutral;
        DeltaText = neutralText;
        CanConfirm = false;
    }

    private static decimal? ParseOrNull(string? text)
        => TryParseAmount(text, out var parsed) ? parsed : null;

    private static bool TryValidateQuantity(string? text, bool isFractional, out decimal quantity, out string? error)
    {
        quantity = 0m;
        error = null;

        var normalized = text?.Trim().Replace(',', '.') ?? string.Empty;
        if (isFractional)
        {
            var separatorIndex = normalized.IndexOf('.');
            if (separatorIndex >= 0
                && normalized.Length - separatorIndex - 1 > MaxQuantityDecimalPlaces)
            {
                error = TooManyDecimalsMessage;
                return false;
            }
        }

        if (!TryParseAmount(text, out var parsed) || !parsed.HasValue || parsed.Value <= 0m)
        {
            error = InvalidQuantityMessage;
            return false;
        }

        if (!isFractional && parsed.Value != Math.Truncate(parsed.Value))
        {
            error = NonIntegerQuantityMessage;
            return false;
        }

        quantity = isFractional ? Math.Round(parsed.Value, MaxQuantityDecimalPlaces, MidpointRounding.AwayFromZero) : Math.Truncate(parsed.Value);
        return true;
    }

    private static string FormatDerivedUsd(decimal value)
    {
        var fixed4 = value.ToString("0.0000", CultureInfo.InvariantCulture);
        var trimmed = fixed4.TrimEnd('0');
        var dotIndex = trimmed.IndexOf('.');
        if (dotIndex < 0 || trimmed.Length - dotIndex - 1 < 2)
        {
            return value.ToString("0.00", CultureInfo.InvariantCulture);
        }
        return trimmed;
    }

    private static string FormatAmount(decimal value)
        => value.ToString("N2", MoneyFormat.Culture);

    private static string FormatQuantity(decimal qty)
        => qty == Math.Truncate(qty)
            ? qty.ToString("0", CultureInfo.InvariantCulture)
            : qty.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>
    /// Acepta vacio (omitido), separador decimal punto o coma y signo; devuelve null en field vacio.
    /// Un texto no numerico o con mas de un separador devuelve false.
    /// </summary>
    private static bool TryParseAmount(string? text, out decimal? amount)
    {
        amount = null;
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return true;
        }

        var normalized = trimmed.Replace(',', '.');
        if (normalized.Count(c => c == '.') > 1)
        {
            return false;
        }

        if (decimal.TryParse(normalized, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed))
        {
            amount = parsed;
            return true;
        }

        return false;
    }
}
