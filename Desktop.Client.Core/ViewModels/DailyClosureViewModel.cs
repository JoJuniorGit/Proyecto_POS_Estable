using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Desktop.Client.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Core.Helpers;
using Core.Logging;
using Desktop.Client.Helpers;

namespace Desktop.Client.ViewModels;

public partial class ClosureDetailRow : ObservableObject
{
    private readonly Action _onChanged;

    public ClosureDetailRow(
        int paymentMethodId,
        string paymentMethodName,
        decimal expectedAmountBsS,
        Action onChanged,
        string? currency = null,
        decimal? expectedAmountUsd = null,
        decimal exchangeRate = 0m,
        bool isPhysicalCash = true)
    {
        _paymentMethodId = paymentMethodId;
        _paymentMethodName = paymentMethodName;
        _expectedAmountBsS = expectedAmountBsS;
        _onChanged = onChanged;
        Currency = currency;
        ExpectedAmountUsd = expectedAmountUsd;
        ExchangeRate = exchangeRate;
        IsPhysicalCash = isPhysicalCash;
        DenominationCalculator = new DenominationCalculatorViewModel(currency, total => ActualAmountBsS = total);
    }

    private int _paymentMethodId;
    public int PaymentMethodId => _paymentMethodId;

    private string _paymentMethodName;
    public string PaymentMethodName => _paymentMethodName;

    /// <summary>Moneda persistida del método, para distinguir el arqueo USD.</summary>
    public string? Currency { get; }

    /// <summary>S3: true for physical cash methods; electronic methods are informational only.</summary>
    public bool IsPhysicalCash { get; }

    public bool IsElectronic => !IsPhysicalCash;

    /// <summary>S3: UI-only bill/coin counter that sums directly into this row's declared amount.</summary>
    public DenominationCalculatorViewModel DenominationCalculator { get; }

    public bool IsUsd => string.Equals(Currency, "USD", StringComparison.OrdinalIgnoreCase);

    /// <summary>S5: esperado nativo USD informado por el servidor para métodos USD.</summary>
    public decimal? ExpectedAmountUsd { get; }

    /// <summary>Tasa del preview (fallback LastCreatedClosure.ExchangeRate) para totales Bs.S.</summary>
    public decimal ExchangeRate { get; }

    /// <summary>
    /// S5: esperado en la moneda NATIVA de la fila. USD usa ExpectedAmountUsd (nunca el Bs.S
    /// equivalente); Bs.S conserva ExpectedAmountBsS.
    /// </summary>
    public decimal ExpectedAmountNative => IsUsd
        ? (ExpectedAmountUsd ?? (ExchangeRate > 0m ? PricingCalculator.ToUSD(ExpectedAmountBsS, ExchangeRate) : 0m))
        : ExpectedAmountBsS;

    public string RowCurrencySymbol => IsUsd ? "$" : CurrencyDisplay.LocalCurrencySymbol;

    public string ExpectedAmountDisplay => $"{RowCurrencySymbol} {CurrencyDisplay.Number(ExpectedAmountNative)}";

    private decimal _expectedAmountBsS;
    public decimal ExpectedAmountBsS
    {
        get => _expectedAmountBsS;
        set
        {
            if (SetProperty(ref _expectedAmountBsS, value))
            {
                OnPropertyChanged(nameof(ExpectedAmountNative));
                OnPropertyChanged(nameof(ExpectedAmountDisplay));
                NotifyDifferenceProperties();
                _onChanged?.Invoke();
            }
        }
    }

    private decimal _actualAmountBsS;
    /// <summary>
    /// S5: monto declarado en la moneda NATIVA de la fila (USD nativo para métodos USD; Bs.S
    /// para el resto). Es exactamente el valor que viaja al POST en ActualAmountBsS.
    /// </summary>
    public decimal ActualAmountBsS
    {
        get => _actualAmountBsS;
        set
        {
            decimal normalized = value < 0m ? 0m : value;
            if (SetProperty(ref _actualAmountBsS, normalized))
            {
                NotifyDifferenceProperties();
                _onChanged?.Invoke();
            }
        }
    }

    /// <summary>
    /// Single-rate closure valuation: expected USD is converted with the same preview rate as
    /// the declared side, never taken from historical Bs.S totals. Legacy USD rows without a
    /// native expected amount keep their persisted Bs.S value.
    /// </summary>
    public decimal ExpectedAmountBsSEquivalent => IsUsd && ExpectedAmountUsd.HasValue
        ? PricingCalculator.ToBsS(ExpectedAmountUsd.Value, ExchangeRate)
        : ExpectedAmountBsS;

    /// <summary>S5: declarado convertido a Bs.S con la tasa del preview para totales y diferencia.</summary>
    public decimal ActualAmountBsSEquivalent => IsUsd
        ? PricingCalculator.ToBsS(ActualAmountBsS, ExchangeRate)
        : ActualAmountBsS;

    /// <summary>Native USD variance is authoritative for USD rows; zero whenever both counts match.</summary>
    public decimal DifferenceUsd => IsUsd
        ? ActualAmountBsS - ExpectedAmountNative
        : 0m;

    public decimal DifferenceBsS => ActualAmountBsSEquivalent - ExpectedAmountBsSEquivalent;

    private decimal VarianceForStatus => IsUsd ? DifferenceUsd : DifferenceBsS;

    public bool IsEmptyDifference => ExpectedAmountBsSEquivalent == 0m
        && ExpectedAmountNative == 0m
        && ActualAmountBsS == 0m;

    public string DifferenceColor => IsEmptyDifference
        ? "#94A3B8"
        : VarianceForStatus < 0m
            ? "#DC2626"
            : VarianceForStatus > 0m
                ? "#B45309"
                : "#15803D";

    public string DifferenceStatusText => IsEmptyDifference
        ? "—"
        : VarianceForStatus < 0m
            ? "Faltante"
            : VarianceForStatus > 0m
                ? "Sobrante"
                : "✓ Cuadrado";

    public bool ShowDifferenceBadge => !IsEmptyDifference;

    public string DifferenceBadgeBackground => IsEmptyDifference
        ? "#F1F5F9"
        : VarianceForStatus < 0m
            ? "#FEE2E2"
            : VarianceForStatus > 0m
                ? "#FEF3C7"
                : "#DCFCE7";

    public string DifferenceBadgeForeground => IsEmptyDifference
        ? "#64748B"
        : VarianceForStatus < 0m
            ? "#DC2626"
            : VarianceForStatus > 0m
                ? "#B45309"
                : "#15803D";

    private void NotifyDifferenceProperties()
    {
        OnPropertyChanged(nameof(ExpectedAmountBsSEquivalent));
        OnPropertyChanged(nameof(ActualAmountBsSEquivalent));
        OnPropertyChanged(nameof(DifferenceUsd));
        OnPropertyChanged(nameof(DifferenceBsS));
        OnPropertyChanged(nameof(IsEmptyDifference));
        OnPropertyChanged(nameof(DifferenceColor));
        OnPropertyChanged(nameof(DifferenceDisplay));
        OnPropertyChanged(nameof(DifferenceStatusText));
        OnPropertyChanged(nameof(ShowDifferenceBadge));
        OnPropertyChanged(nameof(DifferenceBadgeBackground));
        OnPropertyChanged(nameof(DifferenceBadgeForeground));
    }

    // 8.143: la diferencia mostrada honra el ajuste activo (Venezolano/Internacional) y se
    // re-formatea al vuelo cuando el formato cambia.
    public string DifferenceDisplay => DifferenceBsS switch
    {
        > 0 => $"+{CurrencyDisplay.Number(DifferenceBsS)}",
        < 0 => $"{CurrencyDisplay.Number(DifferenceBsS)}",
        _ => CurrencyDisplay.Number(0m)
    };

    // 8.143: re-notifica la diferencia formateada al cambiar el ajuste de moneda en caliente.
    public void NotifyCurrencyFormatChanged()
    {
        OnPropertyChanged(nameof(RowCurrencySymbol));
        OnPropertyChanged(nameof(ExpectedAmountDisplay));
        OnPropertyChanged(nameof(DifferenceDisplay));
    }
}

/// <summary>Wave 2 Money Refund: one electronic-refund audit row (es-VE, tabular amounts).</summary>
public sealed class ElectronicRefundRowViewModel
{
    public ElectronicRefundRowViewModel(ElectronicRefundClientDto source)
    {
        ArgumentNullException.ThrowIfNull(source);
        ReturnNumber = string.IsNullOrWhiteSpace(source.ReturnNumber) ? "—" : source.ReturnNumber;
        InvoiceDisplay = source.InvoiceNumber.HasValue ? $"Factura N° {source.InvoiceNumber.Value:D6}" : "—";
        DateDisplay = source.CreatedAtUtc.HasValue
            ? source.CreatedAtUtc.Value.ToLocalTime().ToString("dd/MM/yyyy HH:mm", MoneyFormat.Culture)
            : "—";
        PaymentMethodName = string.IsNullOrWhiteSpace(source.PaymentMethodName) ? "—" : source.PaymentMethodName;
        ReferenceDisplay = string.IsNullOrWhiteSpace(source.ReferenceNumber) ? "—" : source.ReferenceNumber;
        AmountDisplay = FormatAmount(source);
        CashierName = string.IsNullOrWhiteSpace(source.CashierName) ? "—" : source.CashierName;
        AuthorizerDisplay = string.IsNullOrWhiteSpace(source.AuthorizedByUserName) ? "—" : source.AuthorizedByUserName;
    }

    public string ReturnNumber { get; }
    public string InvoiceDisplay { get; }
    public string DateDisplay { get; }
    public string PaymentMethodName { get; }
    public string ReferenceDisplay { get; }
    public string AmountDisplay { get; }
    public string CashierName { get; }
    public string AuthorizerDisplay { get; }

    private static string FormatAmount(ElectronicRefundClientDto source)
    {
        if (source.Amount != 0m)
        {
            string symbol = string.Equals(source.CurrencyCode, "USD", StringComparison.OrdinalIgnoreCase)
                ? "$"
                : string.IsNullOrWhiteSpace(source.CurrencyCode) ? "Bs.S" : source.CurrencyCode;
            return $"{symbol} {source.Amount.ToString("N2", MoneyFormat.Culture)}";
        }
        if (source.AmountBsS.HasValue)
        {
            return $"Bs.S {source.AmountBsS.Value.ToString("N2", MoneyFormat.Culture)}";
        }
        if (source.AmountUsd.HasValue)
        {
            return $"$ {source.AmountUsd.Value.ToString("N2", MoneyFormat.Culture)}";
        }
        return "—";
    }
}

