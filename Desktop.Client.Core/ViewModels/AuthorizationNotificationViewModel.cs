using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Common;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

/// <summary>8.150 (T10, design D7): solicitud pendiente en la cola admin del WPF.</summary>
public sealed class AuthorizationNotificationItem
{
    public int RequestId { get; init; }

    public string? ActionType { get; init; }

    public int? SaleId { get; init; }

    public string? RequestedByName { get; init; }

    public string? Terminal { get; init; }

    public DateTimeOffset? CreatedAt { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Contexto JSON clonado para renderizar el detalle financiero estructurado sin depender del buffer de red.</summary>
    public JsonElement? Context { get; init; }

    /// <summary>Mensaje enriquecido ya armado (plantilla D7) al momento de encolar.</summary>
    public string Message { get; init; } = string.Empty;
}

/// <summary>Nivel visual de urgencia del semáforo de cuenta regresiva.</summary>
public enum AuthorizationCountdownUrgency
{
    Normal,
    Warning,
    Critical
}

/// <summary>Métrica financiera destacada dentro de la tarjeta de detalle estructurado.</summary>
public sealed record AuthorizationMetricItem(string Label, string Value);

/// <summary>Línea secundaria de metadato dentro de la tarjeta de detalle estructurado.</summary>
public sealed record AuthorizationDetailLine(string Label, string Value);

/// <summary>Modelo estructurado de presentación para la tarjeta financiera del modal (paridad 1:1 Web).</summary>
public sealed record AuthorizationDetailModel(
    string? PrimaryHeading,
    string? PrimaryBadgeText,
    string? PrimaryBadgeBgHex,
    string? PrimaryBadgeFgHex,
    string? SecondaryHeading,
    IReadOnlyList<AuthorizationDetailLine> MetadataLines,
    IReadOnlyList<AuthorizationMetricItem> Metrics,
    string? FooterCalloutText,
    string? FooterCalloutBgHex,
    string? FooterCalloutFgHex,
    string? FallbackMessage)
{
    public bool HasStructuredContent => string.IsNullOrWhiteSpace(FallbackMessage);
    public bool HasMetadataLines => MetadataLines.Count > 0;
    public bool HasMetrics => Metrics.Count > 0;

    /// <summary>Comparativa base vs manual solicitado; null conserva el render legacy.</summary>
    public ManualPriceComparisonDisplay? PriceComparison { get; init; }

    public bool HasPriceComparison => PriceComparison is not null;

    /// <summary>Las métricas de precio solicitado se ocultan cuando la comparativa las reemplaza.</summary>
    public bool ShowMetrics => HasMetrics && !HasPriceComparison;

    public static AuthorizationDetailModel FromFallback(string message) => new(
        PrimaryHeading: null,
        PrimaryBadgeText: null,
        PrimaryBadgeBgHex: null,
        PrimaryBadgeFgHex: null,
        SecondaryHeading: null,
        MetadataLines: Array.Empty<AuthorizationDetailLine>(),
        Metrics: Array.Empty<AuthorizationMetricItem>(),
        FooterCalloutText: null,
        FooterCalloutBgHex: null,
        FooterCalloutFgHex: null,
        FallbackMessage: message);
}

/// <summary>
/// 8.150 (T10, design D7): cola de notificaciones admin (Admin/Manager) del WPF, paridad con T8
/// Web. Escucha los eventos del hub, muestra una solicitud a la vez con badge de pendientes,
/// resuelve con aprobar/rechazar + motivo opcional y cierra silenciosamente cuando la resolucion
/// es propia. Los avisos de carrera/expiracion son el mensaje exacto de la spec, prefiriendo el
/// mensaje del servidor. Todos los cambios de estado se marshalean al dispatcher de UI.
/// </summary>
public partial class AuthorizationNotificationViewModel : ObservableObject, IDisposable
{
    public const string TitleMessage = "Solicitud de autorización";
    public const string ApproveMessage = "Aprobar";
    public const string RejectMessage = "Rechazar";
    public const string ReasonLabel = "Motivo (opcional)";
    public const string TerminalLabel = "Terminal";
    public const string RemainingTimeLabel = "Tiempo restante";
    public const string ExpiredNoticeMessage = "Solicitud expirada.";
    public const string PendingCountLabel = "solicitudes pendientes";
    public const string DismissMessage = "Cerrar";
    public const string ResolveFailedMessage = "No se pudo resolver la solicitud de autorización.";
    public const string FallbackResolverName = "otro usuario";
    public const string DefaultActionLabel = "una acción protegida";
    public const string ManualPriceOverrideActionLabel = "modificar el precio manual";

    /// <summary>Quick win 8.188 (Paso 13): etiqueta espanola del gasto de caja chica en supervision.</summary>
    public const string PettyCashExpenseActionLabel = "un gasto de caja chica";

    /// <summary>Fase 1 (Anticipos): etiqueta de devolución en efectivo exclusiva de Administrador.</summary>
    public const string CustomerAdvanceRefundActionLabel = "devolver efectivo de un anticipo";

    /// <summary>Fase 2 (Devoluciones): etiqueta de devolución de venta autorizable por Supervisor.</summary>
    public const string SalesReturnActionLabel = "procesar una devolución de venta";

    /// <summary>Lote 10 (S9): etiqueta del sobregiro de crédito.</summary>
    public const string CreditOverLimitActionLabel = "exceder el crédito disponible del cliente";

    /// <summary>Lote 10 (S9): tope de la cola en memoria para sesiones prolongadas.</summary>
    public const int MaxPendingRequests = 100;

    public const string CancelledNoticeMessage = "Solicitud cancelada por el cajero.";

    /// <summary>8.151 (W3, R7/design D4d): tope del set own-resolved, espejo de MAX_OWN_RESOLVED_IDS (W2).</summary>
    public const int MaxOwnResolvedRequestIds = 50;

    internal static readonly TimeSpan CountdownInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>8.151 (W3, R7/design D4d): conserva solo los ids mas recientes; espejo de pruneOwnResolvedIds (W2).</summary>
    public static void PruneOwnResolvedRequestIds(List<int> ids, int maxSize = MaxOwnResolvedRequestIds)
    {
        ArgumentNullException.ThrowIfNull(ids);

        if (ids.Count > maxSize)
        {
            ids.RemoveRange(0, ids.Count - maxSize);
        }
    }

    private readonly IAuthorizationHubService _hubService;
    private readonly IDispatcherInvoker _dispatcherInvoker;
    private readonly IAuthorizationCountdownTimer _countdownTimer;
    private readonly Func<DateTimeOffset> _utcNow;

    // Lista ordenada: la poda conserva los ids mas recientes igual que el Set de JS (W2).
    private readonly List<int> _ownResolvedRequestIds = new();

    private int _pendingResolutionRequestId;
    private int _selectedQueueIndex;
    private int _isActive;
    private int _isDisposed;

