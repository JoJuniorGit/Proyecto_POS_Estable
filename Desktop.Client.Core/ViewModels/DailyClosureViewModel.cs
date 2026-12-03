using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Desktop.Client.Services;
using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Core.Helpers;
using Core.Logging;

namespace Desktop.Client.ViewModels;

public partial class ClosureDetailRow : ObservableObject
{
    private readonly Action _onChanged;

    public ClosureDetailRow(
        int paymentMethodId,
        string paymentMethodName,
        decimal expectedAmountBsS,
        Action onChanged,
        string? currency = null)
    {
        _paymentMethodId = paymentMethodId;
        _paymentMethodName = paymentMethodName;
        _expectedAmountBsS = expectedAmountBsS;
        _onChanged = onChanged;
        Currency = currency;
    }

    private int _paymentMethodId;
    public int PaymentMethodId => _paymentMethodId;

    private string _paymentMethodName;
    public string PaymentMethodName => _paymentMethodName;

    /// <summary>Moneda persistida del método, para distinguir el arqueo USD.</summary>
    public string? Currency { get; }

    public bool IsUsd => string.Equals(Currency, "USD", StringComparison.OrdinalIgnoreCase);

    private decimal _expectedAmountBsS;
    public decimal ExpectedAmountBsS
    {
        get => _expectedAmountBsS;
        set
        {
            if (SetProperty(ref _expectedAmountBsS, value))
            {
                NotifyDifferenceProperties();
                _onChanged?.Invoke();
            }
        }
    }

    private decimal _actualAmountBsS;
    public decimal ActualAmountBsS
    {
        get => _actualAmountBsS;
        set
        {
            if (SetProperty(ref _actualAmountBsS, value))
            {
                NotifyDifferenceProperties();
                _onChanged?.Invoke();
            }
        }
    }

    public decimal DifferenceBsS => ActualAmountBsS - ExpectedAmountBsS;

    public bool IsEmptyDifference => ExpectedAmountBsS == 0m && ActualAmountBsS == 0m;

    public string DifferenceColor => IsEmptyDifference
        ? "#94A3B8"
        : DifferenceBsS < 0m
            ? "#DC2626"
            : DifferenceBsS > 0m
                ? "#B45309"
                : "#15803D";

    public string DifferenceStatusText => IsEmptyDifference
        ? "—"
        : DifferenceBsS < 0m
            ? "Faltante"
            : DifferenceBsS > 0m
                ? "Sobrante"
                : "✓ Cuadrado";

    public bool ShowDifferenceBadge => !IsEmptyDifference;

    public string DifferenceBadgeBackground => IsEmptyDifference
        ? "#F1F5F9"
        : DifferenceBsS < 0m
            ? "#FEE2E2"
            : DifferenceBsS > 0m
                ? "#FEF3C7"
                : "#DCFCE7";

    public string DifferenceBadgeForeground => IsEmptyDifference
        ? "#64748B"
        : DifferenceBsS < 0m
            ? "#DC2626"
            : DifferenceBsS > 0m
                ? "#B45309"
                : "#15803D";

    private void NotifyDifferenceProperties()
    {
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
        OnPropertyChanged(nameof(DifferenceDisplay));
    }
}

public partial class DailyClosureViewModel : ObservableObject, IDisposable
{
    private readonly IDailyClosureClientService _closureService;
    private readonly IDialogService _dialogService;
    private readonly IFilePickerDialog _filePicker;
    private readonly ISettingsService? _settingsService;
    private bool _invoicingSettingsLoaded;
    private bool _isInitialized;
    private bool _disposed;
    public UserSession? UserSession { get; }

    public bool CanToggleBlindClosing => UserSession?.IsAdmin == true;

    /// <summary>
    /// Residual 8.187-8.188: el arqueo USD esperado/diferencia solo se muestra a supervisores,
    /// igual que el esperado Bs.S (blind closing 8.153). El cajero conserva el conteo ciego.
    /// </summary>
    public bool CanViewExpectedUsd => UserSession?.IsAdmin == true || UserSession?.IsManager == true;

    /// <summary>
    /// El metodo USD solo participa del cierre cuando tuvo cobros en la jornada. En ese caso
    /// el conteo fisico es obligatorio; sin actividad no se muestra ni se envia.
    /// </summary>
    public bool HasUsdActivity => DetailRows.Any(row => row.IsUsd && row.ExpectedAmountBsS != 0m);

    public bool ShowUsdCount => !CurrencyDisplay.IsSingle && HasUsdActivity;