/// <summary>Model A (S4): one attributed (or unattributed) row of the Admin-only breakdown.</summary>
public sealed class CashierBreakdownRowViewModel
{
    public CashierBreakdownRowViewModel(DailyClosureCashierBreakdownUserClientDto source)
    {
        ArgumentNullException.ThrowIfNull(source);
        UserId = source.UserId;
        CashierName = string.IsNullOrWhiteSpace(source.CashierName) ? "Sin atribuir" : source.CashierName;
        CashierCedula = string.IsNullOrWhiteSpace(source.CashierCedula) ? "—" : source.CashierCedula;
        SalesCount = source.SalesCount;
        GrossSalesLocal = source.GrossSalesLocal;
        GrossSalesUsd = source.GrossSalesUsd;
        CollectionsLocal = source.CollectionsLocal;
        CollectionsUsd = source.CollectionsUsd;
        ReturnsCount = source.ReturnsCount;
        ReturnsLocal = source.ReturnsLocal;
        ReturnsUsd = source.ReturnsUsd;
        PettyCashLocal = source.PettyCashLocal;
        PettyCashUsd = source.PettyCashUsd;
        NetExpectedLocal = source.NetExpectedLocal;
        NetExpectedUsd = source.NetExpectedUsd;
        GrossInvoiceSalesLocal = source.GrossInvoiceSalesLocal;
        GrossInvoiceSalesUsd = source.GrossInvoiceSalesUsd;
        RoundingGainLocal = source.RoundingGainLocal;
        RoundingGainUsd = source.RoundingGainUsd;
        RoundingShortfallLocal = source.RoundingShortfallLocal;
        RoundingShortfallUsd = source.RoundingShortfallUsd;
        NetRoundingAdjustmentLocal = source.NetRoundingAdjustmentLocal;
        NetRoundingAdjustmentUsd = source.NetRoundingAdjustmentUsd;
        MethodBreakdown = source.MethodBreakdown ?? new System.Collections.Generic.List<CashierBreakdownMethodClientDto>();
    }

    public int? UserId { get; }
    public string CashierName { get; }
    public string CashierCedula { get; }
    public int SalesCount { get; }
    public decimal GrossSalesLocal { get; }
    public decimal GrossSalesUsd { get; }
    public decimal CollectionsLocal { get; }
    public decimal CollectionsUsd { get; }
    public int ReturnsCount { get; }
    public decimal ReturnsLocal { get; }
    public decimal ReturnsUsd { get; }
    public decimal PettyCashLocal { get; }
    public decimal PettyCashUsd { get; }
    public decimal NetExpectedLocal { get; }
    public decimal NetExpectedUsd { get; }
    public decimal GrossInvoiceSalesLocal { get; }
    public decimal GrossInvoiceSalesUsd { get; }
    public decimal RoundingGainLocal { get; }
    public decimal RoundingGainUsd { get; }
    public decimal RoundingShortfallLocal { get; }
    public decimal RoundingShortfallUsd { get; }
    public decimal NetRoundingAdjustmentLocal { get; }
    public decimal NetRoundingAdjustmentUsd { get; }
    public System.Collections.Generic.List<CashierBreakdownMethodClientDto> MethodBreakdown { get; }

    public bool HasAnyActivity => SalesCount != 0 || ReturnsCount != 0
        || GrossSalesLocal != 0m || GrossSalesUsd != 0m
        || CollectionsLocal != 0m || CollectionsUsd != 0m
        || ReturnsLocal != 0m || ReturnsUsd != 0m
        || PettyCashLocal != 0m || PettyCashUsd != 0m
        || NetExpectedLocal != 0m || NetExpectedUsd != 0m
        || GrossInvoiceSalesLocal != 0m || GrossInvoiceSalesUsd != 0m
        || NetRoundingAdjustmentLocal != 0m || NetRoundingAdjustmentUsd != 0m;

    public string GrossSalesLocalDisplay => CurrencyDisplay.FormatSecondary(GrossSalesLocal);
    public string GrossSalesUsdDisplay => CurrencyDisplay.FormatPrimary(GrossSalesUsd);
    public string CollectionsLocalDisplay => CurrencyDisplay.FormatSecondary(CollectionsLocal);
    public string CollectionsUsdDisplay => CurrencyDisplay.FormatPrimary(CollectionsUsd);
    public string ReturnsLocalDisplay => CurrencyDisplay.FormatSecondary(ReturnsLocal);
    public string ReturnsUsdDisplay => CurrencyDisplay.FormatPrimary(ReturnsUsd);
    public string PettyCashLocalDisplay => CurrencyDisplay.FormatSecondary(PettyCashLocal);
    public string PettyCashUsdDisplay => CurrencyDisplay.FormatPrimary(PettyCashUsd);
    public string NetExpectedLocalDisplay => CurrencyDisplay.FormatSecondary(NetExpectedLocal);
    public string NetExpectedUsdDisplay => CurrencyDisplay.FormatPrimary(NetExpectedUsd);
    public string FacturadoLocalDisplay => CurrencyDisplay.FormatSecondary(GrossInvoiceSalesLocal);
    public string FacturadoUsdDisplay => CurrencyDisplay.FormatPrimary(GrossInvoiceSalesUsd);
    public string AjustesRedondeoLocalDisplay => FormatSignedSecondary(NetRoundingAdjustmentLocal);
    public string AjustesRedondeoUsdDisplay => FormatSignedPrimary(NetRoundingAdjustmentUsd);
    public string AjustesRedondeoDetailDisplay =>
        $"Ganancia +{CurrencyDisplay.FormatSecondary(RoundingGainLocal)} / Faltante -{CurrencyDisplay.FormatSecondary(RoundingShortfallLocal)}";
    public string CobradoLocalDisplay => CurrencyDisplay.FormatSecondary(GrossInvoiceSalesLocal + NetRoundingAdjustmentLocal);
    public string CobradoUsdDisplay => CurrencyDisplay.FormatPrimary(GrossInvoiceSalesUsd + NetRoundingAdjustmentUsd);
    public string SalesSummaryDisplay => $"{SalesCount} venta(s)";
    public string ReturnsSummaryDisplay => $"{ReturnsCount} devolución(es)";

    private static string FormatSignedSecondary(decimal value)
    {
        if (value == 0m) return CurrencyDisplay.FormatSecondary(0m);
        string amount = CurrencyDisplay.FormatSecondary(Math.Abs(value));
        return value < 0m ? $"-{amount}" : $"+{amount}";
    }

    private static string FormatSignedPrimary(decimal value)
    {
        if (value == 0m) return CurrencyDisplay.FormatPrimary(0m);
        string amount = CurrencyDisplay.FormatPrimary(Math.Abs(value));
        return value < 0m ? $"-{amount}" : $"+{amount}";
    }
}

public partial class DailyClosureViewModel : ObservableObject, IDisposable, ISessionResettable
{
    private readonly IDailyClosureClientService _closureService;
    private readonly IDialogService _dialogService;
    private readonly IFilePickerDialog _filePicker;
    private readonly Desktop.Client.Helpers.IdempotentAttemptKey _closureAttemptKey = new();
    private DateTime? _frozenClosureDate;
    private string? _closureAttemptSignature;
    private bool _disposed;
    public UserSession? UserSession { get; }

    public bool CanToggleBlindClosing => UserSession?.IsAdmin == true;

    /// <summary>
    /// S1/S3: Cashier blind closure mode (blind metadata + physical declarations only).
    /// Legacy null session, Admin and Manager keep the existing closure path.
    /// </summary>
    public bool IsCashierBlindClosure => UserSession?.IsCashier == true;

    public bool IsNonCashierClosure => !IsCashierBlindClosure;

    /// <summary>S3/S6: next-opening fund overrides are hidden/ignored for blind Cashier only.</summary>
    public bool ShowNextOpeningFunds => !IsCashierBlindClosure;

    public bool ShowLegacyBlindSubtitle => IsBlindClosing && !IsCashierBlindClosure;

    public bool ShowStandardMethodsSubtitle => !IsBlindClosing && !IsCashierBlindClosure;

    /// <summary>
    /// Residual 8.187-8.188: el arqueo USD esperado/diferencia solo se muestra a supervisores,
    /// igual que el esperado Bs.S (blind closing 8.153). El cajero conserva el conteo ciego.
    /// </summary>
    public bool CanViewExpectedUsd => UserSession?.IsAdmin == true || UserSession?.IsManager == true;

    /// <summary>Model A (S4): the per-user breakdown is strictly Admin-only.</summary>
    public bool CanViewCashierBreakdown => UserSession?.IsAdmin == true;

    // Model A (S3): sin UserSession inyectado (dobles headless) se conserva el legacy;
    // con sesión real solo Admin o el permiso por usuario habilitan el cierre general.
    // Una sesión sin usuario autenticado falla cerrada.
    private bool HasDailyClosurePermission => UserSession == null
        || (UserSession.CurrentUser != null && UserSession.CanCloseDailySales);

    /// <summary>Model A (S3): drives the Spanish permission notice on the Daily Closure view.</summary>
    public bool IsDailyClosurePermissionDenied => !HasDailyClosurePermission;

    /// <summary>Model A (S2): fondo inicial del siguiente turno (vacío = legacy).</summary>
    private string _nextOpeningFundLocalText = string.Empty;
    public string NextOpeningFundLocalText
    {
        get => _nextOpeningFundLocalText;
        set => SetProperty(ref _nextOpeningFundLocalText, value);
    }

    private string _nextOpeningFundUsdText = string.Empty;
    public string NextOpeningFundUsdText
    {
        get => _nextOpeningFundUsdText;
        set => SetProperty(ref _nextOpeningFundUsdText, value);
    }