    public AuthorizationNotificationViewModel(
        IAuthorizationHubService hubService,
        IDispatcherInvoker? dispatcherInvoker = null,
        IAuthorizationCountdownTimer? countdownTimer = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        ArgumentNullException.ThrowIfNull(hubService);

        _hubService = hubService;
        _dispatcherInvoker = dispatcherInvoker ?? new InlineDispatcherInvoker();
        _countdownTimer = countdownTimer ?? new ThreadingAuthorizationCountdownTimer();
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>Cambios estructurales de cola/aviso; lo usa el host para abrir/cerrar el modal.</summary>
    public event EventHandler? StateChanged;

    public ObservableCollection<AuthorizationNotificationItem> PendingRequests { get; } = new();

    public bool IsActive => Volatile.Read(ref _isActive) != 0;

    public bool HasPendingNotifications => PendingRequests.Count > 0;

    public int QueuedCount => PendingRequests.Count;

    public bool ShowQueueBadge => PendingRequests.Count > 1;

    public string QueueBadgeText => $"{PendingRequests.Count} {PendingCountLabel}";

    public int SelectedQueueIndex => PendingRequests.Count == 0
        ? 0
        : Math.Clamp(_selectedQueueIndex, 0, PendingRequests.Count - 1);

    public string QueuePositionText => PendingRequests.Count > 0
        ? $"{SelectedQueueIndex + 1} de {PendingRequests.Count}"
        : string.Empty;

    public AuthorizationNotificationItem? CurrentRequest => PendingRequests.Count > 0
        ? PendingRequests[SelectedQueueIndex]
        : null;

    public string CurrentMessage => CurrentRequest?.Message ?? string.Empty;

    public string CurrentTerminalDisplay => CurrentRequest?.Terminal ?? string.Empty;

    public string CurrentCashierDisplay => string.IsNullOrWhiteSpace(CurrentRequest?.RequestedByName)
        ? "Sin especificar"
        : CurrentRequest!.RequestedByName!;

    public string CurrentReferenceDisplay => BuildReferenceDisplay(CurrentRequest);

    public string CurrentActionTitle => GetActionVisual(CurrentRequest?.ActionType).Title;

    public string CurrentActionIconKind => GetActionVisual(CurrentRequest?.ActionType).IconKind;

    public string CurrentActionAccentHex => GetActionVisual(CurrentRequest?.ActionType).AccentHex;

    public string CurrentActionBackgroundHex => GetActionVisual(CurrentRequest?.ActionType).BackgroundHex;

    public string CurrentActionBorderHex => GetActionVisual(CurrentRequest?.ActionType).BorderHex;

    public AuthorizationDetailModel CurrentDetail => BuildStructuredDetail(CurrentRequest);

    public string RemainingTimeDisplay => $"{RemainingSeconds / 60:00}:{RemainingSeconds % 60:00}";

    public AuthorizationCountdownUrgency CountdownUrgency => RemainingSeconds > 30
        ? AuthorizationCountdownUrgency.Normal
        : RemainingSeconds >= 15
            ? AuthorizationCountdownUrgency.Warning
            : AuthorizationCountdownUrgency.Critical;

    public string CountdownBackgroundHex => CountdownUrgency switch
    {
        AuthorizationCountdownUrgency.Normal => "#ECFDF5",
        AuthorizationCountdownUrgency.Warning => "#FFFBEB",
        _ => "#FEF2F2"
    };

    public string CountdownForegroundHex => CountdownUrgency switch
    {
        AuthorizationCountdownUrgency.Normal => "#047857",
        AuthorizationCountdownUrgency.Warning => "#B45309",
        _ => "#DC2626"
    };

    public string CountdownBorderHex => CountdownUrgency switch
    {
        AuthorizationCountdownUrgency.Normal => "#A7F3D0",
        AuthorizationCountdownUrgency.Warning => "#FDE68A",
        _ => "#FECACA"
    };

    public string CountdownProgressBrushHex => CountdownUrgency switch
    {
        AuthorizationCountdownUrgency.Normal => "#059669",
        AuthorizationCountdownUrgency.Warning => "#D97706",
        _ => "#DC2626"
    };

    public bool ShowDismissButton => !HasPendingNotifications && Notice != null;

    public bool ShowResolutionPanel => HasPendingNotifications;

    public bool IsNotSubmitting => !IsSubmitting;

    [ObservableProperty]
    private int _remainingSeconds;

    [ObservableProperty]
    private double _countdownProgressPercent;

    [ObservableProperty]
    private string _reason = string.Empty;

    [ObservableProperty]
    private string? _notice;

    [ObservableProperty]
    private string _resolveError = string.Empty;

    [ObservableProperty]
    private bool _isSubmitting;

    /// <summary>8.150 (T10): activa la escucha del hub solo durante sesiones elevadas.</summary>
    public void Activate()
    {
        if (Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }

        if (Interlocked.Exchange(ref _isActive, 1) != 0)
        {
            return;
        }

        _hubService.AuthorizationRequested += OnRequested;
        _hubService.AuthorizationResolved += OnResolved;
        _hubService.AuthorizationExpired += OnExpired;
        _hubService.Reconnected += OnReconnected;
        CurrencyDisplay.ProfileChanged += OnCurrencyProfileChanged;
    }

    /// <summary>8.150 (T10): desactiva la escucha y descarta la cola (p. ej. logout o cambio de rol).</summary>
    public void Deactivate()
    {
        if (Interlocked.Exchange(ref _isActive, 0) == 0)
        {
            return;
        }

        _hubService.AuthorizationRequested -= OnRequested;
        _hubService.AuthorizationResolved -= OnResolved;
        _hubService.AuthorizationExpired -= OnExpired;
        _hubService.Reconnected -= OnReconnected;
        CurrencyDisplay.ProfileChanged -= OnCurrencyProfileChanged;

        _countdownTimer.Stop();
        PendingRequests.Clear();
        _selectedQueueIndex = 0;
        Volatile.Write(ref _pendingResolutionRequestId, 0);
        _ownResolvedRequestIds.Clear();
        Notice = null;
        ResolveError = string.Empty;
        Reason = string.Empty;
        RemainingSeconds = 0;
        CountdownProgressPercent = 0;
        RaiseHeadProperties();
        RaiseStateChanged();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
        {
            return;
        }

        Deactivate();
        _countdownTimer.Dispose();
        StateChanged = null;
    }

    [RelayCommand(CanExecute = nameof(CanResolve))]
    private Task ApproveAsync() => ResolveCurrentAsync(approved: true, reason: null);

    [RelayCommand(CanExecute = nameof(CanResolve))]
    private Task RejectAsync() => ResolveCurrentAsync(approved: false, reason: NormalizeReason());

    [RelayCommand(CanExecute = nameof(CanDismissNotice))]
    private void DismissNotice() => Notice = null;

    [RelayCommand(CanExecute = nameof(CanSelectPreviousRequest))]
    private void PreviousRequest() => SelectQueueIndex(_selectedQueueIndex - 1);

    [RelayCommand(CanExecute = nameof(CanSelectNextRequest))]
    private void NextRequest() => SelectQueueIndex(_selectedQueueIndex + 1);

    private bool CanResolve => HasPendingNotifications && !IsSubmitting;

    private bool CanDismissNotice => Notice != null;

    private bool CanSelectPreviousRequest => PendingRequests.Count > 1 && SelectedQueueIndex > 0 && !IsSubmitting;

    private bool CanSelectNextRequest => PendingRequests.Count > 1 && SelectedQueueIndex < PendingRequests.Count - 1 && !IsSubmitting;

    private void SelectQueueIndex(int targetIndex)
    {
        if (PendingRequests.Count == 0 || IsSubmitting)
        {
            return;
        }

        var clamped = Math.Clamp(targetIndex, 0, PendingRequests.Count - 1);
        if (clamped == _selectedQueueIndex)
        {
            return;
        }

        _selectedQueueIndex = clamped;
        Reason = string.Empty;
        ResolveError = string.Empty;
        RefreshCountdown();
        RaiseHeadProperties();
    }

    /// <summary>8.150 (T10): mensaje D7 exacto con cajero, accion, factura y detalle del contexto.</summary>
    public static string BuildNotificationMessage(AuthorizationRequestedPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);

        var cashier = string.IsNullOrWhiteSpace(payload.RequestedByName) ? null : payload.RequestedByName;
        var subject = cashier is null ? "Un cajero" : $"El cajero {cashier}";
        var action = BuildActionLabel(payload.ActionType);
        var saleClause = payload.SaleId.HasValue ? $" en la Factura #{payload.SaleId.Value}" : string.Empty;
        var baseMessage = $"{subject} solicita autorización para {action}{saleClause}.";
        var detail = BuildContextDetail(payload.Context);
        return detail.Length == 0 ? baseMessage : $"{baseMessage} {detail}";
    }

