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

    /// <summary>Mensaje enriquecido ya armado (plantilla D7) al momento de encolar.</summary>
    public string Message { get; init; } = string.Empty;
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

    public AuthorizationNotificationItem? CurrentRequest => PendingRequests.Count > 0 ? PendingRequests[0] : null;

    public string CurrentMessage => CurrentRequest?.Message ?? string.Empty;

    public string CurrentTerminalDisplay => CurrentRequest?.Terminal ?? string.Empty;

    public string RemainingTimeDisplay => $"{RemainingSeconds / 60:00}:{RemainingSeconds % 60:00}";

    public bool ShowDismissButton => !HasPendingNotifications && Notice != null;

    public bool ShowResolutionPanel => HasPendingNotifications;

    [ObservableProperty]
    private int _remainingSeconds;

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

        _countdownTimer.Stop();
        PendingRequests.Clear();
        Volatile.Write(ref _pendingResolutionRequestId, 0);
        _ownResolvedRequestIds.Clear();
        Notice = null;
        ResolveError = string.Empty;
        Reason = string.Empty;
        RemainingSeconds = 0;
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

    private bool CanResolve => HasPendingNotifications && !IsSubmitting;

    private bool CanDismissNotice => Notice != null;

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

        if (PendingRequests.Count == 0 || IsSubmitting)
        {
            return;
        }

        var requestId = PendingRequests[0].RequestId;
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
            Message = BuildNotificationMessage(payload)
        });

        if (wasEmpty)
        {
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

    private void RefreshCountdown()
    {
        if (Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }

        if (PendingRequests.Count == 0)
        {
            RemainingSeconds = 0;
            return;
        }

        var expiresAt = PendingRequests[0].ExpiresAt;
        if (!expiresAt.HasValue)
        {
            RemainingSeconds = 0;
            return;
        }

        // 8.151 (W3, R7/design D4c): piso, nunca techo: el display no muestra 00:01 con <1s vivo.
        var remaining = (expiresAt.Value - _utcNow()).TotalSeconds;
        RemainingSeconds = remaining <= 0 ? 0 : (int)Math.Floor(remaining);
    }

    /// <summary>8.150 (T10): la expiracion local retira la solicitud vencida con el aviso breve.</summary>
    private void DropExpired()
    {
        var now = _utcNow();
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
            _countdownTimer.Stop();
            RemainingSeconds = 0;
        }
        else
        {
            Reason = string.Empty;
            ResolveError = string.Empty;
        }

        Notice = ExpiredNoticeMessage;
        RaiseHeadProperties();
        RaiseStateChanged();
    }

    private void RemoveRequest(int requestId)
    {
        var index = -1;
        for (var i = 0; i < PendingRequests.Count; i++)
        {
            if (PendingRequests[i].RequestId == requestId)
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            return;
        }

        var wasHead = index == 0;
        PendingRequests.RemoveAt(index);

        if (PendingRequests.Count == 0)
        {
            _countdownTimer.Stop();
            RemainingSeconds = 0;
        }
        else if (wasHead)
        {
            Reason = string.Empty;
            ResolveError = string.Empty;
            RefreshCountdown();
        }

        RaiseHeadProperties();
        RaiseStateChanged();
    }

    private void RaiseHeadProperties()
    {
        OnPropertyChanged(nameof(CurrentRequest));
        OnPropertyChanged(nameof(CurrentMessage));
        OnPropertyChanged(nameof(CurrentTerminalDisplay));
        OnPropertyChanged(nameof(HasPendingNotifications));
        OnPropertyChanged(nameof(QueuedCount));
        OnPropertyChanged(nameof(ShowQueueBadge));
        OnPropertyChanged(nameof(QueueBadgeText));
        OnPropertyChanged(nameof(ShowDismissButton));
        OnPropertyChanged(nameof(ShowResolutionPanel));
        ApproveCommand.NotifyCanExecuteChanged();
        RejectCommand.NotifyCanExecuteChanged();
    }

    private void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    partial void OnRemainingSecondsChanged(int value) => OnPropertyChanged(nameof(RemainingTimeDisplay));

    partial void OnNoticeChanged(string? value)
    {
        DismissNoticeCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ShowDismissButton));
        RaiseStateChanged();
    }

    partial void OnIsSubmittingChanged(bool value)
    {
        ApproveCommand.NotifyCanExecuteChanged();
        RejectCommand.NotifyCanExecuteChanged();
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
}