    public bool TryGetNextOpeningFunds(out decimal? nextOpeningFundLocal, out decimal? nextOpeningFundUsd, out string? error)
    {
        nextOpeningFundLocal = null;
        nextOpeningFundUsd = null;
        error = null;

        if (!string.IsNullOrWhiteSpace(NextOpeningFundLocalText))
        {
            if (!DesktopMoneyParser.TryParse(NextOpeningFundLocalText, out decimal parsedLocal) || parsedLocal < 0m)
            {
                error = "Ingrese un fondo inicial siguiente turno válido en moneda local (mayor o igual a cero) o déjelo vacío.";
                return false;
            }

            nextOpeningFundLocal = parsedLocal;
        }

        if (!string.IsNullOrWhiteSpace(NextOpeningFundUsdText))
        {
            if (!DesktopMoneyParser.TryParse(NextOpeningFundUsdText, out decimal parsedUsd) || parsedUsd < 0m)
            {
                error = "Ingrese un fondo inicial siguiente turno válido en USD (mayor o igual a cero) o déjelo vacío.";
                return false;
            }

            nextOpeningFundUsd = parsedUsd;
        }

        return true;
    }

    public ObservableCollection<CashierBreakdownRowViewModel> CashierBreakdownRows { get; } = new();

    private CashierBreakdownRowViewModel? _unattributedBreakdownRow;
    public CashierBreakdownRowViewModel? UnattributedBreakdownRow
    {
        get => _unattributedBreakdownRow;
        private set
        {
            if (SetProperty(ref _unattributedBreakdownRow, value))
            {
                OnPropertyChanged(nameof(HasUnattributedBreakdown));
            }
        }
    }

    public bool HasUnattributedBreakdown => UnattributedBreakdownRow?.HasAnyActivity == true;

    private DailyClosureCashierBreakdownClientDto? _cashierBreakdown;
    public DailyClosureCashierBreakdownClientDto? CashierBreakdown
    {
        get => _cashierBreakdown;
        private set
        {
            if (SetProperty(ref _cashierBreakdown, value))
            {
                OnPropertyChanged(nameof(HasCashierBreakdown));
                OnPropertyChanged(nameof(HasCashierBreakdownObservation));
                OnPropertyChanged(nameof(StoreGrandTotalLocalDisplay));
                OnPropertyChanged(nameof(StoreGrandTotalUsdDisplay));
                OnPropertyChanged(nameof(HasCashierBreakdownRoundingSummary));
                OnPropertyChanged(nameof(BreakdownFacturadoLocalDisplay));
                OnPropertyChanged(nameof(BreakdownFacturadoUsdDisplay));
                OnPropertyChanged(nameof(BreakdownAjustesRedondeoLocalDisplay));
                OnPropertyChanged(nameof(BreakdownAjustesRedondeoUsdDisplay));
                OnPropertyChanged(nameof(BreakdownCobradoLocalDisplay));
                OnPropertyChanged(nameof(BreakdownCobradoUsdDisplay));
            }
        }
    }

    public bool HasCashierBreakdown => CashierBreakdown != null;

    public bool HasCashierBreakdownObservation => !string.IsNullOrWhiteSpace(CashierBreakdown?.Observation);

    public string StoreGrandTotalLocalDisplay => CashierBreakdown?.StoreGrandTotal is { } total
        ? CurrencyDisplay.FormatSecondary(total.NetExpectedLocal)
        : "—";

    public string StoreGrandTotalUsdDisplay => CashierBreakdown?.StoreGrandTotal is { } total
        ? CurrencyDisplay.FormatPrimary(total.NetExpectedUsd)
        : "—";

    public bool HasCashierBreakdownRoundingSummary => HasCashierBreakdown
        && CashierBreakdown?.StoreGrandTotal is not null;

    public string BreakdownFacturadoLocalDisplay => CashierBreakdown?.StoreGrandTotal is { } total
        ? CurrencyDisplay.FormatSecondary(total.GrossInvoiceSalesLocal)
        : "—";

    public string BreakdownFacturadoUsdDisplay => CashierBreakdown?.StoreGrandTotal is { } total
        ? CurrencyDisplay.FormatPrimary(total.GrossInvoiceSalesUsd)
        : "—";

    public string BreakdownAjustesRedondeoLocalDisplay => CashierBreakdown?.StoreGrandTotal is { } total
        ? FormatSignedSecondary(total.NetRoundingAdjustmentLocal)
        : "—";

    public string BreakdownAjustesRedondeoUsdDisplay => CashierBreakdown?.StoreGrandTotal is { } total
        ? FormatSignedPrimary(total.NetRoundingAdjustmentUsd)
        : "—";

    public string BreakdownCobradoLocalDisplay => CashierBreakdown?.StoreGrandTotal is { } total
        ? CurrencyDisplay.FormatSecondary(total.GrossInvoiceSalesLocal + total.NetRoundingAdjustmentLocal)
        : "—";

    public string BreakdownCobradoUsdDisplay => CashierBreakdown?.StoreGrandTotal is { } total
        ? CurrencyDisplay.FormatPrimary(total.GrossInvoiceSalesUsd + total.NetRoundingAdjustmentUsd)
        : "—";

    private static string FormatSignedSecondary(decimal value)
    {
        if (value == 0m) return CurrencyDisplay.FormatSecondary(0m);
        string amount = CurrencyDisplay.FormatSecondary(Math.Abs(value));
        return value < 0m ? $"-{amount}" : $"+{amount}";
    }

    private static string FormatSignedPrimary(decimal value)
    {
        if (value == 0m) return CurrencyDisplay.FormatPrimary(0m);
        string amount = CurrencyDisplay.FormatPrimary(Math.Abs(value));
        return value < 0m ? $"-{amount}" : $"+{amount}";
    }

    private static int ResolveClosureId(DailyClosureDto? closure)
        => closure is null
            ? 0
            : closure.Id > 0
                ? closure.Id
                : closure.ClosureId;

    [RelayCommand]
    public async Task LoadCashierBreakdownAsync()
    {
        CashierBreakdownRows.Clear();
        UnattributedBreakdownRow = null;
        CashierBreakdown = null;

        if (!CanViewCashierBreakdown) return;

        try
        {
            int closureId = ResolveClosureId(LastCreatedClosure);
            var dto = closureId > 0
                ? await _closureService.GetCashierBreakdownAsync(closureId)
                : await _closureService.GetCashierBreakdownByDateAsync(LocalClosureNow().Date);
            if (dto == null) return;

            CashierBreakdown = dto;
            if (dto.Users != null)
            {
                foreach (var user in dto.Users)
                {
                    if (user != null)
                    {
                        CashierBreakdownRows.Add(new CashierBreakdownRowViewModel(user));
                    }
                }
            }

            UnattributedBreakdownRow = dto.Unattributed == null
                ? null
                : new CashierBreakdownRowViewModel(dto.Unattributed);
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Desglose por usuario", $"No se pudo cargar el desglose por usuario: {ex.Message}");
        }
    }

    /// <summary>
    /// El metodo USD solo participa del cierre cuando tuvo cobros en la jornada.
    /// </summary>
    public bool HasUsdActivity => DetailRows.Any(row => row.IsUsd
        && (IsCashierBlindClosure
            || row.ExpectedAmountBsS != 0m
            || (row.ExpectedAmountUsd ?? 0m) != 0m));

    /// <summary>S3: the standalone duplicate USD count input was removed for every role.</summary>
    public bool ShowUsdCount => false;

    /// <summary>S3: declaration inputs are rendered only for physical cash rows.</summary>
    public IEnumerable<ClosureDetailRow> PhysicalCashRows => DetailRows.Where(row => row.IsPhysicalCash);

    public IEnumerable<ClosureDetailRow> ElectronicMethodRows => DetailRows.Where(row => row.IsElectronic);

    public bool HasPhysicalCashRows => DetailRows.Any(row => row.IsPhysicalCash);

    public bool HasElectronicMethodRows => DetailRows.Any(row => row.IsElectronic);

    public bool HasPhysicalUsdRow => DetailRows.Any(row => row.IsPhysicalCash && row.IsUsd);

    /// <summary>S3: single derived physical USD total = sum of physical USD rows' declared amounts.</summary>
    public decimal DerivedPhysicalUsdTotal => DetailRows
        .Where(row => row.IsPhysicalCash && row.IsUsd)
        .Sum(row => row.ActualAmountBsS);

    public string DerivedPhysicalUsdTotalDisplay => $"$ {CurrencyDisplay.Number(DerivedPhysicalUsdTotal)}";

    private int PhysicalUsdRowCount => DetailRows.Count(row => row.IsPhysicalCash && row.IsUsd);

    /// <summary>
    /// S3: Cashier keeps its derived read-only panel; Admin/Manager only show it when more than
    /// one physical USD method exists so the standard single-row case has no redundant row.
    /// </summary>
    public bool ShowDerivedPhysicalUsdTotal => HasPhysicalUsdRow
        && (IsCashierBlindClosure || PhysicalUsdRowCount > 1);

    private bool _isRecountRequired;
    public bool IsRecountRequired
    {
        get => _isRecountRequired;
        set
        {
            if (SetProperty(ref _isRecountRequired, value))
            {
                OnPropertyChanged(nameof(RequiresDiscrepancyNote));
            }
        }
    }

    /// <summary>S5: alias used by the discrepancy observation notice and tests.</summary>
    public bool RequiresDiscrepancyNote => IsRecountRequired;

    private string? _blindRecountMessage;
    public string? BlindRecountMessage
    {
        get => _blindRecountMessage;
        set => SetProperty(ref _blindRecountMessage, value);
    }

    private void ResetRecountState()
    {
        IsRecountRequired = false;
        BlindRecountMessage = null;
    }