    /// <summary>8.150 (T10, spec S4): formato exacto "Esta solicitud ya fue resuelta por {resolverName}.".</summary>
    public static string BuildAlreadyResolvedMessage(string? resolverName)
        => $"Esta solicitud ya fue resuelta por {(string.IsNullOrWhiteSpace(resolverName) ? FallbackResolverName : resolverName)}.";

    public static string BuildActionLabel(string? actionType)
    {
        if (string.IsNullOrWhiteSpace(actionType))
        {
            return DefaultActionLabel;
        }

        return string.Equals(actionType, "ManualPriceOverride", StringComparison.OrdinalIgnoreCase)
            ? ManualPriceOverrideActionLabel
            : string.Equals(actionType, "PettyCashExpense", StringComparison.OrdinalIgnoreCase)
                ? PettyCashExpenseActionLabel
                : string.Equals(actionType, "CustomerAdvanceRefund", StringComparison.OrdinalIgnoreCase)
                    ? CustomerAdvanceRefundActionLabel
                    : string.Equals(actionType, "SalesReturn", StringComparison.OrdinalIgnoreCase)
                        ? SalesReturnActionLabel
                        : string.Equals(actionType, "CreditOverLimit", StringComparison.OrdinalIgnoreCase)
                            ? CreditOverLimitActionLabel
                            : actionType;
    }