    public DailyClosureViewModel(IDailyClosureClientService closureService, IDialogService dialogService, UserSession? userSession = null, IFilePickerDialog? filePicker = null, ISettingsService? settingsService = null)
    {
        _closureService = closureService;
        _dialogService = dialogService;
        _filePicker = filePicker ?? new NoopFilePicker();
        _settingsService = settingsService;
        UserSession = userSession;

        var now = LocalClosureNow();
        ClosureDateLocal = now.Date;
        ClosureTimeText = now.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);

        // Forced true for cashiers, default false for admins
        _isBlindClosing = UserSession?.IsCashier == true;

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

        _isInitialized = true;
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
    private DateTime LocalClosureNow()
    {
        var utcNow = DateTime.UtcNow;
        try
        {
            var tz = Core.Helpers.TimeZoneHelper.GetTimeZone(null);
            return TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), tz);
        }
        catch
        {
            return DateTime.SpecifyKind(utcNow, DateTimeKind.Utc).ToLocalTime();
        }
    }

    /// <summary>
    /// Facturación apagada: el operador elige el corte. Con facturación encendida el selector se
    /// oculta y el cierre conserva now/medianoche.
    /// </summary>
    public bool ShowClosureCutoff => _settingsService is not null && _invoicingSettingsLoaded && !InvoicingEnabled;

    private bool _invoicingEnabled;
    public bool InvoicingEnabled
    {
        get => _invoicingEnabled;
        set
        {
            if (SetProperty(ref _invoicingEnabled, value))
            {
                OnPropertyChanged(nameof(ShowClosureCutoff));
            }
        }
    }

    private DateTime? _closureDateLocal;
    public DateTime? ClosureDateLocal
    {
        get => _closureDateLocal;
        set
        {
            if (SetProperty(ref _closureDateLocal, value) && _isInitialized && ShowClosureCutoff && !IsLoading)
            {
                _ = LoadExpectedTotalsAsync();
            }
        }
    }

    private string _closureTimeText = "00:00";
    public string ClosureTimeText
    {
        get => _closureTimeText;
        set
        {
            if (SetProperty(ref _closureTimeText, value) && _isInitialized && ShowClosureCutoff && !IsLoading)
            {
                _ = LoadExpectedTotalsAsync();
            }
        }
    }

    private async Task EnsureInvoicingSettingsLoadedAsync()
    {
        if (_invoicingSettingsLoaded)
        {
            return;
        }

        if (_settingsService is not null)
        {
            InvoicingEnabled = await _settingsService.GetInvoicingEnabledAsync();
        }

        _invoicingSettingsLoaded = true;
        OnPropertyChanged(nameof(ShowClosureCutoff));
    }

    /// <summary>
    /// Convierte fecha + hora local del selector a UTC. Devuelve false con un mensaje legible
    /// cuando el formato es inválido; las reglas de futuro/24 h/cierre previo las revalida el
    /// servidor (el cliente no conoce el último cierre).
    /// </summary>
    public bool TryGetClosureCutoffUtc(out DateTime cutoffUtc, out string? error)
    {
        cutoffUtc = default;
        error = null;

        if (!ShowClosureCutoff)
        {
            return false;
        }

        if (!ClosureDateLocal.HasValue)
        {
            error = "Seleccione la fecha del corte de caja.";
            return false;
        }

        if (!TimeSpan.TryParse(ClosureTimeText, System.Globalization.CultureInfo.InvariantCulture, out var time)
            || time < TimeSpan.Zero
            || time >= TimeSpan.FromDays(1))
        {
            error = "Ingrese una hora de corte válida en formato HH:mm.";
            return false;
        }

        var local = DateTime.SpecifyKind(ClosureDateLocal.Value.Date + time, DateTimeKind.Unspecified);
        var tz = Core.Helpers.TimeZoneHelper.GetTimeZone(null);
        cutoffUtc = TimeZoneInfo.ConvertTimeToUtc(local, tz);

        var nowUtc = DateTime.UtcNow;
        if (cutoffUtc > nowUtc.AddMinutes(5))
        {
            error = "La hora de corte no puede ser en el futuro.";
            return false;
        }

        if (nowUtc - cutoffUtc > TimeSpan.FromHours(24))
        {
            error = "No se permite un corte con más de 24 horas de retroactividad.";
            return false;
        }

        return true;
    }

    private string SelectedCutoffDisplay()
    {
        if (!ShowClosureCutoff)
        {
            return LocalClosureNow().ToString("dd/MM/yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        }

        if (!TryGetClosureCutoffUtc(out var cutoffUtc, out _))
        {
            return "hora inválida";
        }

        return Core.Helpers.TimeZoneHelper.ToVenezuelaTime(cutoffUtc)
            .ToString("dd/MM/yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture);
    }

    public ObservableCollection<ClosureDetailRow> DetailRows { get; } = new();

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
    /// Residual 8.187-8.188: conteo fisico USD opcional. Se guarda como texto para distinguir
    /// "vacio" (sin conteo, contrato previo) de "0.00" (conteo en cero), algo que un decimal no
    /// puede expresar con el binding actual de la vista.
    /// </summary>
    private string _actualClosingBalanceUsdText = string.Empty;
    public string ActualClosingBalanceUsdText
    {
        get => _actualClosingBalanceUsdText;
        set
        {
            if (SetProperty(ref _actualClosingBalanceUsdText, value))
            {
                OnPropertyChanged(nameof(HasUsdCountInput));
            }
        }
    }

    public bool HasUsdCountInput => !string.IsNullOrWhiteSpace(ActualClosingBalanceUsdText);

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
                OnPropertyChanged(nameof(HasUsdClosureResult));
                OnPropertyChanged(nameof(ShowUsdReconciliation));
                OnPropertyChanged(nameof(ExpectedClosingBalanceUsdDisplay));
                OnPropertyChanged(nameof(DifferenceUsdDisplay));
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

    /// <summary>
    /// Interpreta el conteo USD: vacio = sin conteo (null), texto invalido o negativo = error de
    /// validacion. Reutiliza el parser tolerante del Core (es-VE/internacional).
    /// </summary>
    public bool TryGetActualClosingBalanceUsd(out decimal? amount, out string? error)
    {
        amount = null;
        error = null;

        if (string.IsNullOrWhiteSpace(ActualClosingBalanceUsdText))
        {
            if (HasUsdActivity)
            {
                error = $"Debe ingresar el conteo físico {CurrencyDisplay.PrimaryCurrencyCode}: se recibieron pagos por ese método durante la jornada.";
                return false;
            }

            return true;
        }

        if (!FlexibleDecimalParser.TryParse(ActualClosingBalanceUsdText, out decimal parsed))
        {
            error = HasUsdActivity
                ? $"Ingrese un conteo {CurrencyDisplay.PrimaryCurrencyCode} válido."
                : $"Ingrese un conteo {CurrencyDisplay.PrimaryCurrencyCode} válido o deje el campo vacío.";
            return false;
        }

        if (parsed < 0m)
        {
            error = $"El conteo de efectivo {CurrencyDisplay.PrimaryCurrencyCode} no puede ser negativo.";
            return false;
        }

        amount = Math.Round(parsed, 4, MidpointRounding.AwayFromZero);
        return true;
    }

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
    public string DifferenceStatusLabel => TotalDifferenceBsS > 0
        ? $"SOBRANTE EN CAJA (+{CurrencyDisplay.Number(TotalDifferenceBsS)} {CurrencyDisplay.LocalCurrencySymbol})"
        : (TotalDifferenceBsS < 0 ? $"FALTANTE EN CAJA ({CurrencyDisplay.Number(TotalDifferenceBsS)} {CurrencyDisplay.LocalCurrencySymbol})" : "CUADRADO EXACTO");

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

    public int PaymentMethodCount => DetailRows.Count;

    public int DeclaredMethodCount => DetailRows.Count(r => r.ActualAmountBsS != 0m);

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
            }
        }
    }

    private bool _isSaved;
    public bool IsSaved
    {
        get => _isSaved;
        set => SetProperty(ref _isSaved, value);
    }

    private void RecalculateTotals()
    {
        TotalExpectedBsS = DetailRows.Sum(r => r.ExpectedAmountBsS);
        TotalActualBsS = DetailRows.Sum(r => r.ActualAmountBsS);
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
    }

    [RelayCommand]
    private void EqualizeAll()
    {
        if (!CanEqualize) return;

        foreach (var row in DetailRows)
        {
            row.ActualAmountBsS = row.ExpectedAmountBsS;
        }

        RecalculateTotals();
    }

    [RelayCommand]
    private void EqualizeRow(ClosureDetailRow? row)
    {
        if (row is null || IsBlindClosing) return;

        row.ActualAmountBsS = row.ExpectedAmountBsS;
    }

    [RelayCommand]
    public async Task LoadExpectedTotalsAsync()
    {
        if (UserSession != null && !UserSession.IsLoggedIn) return;

        IsLoading = true;
        IsSaved = false;
        try
        {
            await EnsureInvoicingSettingsLoadedAsync();

            DateTime? cutoffUtc = null;
            if (ShowClosureCutoff)
            {
                if (!TryGetClosureCutoffUtc(out var selectedCutoffUtc, out string? cutoffError))
                {
                    _dialogService.ShowWarning("Hora de corte", cutoffError ?? "Ingrese una hora de corte válida.");
                    return;
                }

                cutoffUtc = selectedCutoffUtc;
            }

            // Solo se declaran montos para los metodos empleados en la jornada. El endpoint
            // devuelve todos los metodos activos (incluidos los de esperado cero) para la
            // auditoria; la UI de arqueo se limita a los que tuvieron movimiento real.
            var totals = (await _closureService.GetExpectedTotalsAsync(DateTime.UtcNow, cutoffUtc))
                .Where(t => t.ExpectedAmountBsS != 0m)
                .ToList();

            DetailRows.Clear();
            foreach (var t in totals)
            {
                DetailRows.Add(new ClosureDetailRow(
                    t.PaymentMethodId,
                    t.PaymentMethodName,
                    t.ExpectedAmountBsS,
                    RecalculateTotals,
                    t.PaymentMethodCurrency));
            }

            // El bloque USD solo existe si el metodo USD tuvo actividad en la jornada. Al
            // ocultarse, cualquier conteo residual de una carga anterior no debe viajar al cierre.
            if (!HasUsdActivity)
            {
                ActualClosingBalanceUsdText = string.Empty;
            }

            RecalculateTotals();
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
            _dialogService.ShowError("Error", $"Error al cargar totales esperados: {ex.Message}");
        }
        finally
        {
            IsLoading = false;
        }
    }

    private string BuildConfirmationMessage(decimal? actualClosingBalanceUsd)
    {
        var userName = UserSession?.CurrentUser?.Name ?? UserSession?.CurrentUser?.Cedula ?? "Usuario";
        var dateStr = SelectedCutoffDisplay();

        if (IsBlindClosing)
        {
            // Cashier Mode (Blind) - ONLY DECLARED AMOUNTS
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("=== RESUMEN DE ARQUEO A CIEGAS ===");
            sb.AppendLine($"Fecha: {dateStr}");
            sb.AppendLine($"Cajero: {userName}");
            sb.AppendLine();
            sb.AppendLine("DESGLOSE DE MONTOS DECLARADOS:");
            foreach (var row in DetailRows)
            {
                sb.AppendLine($"• {row.PaymentMethodName}: {CurrencyDisplay.FormatSecondary(row.ActualAmountBsS)}");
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
                sb.AppendLine($"    Esperado:  {CurrencyDisplay.FormatSecondary(row.ExpectedAmountBsS)}");
                sb.AppendLine($"    Declarado: {CurrencyDisplay.FormatSecondary(row.ActualAmountBsS)}");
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
        var message = $"Cierre diario procesado y guardado exitosamente. Comprobantes guardados automáticamente en Descargas y en Documentos\\Registro de cierres.\n\nLos acumuladores de ingresos y egresos han sido reiniciados a {CurrencyDisplay.FormatSecondary(0m)} para el nuevo turno.";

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

    [RelayCommand]
    private async Task ConfirmClosure()
    {
        if (!DetailRows.Any())
        {
            _dialogService.ShowWarning("Advertencia", "No hay datos de métodos de pago para procesar el cierre.");
            return;
        }

        if (!TryGetActualClosingBalanceUsd(out decimal? actualClosingBalanceUsd, out string? usdError))
        {
            _dialogService.ShowWarning(
                "Advertencia",
                usdError ?? $"Ingrese un conteo {CurrencyDisplay.PrimaryCurrencyCode} válido o deje el campo vacío.");
            return;
        }

        DateTime? cutoffUtc = null;
        if (ShowClosureCutoff)
        {
            if (!TryGetClosureCutoffUtc(out var selectedCutoffUtc, out string? cutoffError))
            {
                _dialogService.ShowWarning("Hora de corte", cutoffError ?? "Ingrese una hora de corte válida.");
                return;
            }

            cutoffUtc = selectedCutoffUtc;
        }

        string confirmMessage = BuildConfirmationMessage(actualClosingBalanceUsd);
        string dialogTitle = IsBlindClosing ? "Confirmar Arqueo a Ciegas" : "Confirmar Cierre Diario (Admin)";

        bool confirmed = _dialogService.ShowConfirm(dialogTitle, confirmMessage);
        if (!confirmed) return;

        IsLoading = true;
        try
        {
            var request = new Services.CreateClosureRequest
            {
                ClosureDate = cutoffUtc ?? DateTime.UtcNow,
                UserId = UserSession?.CurrentUser?.Name ?? UserSession?.CurrentUser?.Cedula ?? "Admin",
                Observation = Observation,
                ActualClosingBalanceUsd = actualClosingBalanceUsd,
                Details = DetailRows.Select(r => new Services.CreateClosureDetailRequest
                {
                    PaymentMethodId = r.PaymentMethodId,
                    PaymentMethodName = r.PaymentMethodName,
                    ExpectedAmountBsS = r.ExpectedAmountBsS,
                    ActualAmountBsS = r.ActualAmountBsS
                }).ToList()
            };

            LastCreatedClosure = await _closureService.CreateClosureAsync(request);
            IsSaved = true;
            CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default.Send(new Desktop.Client.Messages.ShiftClosedMessage());
            _dialogService.ShowInfo("Éxito de Cierre", BuildSuccessMessage());
            await LoadExpectedTotalsAsync();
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

    [RelayCommand]
    private async Task ExportClosureReceiptAsync()
    {
        if (!DetailRows.Any())
        {
            _dialogService.ShowWarning("Advertencia", "No hay datos de cierre para exportar.");
            return;
        }

        var userName = UserSession?.CurrentUser?.Name ?? UserSession?.CurrentUser?.Cedula ?? "Usuario";
        var localNow = LocalClosureNow();
        var dateStr = localNow.ToString("dd/MM/yyyy HH:mm:ss");

        var sb = new System.Text.StringBuilder();
        if (IsBlindClosing)
        {
            sb.AppendLine("=========================================");
            sb.AppendLine("      COMPROBANTE DE ARQUEO A CIEGAS     ");
            sb.AppendLine("=========================================");
            sb.AppendLine($"Fecha/Hora: {dateStr}");
            sb.AppendLine($"Cajero:     {userName}");
            sb.AppendLine("-----------------------------------------");
            sb.AppendLine("MÉTODOS DE PAGO DECLARADOS:");
            foreach (var row in DetailRows)
            {
                sb.AppendLine($"  {row.PaymentMethodName,-22} {CurrencyDisplay.FormatSecondary(row.ActualAmountBsS),10}");
            }
            sb.AppendLine("-----------------------------------------");
            sb.AppendLine($"TOTAL DECLARADO:         {CurrencyDisplay.FormatSecondary(TotalActualBsS),10}");
            if (!string.IsNullOrWhiteSpace(Observation))
            {
                sb.AppendLine($"Notas: {Observation}");
            }
            sb.AppendLine("=========================================");
        }
        else
        {
            sb.AppendLine("=========================================");
            sb.AppendLine(" COMPROBANTE DE CIERRE Y AUDITORÍA DE CAJA ");
            sb.AppendLine("=========================================");
            sb.AppendLine($"Fecha/Hora:    {dateStr}");
            sb.AppendLine($"Administrador: {userName}");
            sb.AppendLine("-----------------------------------------");
            sb.AppendLine("DETALLE DE ARQUEO DE MÉTODOS DE PAGO:");
            foreach (var row in DetailRows)
            {
                sb.AppendLine($"  {row.PaymentMethodName}");
                sb.AppendLine($"    Declarado: {CurrencyDisplay.FormatSecondary(row.ActualAmountBsS)} | Esperado: {CurrencyDisplay.FormatSecondary(row.ExpectedAmountBsS)} | Dif: {CurrencyDisplay.FormatSecondary(row.DifferenceBsS)}");
            }
            sb.AppendLine("-----------------------------------------");
            sb.AppendLine($"TOTAL DECLARADO:  {CurrencyDisplay.FormatSecondary(TotalActualBsS),10}");
            sb.AppendLine($"TOTAL ESPERADO:   {CurrencyDisplay.FormatSecondary(TotalExpectedBsS),10}");
            sb.AppendLine($"DIFERENCIA TOTAL: {CurrencyDisplay.FormatSecondary(TotalDifferenceBsS),10}");
            sb.AppendLine($"ESTADO DE CAJA:   {DifferenceStatusLabel}");
            if (!string.IsNullOrWhiteSpace(Observation))
            {
                sb.AppendLine($"Notas: {Observation}");
            }
            sb.AppendLine("=========================================");
        }

        try
        {
            var savePath = _filePicker.PickSaveFilePath(
                "Guardar Comprobante de Cierre",
                "Archivo de Texto (*.txt)|*.txt",
                $"Comprobante_Cierre_{localNow:yyyyMMdd_HHmmss}.txt");

            if (!string.IsNullOrEmpty(savePath))
            {
                await System.IO.File.WriteAllTextAsync(savePath, sb.ToString());
                _dialogService.ShowInfo("Comprobante Guardado", $"El comprobante se guardó correctamente en:\n{savePath}");
            }
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Error de Exportación", $"No se pudo guardar el comprobante: {ex.Message}");
        }
    }
}