    public DailyClosureViewModel(IDailyClosureClientService closureService, IDialogService dialogService, UserSession? userSession = null, IFilePickerDialog? filePicker = null)
    {
        _closureService = closureService;
        _dialogService = dialogService;
        _filePicker = filePicker ?? new NoopFilePicker();
        UserSession = userSession;
        RegisterOperationalLocksMessaging();

        // Forced true for cashiers, default false for admins
        _isBlindClosing = UserSession?.IsCashier == true;

        DetailRows.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(PhysicalCashRows));
            OnPropertyChanged(nameof(ElectronicMethodRows));
            OnPropertyChanged(nameof(HasPhysicalCashRows));
            OnPropertyChanged(nameof(HasElectronicMethodRows));
            OnPropertyChanged(nameof(HasPhysicalUsdRow));
            OnPropertyChanged(nameof(ShowDerivedPhysicalUsdTotal));
            OnPropertyChanged(nameof(DerivedPhysicalUsdTotal));
            OnPropertyChanged(nameof(DerivedPhysicalUsdTotalDisplay));
            OnPropertyChanged(nameof(PaymentMethodCount));
            OnPropertyChanged(nameof(DeclaredMethodCount));
            OnPropertyChanged(nameof(DeclaredMethodsProgress));
            OnPropertyChanged(nameof(DeclaredMethodsSummary));
            OnPropertyChanged(nameof(CanEqualize));
            OnPropertyChanged(nameof(IsEmptyStateVisible));
            OnPropertyChanged(nameof(CanConfirmClosure));
            ConfirmClosureCommand.NotifyCanExecuteChanged();
            NotifyExportStateChanged();
        };

        ElectronicRefunds.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasElectronicRefunds));
        RefundMethodGroups.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasElectronicRefunds));
        RefundItems.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasElectronicRefunds));

        // 8.143: refresco en vivo del formato de moneda para el cierre diario abierto.
        WeakReferenceMessenger.Default.Register<Desktop.Client.Messages.CurrencyFormatChangedMessage>(this, (r, m) =>
        {
            var vm = (DailyClosureViewModel)r;
            vm.OnPropertyChanged(nameof(DifferenceStatusLabel));
            vm.OnPropertyChanged(nameof(DifferenceStatusColor));
            vm.OnPropertyChanged(nameof(FooterStatusText));
            foreach (var row in vm.DetailRows)
            {
                row.NotifyCurrencyFormatChanged();
            }
        });
    }

    public void ResetForLogout()
    {
        ResetClosureAttempt();
        ResetRecountState();
        DetailRows.Clear();
        SetElectronicRefunds(null);
        RefundMethodGroups.Clear();
        RefundItems.Clear();
        CashierBreakdownRows.Clear();
        UnattributedBreakdownRow = null;
        CashierBreakdown = null;
        LastCreatedClosure = null;
        NextOpeningFundLocalText = string.Empty;
        NextOpeningFundUsdText = string.Empty;
        Observation = null;
        IsSaved = false;
        IsLoading = false;
        HasConflictRecoveryFailure = false;
        TotalExpectedBsS = 0m;
        TotalActualBsS = 0m;
        TotalDifferenceBsS = 0m;
        ClearOperationalLocksState();
        RecalculateTotals();
        RefreshSessionPermissions();
    }

    public void RefreshSessionPermissions()
    {
        SetBlindClosingForRole(UserSession?.IsCashier == true);

        OnPropertyChanged(nameof(IsDailyClosurePermissionDenied));
        OnPropertyChanged(nameof(IsCashierBlindClosure));
        OnPropertyChanged(nameof(IsNonCashierClosure));
        OnPropertyChanged(nameof(ShowNextOpeningFunds));
        OnPropertyChanged(nameof(ShowLegacyBlindSubtitle));
        OnPropertyChanged(nameof(ShowStandardMethodsSubtitle));
        OnPropertyChanged(nameof(CanToggleBlindClosing));
        OnPropertyChanged(nameof(CanViewExpectedUsd));
        OnPropertyChanged(nameof(CanViewCashierBreakdown));
        OnPropertyChanged(nameof(CanViewUsdExpected));
        OnPropertyChanged(nameof(ShowUsdReconciliation));
        OnPropertyChanged(nameof(ShowUsdCount));
        OnPropertyChanged(nameof(ShowDerivedPhysicalUsdTotal));
        OnPropertyChanged(nameof(DerivedPhysicalUsdTotal));
        OnPropertyChanged(nameof(DerivedPhysicalUsdTotalDisplay));
        OnPropertyChanged(nameof(HasPhysicalUsdRow));
        OnPropertyChanged(nameof(PhysicalCashRows));
        OnPropertyChanged(nameof(ElectronicMethodRows));
        OnPropertyChanged(nameof(HasPhysicalCashRows));
        OnPropertyChanged(nameof(HasElectronicMethodRows));
        OnPropertyChanged(nameof(DeclaredMethodCount));
        OnPropertyChanged(nameof(PaymentMethodCount));
        OnPropertyChanged(nameof(DeclaredMethodsProgress));
        OnPropertyChanged(nameof(DeclaredMethodsSummary));
        OnPropertyChanged(nameof(ExpectedClosingBalanceUsdDisplay));
        OnPropertyChanged(nameof(DifferenceUsdDisplay));
        OnPropertyChanged(nameof(CanConfirmClosure));
        ConfirmClosureCommand.NotifyCanExecuteChanged();
        NotifyOperationalLockPermissionsChanged();

        if (!CanViewCashierBreakdown)
        {
            CashierBreakdownRows.Clear();
            UnattributedBreakdownRow = null;
            CashierBreakdown = null;
        }

        if (!HasDailyClosurePermission)
        {
            ClearForDeniedPermission();
        }
    }

    private void SetBlindClosingForRole(bool value)
    {
        if (_isBlindClosing == value)
        {
            return;
        }

        _isBlindClosing = value;
        OnPropertyChanged(nameof(IsBlindClosing));
        OnPropertyChanged(nameof(DifferenceStatusLabel));
        OnPropertyChanged(nameof(DifferenceStatusColor));
        OnPropertyChanged(nameof(DifferenceBadgeLabel));
        OnPropertyChanged(nameof(DifferenceBadgeBackground));
        OnPropertyChanged(nameof(DifferenceBadgeForeground));
        OnPropertyChanged(nameof(DifferenceCardBackground));
        OnPropertyChanged(nameof(DifferenceCardBorder));
        OnPropertyChanged(nameof(FooterStatusText));
        OnPropertyChanged(nameof(FooterStatusColor));
        OnPropertyChanged(nameof(CanViewUsdExpected));
        OnPropertyChanged(nameof(ShowUsdReconciliation));
        OnPropertyChanged(nameof(ExpectedClosingBalanceUsdDisplay));
        OnPropertyChanged(nameof(DifferenceUsdDisplay));
        OnPropertyChanged(nameof(ShowLegacyBlindSubtitle));
        OnPropertyChanged(nameof(ShowStandardMethodsSubtitle));
        OnPropertyChanged(nameof(HasUsdActivity));
        OnPropertyChanged(nameof(ShowUsdCount));
        OnPropertyChanged(nameof(CanEqualize));
        OnPropertyChanged(nameof(CanConfirmClosure));
        ConfirmClosureCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        WeakReferenceMessenger.Default.UnregisterAll(this);
    }

    // 8.6-M7: instante único de cierre en la zona legal (Venezuela). La API recibe UTC y el
    // comprobante/fecha se muestran en hora local legal para no mezclar ahora-UTC con DateTime.Now
    // del equipo (que podría estar en otra zona y desalinear fecha del arqueo).
    private DateTime LocalClosureNow() => ToLocalClosureTime(DateTime.UtcNow);

    private static DateTime ToLocalClosureTime(DateTime utcDate)
    {
        var normalizedUtc = utcDate.Kind == DateTimeKind.Local
            ? utcDate.ToUniversalTime()
            : DateTime.SpecifyKind(utcDate, DateTimeKind.Utc);
        try
        {
            var tz = Core.Helpers.TimeZoneHelper.GetTimeZone(null);
            return TimeZoneInfo.ConvertTimeFromUtc(normalizedUtc, tz);
        }
        catch
        {
            return normalizedUtc.ToLocalTime();
        }
    }

    public ObservableCollection<ClosureDetailRow> DetailRows { get; } = new();

    /// <summary>
    /// S5 (3.2b/3.2c): dedicated refunds display; the card stays visible when any separated
    /// refund data exists, including legacy electronicRefunds-only payloads.
    /// </summary>
    public bool HasElectronicRefunds => HasAnyRefundData;

    /// <summary>Legacy entry point: builds both the audit rows and the separated refunds view.</summary>
    public void SetElectronicRefunds(IEnumerable<ElectronicRefundClientDto>? records)
        => ApplyRefundSnapshot(records, null, null, null, preserveExistingWhenEmpty: false);

    private bool _isBlindClosing;
    public bool IsBlindClosing
    {
        get => _isBlindClosing;
        set
        {
            if (!CanToggleBlindClosing && !value)
            {
                // Prevent Cashiers from disabling blind closing
                return;
            }
            if (SetProperty(ref _isBlindClosing, value))
            {
                OnPropertyChanged(nameof(DifferenceStatusLabel));
                OnPropertyChanged(nameof(DifferenceStatusColor));
                OnPropertyChanged(nameof(DifferenceBadgeLabel));
                OnPropertyChanged(nameof(DifferenceBadgeBackground));
                OnPropertyChanged(nameof(DifferenceBadgeForeground));
                OnPropertyChanged(nameof(DifferenceCardBackground));
                OnPropertyChanged(nameof(DifferenceCardBorder));
                OnPropertyChanged(nameof(FooterStatusText));
                OnPropertyChanged(nameof(FooterStatusColor));
                OnPropertyChanged(nameof(CanViewUsdExpected));
                OnPropertyChanged(nameof(ShowUsdReconciliation));
                OnPropertyChanged(nameof(ExpectedClosingBalanceUsdDisplay));
                OnPropertyChanged(nameof(DifferenceUsdDisplay));
                OnPropertyChanged(nameof(ShowLegacyBlindSubtitle));
                OnPropertyChanged(nameof(ShowStandardMethodsSubtitle));
                OnPropertyChanged(nameof(HasUsdActivity));
                OnPropertyChanged(nameof(ShowUsdCount));
                OnPropertyChanged(nameof(CanEqualize));
            }
        }
    }

    private string? _observation;
    public string? Observation
    {
        get => _observation;
        set
        {
            if (SetProperty(ref _observation, value))
            {
                OnPropertyChanged(nameof(ObservationCounterText));
            }
        }
    }

    public string ObservationCounterText => $"{Observation?.Length ?? 0} / 500";

    /// <summary>
    /// Resultado del ultimo cierre creado. Es la unica fuente del esperado/diferencia USD: el
    /// servidor los calcula por bucket de la sesion y los oculta a roles no supervisores.
    /// </summary>
    private DailyClosureDto? _lastCreatedClosure;
    public DailyClosureDto? LastCreatedClosure
    {
        get => _lastCreatedClosure;
        private set
        {
            if (SetProperty(ref _lastCreatedClosure, value))
            {
                ApplyRefundSnapshot(
                    value?.ElectronicRefunds,
                    value?.RefundsSummary,
                    value?.RefundsByMethod,
                    value?.RefundItems,
                    preserveExistingWhenEmpty: true);
                ApplyClosureResultSnapshot(value);
                if (!string.IsNullOrWhiteSpace(value?.Observation))
                {
                    Observation = value!.Observation;
                }
                OnPropertyChanged(nameof(HasUsdClosureResult));
                OnPropertyChanged(nameof(ShowUsdReconciliation));
                OnPropertyChanged(nameof(ExpectedClosingBalanceUsdDisplay));
                OnPropertyChanged(nameof(DifferenceUsdDisplay));
                NotifyExportStateChanged();
            }
        }
    }

    public bool HasUsdClosureResult => LastCreatedClosure?.ActualClosingBalanceUsd.HasValue == true;

    /// <summary>Esperado/diferencia se muestran solo cuando el rol y el modo ciego lo permiten.</summary>
    public bool CanViewUsdExpected => CanViewExpectedUsd && !IsBlindClosing;

    public bool ShowUsdReconciliation => CanViewUsdExpected && HasUsdClosureResult;

    // 8.211-T4c2b4 (S9): the reconciliation uses the primary currency of the active profile.
    // Authorization/blanking stays in this view model so XAML never binds the raw USD decimals.
    public string ExpectedClosingBalanceUsdDisplay => ShowUsdReconciliation
        && LastCreatedClosure?.ExpectedClosingBalanceUsd is { } expected
            ? CurrencyDisplay.FormatPrimary(expected)
            : "—";

    public string DifferenceUsdDisplay => ShowUsdReconciliation
        && LastCreatedClosure?.DifferenceUsd is { } difference
            ? (difference > 0 ? "+" : string.Empty) + CurrencyDisplay.FormatPrimary(difference)
            : "—";

    private decimal _totalExpectedBsS;
    public decimal TotalExpectedBsS
    {
        get => _totalExpectedBsS;
        set => SetProperty(ref _totalExpectedBsS, value);
    }

    private decimal _totalActualBsS;
    public decimal TotalActualBsS
    {
        get => _totalActualBsS;
        set => SetProperty(ref _totalActualBsS, value);
    }

    private decimal _totalDifferenceBsS;
    public decimal TotalDifferenceBsS
    {
        get => _totalDifferenceBsS;
        set => SetProperty(ref _totalDifferenceBsS, value);
    }

    // 8.211-T4c2b4 (S9): the symbol comes from the active profile. The historical suffix layout
    // ("50,00 Bs.S") is preserved so the existing live-refresh contract keeps its shape.
    public string DifferenceStatusLabel => FormatDifferenceStatusLabel(TotalDifferenceBsS);

    private static string FormatDifferenceStatusLabel(decimal totalDifferenceBsS) => totalDifferenceBsS > 0
        ? $"SOBRANTE EN CAJA (+{CurrencyDisplay.Number(totalDifferenceBsS)} {CurrencyDisplay.LocalCurrencySymbol})"
        : (totalDifferenceBsS < 0 ? $"FALTANTE EN CAJA ({CurrencyDisplay.Number(totalDifferenceBsS)} {CurrencyDisplay.LocalCurrencySymbol})" : "CUADRADO EXACTO");

    public string DifferenceStatusColor => IsBlindClosing
        ? "#94A3B8"
        : TotalDifferenceBsS > 0
            ? "#B45309"
            : TotalDifferenceBsS < 0
                ? "#DC2626"
                : "#15803D";

    public string DifferenceCardBackground => IsBlindClosing
        ? "#F8FAFC"
        : TotalDifferenceBsS switch
        {
            < 0 => "#FEF2F2",
            > 0 => "#FFFBEB",
            _ => "#F0FDF4"
        };

    public string DifferenceCardBorder => IsBlindClosing
        ? "#E2E8F0"
        : TotalDifferenceBsS switch
        {
            < 0 => "#FECACA",
            > 0 => "#FDE68A",
            _ => "#BBF7D0"
        };

    public string DifferenceBadgeLabel => IsBlindClosing
        ? "Se calculará al procesar"
        : !DetailRows.Any()
            ? "Sin métodos cargados"
            : TotalDifferenceBsS < 0
                ? "Faltante en caja"
                : TotalDifferenceBsS > 0
                    ? "Sobrante en caja"
                    : "Caja cuadrada";

    public string DifferenceBadgeBackground => IsBlindClosing
        ? "#F1F5F9"
        : TotalDifferenceBsS < 0
            ? "#FEE2E2"
            : TotalDifferenceBsS > 0
                ? "#FEF3C7"
                : "#DCFCE7";

    public string DifferenceBadgeForeground => IsBlindClosing
        ? "#64748B"
        : TotalDifferenceBsS < 0
            ? "#B91C1C"
            : TotalDifferenceBsS > 0
                ? "#B45309"
                : "#15803D";

    public bool CanEqualize => !IsBlindClosing && DetailRows.Count > 0;

    public int PaymentMethodCount => IsCashierBlindClosure
        ? DetailRows.Count(r => r.IsPhysicalCash)
        : DetailRows.Count;

    public int DeclaredMethodCount => IsCashierBlindClosure
        ? DetailRows.Count(r => r.IsPhysicalCash && r.ActualAmountBsS != 0m)
        : DetailRows.Count(r => r.ActualAmountBsS != 0m);

    public double DeclaredMethodsProgress => PaymentMethodCount == 0
        ? 0d
        : DeclaredMethodCount * 100d / PaymentMethodCount;

    public string DeclaredMethodsSummary =>
        $"{DeclaredMethodCount} de {PaymentMethodCount} métodos declarados";

    public bool IsEmptyStateVisible => !IsLoading && DetailRows.Count == 0;

    public string FooterStatusColor => IsBlindClosing
        ? "#6D28D9"
        : !DetailRows.Any()
            ? "#94A3B8"
            : TotalDifferenceBsS < 0
                ? "#DC2626"
                : TotalDifferenceBsS > 0
                    ? "#B45309"
                    : "#15803D";

    public string FooterStatusText => IsBlindClosing
        ? $"Modo Cierre a Ciegas · {DeclaredMethodCount} de {PaymentMethodCount} métodos declarados"
        : !DetailRows.Any()
            ? "Sin métodos de pago cargados"
            : TotalDifferenceBsS < 0
                ? $"Diferencia actual: {CurrencyDisplay.FormatSecondary(TotalDifferenceBsS)} (Faltante)"
                : TotalDifferenceBsS > 0
                    ? $"Diferencia actual: {CurrencyDisplay.FormatSecondary(TotalDifferenceBsS)} (Sobrante)"
                    : "Arqueo cuadrado · Listo para cerrar";

    private bool _isLoading;
    public bool IsLoading
    {
        get => _isLoading;
        set
        {
            if (SetProperty(ref _isLoading, value))
            {
                OnPropertyChanged(nameof(IsEmptyStateVisible));
                OnPropertyChanged(nameof(CanConfirmClosure));
                ConfirmClosureCommand.NotifyCanExecuteChanged();
                NotifyExportStateChanged();
            }
        }
    }

    private bool _isSaved;
    public bool IsSaved
    {
        get => _isSaved;
        set
        {
            if (SetProperty(ref _isSaved, value))
            {
                OnPropertyChanged(nameof(CanConfirmClosure));
                ConfirmClosureCommand.NotifyCanExecuteChanged();
                NotifyExportStateChanged();
            }
        }
    }

    private bool _hasConflictRecoveryFailure;
    public bool HasConflictRecoveryFailure
    {
        get => _hasConflictRecoveryFailure;
        private set
        {
            if (SetProperty(ref _hasConflictRecoveryFailure, value))
            {
                NotifyExportStateChanged();
            }
        }
    }

    /// <summary>The command must never fire while loading, after a saved closure, with no rows, or without the per-user permission.</summary>
    public bool CanConfirmClosure => HasDailyClosurePermission && !IsLoading && !IsSaved
        && (IsCashierBlindClosure
            ? DetailRows.Any(r => r.IsPhysicalCash)
            : DetailRows.Count > 0);

    /// <summary>
    /// Permite exportar desde el cierre oficial devuelto por el servidor o desde el borrador
    /// local previo al guardado; bloqueado si un 409 no pudo hidratar el cierre oficial.
    /// </summary>
    public bool CanExportClosureReceipt => !IsLoading
        && !HasConflictRecoveryFailure
        && (LastCreatedClosure != null || (!IsSaved && DetailRows.Count > 0));

    private void NotifyExportStateChanged()
    {
        OnPropertyChanged(nameof(CanExportClosureReceipt));
        ExportClosureReceiptCommand.NotifyCanExecuteChanged();
    }

    private void RecalculateTotals()
    {
        // S5: las tarjetas son Bs.S. El esperado usa el equivalente Bs.S del API; el declarado
        // convierte la fila USD nativa con la tasa del preview (identico al servidor).
        var declaredRows = IsCashierBlindClosure
            ? DetailRows.Where(r => r.IsPhysicalCash)
            : DetailRows;
        // Both totals use the same per-row valuation; USD expected and declared are converted
        // with the preview closing rate so exact native counts reconcile to 0.00.
        TotalExpectedBsS = DetailRows.Sum(r => r.ExpectedAmountBsSEquivalent);
        TotalActualBsS = declaredRows.Sum(r => r.ActualAmountBsSEquivalent);
        TotalDifferenceBsS = TotalActualBsS - TotalExpectedBsS;
        OnPropertyChanged(nameof(DifferenceStatusLabel));
        OnPropertyChanged(nameof(DifferenceStatusColor));
        OnPropertyChanged(nameof(DifferenceCardBackground));
        OnPropertyChanged(nameof(DifferenceCardBorder));
        OnPropertyChanged(nameof(DifferenceBadgeLabel));
        OnPropertyChanged(nameof(DifferenceBadgeBackground));
        OnPropertyChanged(nameof(DifferenceBadgeForeground));
        OnPropertyChanged(nameof(PaymentMethodCount));
        OnPropertyChanged(nameof(DeclaredMethodCount));
        OnPropertyChanged(nameof(DeclaredMethodsProgress));
        OnPropertyChanged(nameof(DeclaredMethodsSummary));
        OnPropertyChanged(nameof(IsEmptyStateVisible));
        OnPropertyChanged(nameof(FooterStatusText));
        OnPropertyChanged(nameof(FooterStatusColor));
        OnPropertyChanged(nameof(CanEqualize));
        OnPropertyChanged(nameof(HasUsdActivity));
        OnPropertyChanged(nameof(ShowUsdCount));
        OnPropertyChanged(nameof(PhysicalCashRows));
        OnPropertyChanged(nameof(ElectronicMethodRows));
        OnPropertyChanged(nameof(HasPhysicalCashRows));
        OnPropertyChanged(nameof(HasElectronicMethodRows));
        OnPropertyChanged(nameof(HasPhysicalUsdRow));
        OnPropertyChanged(nameof(DerivedPhysicalUsdTotal));
        OnPropertyChanged(nameof(DerivedPhysicalUsdTotalDisplay));
        OnPropertyChanged(nameof(ShowDerivedPhysicalUsdTotal));
    }

    [RelayCommand]
    private void EqualizeAll()
    {
        if (!CanEqualize) return;

        foreach (var row in DetailRows)
        {
            // S5: copia el esperado NATIVO (USD para filas USD) y nunca propaga negativos.
            row.ActualAmountBsS = Math.Max(0m, row.ExpectedAmountNative);
        }

        RecalculateTotals();
    }

    [RelayCommand]
    private void EqualizeRow(ClosureDetailRow? row)
    {
        if (row is null || IsBlindClosing) return;

        row.ActualAmountBsS = Math.Max(0m, row.ExpectedAmountNative);
    }

    private void ClearForDeniedPermission()
    {
        DetailRows.Clear();
        SetElectronicRefunds(null);
        RefundMethodGroups.Clear();
        RefundItems.Clear();
        CashierBreakdownRows.Clear();
        UnattributedBreakdownRow = null;
        CashierBreakdown = null;
        LastCreatedClosure = null;
        NextOpeningFundLocalText = string.Empty;
        NextOpeningFundUsdText = string.Empty;
        ResetRecountState();
        IsSaved = false;
        ClearOperationalLocksState();
        OnPropertyChanged(nameof(IsDailyClosurePermissionDenied));
    }

    [RelayCommand]
    public async Task LoadExpectedTotalsAsync()
    {
        if (UserSession != null && !UserSession.IsLoggedIn)
        {
            ClearForDeniedPermission();
            return;
        }

        OnPropertyChanged(nameof(IsDailyClosurePermissionDenied));

        // Model A (S3, advisory): sin el permiso de cierre general no se consultan los totales
        // del servidor (el panel ya está gateado en XAML; esto evita la llamada y su diálogo).
        if (!HasDailyClosurePermission)
        {
            ClearForDeniedPermission();
            return;
        }

        ResetClosureAttempt();
        ResetRecountState();
        HasConflictRecoveryFailure = false;
        IsLoading = true;
        IsSaved = false;
        try
        {
            await RefreshOperationalLocksAsync();
            if (IsCashierBlindClosure)
            {
                // S2/S3: Cashier blind closure uses only the blind metadata endpoint; expected
                // totals/preview are never requested and expected amounts never leak.
                await LoadCashierBlindPaymentMethodsAsync();
                return;
            }

            // S4/S5: el preview es la fuente canonica (tasa + esperados + devoluciones). Si el
            // servidor es legacy (endpoint ausente -> null) se conserva expected-totals.
            var previewTask = _closureService.GetPreviewAsync(DateTime.UtcNow);
            var preview = previewTask is null ? null : await previewTask;
            List<ExpectedTotalDto> totals;
            decimal exchangeRate;
            if (preview != null)
            {
                exchangeRate = preview.ExchangeRate > 0m
                    ? preview.ExchangeRate
                    : (LastCreatedClosure?.ExchangeRate ?? 0m);
                totals = (preview.ExpectedTotals ?? new System.Collections.Generic.List<ExpectedTotalDto>())
                    .Where(t => t.ExpectedAmountBsS != 0m || (t.ExpectedAmountUsd ?? 0m) != 0m)
                    .ToList();
            }
            else
            {
                exchangeRate = LastCreatedClosure?.ExchangeRate ?? 0m;
                totals = (await _closureService.GetExpectedTotalsAsync(DateTime.UtcNow))
                    .Where(t => t.ExpectedAmountBsS != 0m || (t.ExpectedAmountUsd ?? 0m) != 0m)
                    .ToList();
            }

            // Solo se declaran montos para los metodos empleados en la jornada. El endpoint
            // devuelve todos los metodos activos (incluidos los de esperado cero) para la
            // auditoria; la UI de arqueo se limita a los que tuvieron movimiento real.
            DetailRows.Clear();
            foreach (var t in totals)
            {
                DetailRows.Add(new ClosureDetailRow(
                    t.PaymentMethodId,
                    t.PaymentMethodName,
                    t.ExpectedAmountBsS,
                    RecalculateTotals,
                    t.PaymentMethodCurrency,
                    t.ExpectedAmountUsd,
                    exchangeRate,
                    t.IsCash));
            }

            RecalculateTotals();

            if (preview != null)
            {
                // Tras un cierre normal el preview del turno nuevo llega vacio: se conserva el
                // snapshot de devoluciones del cierre recien creado.
                ApplyRefundSnapshot(
                    preview.ElectronicRefunds,
                    preview.RefundsSummary,
                    preview.RefundsByMethod,
                    preview.RefundItems,
                    preserveExistingWhenEmpty: LastCreatedClosure != null);
            }
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized || ex.Message.Contains("401"))
        {
            // El cierre de sesión y redirección a login son gestionados centralizadamente por UserSessionHeaderHandler.
            ClientStateLogger.LogWarning("[DAILY_CLOSURE] Petición no autorizada al cargar totales esperados. La sesión fue cerrada.", nameof(DailyClosureViewModel));
        }
        catch (OperationCanceledException)
        {
            // Petición cancelada o reemplazada
        }
        catch (Exception ex)
        {
            _dialogService.ShowError(
                "Error",
                IsCashierBlindClosure
                    ? $"Error al cargar métodos de pago del turno: {ex.Message}"
                    : $"Error al cargar totales esperados: {ex.Message}");
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task LoadCashierBlindPaymentMethodsAsync()
    {
        var methods = await _closureService.GetCurrentShiftPaymentMethodsAsync();
        var list = (methods ?? new List<ShiftPaymentMethodClientDto>())
            .Where(method => method != null)
            .ToList();
        decimal exchangeRate = list
            .Select(method => method.ExchangeRate)
            .FirstOrDefault(rate => rate > 0m);
        if (exchangeRate <= 0m)
        {
            exchangeRate = LastCreatedClosure?.ExchangeRate ?? 0m;
        }

        DetailRows.Clear();
        foreach (var method in list)
        {
            // Expected values stay zero on the client as well: the blind metadata endpoint
            // never publishes them, so the form cannot expose or submit an expected figure.
            DetailRows.Add(new ClosureDetailRow(
                method.Id,
                string.IsNullOrWhiteSpace(method.Name) ? "—" : method.Name,
                0m,
                RecalculateTotals,
                method.Currency,
                null,
                exchangeRate,
                method.IsCash));
        }

        RecalculateTotals();
    }

    private static string FormatRowNativeAmount(ClosureDetailRow row, decimal amount)
        => row.IsUsd
            ? $"$ {CurrencyDisplay.Number(amount)}"
            : CurrencyDisplay.FormatSecondary(amount);

    private static string FormatRowExpectedAmount(ClosureDetailRow row)
        => row.IsUsd
            ? $"$ {CurrencyDisplay.Number(row.ExpectedAmountNative)}"
            : CurrencyDisplay.FormatSecondary(row.ExpectedAmountBsS);

    private string BuildConfirmationMessage(decimal? actualClosingBalanceUsd)
    {
        var userName = UserSession?.CurrentUser?.Name ?? UserSession?.CurrentUser?.Cedula ?? "Usuario";
        var dateStr = LocalClosureNow().ToString("dd/MM/yyyy HH:mm");

        if (IsCashierBlindClosure)
        {
            // S7: Cashier confirmation lists ONLY declared physical existences; never expected,
            // system or difference amounts.
            var physicalRows = DetailRows.Where(row => row.IsPhysicalCash).ToList();
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("=== RESUMEN DE ARQUEO A CIEGAS ===");
            sb.AppendLine($"Fecha: {dateStr}");
            sb.AppendLine($"Cajero: {userName}");
            sb.AppendLine();
            sb.AppendLine("EXISTENCIAS FÍSICAS DECLARADAS:");
            foreach (var row in physicalRows)
            {
                sb.AppendLine($"• {row.PaymentMethodName}: {FormatRowNativeAmount(row, row.ActualAmountBsS)}");
            }
            sb.AppendLine("-----------------------------------");
            sb.AppendLine($"TOTAL DECLARADO: {CurrencyDisplay.FormatSecondary(TotalActualBsS)}");
            if (HasPhysicalUsdRow)
            {
                sb.AppendLine($"EFECTIVO USD DECLARADO: {DerivedPhysicalUsdTotalDisplay}");
            }

            bool allZero = physicalRows.Sum(row => row.ActualAmountBsS) == 0m;
            if (allZero)
            {
                sb.AppendLine();
                sb.AppendLine("ADVERTENCIA: TODOS LOS MONTOS DECLARADOS DE EFECTIVO FÍSICO SON CERO. Confirma que la gaveta realmente no contiene efectivo.");
            }
            if (!string.IsNullOrWhiteSpace(Observation))
            {
                sb.AppendLine($"Observaciones: {Observation}");
            }
            sb.AppendLine(allZero
                ? "\n¿Confirma que desea registrar el cierre con existencias físicas en cero?"
                : "\n¿Desea confirmar y registrar este arqueo a ciegas?");
            return sb.ToString();
        }
        else if (IsBlindClosing)
        {
            // Admin manual blind mode - ONLY DECLARED AMOUNTS
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("=== RESUMEN DE ARQUEO A CIEGAS ===");
            sb.AppendLine($"Fecha: {dateStr}");
            sb.AppendLine($"Cajero: {userName}");
            sb.AppendLine();
            sb.AppendLine("DESGLOSE DE MONTOS DECLARADOS:");
            foreach (var row in DetailRows)
            {
                sb.AppendLine($"• {row.PaymentMethodName}: {FormatRowNativeAmount(row, row.ActualAmountBsS)}");
            }
            sb.AppendLine("-----------------------------------");
            sb.AppendLine($"TOTAL DECLARADO: {CurrencyDisplay.FormatSecondary(TotalActualBsS)}");
            if (actualClosingBalanceUsd.HasValue)
            {
                sb.AppendLine($"EFECTIVO {CurrencyDisplay.PrimaryCurrencyCode} CONTADO: {CurrencyDisplay.FormatPrimary(actualClosingBalanceUsd.Value)}");
            }
            if (!string.IsNullOrWhiteSpace(Observation))
            {
                sb.AppendLine($"Observaciones: {Observation}");
            }
            sb.AppendLine("\n¿Desea confirmar y registrar este arqueo a ciegas?");
            return sb.ToString();
        }
        else
        {
            // Admin Mode (Detailed)
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("=== RESUMEN DE CIERRE DIARIO (AUDITORÍA) ===");
            sb.AppendLine($"Fecha: {dateStr}");
            sb.AppendLine($"Administrador: {userName}");
            sb.AppendLine();
            sb.AppendLine("DETALLE POR MÉTODO DE PAGO:");
            foreach (var row in DetailRows)
            {
                var diffSign = row.DifferenceBsS >= 0 ? "+" : "";
                sb.AppendLine($"• {row.PaymentMethodName}:");
                sb.AppendLine($"    Esperado:  {FormatRowExpectedAmount(row)}");
                sb.AppendLine($"    Declarado: {FormatRowNativeAmount(row, row.ActualAmountBsS)}");
                sb.AppendLine($"    Diferencia: {diffSign}{CurrencyDisplay.FormatSecondary(row.DifferenceBsS)}");
            }
            sb.AppendLine("-----------------------------------");
            sb.AppendLine($"TOTAL ESPERADO:  {CurrencyDisplay.FormatSecondary(TotalExpectedBsS)}");
            sb.AppendLine($"TOTAL DECLARADO: {CurrencyDisplay.FormatSecondary(TotalActualBsS)}");
            var totalDiffSign = TotalDifferenceBsS >= 0 ? "+" : "";
            sb.AppendLine($"DIFERENCIA NETA: {totalDiffSign}{CurrencyDisplay.FormatSecondary(TotalDifferenceBsS)} ({DifferenceStatusLabel})");
            if (actualClosingBalanceUsd.HasValue)
            {
                sb.AppendLine($"EFECTIVO {CurrencyDisplay.PrimaryCurrencyCode} CONTADO: {CurrencyDisplay.FormatPrimary(actualClosingBalanceUsd.Value)}");
            }
            if (!string.IsNullOrWhiteSpace(Observation))
            {
                sb.AppendLine($"Observaciones: {Observation}");
            }
            sb.AppendLine("\n¿Desea confirmar y registrar este cierre contable?");
            return sb.ToString();
        }
    }

    /// <summary>
    /// Mensaje de exito con el arqueo USD cuando el servidor lo devolvio y el rol puede verlo.
    /// El cajero conserva el cierre ciego (solo se le confirma que el cierre fue registrado).
    /// </summary>
    private string BuildSuccessMessage()
    {
        // #2: solo se afirma que los comprobantes se guardaron cuando el servidor lo confirmó.
        string header = LastCreatedClosure?.ReceiptSaved == true
            ? "Cierre diario procesado y guardado exitosamente. Comprobantes guardados automáticamente en Descargas y en Documentos\\Registro de cierres."
            : "Cierre diario procesado y guardado exitosamente.";
        var message = $"{header}\n\nLos acumuladores de ingresos y egresos han sido reiniciados a {CurrencyDisplay.FormatSecondary(0m)} para el nuevo turno.";

        if (!ShowUsdReconciliation || LastCreatedClosure is not { ActualClosingBalanceUsd: { } actual } closure)
        {
            return message;
        }

        var usd = new System.Text.StringBuilder();
        usd.AppendLine();
        usd.AppendLine();
        usd.AppendLine($"ARQUEO FÍSICO {CurrencyDisplay.PrimaryCurrencyCode}:");
        usd.AppendLine($"  Contado:    {CurrencyDisplay.FormatPrimary(actual)}");
        if (closure.ExpectedClosingBalanceUsd is { } expected)
        {
            usd.AppendLine($"  Esperado:   {CurrencyDisplay.FormatPrimary(expected)}");
        }
        if (closure.DifferenceUsd is { } difference)
        {
            usd.AppendLine($"  Diferencia: {(difference > 0 ? "+" : string.Empty)}{CurrencyDisplay.FormatPrimary(difference)}");
        }

        return message + usd.ToString().TrimEnd();
    }

    [RelayCommand(CanExecute = nameof(CanConfirmClosure))]
    private async Task ConfirmClosure()
    {
        if (!HasDailyClosurePermission)
        {
            _dialogService.ShowWarning("Advertencia", "Su usuario no tiene el permiso para realizar el cierre general del día. Solicite a un Administrador que lo habilite en su usuario.");
            return;
        }

        if (!DetailRows.Any())
        {
            _dialogService.ShowWarning("Advertencia", "No hay datos de métodos de pago para procesar el cierre.");
            return;
        }

        if (IsCashierBlindClosure && !DetailRows.Any(r => r.IsPhysicalCash))
        {
            _dialogService.ShowWarning("Advertencia", "No hay métodos de efectivo físico para declarar en el cierre.");
            return;
        }

        // S3: single derived physical USD total for every role; only sent when a physical USD
        // method exists, matching the unified Web behavior and eliminating the duplicate input.
        decimal? actualClosingBalanceUsd = HasPhysicalUsdRow
            ? Math.Round(DerivedPhysicalUsdTotal, 4, MidpointRounding.AwayFromZero)
            : null;

        decimal? nextOpeningFundLocal = null;
        decimal? nextOpeningFundUsd = null;
        if (!IsCashierBlindClosure)
        {
            if (!TryGetNextOpeningFunds(out nextOpeningFundLocal, out nextOpeningFundUsd, out string? fundError))
            {
                _dialogService.ShowWarning("Advertencia", fundError ?? "Ingrese un fondo inicial siguiente turno válido o déjelo vacío.");
                return;
            }
        }

        string confirmMessage = BuildConfirmationMessage(actualClosingBalanceUsd);
        string dialogTitle = IsBlindClosing ? "Confirmar Arqueo a Ciegas" : "Confirmar Cierre Diario (Admin)";

        bool confirmed = _dialogService.ShowConfirm(dialogTitle, confirmMessage);
        if (!confirmed) return;

        bool isRecountConfirmation = IsCashierBlindClosure && IsRecountRequired;
        var request = new Services.CreateClosureRequest
        {
            UserId = UserSession?.CurrentUser?.Name ?? UserSession?.CurrentUser?.Cedula ?? "Admin",
            Observation = Observation,
            ActualClosingBalanceUsd = actualClosingBalanceUsd,
            NextOpeningFundLocal = nextOpeningFundLocal,
            NextOpeningFundUsd = nextOpeningFundUsd,
            ConfirmDiscrepancy = isRecountConfirmation,
            Notes = isRecountConfirmation ? Observation?.Trim() : null,
            Details = (IsCashierBlindClosure ? DetailRows.Where(r => r.IsPhysicalCash) : DetailRows)
                .Select(r => new Services.CreateClosureDetailRequest
                {
                    PaymentMethodId = r.PaymentMethodId,
                    PaymentMethodName = r.PaymentMethodName,
                    ExpectedAmountBsS = IsCashierBlindClosure ? 0m : r.ExpectedAmountBsSEquivalent,
                    // S5: el backend interpreta ActualAmountBsS como nativo (USD * tasa para USD).
                    ActualAmountBsS = Math.Max(0m, r.ActualAmountBsS)
                }).ToList()
        };

        // Signature excludes the frozen date/key: retrying the same declared payload replays the
        // exact closure (server hash includes ClosureDate); editing any amount rotates both.
        // S5: recount confirmation/notes also rotate the attempt so Attempt 2 gets a fresh key.
        string signature = IdempotentAttemptSignature.Build(new
        {
            request.UserId,
            request.Observation,
            request.ActualClosingBalanceUsd,
            request.NextOpeningFundLocal,
            request.NextOpeningFundUsd,
            request.ConfirmDiscrepancy,
            request.Notes,
            Details = request.Details.Select(d => new
            {
                d.PaymentMethodId,
                d.ExpectedAmountBsS,
                d.ActualAmountBsS
            })
        });

        if (!string.Equals(_closureAttemptSignature, signature, StringComparison.Ordinal))
        {
            _closureAttemptSignature = signature;
            _closureAttemptKey.Reset();
            _frozenClosureDate = DateTime.UtcNow;
        }

        request.ClosureDate = _frozenClosureDate ??= DateTime.UtcNow;
        string idempotencyKey = _closureAttemptKey.GetOrCreate(signature);

        IsLoading = true;
        try
        {
            HasConflictRecoveryFailure = false;
            LastCreatedClosure = await _closureService.CreateClosureAsync(request, idempotencyKey);
            ResetRecountState();
            NextOpeningFundLocalText = string.Empty;
            NextOpeningFundUsdText = string.Empty;
            ResetClosureAttempt();
            WeakReferenceMessenger.Default.Send(new Desktop.Client.Messages.ShiftClosedMessage());
            _dialogService.ShowInfo("Éxito de Cierre", BuildSuccessMessage());
            if (LastCreatedClosure?.ReceiptSaved == false)
            {
                _dialogService.ShowWarning(
                    "Comprobantes no guardados",
                    "El cierre se registró correctamente, pero no fue posible guardar los comprobantes automáticos en disco. Exporte el comprobante manualmente si lo necesita.");
            }
            await LoadExpectedTotalsAsync();
            IsSaved = true;
            await LoadCashierBreakdownAsync();
        }
        catch (BlindRecountRequiredException ex)
        {
            // S5: keep the form editable and re-confirm without revealing expected values.
            IsRecountRequired = true;
            BlindRecountMessage = string.IsNullOrWhiteSpace(ex.Message)
                ? BlindRecountRequiredException.DefaultMessage
                : ex.Message;
        }
        catch (DailyClosureConflictException ex)
        {
            // 409 = another terminal already closed this date. Fetch the authoritative server
            // closure before releasing the terminal or allowing receipt export.
            var targetDate = ToLocalClosureTime(request.ClosureDate).Date;
            DailyClosureDto? serverClosure = null;
            try
            {
                serverClosure = await _closureService.GetClosureByDateAsync(targetDate);
            }
            catch (Exception fetchEx)
            {
                ClientStateLogger.LogWarning(
                    $"[DAILY_CLOSURE] No se pudo recuperar el cierre registrado para {targetDate:yyyy-MM-dd}: {fetchEx.Message}",
                    nameof(DailyClosureViewModel));
            }

            if (serverClosure != null)
            {
                HasConflictRecoveryFailure = false;
                LastCreatedClosure = serverClosure;
                ResetRecountState();
                NextOpeningFundLocalText = string.Empty;
                NextOpeningFundUsdText = string.Empty;
                ResetClosureAttempt();
                WeakReferenceMessenger.Default.Send(new Desktop.Client.Messages.ShiftClosedMessage());
                _dialogService.ShowInfo("Cierre ya registrado", ex.Message);
                await LoadExpectedTotalsAsync();
                IsSaved = true;
                await LoadCashierBreakdownAsync();
            }
            else
            {
                LastCreatedClosure = null;
                HasConflictRecoveryFailure = true;
                _dialogService.ShowWarning(
                    "Cierre ya registrado",
                    "El cierre ya estaba registrado en el servidor, pero no se pudo recuperar el comprobante oficial. La exportación del comprobante fue bloqueada hasta confirmar los datos reales.");
            }
        }
        catch (OperationCanceledException)
        {
            _dialogService.ShowWarning("Cierre Interrumpido", RecoverableOperationMessage.ConnectionInterrupted);
        }
        catch (HttpRequestException)
        {
            _dialogService.ShowWarning("Cierre Interrumpido", RecoverableOperationMessage.ConnectionInterrupted);
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Error", $"Error al guardar el cierre: {ex.Message}");
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void ResetClosureAttempt()
    {
        _closureAttemptKey.Reset();
        _closureAttemptSignature = null;
        _frozenClosureDate = null;
    }

    [RelayCommand(CanExecute = nameof(CanExportClosureReceipt))]
    private async Task ExportClosureReceiptAsync()
    {
        if (HasConflictRecoveryFailure)
        {
            _dialogService.ShowWarning(
                "Exportación Bloqueada",
                "No se pudo recuperar el cierre oficial del servidor. No es posible exportar el comprobante.");
            return;
        }

        if (LastCreatedClosure is null && (IsSaved || !DetailRows.Any()))
        {
            _dialogService.ShowWarning("Advertencia", "No hay datos de cierre para exportar.");
            return;
        }

        var closure = LastCreatedClosure;
        var sessionUser = UserSession?.CurrentUser?.Name ?? UserSession?.CurrentUser?.Cedula ?? "Usuario";
        var userName = closure != null
            ? (!string.IsNullOrWhiteSpace(closure.CashierName)
                ? closure.CashierName
                : !string.IsNullOrWhiteSpace(closure.UserId) ? closure.UserId : sessionUser)
            : sessionUser;
        var localTime = closure != null && closure.ClosureDate != default
            ? ToLocalClosureTime(closure.ClosureDate)
            : LocalClosureNow();

        var details = closure != null
            ? (closure.Details ?? new System.Collections.Generic.List<ClosureDetailDto>())
            : DetailRows.Select(r => new ClosureDetailDto
            {
                PaymentMethodId = r.PaymentMethodId,
                PaymentMethodName = r.PaymentMethodName,
                ExpectedAmountBsS = r.ExpectedAmountBsSEquivalent,
                ActualAmountBsS = r.ActualAmountBsSEquivalent,
                DifferenceBsS = r.DifferenceBsS
            }).ToList();

        decimal totalActualBsS = closure?.TotalActualBsS ?? TotalActualBsS;
        decimal totalExpectedBsS = closure?.TotalExpectedBsS ?? TotalExpectedBsS;
        decimal totalDifferenceBsS = closure?.TotalDifferenceBsS ?? TotalDifferenceBsS;
        if (closure?.Details is { Count: > 0 }
            && totalActualBsS == 0m
            && totalExpectedBsS == 0m
            && totalDifferenceBsS == 0m)
        {
            // POST CloseShiftResult publishes native report details only; derive Bs.S totals.
            ComputeReceiptTotalsFromDetails(
                closure.Details,
                closure.ExchangeRate,
                out totalExpectedBsS,
                out totalActualBsS,
                out totalDifferenceBsS);
        }
        string? observation = closure != null ? closure.Observation : Observation;

        string receiptContent = BuildExportReceiptText(
            closure,
            localTime,
            userName,
            details,
            totalActualBsS,
            totalExpectedBsS,
            totalDifferenceBsS,
            observation);

        try
        {
            var savePath = _filePicker.PickSaveFilePath(
                "Guardar Comprobante de Cierre",
                "Archivo de Texto (*.txt)|*.txt",
                $"Comprobante_Cierre_{localTime:yyyyMMdd_HHmmss}.txt");

            if (!string.IsNullOrEmpty(savePath))
            {
                await System.IO.File.WriteAllTextAsync(savePath, receiptContent);
                _dialogService.ShowInfo("Comprobante Guardado", $"El comprobante se guardó correctamente en:\n{savePath}");
            }
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Error de Exportación", $"No se pudo guardar el comprobante: {ex.Message}");
        }
    }

    private string BuildExportReceiptText(
        DailyClosureDto? closure,
        DateTime localTime,
        string userName,
        System.Collections.Generic.IReadOnlyList<ClosureDetailDto> details,
        decimal totalActualBsS,
        decimal totalExpectedBsS,
        decimal totalDifferenceBsS,
        string? observation)
    {
        var dateStr = localTime.ToString("dd/MM/yyyy HH:mm:ss");
        var sb = new System.Text.StringBuilder();

        int closureNumber = closure == null ? 0 : (closure.Id > 0 ? closure.Id : closure.ClosureId);
        if (IsBlindClosing)
        {
            sb.AppendLine("=========================================");
            sb.AppendLine("      COMPROBANTE DE ARQUEO A CIEGAS     ");
            sb.AppendLine("=========================================");
            if (closureNumber > 0)
            {
                sb.AppendLine($"Cierre N°:  #{closureNumber}");
            }
            sb.AppendLine($"Fecha/Hora: {dateStr}");
            sb.AppendLine($"Cajero:     {userName}");
            if (!string.IsNullOrWhiteSpace(closure?.CashierCedula))
            {
                sb.AppendLine($"Cédula:     {closure.CashierCedula}");
            }
            sb.AppendLine("-----------------------------------------");
            sb.AppendLine("MÉTODOS DE PAGO DECLARADOS:");
            foreach (var row in details)
            {
                string declaredText = FormatDetailAmountForReceipt(row, GetDeclaredAmountForReceipt(row));
                sb.AppendLine($"  {row.PaymentMethodName,-22} {declaredText,10}");
            }
            sb.AppendLine("-----------------------------------------");
            sb.AppendLine($"TOTAL DECLARADO:         {CurrencyDisplay.FormatSecondary(totalActualBsS),10}");
            if (closure?.ActualClosingBalanceUsd is { } actualUsd)
            {
                sb.AppendLine($"EFECTIVO {CurrencyDisplay.PrimaryCurrencyCode} CONTADO:  {CurrencyDisplay.FormatPrimary(actualUsd)}");
            }
            if (!string.IsNullOrWhiteSpace(observation))
            {
                sb.AppendLine($"Notas: {observation}");
            }
            sb.AppendLine("=========================================");
        }
        else
        {
            sb.AppendLine("=========================================");
            sb.AppendLine(" COMPROBANTE DE CIERRE Y AUDITORÍA DE CAJA ");
            sb.AppendLine("=========================================");
            if (closureNumber > 0)
            {
                sb.AppendLine($"Cierre N°:     #{closureNumber}");
            }
            sb.AppendLine($"Fecha/Hora:    {dateStr}");
            sb.AppendLine($"Administrador: {userName}");
            if (!string.IsNullOrWhiteSpace(closure?.CashierCedula))
            {
                sb.AppendLine($"Cédula:        {closure.CashierCedula}");
            }
            sb.AppendLine("-----------------------------------------");
            sb.AppendLine("DETALLE DE ARQUEO DE MÉTODOS DE PAGO:");
            foreach (var row in details)
            {
                string declaredText = FormatDetailAmountForReceipt(row, GetDeclaredAmountForReceipt(row));
                string expectedText = FormatDetailAmountForReceipt(row, GetSystemAmountForReceipt(row));
                string differenceText = FormatDetailAmountForReceipt(row, GetDifferenceForReceipt(row));
                sb.AppendLine($"  {row.PaymentMethodName}");
                sb.AppendLine($"    Declarado: {declaredText} | Esperado: {expectedText} | Dif: {differenceText}");
            }
            sb.AppendLine("-----------------------------------------");
            sb.AppendLine($"TOTAL DECLARADO:  {CurrencyDisplay.FormatSecondary(totalActualBsS),10}");
            sb.AppendLine($"TOTAL ESPERADO:   {CurrencyDisplay.FormatSecondary(totalExpectedBsS),10}");
            sb.AppendLine($"DIFERENCIA TOTAL: {CurrencyDisplay.FormatSecondary(totalDifferenceBsS),10}");
            sb.AppendLine($"ESTADO DE CAJA:   {FormatDifferenceStatusLabel(totalDifferenceBsS)}");
            if (closure?.ActualClosingBalanceUsd is { } actualUsd)
            {
                sb.AppendLine($"EFECTIVO {CurrencyDisplay.PrimaryCurrencyCode} CONTADO:  {CurrencyDisplay.FormatPrimary(actualUsd)}");
                if (CanViewUsdExpected && closure.ExpectedClosingBalanceUsd is { } expectedUsd)
                {
                    sb.AppendLine($"EFECTIVO {CurrencyDisplay.PrimaryCurrencyCode} ESPERADO: {CurrencyDisplay.FormatPrimary(expectedUsd)}");
                }
                if (CanViewUsdExpected && closure.DifferenceUsd is { } diffUsd)
                {
                    sb.AppendLine($"DIFERENCIA {CurrencyDisplay.PrimaryCurrencyCode}:       {(diffUsd > 0 ? "+" : string.Empty)}{CurrencyDisplay.FormatPrimary(diffUsd)}");
                }
            }
            if (!string.IsNullOrWhiteSpace(observation))
            {
                sb.AppendLine($"Notas: {observation}");
            }
            sb.AppendLine("=========================================");
        }

        return sb.ToString();
    }
}