    /// <summary>8.150 (T10): detalle de presentacion del contexto (nunca se hashea, design D3).</summary>
    public static string BuildContextDetail(JsonElement? context)
    {
        if (context is not { } element || element.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        if (TryGetString(element, "productName", out var productName) && !string.IsNullOrWhiteSpace(productName))
        {
            var quantitySuffix = TryGetDecimal(element, "quantity", out var quantity)
                ? $" × {quantity.ToString("0.###", CultureInfo.InvariantCulture)}"
                : string.Empty;
            parts.Add($"Producto: {productName}{quantitySuffix}");
        }

        if (TryGetDecimal(element, "customUnitPriceUsd", out var usd))
        {
            parts.Add($"Precio USD: $ {usd.ToString("0.00", CultureInfo.InvariantCulture)}");
        }

        if (TryGetDecimal(element, "customUnitPriceLocal", out var local))
        {
            parts.Add($"Precio Bs.S: {local.ToString("0.00", CultureInfo.InvariantCulture)}");
        }

        if (TryGetString(element, "customerName", out var custName) && !string.IsNullOrWhiteSpace(custName))
        {
            parts.Add($"Cliente: {custName}");
        }

        if (TryGetString(element, "currency", out var advCurr) && TryGetDecimal(element, "amount", out var advAmt))
        {
            string sym = string.Equals(advCurr, "USD", StringComparison.OrdinalIgnoreCase) ? "$" : "Bs.S";
            parts.Add($"Retiro: {sym} {advAmt.ToString("0.00", CultureInfo.InvariantCulture)}");
        }

        // Lote 10 (S9): caja chica (sesion, categoria, beneficiario, concepto, anulacion y ambos
        // montos). El contexto del backend usa `currency` numerico, por eso no cae en "Retiro".
        if (TryGetInt(element, "sessionId", out var sessionId))
        {
            parts.Add($"Sesión #{sessionId}");
            if (TryGetInt(element, "category", out var categoryValue)
                && Enum.IsDefined(typeof(PettyCashCategoryClient), categoryValue))
            {
                parts.Add(PettyCashLabels.Category((PettyCashCategoryClient)categoryValue));
            }
            if (TryGetString(element, "beneficiary", out var beneficiary) && !string.IsNullOrWhiteSpace(beneficiary))
            {
                parts.Add($"Beneficiario: {beneficiary}");
            }
            if (TryGetString(element, "concept", out var concept) && !string.IsNullOrWhiteSpace(concept))
            {
                parts.Add($"Concepto: {concept}");
            }
            if (TryGetBool(element, "isCancellation", out var isCancellation) && isCancellation)
            {
                parts.Add("Anulación de gasto");
            }

            var pettyAmounts = new List<string>();
            if (TryGetDecimal(element, "amountBsS", out var pettyBsS))
            {
                pettyAmounts.Add($"Bs.S {pettyBsS.ToString("0.00", CultureInfo.InvariantCulture)}");
            }
            if (TryGetDecimal(element, "amountUsd", out var pettyUsd))
            {
                pettyAmounts.Add($"$ {pettyUsd.ToString("0.00", CultureInfo.InvariantCulture)}");
            }
            if (pettyAmounts.Count > 0)
            {
                parts.Add(string.Join(" / ", pettyAmounts));
            }
        }

        // Lote 10 (S9): sobregiro de credito con financiado y disponible.
        if (TryGetDecimal(element, "financedUSD", out var financed))
        {
            parts.Add($"Financiado: $ {financed.ToString("0.00", CultureInfo.InvariantCulture)}");
        }
        if (TryGetDecimal(element, "availableCreditUSD", out var available))
        {
            parts.Add($"Disponible: $ {available.ToString("0.00", CultureInfo.InvariantCulture)}");
        }

        // Lote 10 (S9): el backend canónico emite `totalReturnedBsS`; `returnTotalBsS` queda
        // como fallback del contrato de solicitud usado por clientes previos.
        bool hasReturnTotal = TryGetDecimal(element, "totalReturnedBsS", out var retBsS)
            || TryGetDecimal(element, "returnTotalBsS", out retBsS);
        if (hasReturnTotal)
        {
            string resolution = TryGetInt(element, "resolutionType", out var resolutionType)
                ? resolutionType switch
                {
                    0 => "Saldo a Favor",
                    1 => "Cambio por Mercancía",
                    2 => "Reducción de deuda CxC",
                    _ => string.Empty
                }
                : string.Empty;
            parts.Add(string.IsNullOrEmpty(resolution)
                ? $"Devolución: Bs.S {retBsS.ToString("0.00", CultureInfo.InvariantCulture)}"
                : $"Devolución ({resolution}): Bs.S {retBsS.ToString("0.00", CultureInfo.InvariantCulture)}");

            if (TryGetString(element, "exchangePriceListType", out var priceList) && !string.IsNullOrWhiteSpace(priceList))
            {
                parts.Add($"Lista: {(string.Equals(priceList, "Wholesale", StringComparison.OrdinalIgnoreCase) ? "Mayorista" : "Detal")}");
            }

            if (TryGetProperty(element, "returnLines", out var linesElement) && linesElement.ValueKind == JsonValueKind.Array)
            {
                var lineDescriptions = new List<string>();
                foreach (var line in linesElement.EnumerateArray())
                {
                    if (!TryGetInt(line, "originalOrderItemId", out var lineId))
                    {
                        continue;
                    }

                    var quantities = new List<string>();
                    if (TryGetDecimal(line, "goodConditionQty", out var good) && good != 0m) quantities.Add($"{good.ToString("0.###", CultureInfo.InvariantCulture)} buena(s)");
                    if (TryGetDecimal(line, "damagedMermaQty", out var damaged) && damaged != 0m) quantities.Add($"{damaged.ToString("0.###", CultureInfo.InvariantCulture)} merma");
                    if (TryGetDecimal(line, "custodyReleasedQty", out var custody) && custody != 0m) quantities.Add($"{custody.ToString("0.###", CultureInfo.InvariantCulture)} custodia");
                    if (quantities.Count > 0)
                    {
                        lineDescriptions.Add($"Línea #{lineId}: {string.Join(", ", quantities)}");
                    }
                }

                if (lineDescriptions.Count > 0)
                {
                    parts.Add(string.Join("; ", lineDescriptions));
                }
            }

            if (TryGetProperty(element, "exchangeCustomPrices", out var customPricesElement)
                && customPricesElement.ValueKind == JsonValueKind.Array
                && customPricesElement.GetArrayLength() > 0)
            {
                parts.Add($"Precios manuales del cambio: {customPricesElement.GetArrayLength()}");
            }
        }

        return string.Join(". ", parts);
    }

    private async Task ResolveCurrentAsync(bool approved, string? reason)
    {
        if (Volatile.Read(ref _isDisposed) != 0 || Volatile.Read(ref _isActive) == 0)
        {
            return;
        }

        var current = CurrentRequest;
        if (current is null || IsSubmitting)
        {
            return;
        }

        var requestId = current.RequestId;
        Volatile.Write(ref _pendingResolutionRequestId, requestId);
        IsSubmitting = true;
        ResolveError = string.Empty;

        try
        {
            await _hubService.ResolveAuthorizationAsync(requestId, approved, reason);
            // Guard de resolucion propia (paridad Web ownResolvedRef): si el push del hub llega
            // despues de la respuesta, no debe mostrarse el aviso de carrera al propio resolutor.
            _ownResolvedRequestIds.Add(requestId);
            PruneOwnResolvedRequestIds(_ownResolvedRequestIds);
            RemoveRequest(requestId);
        }
        catch (AuthorizationHubException ex) when (ex.StatusCode is 409 or 404)
        {
            Notice = string.IsNullOrWhiteSpace(ex.Message) ? ResolveFailedMessage : ex.Message;
            RemoveRequest(requestId);
        }
        catch (Exception ex)
        {
            ResolveError = string.IsNullOrWhiteSpace(ex.Message) ? ResolveFailedMessage : ex.Message;
        }
        finally
        {
            Volatile.Write(ref _pendingResolutionRequestId, 0);
            IsSubmitting = false;
        }
    }

    private string? NormalizeReason()
    {
        var trimmed = (Reason ?? string.Empty).Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    private void OnRequested(object? sender, AuthorizationRequestedPayload payload)
        => _dispatcherInvoker.BeginInvoke(() => ApplyRequested(payload));

    private void ApplyRequested(AuthorizationRequestedPayload payload)
    {
        if (Volatile.Read(ref _isDisposed) != 0 || Volatile.Read(ref _isActive) == 0)
        {
            return;
        }

        if (payload.RequestId <= 0 || PendingRequests.Any(item => item.RequestId == payload.RequestId))
        {
            return;
        }

        // Lote 10 (S9): tope de la cola en memoria; una rafaga de solicitudes no puede crecer sin
        // limite durante una sesion larga (se descarta la nueva, preservando la que ya se muestra).
        if (PendingRequests.Count >= MaxPendingRequests)
        {
            return;
        }

        var wasEmpty = PendingRequests.Count == 0;
        PendingRequests.Add(new AuthorizationNotificationItem
        {
            RequestId = payload.RequestId,
            ActionType = payload.ActionType,
            SaleId = payload.SaleId,
            RequestedByName = payload.RequestedByName,
            Terminal = payload.Terminal,
            CreatedAt = payload.CreatedAt,
            ExpiresAt = payload.ExpiresAt,
            Context = payload.Context is { ValueKind: JsonValueKind.Object } ctx ? ctx.Clone() : null,
            Message = BuildNotificationMessage(payload)
        });

        if (wasEmpty)
        {
            _selectedQueueIndex = 0;
            Reason = string.Empty;
            ResolveError = string.Empty;
            _countdownTimer.Start(CountdownInterval, OnCountdownTick);
        }

        RefreshCountdown();
        RaiseHeadProperties();
        RaiseStateChanged();
    }

    private void OnResolved(object? sender, AuthorizationResolvedPayload payload)
        => _dispatcherInvoker.BeginInvoke(() => ApplyResolved(payload));

    private void ApplyResolved(AuthorizationResolvedPayload payload)
    {
        if (Volatile.Read(ref _isDisposed) != 0 || Volatile.Read(ref _isActive) == 0)
        {
            return;
        }

        var requestId = payload.RequestId;
        var ownResolvedIndex = _ownResolvedRequestIds.IndexOf(requestId);
        var isOwnResolution = Volatile.Read(ref _pendingResolutionRequestId) == requestId || ownResolvedIndex >= 0;
        if (ownResolvedIndex >= 0)
        {
            // Consumo del eco propio: la entrada no se acumula (W2/W3, design D4d).
            _ownResolvedRequestIds.RemoveAt(ownResolvedIndex);
        }

        if (!PendingRequests.Any(item => item.RequestId == requestId))
        {
            return;
        }

        // El aviso debe existir ANTES de que la cola quede vacia: el host cierra el modal cuando
        // no hay pendientes y no hay aviso, y el StateChanged de la remocion es el que dispara ese
        // cierre (si el aviso se asigna despues, el mensaje de carrera/expired nunca se muestra).
        if (!isOwnResolution)
        {
            // 8.151 (W3, R4-client): la cancelacion del cajero cierra con su nota exacta, jamas
            // con el mensaje de carrera, aunque el payload traiga resolvedByName.
            Notice = string.Equals(payload.Status, "Cancelled", StringComparison.OrdinalIgnoreCase)
                ? CancelledNoticeMessage
                : BuildAlreadyResolvedMessage(payload.ResolvedByName);
        }
        RemoveRequest(requestId);
    }

    private void OnExpired(object? sender, AuthorizationExpiredPayload payload)
        => _dispatcherInvoker.BeginInvoke(() => ApplyExpired(payload));

    private void ApplyExpired(AuthorizationExpiredPayload payload)
    {
        if (Volatile.Read(ref _isDisposed) != 0 || Volatile.Read(ref _isActive) == 0)
        {
            return;
        }

        if (!PendingRequests.Any(item => item.RequestId == payload.RequestId))
        {
            return;
        }

        Notice = ExpiredNoticeMessage;
        RemoveRequest(payload.RequestId);
    }

    private void OnReconnected(object? sender, EventArgs e)
        => _dispatcherInvoker.BeginInvoke(
            () => ReconcileQueueAsync().SafeFireAndForget("AuthorizationNotificationViewModel.ReconcileQueue"));

    /// <summary>
    /// 8.151 (W3, R6/design D4a): en cada reconexion re-sincroniza la cola completa por REST para
    /// cerrar los modales obsoletos (resuelto/expirado/cancelado) que se perdieron con el socket caido.
    /// </summary>
    private async Task ReconcileQueueAsync()
    {
        if (Volatile.Read(ref _isDisposed) != 0 || Volatile.Read(ref _isActive) == 0)
        {
            return;
        }

        var requestIds = PendingRequests.Select(item => item.RequestId).ToArray();
        foreach (var requestId in requestIds)
        {
            if (Volatile.Read(ref _isDisposed) != 0 || Volatile.Read(ref _isActive) == 0)
            {
                return;
            }

            AuthorizationStatusInfo? status;
            try
            {
                status = await _hubService.GetStatusAsync(requestId).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best-effort: un fallo de red deja la solicitud en cola para el proximo reconnect.
                continue;
            }

            if (Volatile.Read(ref _isDisposed) != 0 || Volatile.Read(ref _isActive) == 0)
            {
                return;
            }

            _dispatcherInvoker.BeginInvoke(() => ApplyReconciledStatus(requestId, status));
        }
    }

    private void ApplyReconciledStatus(int requestId, AuthorizationStatusInfo? status)
    {
        if (Volatile.Read(ref _isDisposed) != 0 || Volatile.Read(ref _isActive) == 0)
        {
            return;
        }

        // 404/estado ausente: la solicitud ya no existe; se cierra como expirada (paridad Web W2).
        if (status is null)
        {
            ApplyExpired(new AuthorizationExpiredPayload { RequestId = requestId, Status = "Expired" });
            return;
        }

        if (string.Equals(status.Status, "Approved", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status.Status, "Rejected", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status.Status, "Cancelled", StringComparison.OrdinalIgnoreCase))
        {
            ApplyResolved(new AuthorizationResolvedPayload
            {
                RequestId = requestId,
                Status = status.Status,
                ResolvedByName = status.ResolvedByName
            });
            return;
        }

        if (string.Equals(status.Status, "Expired", StringComparison.OrdinalIgnoreCase)
            || (status.ExpiresAt.HasValue && status.ExpiresAt.Value <= _utcNow()))
        {
            ApplyExpired(new AuthorizationExpiredPayload { RequestId = requestId, Status = "Expired" });
        }
    }

    private void OnCountdownTick()
    {
        _dispatcherInvoker.BeginInvoke(() =>
        {
            if (Volatile.Read(ref _isDisposed) != 0)
            {
                return;
            }

            DropExpired();
            RefreshCountdown();
        });
    }

    private void OnCurrencyProfileChanged()
        => _dispatcherInvoker.BeginInvoke(() =>
        {
            if (Volatile.Read(ref _isDisposed) != 0 || Volatile.Read(ref _isActive) == 0)
            {
                return;
            }

            OnPropertyChanged(nameof(CurrentDetail));
        });

    private void RefreshCountdown()
    {
        if (Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }

        var current = CurrentRequest;
        if (current is null)
        {
            RemainingSeconds = 0;
            CountdownProgressPercent = 0;
            return;
        }

        var expiresAt = current.ExpiresAt;
        if (!expiresAt.HasValue)
        {
            RemainingSeconds = 0;
            CountdownProgressPercent = 0;
            return;
        }

        // 8.151 (W3, R7/design D4c): piso, nunca techo: el display no muestra 00:01 con <1s vivo.
        var remaining = (expiresAt.Value - _utcNow()).TotalSeconds;
        RemainingSeconds = remaining <= 0 ? 0 : (int)Math.Floor(remaining);

        var totalLifetimeSeconds = current.CreatedAt.HasValue
            ? (expiresAt.Value - current.CreatedAt.Value).TotalSeconds
            : 60d;
        if (totalLifetimeSeconds <= 0d)
        {
            totalLifetimeSeconds = 60d;
        }

        CountdownProgressPercent = remaining <= 0d
            ? 0d
            : Math.Clamp((remaining / totalLifetimeSeconds) * 100d, 0d, 100d);
    }

    /// <summary>8.150 (T10): la expiracion local retira la solicitud vencida con el aviso breve.</summary>
    private void DropExpired()
    {
        var now = _utcNow();
        var previousCurrentId = CurrentRequest?.RequestId;
        var removed = false;
        for (var i = PendingRequests.Count - 1; i >= 0; i--)
        {
            var item = PendingRequests[i];
            if (item.ExpiresAt.HasValue && item.ExpiresAt.Value <= now)
            {
                PendingRequests.RemoveAt(i);
                removed = true;
            }
        }

        if (!removed)
        {
            return;
        }

        if (PendingRequests.Count == 0)
        {
            _selectedQueueIndex = 0;
            _countdownTimer.Stop();
            RemainingSeconds = 0;
            CountdownProgressPercent = 0;
        }
        else
        {
            var survivingIndex = previousCurrentId.HasValue
                ? IndexOfRequest(previousCurrentId.Value)
                : -1;
            if (survivingIndex >= 0)
            {
                _selectedQueueIndex = survivingIndex;
            }
            else
            {
                _selectedQueueIndex = Math.Clamp(_selectedQueueIndex, 0, PendingRequests.Count - 1);
                Reason = string.Empty;
                ResolveError = string.Empty;
            }
        }

        Notice = ExpiredNoticeMessage;
        RaiseHeadProperties();
        RaiseStateChanged();
    }

    private void RemoveRequest(int requestId)
    {
        var index = IndexOfRequest(requestId);
        if (index < 0)
        {
            return;
        }

        var wasCurrent = index == SelectedQueueIndex;
        PendingRequests.RemoveAt(index);

        if (PendingRequests.Count == 0)
        {
            _selectedQueueIndex = 0;
            _countdownTimer.Stop();
            RemainingSeconds = 0;
            CountdownProgressPercent = 0;
        }
        else
        {
            if (index < _selectedQueueIndex)
            {
                _selectedQueueIndex--;
            }
            else if (_selectedQueueIndex >= PendingRequests.Count)
            {
                _selectedQueueIndex = PendingRequests.Count - 1;
            }

            if (wasCurrent)
            {
                Reason = string.Empty;
                ResolveError = string.Empty;
                RefreshCountdown();
            }
        }

        RaiseHeadProperties();
        RaiseStateChanged();
    }

    private int IndexOfRequest(int requestId)
    {
        for (var i = 0; i < PendingRequests.Count; i++)
        {
            if (PendingRequests[i].RequestId == requestId)
            {
                return i;
            }
        }

        return -1;
    }

    private void RaiseHeadProperties()
    {
        OnPropertyChanged(nameof(SelectedQueueIndex));
        OnPropertyChanged(nameof(QueuePositionText));
        OnPropertyChanged(nameof(CurrentRequest));
        OnPropertyChanged(nameof(CurrentMessage));
        OnPropertyChanged(nameof(CurrentTerminalDisplay));
        OnPropertyChanged(nameof(CurrentCashierDisplay));
        OnPropertyChanged(nameof(CurrentReferenceDisplay));
        OnPropertyChanged(nameof(CurrentActionTitle));
        OnPropertyChanged(nameof(CurrentActionIconKind));
        OnPropertyChanged(nameof(CurrentActionAccentHex));
        OnPropertyChanged(nameof(CurrentActionBackgroundHex));
        OnPropertyChanged(nameof(CurrentActionBorderHex));
        OnPropertyChanged(nameof(CurrentDetail));
        OnPropertyChanged(nameof(HasPendingNotifications));
        OnPropertyChanged(nameof(QueuedCount));
        OnPropertyChanged(nameof(ShowQueueBadge));
        OnPropertyChanged(nameof(QueueBadgeText));
        OnPropertyChanged(nameof(ShowDismissButton));
        OnPropertyChanged(nameof(ShowResolutionPanel));
        ApproveCommand.NotifyCanExecuteChanged();
        RejectCommand.NotifyCanExecuteChanged();
        PreviousRequestCommand.NotifyCanExecuteChanged();
        NextRequestCommand.NotifyCanExecuteChanged();
    }

    private void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    partial void OnRemainingSecondsChanged(int value)
    {
        OnPropertyChanged(nameof(RemainingTimeDisplay));
        OnPropertyChanged(nameof(CountdownUrgency));
        OnPropertyChanged(nameof(CountdownBackgroundHex));
        OnPropertyChanged(nameof(CountdownForegroundHex));
        OnPropertyChanged(nameof(CountdownBorderHex));
        OnPropertyChanged(nameof(CountdownProgressBrushHex));
    }

    partial void OnNoticeChanged(string? value)
    {
        DismissNoticeCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ShowDismissButton));
        RaiseStateChanged();
    }

    partial void OnIsSubmittingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsNotSubmitting));
        ApproveCommand.NotifyCanExecuteChanged();
        RejectCommand.NotifyCanExecuteChanged();
        PreviousRequestCommand.NotifyCanExecuteChanged();
        NextRequestCommand.NotifyCanExecuteChanged();
    }

    private static bool TryGetString(JsonElement element, string name, out string? value)
    {
        value = null;
        if (TryGetProperty(element, name, out var property) && property.ValueKind == JsonValueKind.String)
        {
            value = property.GetString();
            return true;
        }

        return false;
    }

    private static bool TryGetDecimal(JsonElement element, string name, out decimal value)
    {
        value = 0m;
        if (!TryGetProperty(element, name, out var property))
        {
            return false;
        }

        if (property.ValueKind == JsonValueKind.Number && property.TryGetDecimal(out value))
        {
            return true;
        }

        return property.ValueKind == JsonValueKind.String
            && decimal.TryParse(property.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryGetInt(JsonElement element, string name, out int value)
    {
        value = 0;
        return TryGetProperty(element, name, out var property)
            && property.ValueKind == JsonValueKind.Number
            && property.TryGetInt32(out value);
    }

    private static bool TryGetBool(JsonElement element, string name, out bool value)
    {
        value = false;
        if (!TryGetProperty(element, name, out var property)
            || property.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return false;
        }

        value = property.GetBoolean();
        return true;
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value))
        {
            return true;
        }

        // El notificador del backend emite camelCase; se acepta PascalCase por robustez.
        var pascalName = char.ToUpperInvariant(name[0]) + name[1..];
        if (element.TryGetProperty(pascalName, out value))
        {
            return true;
        }

        value = default;
        return false;
    }

    private readonly record struct ActionVisualSpec(
        string Title,
        string IconKind,
        string AccentHex,
        string BackgroundHex,
        string BorderHex);

    private static ActionVisualSpec GetActionVisual(string? actionType)
    {
        if (string.Equals(actionType, "ManualPriceOverride", StringComparison.OrdinalIgnoreCase))
        {
            return new ActionVisualSpec("Precio Manual", "TagEditOutline", "#6D28D9", "#F5F3FF", "#DDD6FE");
        }

        if (string.Equals(actionType, "CreditOverLimit", StringComparison.OrdinalIgnoreCase))
        {
            return new ActionVisualSpec("Sobregiro de Crédito", "CreditCardOutline", "#B45309", "#FFFBEB", "#FDE68A");
        }

        if (string.Equals(actionType, "PettyCashExpense", StringComparison.OrdinalIgnoreCase))
        {
            return new ActionVisualSpec("Gasto de Caja Chica", "CashMinus", "#C2410C", "#FFF7ED", "#FED7AA");
        }

        if (string.Equals(actionType, "SalesReturn", StringComparison.OrdinalIgnoreCase))
        {
            return new ActionVisualSpec("Devolución / Cambio", "KeyboardReturn", "#1D4ED8", "#EFF6FF", "#BFDBFE");
        }

        if (string.Equals(actionType, "CustomerAdvanceRefund", StringComparison.OrdinalIgnoreCase))
        {
            return new ActionVisualSpec("Reembolso de Anticipo", "CashRefund", "#BE123C", "#FFF1F2", "#FECDD3");
        }

        return new ActionVisualSpec("Autorización", "ShieldAlertOutline", "#475569", "#F1F5F9", "#CBD5E1");
    }

    private static string BuildReferenceDisplay(AuthorizationNotificationItem? item)
    {
        if (item is null)
        {
            return string.Empty;
        }

        if (item.SaleId is > 0)
        {
            return $"Factura #{item.SaleId.Value}";
        }

        if (string.Equals(item.ActionType, "PettyCashExpense", StringComparison.OrdinalIgnoreCase)
            && item.Context is { ValueKind: JsonValueKind.Object } ctx
            && TryGetInt(ctx, "sessionId", out var sessionId)
            && sessionId > 0)
        {
            return $"Sesión #{sessionId}";
        }

        return string.Empty;
    }

    /// <summary>Construye la tarjeta financiera estructurada para las 5 acciones protegidas (paridad 1:1 Web).</summary>
    public static AuthorizationDetailModel BuildStructuredDetail(AuthorizationNotificationItem? item)
    {
        if (item is null)
        {
            return AuthorizationDetailModel.FromFallback(string.Empty);
        }

        if (item.Context is not { ValueKind: JsonValueKind.Object } element)
        {
            return AuthorizationDetailModel.FromFallback(item.Message);
        }

        AuthorizationDetailModel? model = null;
        if (string.Equals(item.ActionType, "ManualPriceOverride", StringComparison.OrdinalIgnoreCase))
        {
            model = BuildManualPriceOverrideDetail(element);
        }
        else if (string.Equals(item.ActionType, "CreditOverLimit", StringComparison.OrdinalIgnoreCase))
        {
            model = BuildCreditOverLimitDetail(element);
        }
        else if (string.Equals(item.ActionType, "PettyCashExpense", StringComparison.OrdinalIgnoreCase))
        {
            model = BuildPettyCashExpenseDetail(element);
        }
        else if (string.Equals(item.ActionType, "SalesReturn", StringComparison.OrdinalIgnoreCase))
        {
            model = BuildSalesReturnDetail(element);
        }
        else if (string.Equals(item.ActionType, "CustomerAdvanceRefund", StringComparison.OrdinalIgnoreCase))
        {
            model = BuildCustomerAdvanceRefundDetail(element);
        }

        return model ?? AuthorizationDetailModel.FromFallback(item.Message);
    }

    private static AuthorizationDetailModel? BuildManualPriceOverrideDetail(JsonElement element)
    {
        var hasProduct = TryGetString(element, "productName", out var productName) && !string.IsNullOrWhiteSpace(productName);
        var hasQty = TryGetDecimal(element, "quantity", out var quantity);
        var hasUsd = TryGetDecimal(element, "customUnitPriceUsd", out var usd);
        var hasLocal = TryGetDecimal(element, "customUnitPriceLocal", out var local);

        if (!hasProduct && !hasUsd && !hasLocal)
        {
            return null;
        }

        // Display-only resuelto por el backend; las solicitudes historicas sin base conservan el
        // detalle plano de metricas sin inventar montos.
        var comparison = ManualPriceComparisonDisplay.Create(
            TryGetDecimal(element, "basePriceUsd", out var baseUsd) ? baseUsd : null,
            TryGetDecimal(element, "basePriceLocal", out var baseLocal) ? baseLocal : null,
            hasUsd ? usd : null,
            hasLocal ? local : null);

        var metrics = new List<AuthorizationMetricItem>();
        if (hasUsd)
        {
            metrics.Add(new AuthorizationMetricItem(
                $"PRECIO {CurrencyDisplay.PrimaryCurrencyCode}",
                CurrencyDisplay.FormatPrimary(usd)));
        }

        if (!CurrencyDisplay.IsSingle && hasLocal)
        {
            metrics.Add(new AuthorizationMetricItem(
                $"PRECIO {CurrencyDisplay.LocalCurrencySymbol.ToUpperInvariant()}",
                CurrencyDisplay.FormatSecondary(local)));
        }
        else if (CurrencyDisplay.IsSingle && !hasUsd && hasLocal)
        {
            metrics.Add(new AuthorizationMetricItem(
                $"PRECIO {CurrencyDisplay.PrimaryCurrencyCode}",
                CurrencyDisplay.FormatPrimary(local)));
        }

        string? footerText = null;
        if (hasQty && quantity > 1m && (hasUsd || hasLocal))
        {
            var totals = new List<string>();
            if (hasUsd)
            {
                totals.Add(CurrencyDisplay.FormatPrimary(usd * quantity));
            }
            if (!CurrencyDisplay.IsSingle && hasLocal)
            {
                totals.Add(CurrencyDisplay.FormatSecondary(local * quantity));
            }
            else if (CurrencyDisplay.IsSingle && !hasUsd && hasLocal)
            {
                totals.Add(CurrencyDisplay.FormatPrimary(local * quantity));
            }

            if (totals.Count > 0)
            {
                footerText = $"Total línea (× {FormatQuantity(quantity)}): {string.Join(" · ", totals)}";
            }
        }

        return new AuthorizationDetailModel(
            PrimaryHeading: hasProduct ? productName : "Producto",
            PrimaryBadgeText: hasQty ? $"× {FormatQuantity(quantity)}" : null,
            PrimaryBadgeBgHex: "#EDE9FE",
            PrimaryBadgeFgHex: "#5B21B6",
            SecondaryHeading: null,
            MetadataLines: Array.Empty<AuthorizationDetailLine>(),
            Metrics: metrics,
            FooterCalloutText: footerText,
            FooterCalloutBgHex: "#F1F5F9",
            FooterCalloutFgHex: "#334155",
            FallbackMessage: null)
        {
            PriceComparison = comparison
        };
    }

    private static AuthorizationDetailModel? BuildCreditOverLimitDetail(JsonElement element)
    {
        var hasCustomer = TryGetString(element, "customerName", out var customerName) && !string.IsNullOrWhiteSpace(customerName);
        var hasFinanced = TryGetDecimal(element, "financedUSD", out var financedUsd);
        var hasAvailable = TryGetDecimal(element, "availableCreditUSD", out var availableUsd);

        if (!hasCustomer && !hasFinanced && !hasAvailable)
        {
            return null;
        }

        var metrics = new List<AuthorizationMetricItem>();
        if (hasFinanced)
        {
            metrics.Add(new AuthorizationMetricItem("MONTO FINANCIADO", CurrencyDisplay.FormatPrimary(financedUsd)));
        }
        if (hasAvailable)
        {
            metrics.Add(new AuthorizationMetricItem("CRÉDITO DISPONIBLE", CurrencyDisplay.FormatPrimary(availableUsd)));
        }

        string? excessCallout = null;
        if (hasFinanced && hasAvailable && financedUsd > availableUsd)
        {
            excessCallout = $"Exceso: {CurrencyDisplay.FormatPrimary(financedUsd - availableUsd)}";
        }

        return new AuthorizationDetailModel(
            PrimaryHeading: hasCustomer ? customerName : "Cliente",
            PrimaryBadgeText: null,
            PrimaryBadgeBgHex: null,
            PrimaryBadgeFgHex: null,
            SecondaryHeading: null,
            MetadataLines: Array.Empty<AuthorizationDetailLine>(),
            Metrics: metrics,
            FooterCalloutText: excessCallout,
            FooterCalloutBgHex: "#FEF2F2",
            FooterCalloutFgHex: "#B91C1C",
            FallbackMessage: null);
    }

    private static AuthorizationDetailModel? BuildPettyCashExpenseDetail(JsonElement element)
    {
        var hasCategory = TryGetInt(element, "category", out var categoryValue)
            && Enum.IsDefined(typeof(PettyCashCategoryClient), categoryValue);
        var isCancellation = TryGetBool(element, "isCancellation", out var cancelFlag) && cancelFlag;
        var hasExpenseId = TryGetInt(element, "expenseId", out var expenseId) && expenseId > 0;
        var hasBeneficiary = TryGetString(element, "beneficiary", out var beneficiary) && !string.IsNullOrWhiteSpace(beneficiary);
        var hasConcept = TryGetString(element, "concept", out var concept) && !string.IsNullOrWhiteSpace(concept);
        var hasBsS = TryGetDecimal(element, "amountBsS", out var amountBsS);
        var hasUsd = TryGetDecimal(element, "amountUsd", out var amountUsd);

        if (!hasCategory && !hasBsS && !hasUsd && !hasBeneficiary && !hasConcept)
        {
            return null;
        }

        var heading = hasCategory
            ? PettyCashLabels.Category((PettyCashCategoryClient)categoryValue)
            : "Gasto de Caja Chica";

        var metadata = new List<AuthorizationDetailLine>();
        if (hasBeneficiary)
        {
            metadata.Add(new AuthorizationDetailLine("Beneficiario", beneficiary!));
        }
        if (hasConcept)
        {
            metadata.Add(new AuthorizationDetailLine("Concepto", concept!));
        }

        var metrics = new List<AuthorizationMetricItem>();
        if (!CurrencyDisplay.IsSingle)
        {
            if (hasBsS)
            {
                metrics.Add(new AuthorizationMetricItem(
                    CurrencyDisplay.LocalCurrencySymbol.ToUpperInvariant(),
                    CurrencyDisplay.FormatSecondary(amountBsS)));
            }
            if (hasUsd)
            {
                metrics.Add(new AuthorizationMetricItem(
                    CurrencyDisplay.PrimaryCurrencyCode,
                    CurrencyDisplay.FormatPrimary(amountUsd)));
            }
        }
        else if (hasUsd)
        {
            metrics.Add(new AuthorizationMetricItem(
                CurrencyDisplay.PrimaryCurrencyCode,
                CurrencyDisplay.FormatPrimary(amountUsd)));
        }
        else if (hasBsS)
        {
            metrics.Add(new AuthorizationMetricItem(
                CurrencyDisplay.PrimaryCurrencyCode,
                CurrencyDisplay.FormatPrimary(amountBsS)));
        }

        return new AuthorizationDetailModel(
            PrimaryHeading: heading,
            PrimaryBadgeText: isCancellation ? "ANULACIÓN" : null,
            PrimaryBadgeBgHex: "#FEE2E2",
            PrimaryBadgeFgHex: "#B91C1C",
            SecondaryHeading: hasExpenseId ? $"Gasto #{expenseId}" : null,
            MetadataLines: metadata,
            Metrics: metrics,
            FooterCalloutText: null,
            FooterCalloutBgHex: null,
            FooterCalloutFgHex: null,
            FallbackMessage: null);
    }

    private static AuthorizationDetailModel? BuildSalesReturnDetail(JsonElement element)
    {
        var hasTotal = TryGetDecimal(element, "totalReturnedBsS", out var totalBsS)
            || TryGetDecimal(element, "returnTotalBsS", out totalBsS);
        var hasResolution = TryGetInt(element, "resolutionType", out var resolutionType);
        var hasCustomer = TryGetString(element, "customerName", out var customerName) && !string.IsNullOrWhiteSpace(customerName);
        var hasPriceList = TryGetString(element, "exchangePriceListType", out var priceList) && !string.IsNullOrWhiteSpace(priceList);

        if (!hasTotal && !hasResolution && !hasCustomer)
        {
            return null;
        }

        var resolutionHeading = hasResolution
            ? resolutionType switch
            {
                0 => "Saldo a Favor",
                1 => "Cambio por Mercancía",
                2 => "Reducción de deuda CxC",
                _ => "Devolución de Venta"
            }
            : "Devolución de Venta";

        string? priceListBadge = hasPriceList
            ? (string.Equals(priceList, "Wholesale", StringComparison.OrdinalIgnoreCase) ? "Lista Mayorista" : "Lista Detal")
            : null;

        var metadata = new List<AuthorizationDetailLine>();
        if (TryGetProperty(element, "returnLines", out var linesElement) && linesElement.ValueKind == JsonValueKind.Array)
        {
            decimal totalGood = 0m;
            decimal totalDamaged = 0m;
            decimal totalCustody = 0m;
            foreach (var line in linesElement.EnumerateArray())
            {
                if (TryGetDecimal(line, "goodConditionQty", out var good) && good > 0m) totalGood += good;
                if (TryGetDecimal(line, "damagedMermaQty", out var damaged) && damaged > 0m) totalDamaged += damaged;
                if (TryGetDecimal(line, "custodyReleasedQty", out var custody) && custody > 0m) totalCustody += custody;
            }

            var summaryParts = new List<string>();
            if (totalGood > 0m) summaryParts.Add($"{FormatQuantity(totalGood)} buen estado");
            if (totalDamaged > 0m) summaryParts.Add($"{FormatQuantity(totalDamaged)} merma");
            if (totalCustody > 0m) summaryParts.Add($"{FormatQuantity(totalCustody)} custodia");
            if (summaryParts.Count > 0)
            {
                metadata.Add(new AuthorizationDetailLine("Unidades", string.Join(" · ", summaryParts)));
            }
        }

        if (TryGetProperty(element, "exchangeCustomPrices", out var customPricesElement)
            && customPricesElement.ValueKind == JsonValueKind.Array
            && customPricesElement.GetArrayLength() > 0)
        {
            var count = customPricesElement.GetArrayLength();
            metadata.Add(new AuthorizationDetailLine(
                "Precios manuales",
                count == 1 ? "1 producto en el cambio" : $"{count} productos en el cambio"));
        }

        var metrics = new List<AuthorizationMetricItem>();
        if (hasTotal)
        {
            var label = CurrencyDisplay.IsSingle
                ? $"TOTAL DEVUELTO {CurrencyDisplay.PrimaryCurrencyCode}"
                : $"TOTAL DEVUELTO {CurrencyDisplay.LocalCurrencySymbol.ToUpperInvariant()}";
            var value = CurrencyDisplay.IsSingle
                ? CurrencyDisplay.FormatPrimary(totalBsS)
                : CurrencyDisplay.FormatSecondary(totalBsS);
            metrics.Add(new AuthorizationMetricItem(label, value));
        }

        return new AuthorizationDetailModel(
            PrimaryHeading: resolutionHeading,
            PrimaryBadgeText: priceListBadge,
            PrimaryBadgeBgHex: "#DBEAFE",
            PrimaryBadgeFgHex: "#1D4ED8",
            SecondaryHeading: hasCustomer ? $"Cliente: {customerName}" : null,
            MetadataLines: metadata,
            Metrics: metrics,
            FooterCalloutText: null,
            FooterCalloutBgHex: null,
            FooterCalloutFgHex: null,
            FallbackMessage: null);
    }

    private static AuthorizationDetailModel? BuildCustomerAdvanceRefundDetail(JsonElement element)
    {
        var hasCustomer = TryGetString(element, "customerName", out var customerName) && !string.IsNullOrWhiteSpace(customerName);
        var hasCurrency = (TryGetString(element, "currency", out var currency) && !string.IsNullOrWhiteSpace(currency))
            || (TryGetString(element, "customerCreditCurrency", out currency) && !string.IsNullOrWhiteSpace(currency));
        var hasAmount = TryGetDecimal(element, "amount", out var amount)
            || TryGetDecimal(element, "customerCreditAmount", out amount);

        if (!hasCustomer && !hasAmount)
        {
            return null;
        }

        var metrics = new List<AuthorizationMetricItem>();
        if (hasAmount)
        {
            var symbol = hasCurrency
                ? CurrencyDisplay.SymbolFor(currency)
                : CurrencyDisplay.LocalCurrencySymbol;
            if (string.IsNullOrWhiteSpace(symbol))
            {
                symbol = CurrencyDisplay.LocalCurrencySymbol;
            }

            metrics.Add(new AuthorizationMetricItem(
                "MONTO A REEMBOLSAR",
                $"{symbol} {CurrencyDisplay.Number(amount)}"));
        }

        return new AuthorizationDetailModel(
            PrimaryHeading: hasCustomer ? customerName : "Cliente",
            PrimaryBadgeText: null,
            PrimaryBadgeBgHex: null,
            PrimaryBadgeFgHex: null,
            SecondaryHeading: null,
            MetadataLines: Array.Empty<AuthorizationDetailLine>(),
            Metrics: metrics,
            FooterCalloutText: null,
            FooterCalloutBgHex: null,
            FooterCalloutFgHex: null,
            FallbackMessage: null);
    }

    private static string FormatQuantity(decimal quantity)
    {
        if (quantity == Math.Truncate(quantity))
        {
            return decimal.Truncate(quantity).ToString("0", CultureInfo.InvariantCulture);
        }

        var formatted = CurrencyDisplay.Number(quantity, 3);
        var decimalSeparator = formatted.Contains(',') ? ',' : '.';
        var separatorIndex = formatted.LastIndexOf(decimalSeparator);
        if (separatorIndex < 0)
        {
            return formatted;
        }

        var trimmed = formatted.TrimEnd('0');
        return trimmed.EndsWith(decimalSeparator) ? trimmed[..^1] : trimmed;
    }
}
