using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Helpers;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// 8.150 (T10, design D7): cola de notificaciones admin del WPF. Determinista: sin timers reales
/// (IAuthorizationCountdownTimer fake) y sin red (hub mockeado). Paridad con T8 Web.
/// </summary>
public class AuthorizationNotificationViewModelTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 8, 12, 0, 0, TimeSpan.Zero);

    private sealed class FakeCountdownTimer : IAuthorizationCountdownTimer
    {
        private Action? _tick;

        public int StartCount { get; private set; }
        public int StopCount { get; private set; }
        public bool Disposed { get; private set; }
        public TimeSpan? LastInterval { get; private set; }

        public void Start(TimeSpan interval, Action onTick)
        {
            StartCount++;
            LastInterval = interval;
            _tick = onTick;
        }

        public void Stop() => StopCount++;

        public void Dispose() => Disposed = true;

        public void RaiseTick() => _tick?.Invoke();
    }

    private sealed class Harness
    {
        public Harness()
        {
            Hub = new Mock<IAuthorizationHubService>();
            Timer = new FakeCountdownTimer();
            Vm = new AuthorizationNotificationViewModel(
                Hub.Object,
                new InlineDispatcherInvoker(),
                Timer,
                () => Now);
            Vm.Activate();
        }

        public Mock<IAuthorizationHubService> Hub { get; }
        public FakeCountdownTimer Timer { get; }
        public AuthorizationNotificationViewModel Vm { get; }
        public DateTimeOffset Now { get; set; } = Start;

        public void RaiseRequested(AuthorizationRequestedPayload payload)
        {
            Hub.Raise(h => h.AuthorizationRequested += null, payload);
        }

        public void RaiseResolved(int requestId, string? resolvedByName = "Admin Uno", bool approved = true)
        {
            Hub.Raise(
                h => h.AuthorizationResolved += null,
                new AuthorizationResolvedPayload
                {
                    RequestId = requestId,
                    Status = approved ? "Approved" : "Rejected",
                    Approved = approved,
                    ResolvedByName = resolvedByName
                });
        }

        public void RaiseResolvedStatus(int requestId, string status, string? resolvedByName = null)
        {
            Hub.Raise(
                h => h.AuthorizationResolved += null,
                new AuthorizationResolvedPayload
                {
                    RequestId = requestId,
                    Status = status,
                    Approved = string.Equals(status, "Approved", StringComparison.OrdinalIgnoreCase),
                    ResolvedByName = resolvedByName
                });
        }

        public void RaiseReconnected()
        {
            Hub.Raise(h => h.Reconnected += null, EventArgs.Empty);
        }

        public void RaiseExpired(int requestId)
        {
            Hub.Raise(
                h => h.AuthorizationExpired += null,
                new AuthorizationExpiredPayload { RequestId = requestId, Status = "Expired" });
        }
    }

    private static AuthorizationRequestedPayload BuildRequested(
        int requestId,
        string? cashier = "Cajero 01",
        int? saleId = 445,
        string? terminal = "Caja-01",
        string? actionType = "ManualPriceOverride",
        DateTimeOffset? expiresAt = null,
        JsonElement? context = null)
        => new()
        {
            RequestId = requestId,
            ActionType = actionType,
            SaleId = saleId,
            RequestedByName = cashier,
            Terminal = terminal,
            Context = context,
            CreatedAt = Start,
            ExpiresAt = expiresAt ?? Start.AddSeconds(60)
        };

    private static JsonElement Context(
        string productName = "Café molido",
        decimal quantity = 2m,
        decimal? usd = 1.5m,
        decimal? local = 55.5m)
        => JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["productName"] = productName,
            ["quantity"] = quantity,
            ["customUnitPriceUsd"] = usd,
            ["customUnitPriceLocal"] = local
        });

    // ── Cola enriquecida ───────────────────────────────────────────────────

    [Fact]
    public void RequestedEvent_QueuesEnrichedNotificationWithExactMessageAndCountdown()
    {
        var h = new Harness();

        h.RaiseRequested(BuildRequested(1, context: Context()));

        Assert.Equal(1, h.Vm.QueuedCount);
        Assert.True(h.Vm.HasPendingNotifications);
        Assert.False(h.Vm.ShowQueueBadge);
        Assert.NotNull(h.Vm.CurrentRequest);
        Assert.Equal(1, h.Vm.CurrentRequest!.RequestId);
        Assert.Equal(
            "El cajero Cajero 01 solicita autorización para modificar el precio manual en la Factura #445."
            + " Producto: Café molido × 2. Precio USD: $ 1.50. Precio Bs.S: 55.50",
            h.Vm.CurrentMessage);
        Assert.Equal("Caja-01", h.Vm.CurrentTerminalDisplay);
        Assert.Equal(60, h.Vm.RemainingSeconds);
        Assert.Equal("01:00", h.Vm.RemainingTimeDisplay);
        Assert.Equal(1, h.Timer.StartCount);
        Assert.Equal(TimeSpan.FromMilliseconds(500), h.Timer.LastInterval);
    }

    [Fact]
    public void Message_DegradesGracefullyWithoutCashierSaleIdOrContext()
    {
        Assert.Equal(
            "Un cajero solicita autorización para modificar el precio manual.",
            AuthorizationNotificationViewModel.BuildNotificationMessage(
                BuildRequested(1, cashier: null, saleId: null, actionType: "ManualPriceOverride", context: null)));

        Assert.Equal(
            "El cajero Cajero 02 solicita autorización para SaleCancellation en la Factura #12.",
            AuthorizationNotificationViewModel.BuildNotificationMessage(
                BuildRequested(2, cashier: "Cajero 02", saleId: 12, actionType: "SaleCancellation", context: null)));
    }

    [Fact]
    public void ActionLabel_MapsPettyCashExpenseToSpanishLikeManualPriceOverride()
    {
        // Quick win 8.188: la caja chica sale del label crudo en la cola de supervision (paridad web).
        Assert.Equal(
            "un gasto de caja chica",
            AuthorizationNotificationViewModel.BuildActionLabel("PettyCashExpense"));
        Assert.Equal(
            "un gasto de caja chica",
            AuthorizationNotificationViewModel.BuildActionLabel("pettycashexpense"));
        Assert.Equal(
            "modificar el precio manual",
            AuthorizationNotificationViewModel.BuildActionLabel("ManualPriceOverride"));

        Assert.Equal(
            "El cajero Cajero 01 solicita autorización para un gasto de caja chica.",
            AuthorizationNotificationViewModel.BuildNotificationMessage(
                BuildRequested(1, saleId: null, actionType: "PettyCashExpense", context: null)));
    }

    [Fact]
    public void MultipleRequests_AreQueuedInArrivalOrderWithPendingBadge()
    {
        var h = new Harness();

        h.RaiseRequested(BuildRequested(1, cashier: "Cajero 01"));
        h.RaiseRequested(BuildRequested(2, cashier: "Cajero 02", saleId: 446));
        h.RaiseRequested(BuildRequested(3, cashier: "Cajero 03", saleId: 447));

        Assert.Equal(new[] { 1, 2, 3 }, System.Linq.Enumerable.Select(h.Vm.PendingRequests, i => i.RequestId));
        Assert.Equal(3, h.Vm.QueuedCount);
        Assert.True(h.Vm.ShowQueueBadge);
        Assert.Equal("3 solicitudes pendientes", h.Vm.QueueBadgeText);
        Assert.Equal(1, h.Vm.CurrentRequest!.RequestId);
    }

    [Fact]
    public void MalformedAndDuplicatePayloads_AreIgnored()
    {
        var h = new Harness();

        h.RaiseRequested(BuildRequested(0));
        h.RaiseRequested(BuildRequested(1));
        h.RaiseRequested(BuildRequested(1, cashier: "Duplicado"));

        Assert.Equal(1, h.Vm.QueuedCount);
        Assert.Equal("Cajero 01", h.Vm.CurrentRequest!.RequestedByName);
    }

    // ── Resolucion remota y carrera ────────────────────────────────────────

    [Fact]
    public async Task Approve_ResolvesHeadAndRemovesItSilently()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(1));
        h.Hub.Setup(x => x.ResolveAuthorizationAsync(1, true, null))
            .ReturnsAsync(new AuthorizationResolveInfo("Approved", "Yo Mismo", null));

        await h.Vm.ApproveCommand.ExecuteAsync(null);

        h.Hub.Verify(x => x.ResolveAuthorizationAsync(1, true, null), Times.Once);
        Assert.Equal(0, h.Vm.QueuedCount);
        Assert.Null(h.Vm.Notice);
        Assert.Empty(h.Vm.ResolveError);
    }

    [Fact]
    public async Task Reject_SendsTrimmedReason_AndApproveSendsNoReason()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(1));
        h.Vm.Reason = "  Duplicado  ";
        h.Hub.Setup(x => x.ResolveAuthorizationAsync(1, false, "Duplicado"))
            .ReturnsAsync(new AuthorizationResolveInfo("Rejected", "Yo Mismo", "Duplicado"));

        await h.Vm.RejectCommand.ExecuteAsync(null);

        h.Hub.Verify(x => x.ResolveAuthorizationAsync(1, false, "Duplicado"), Times.Once);
        Assert.Equal(0, h.Vm.QueuedCount);

        h.RaiseRequested(BuildRequested(2));
        h.Hub.Setup(x => x.ResolveAuthorizationAsync(2, true, null))
            .ReturnsAsync(new AuthorizationResolveInfo("Approved", "Yo Mismo", null));

        await h.Vm.ApproveCommand.ExecuteAsync(null);

        h.Hub.Verify(x => x.ResolveAuthorizationAsync(2, true, null), Times.Once);
    }

    [Fact]
    public void ResolvedByOther_ClosesRequestWithExactRaceMessage()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(1));
        h.RaiseRequested(BuildRequested(2, cashier: "Cajero 02"));

        h.RaiseResolved(1, resolvedByName: "Admin Uno");

        Assert.Equal(new[] { 2 }, System.Linq.Enumerable.Select(h.Vm.PendingRequests, i => i.RequestId));
        Assert.Equal("Esta solicitud ya fue resuelta por Admin Uno.", h.Vm.Notice);
        Assert.Equal(2, h.Vm.CurrentRequest!.RequestId);
    }

    [Fact]
    public void ResolvedEventForNeverQueuedRequest_IsIgnored()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(1));

        h.RaiseResolved(99, resolvedByName: "Admin Uno");

        Assert.Equal(1, h.Vm.QueuedCount);
        Assert.Null(h.Vm.Notice);
    }

    [Fact]
    public async Task OwnResolutionPush_AfterApprove_ClosesSilently()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(1));
        h.Hub.Setup(x => x.ResolveAuthorizationAsync(1, true, null))
            .ReturnsAsync(new AuthorizationResolveInfo("Approved", "Yo Mismo", null));

        await h.Vm.ApproveCommand.ExecuteAsync(null);
        h.RaiseResolved(1, resolvedByName: "Yo Mismo");

        Assert.Equal(0, h.Vm.QueuedCount);
        Assert.Null(h.Vm.Notice);
    }

    [Fact]
    public async Task LostRaceResponse_PrefersServerMessageAndRemovesRequest()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(1));
        h.Hub.Setup(x => x.ResolveAuthorizationAsync(1, true, null))
            .ThrowsAsync(new AuthorizationHubException("Esta solicitud ya fue resuelta por Admin Dos.", 409));

        await h.Vm.ApproveCommand.ExecuteAsync(null);

        Assert.Equal(0, h.Vm.QueuedCount);
        Assert.Equal("Esta solicitud ya fue resuelta por Admin Dos.", h.Vm.Notice);
    }

    [Fact]
    public async Task LostRaceResponse_WithoutServerMessage_FallsBackToResolveFailed()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(1));
        h.Hub.Setup(x => x.ResolveAuthorizationAsync(1, true, null))
            .ThrowsAsync(new AuthorizationHubException(string.Empty, 404));

        await h.Vm.ApproveCommand.ExecuteAsync(null);

        Assert.Equal(0, h.Vm.QueuedCount);
        Assert.Equal(AuthorizationNotificationViewModel.ResolveFailedMessage, h.Vm.Notice);
    }

    [Fact]
    public async Task ResolveTransportFailure_KeepsRequestAndSurfacesError()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(1));
        h.Hub.Setup(x => x.ResolveAuthorizationAsync(1, true, null))
            .ThrowsAsync(new InvalidOperationException("boom"));

        await h.Vm.ApproveCommand.ExecuteAsync(null);

        Assert.Equal(1, h.Vm.QueuedCount);
        Assert.Equal("boom", h.Vm.ResolveError);
        Assert.Null(h.Vm.Notice);
    }

    // ── Cancelacion del cajero y reconciliacion en reconnect (W3) ──────────

    [Fact]
    public void CancelledResolutionPush_ClosesWithExactNoteNeverTheRaceMessage()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(1));

        h.RaiseResolvedStatus(1, "Cancelled", resolvedByName: "Admin Uno");

        Assert.Equal(0, h.Vm.QueuedCount);
        Assert.Equal("Solicitud cancelada por el cajero.", h.Vm.Notice);
        Assert.Equal(AuthorizationNotificationViewModel.CancelledNoticeMessage, h.Vm.Notice);
        Assert.DoesNotContain("ya fue resuelta", h.Vm.Notice, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OwnResolutionPush_WithCancelledStatus_StillClosesSilently()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(1));
        h.Hub.Setup(x => x.ResolveAuthorizationAsync(1, true, null))
            .ReturnsAsync(new AuthorizationResolveInfo("Approved", "Yo Mismo", null));

        await h.Vm.ApproveCommand.ExecuteAsync(null);
        h.RaiseResolvedStatus(1, "Cancelled", resolvedByName: "Admin Dos");

        Assert.Equal(0, h.Vm.QueuedCount);
        Assert.Null(h.Vm.Notice);
    }

    [Fact]
    public void Reconnected_ReconcilesResolvedQueuedRequestWithRaceNote()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(1));
        h.Hub.Setup(x => x.GetStatusAsync(1))
            .ReturnsAsync(new AuthorizationStatusInfo { Id = 1, Status = "Approved", ResolvedByName = "Admin Dos" });

        h.RaiseReconnected();

        Assert.Equal(0, h.Vm.QueuedCount);
        Assert.Equal("Esta solicitud ya fue resuelta por Admin Dos.", h.Vm.Notice);
    }

    [Fact]
    public void Reconnected_ReconcilesCancelledQueuedRequestWithExactNote()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(1));
        h.Hub.Setup(x => x.GetStatusAsync(1))
            .ReturnsAsync(new AuthorizationStatusInfo { Id = 1, Status = "Cancelled", ResolvedByName = "Admin Uno" });

        h.RaiseReconnected();

        Assert.Equal(0, h.Vm.QueuedCount);
        Assert.Equal(AuthorizationNotificationViewModel.CancelledNoticeMessage, h.Vm.Notice);
    }

    [Fact]
    public void Reconnected_ReconcilesExpiredQueuedRequest()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(1));
        h.Hub.Setup(x => x.GetStatusAsync(1))
            .ReturnsAsync(new AuthorizationStatusInfo { Id = 1, Status = "Expired" });

        h.RaiseReconnected();

        Assert.Equal(0, h.Vm.QueuedCount);
        Assert.Equal(AuthorizationNotificationViewModel.ExpiredNoticeMessage, h.Vm.Notice);
    }

    [Fact]
    public void Reconnected_NotFoundStatus_ClosesQueueAsExpired()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(1));
        h.Hub.Setup(x => x.GetStatusAsync(1)).ReturnsAsync((AuthorizationStatusInfo?)null);

        h.RaiseReconnected();

        Assert.Equal(0, h.Vm.QueuedCount);
        Assert.Equal(AuthorizationNotificationViewModel.ExpiredNoticeMessage, h.Vm.Notice);
    }

    [Fact]
    public void Reconnected_StatusLookupFailure_KeepsQueueForNextReconnect()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(1));
        h.Hub.Setup(x => x.GetStatusAsync(1)).ThrowsAsync(new InvalidOperationException("socket caido"));

        h.RaiseReconnected();

        Assert.Equal(1, h.Vm.QueuedCount);
        Assert.Null(h.Vm.Notice);
    }

    [Fact]
    public void Reconnected_ReconcilesEveryQueuedRequestAndKeepsPendingOnes()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(1));
        h.RaiseRequested(BuildRequested(2, cashier: "Cajero 02"));
        h.RaiseRequested(BuildRequested(3, cashier: "Cajero 03"));
        h.Hub.Setup(x => x.GetStatusAsync(1))
            .ReturnsAsync(new AuthorizationStatusInfo { Id = 1, Status = "Approved", ResolvedByName = "Admin Dos" });
        h.Hub.Setup(x => x.GetStatusAsync(2))
            .ReturnsAsync(new AuthorizationStatusInfo { Id = 2, Status = "Pending", ExpiresAt = Start.AddSeconds(120) });
        h.Hub.Setup(x => x.GetStatusAsync(3))
            .ReturnsAsync(new AuthorizationStatusInfo { Id = 3, Status = "Cancelled" });

        h.RaiseReconnected();

        Assert.Equal(new[] { 2 }, System.Linq.Enumerable.Select(h.Vm.PendingRequests, i => i.RequestId));
        Assert.Equal(AuthorizationNotificationViewModel.CancelledNoticeMessage, h.Vm.Notice);
        h.Hub.Verify(x => x.GetStatusAsync(1), Times.Once);
        h.Hub.Verify(x => x.GetStatusAsync(2), Times.Once);
        h.Hub.Verify(x => x.GetStatusAsync(3), Times.Once);
    }

    // ── Expiracion ─────────────────────────────────────────────────────────

    [Fact]
    public void ExpiredEvent_RemovesRequestWithBriefNote()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(1));
        h.RaiseRequested(BuildRequested(2, cashier: "Cajero 02"));

        h.RaiseExpired(1);

        Assert.Equal(new[] { 2 }, System.Linq.Enumerable.Select(h.Vm.PendingRequests, i => i.RequestId));
        Assert.Equal(AuthorizationNotificationViewModel.ExpiredNoticeMessage, h.Vm.Notice);
    }

    [Fact]
    public void CountdownToZero_ExpiresHeadLocally_AndStopsTimerWhenEmpty()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(1, expiresAt: Start.AddSeconds(60)));

        h.Now = Start.AddSeconds(61);
        h.Timer.RaiseTick();

        Assert.Equal(0, h.Vm.QueuedCount);
        Assert.False(h.Vm.HasPendingNotifications);
        Assert.Equal(AuthorizationNotificationViewModel.ExpiredNoticeMessage, h.Vm.Notice);
        Assert.True(h.Timer.StopCount >= 1);
        Assert.Equal(0, h.Vm.RemainingSeconds);
    }

    [Fact]
    public void Countdown_RefreshesForHeadAndNextRequestAfterRemoval()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(1, expiresAt: Start.AddSeconds(30)));
        h.RaiseRequested(BuildRequested(2, cashier: "Cajero 02", expiresAt: Start.AddSeconds(90)));

        h.Now = Start.AddSeconds(10);
        h.Timer.RaiseTick();
        Assert.Equal("00:20", h.Vm.RemainingTimeDisplay);

        h.RaiseExpired(1);
        Assert.Equal("01:20", h.Vm.RemainingTimeDisplay);
    }

    [Fact]
    public void CountdownDisplay_FloorsPartialSecondInsteadOfCeiling()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(1, expiresAt: Start.AddMilliseconds(59_900)));

        Assert.Equal(59, h.Vm.RemainingSeconds);
        Assert.Equal("00:59", h.Vm.RemainingTimeDisplay);
    }

    // ── Poda del set own-resolved (W3, R7/D4d) ─────────────────────────────

    [Fact]
    public void PruneOwnResolvedRequestIds_KeepsNewestEntriesWithinBound()
    {
        var ids = new System.Collections.Generic.List<int>();
        for (var id = 1; id <= AuthorizationNotificationViewModel.MaxOwnResolvedRequestIds + 5; id++)
        {
            ids.Add(id);
        }

        AuthorizationNotificationViewModel.PruneOwnResolvedRequestIds(ids);

        Assert.Equal(AuthorizationNotificationViewModel.MaxOwnResolvedRequestIds, ids.Count);
        Assert.Equal(6, ids[0]);
        Assert.Equal(AuthorizationNotificationViewModel.MaxOwnResolvedRequestIds + 5, ids[^1]);
    }

    [Fact]
    public void PruneOwnResolvedRequestIds_WithinBound_KeepsAllEntriesInOrder()
    {
        var ids = new System.Collections.Generic.List<int> { 4, 8, 15 };

        AuthorizationNotificationViewModel.PruneOwnResolvedRequestIds(ids);

        Assert.Equal(new[] { 4, 8, 15 }, ids);
    }

    // ── Ciclo de vida ──────────────────────────────────────────────────────

    [Fact]
    public void Deactivate_UnsubscribesAndClearsQueue()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(1));

        h.Vm.Deactivate();
        h.RaiseRequested(BuildRequested(2));

        Assert.Equal(0, h.Vm.QueuedCount);
        Assert.False(h.Vm.IsActive);

        h.Vm.Activate();
        h.RaiseRequested(BuildRequested(3));

        Assert.Equal(1, h.Vm.QueuedCount);
        Assert.Equal(3, h.Vm.CurrentRequest!.RequestId);
    }

    [Fact]
    public void Dispose_UnsubscribesFromHubAndDisposesTimer()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(1));

        h.Vm.Dispose();
        h.Vm.Dispose();

        Assert.True(h.Timer.Disposed);
        Assert.Equal(0, h.Vm.QueuedCount);

        h.RaiseRequested(BuildRequested(2));
        h.RaiseResolved(1);

        Assert.Equal(0, h.Vm.QueuedCount);
        Assert.Null(h.Vm.Notice);
    }

    // ── Orden aviso/cola (regresion del hallazgo T10) ──────────────────────

    [Fact]
    public void ResolvedByOther_SetsNoticeBeforeTheQueueDrainStateChange()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(11));

        var noticesSeenAtDrain = new System.Collections.Generic.List<string?>();
        h.Vm.StateChanged += (_, _) =>
        {
            if (!h.Vm.HasPendingNotifications)
            {
                noticesSeenAtDrain.Add(h.Vm.Notice);
            }
        };

        h.RaiseResolved(11, resolvedByName: "Admin Dos");

        Assert.NotEmpty(noticesSeenAtDrain);
        Assert.All(noticesSeenAtDrain, notice =>
            Assert.Equal("Esta solicitud ya fue resuelta por Admin Dos.", notice));
    }

    [Fact]
    public void Expired_SetsNoticeBeforeTheQueueDrainStateChange()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(21));

        var noticesSeenAtDrain = new System.Collections.Generic.List<string?>();
        h.Vm.StateChanged += (_, _) =>
        {
            if (!h.Vm.HasPendingNotifications)
            {
                noticesSeenAtDrain.Add(h.Vm.Notice);
            }
        };

        h.RaiseExpired(21);

        Assert.NotEmpty(noticesSeenAtDrain);
        Assert.All(noticesSeenAtDrain, notice =>
            Assert.Equal(AuthorizationNotificationViewModel.ExpiredNoticeMessage, notice));
    }

    [Fact]
    public void BuildContextDetail_CreditOverLimit_ShowsFinancedAndAvailable()
    {
        using var doc = JsonDocument.Parse("""{"customerName":"Ana Perez","financedUSD":120.5,"availableCreditUSD":20}""");

        var detail = AuthorizationNotificationViewModel.BuildContextDetail(doc.RootElement);

        Assert.Equal("Cliente: Ana Perez. Financiado: $ 120.50. Disponible: $ 20.00", detail);
        Assert.Equal(
            AuthorizationNotificationViewModel.CreditOverLimitActionLabel,
            AuthorizationNotificationViewModel.BuildActionLabel("CreditOverLimit"));
    }

    [Fact]
    public void BuildContextDetail_PettyCash_ShowsBeneficiaryConceptAmountsAndCancellation()
    {
        using var doc = JsonDocument.Parse(
            """{"sessionId":42,"category":2,"beneficiary":"Proveedor X","concept":"Compra de insumos","isCancellation":true,"amountBsS":1825,"amountUsd":50}""");

        var detail = AuthorizationNotificationViewModel.BuildContextDetail(doc.RootElement);

        Assert.Equal(
            "Sesión #42. Mantenimiento y Reparaciones. Beneficiario: Proveedor X. Concepto: Compra de insumos. Anulación de gasto. Bs.S 1825.00 / $ 50.00",
            detail);
    }

    [Fact]
    public void BuildContextDetail_SalesReturn_ShowsResolutionLinesAndManualPrices()
    {
        using var doc = JsonDocument.Parse(
            """{"customerName":"Pedro Diaz","totalReturnedBsS":320.5,"resolutionType":1,"exchangePriceListType":"Wholesale","returnLines":[{"originalOrderItemId":7,"goodConditionQty":1,"damagedMermaQty":2,"custodyReleasedQty":0}],"exchangeCustomPrices":[{"productId":9,"quantity":1}]}""");

        var detail = AuthorizationNotificationViewModel.BuildContextDetail(doc.RootElement);

        Assert.Equal(
            "Cliente: Pedro Diaz. Devolución (Cambio por Mercancía): Bs.S 320.50. Lista: Mayorista. Línea #7: 1 buena(s), 2 merma. Precios manuales del cambio: 1",
            detail);
    }

    [Fact]
    public void ApplyRequested_CapsPendingQueueInMemory()
    {
        var harness = new Harness();
        using var contextDoc = JsonDocument.Parse("""{"productName":"Producto","quantity":1}""");

        for (var i = 1; i <= AuthorizationNotificationViewModel.MaxPendingRequests + 5; i++)
        {
            harness.RaiseRequested(new AuthorizationRequestedPayload
            {
                RequestId = i,
                ActionType = "ManualPriceOverride",
                RequestedByName = "Cajero 70",
                Context = contextDoc.RootElement.Clone(),
                ExpiresAt = Start.AddSeconds(60)
            });
        }

        Assert.Equal(AuthorizationNotificationViewModel.MaxPendingRequests, harness.Vm.QueuedCount);
    }

    // ── Tarjeta financiera estructurada, semáforo y cola navegable (Paridad 1:1 Web) ──

    private static IDisposable WithCurrencyProfile(
        MonetaryProfileDto? profile = null,
        MoneyDisplayFormat format = MoneyDisplayFormat.Venezuelan)
    {
        var previousFormat = CurrencyDisplay.Current;
        CurrencyDisplay.Current = format;
        CurrencyDisplay.SetMonetaryProfile(profile);
        return new ActionDisposable(() =>
        {
            CurrencyDisplay.Current = previousFormat;
            CurrencyDisplay.SetMonetaryProfile(null);
        });
    }

    private sealed class ActionDisposable : IDisposable
    {
        private readonly Action _onDispose;
        public ActionDisposable(Action onDispose) => _onDispose = onDispose;
        public void Dispose() => _onDispose();
    }

    [Fact]
    public void BuildStructuredDetail_ManualPriceOverride_FormatsThousandsAndLineTotalInDualMode()
    {
        using var _ = WithCurrencyProfile(null, MoneyDisplayFormat.Venezuelan);
        using var doc = JsonDocument.Parse(
            """{"productName":"Aceite 1L","quantity":3,"customUnitPriceUsd":3.2,"customUnitPriceLocal":3000}""");

        var h = new Harness();
        h.RaiseRequested(BuildRequested(101, actionType: "ManualPriceOverride", context: doc.RootElement.Clone()));

        var detail = h.Vm.CurrentDetail;
        Assert.Equal("Precio Manual", h.Vm.CurrentActionTitle);
        Assert.Equal("TagEditOutline", h.Vm.CurrentActionIconKind);
        Assert.Equal("Factura #445", h.Vm.CurrentReferenceDisplay);
        Assert.True(detail.HasStructuredContent);
        Assert.Equal("Aceite 1L", detail.PrimaryHeading);
        Assert.Equal("× 3", detail.PrimaryBadgeText);
        Assert.Equal(2, detail.Metrics.Count);
        Assert.Equal("PRECIO USD", detail.Metrics[0].Label);
        Assert.Equal("$ 3,20", detail.Metrics[0].Value);
        Assert.Equal("PRECIO BS.S", detail.Metrics[1].Label);
        Assert.Equal("Bs.S 3.000,00", detail.Metrics[1].Value);
        Assert.Equal("Total línea (× 3): $ 9,60 · Bs.S 9.000,00", detail.FooterCalloutText);
    }

    [Fact]
    public void BuildStructuredDetail_ManualPriceOverride_SingleModeHidesSecondaryMetric()
    {
        var singleCop = new MonetaryProfileDto
        {
            Mode = MonetaryMode.Single,
            PrimaryCurrencyCode = "COP",
            PrimaryCurrencySymbol = "COP",
            SecondaryCurrencyCode = null,
            SecondaryCurrencySymbol = null,
            IsConfigured = true
        };
        using var _ = WithCurrencyProfile(singleCop, MoneyDisplayFormat.Venezuelan);
        using var doc = JsonDocument.Parse(
            """{"productName":"Café molido","quantity":2,"customUnitPriceUsd":1500,"customUnitPriceLocal":1500}""");

        var item = new AuthorizationNotificationItem
        {
            RequestId = 102,
            ActionType = "ManualPriceOverride",
            Context = doc.RootElement.Clone(),
            Message = "fallback"
        };

        var detail = AuthorizationNotificationViewModel.BuildStructuredDetail(item);

        Assert.True(detail.HasStructuredContent);
        var metric = Assert.Single(detail.Metrics);
        Assert.Equal("PRECIO COP", metric.Label);
        Assert.Equal("COP 1.500,00", metric.Value);
        Assert.Equal("Total línea (× 2): COP 3.000,00", detail.FooterCalloutText);
    }

    [Fact]
    public void BuildStructuredDetail_ManualPriceOverride_WithBase_ShowsComparisonAndHidesDuplicateMetrics()
    {
        using var _ = WithCurrencyProfile(null, MoneyDisplayFormat.Venezuelan);
        using var doc = JsonDocument.Parse(
            """{"productName":"Harina PAN 1kg","quantity":2,"customUnitPriceUsd":3.5,"customUnitPriceLocal":175,"basePriceUsd":1.5,"basePriceLocal":75}""");

        var item = new AuthorizationNotificationItem
        {
            RequestId = 103,
            ActionType = "ManualPriceOverride",
            Context = doc.RootElement.Clone(),
            Message = "fallback"
        };

        var detail = AuthorizationNotificationViewModel.BuildStructuredDetail(item);

        Assert.True(detail.HasPriceComparison);
        Assert.False(detail.ShowMetrics);
        var comparison = Assert.IsType<ManualPriceComparisonDisplay>(detail.PriceComparison);
        Assert.Equal("$ 1,50", comparison.BasePriceUsdDisplay);
        Assert.Equal("Bs.S 75,00", comparison.BasePriceLocalDisplay);
        Assert.Equal("$ 3,50", comparison.RequestedPriceUsdDisplay);
        Assert.Equal("Bs.S 175,00", comparison.RequestedPriceLocalDisplay);
        Assert.Equal("+133,3% · +$ 2,00", comparison.PriceDeltaText);
        Assert.True(comparison.IsPriceIncreaseTone);
        Assert.False(comparison.IsPriceDiscountTone);
        Assert.Equal("Total línea (× 2): $ 7,00 · Bs.S 350,00", detail.FooterCalloutText);
    }

    [Fact]
    public void BuildStructuredDetail_ManualPriceOverride_HistoricalWithoutBase_KeepsLegacyMetrics()
    {
        using var _ = WithCurrencyProfile(null, MoneyDisplayFormat.Venezuelan);
        using var doc = JsonDocument.Parse(
            """{"productName":"Harina PAN 1kg","quantity":2,"customUnitPriceUsd":3.5,"customUnitPriceLocal":175}""");

        var item = new AuthorizationNotificationItem
        {
            RequestId = 104,
            ActionType = "ManualPriceOverride",
            Context = doc.RootElement.Clone(),
            Message = "fallback"
        };

        var detail = AuthorizationNotificationViewModel.BuildStructuredDetail(item);

        Assert.False(detail.HasPriceComparison);
        Assert.Null(detail.PriceComparison);
        Assert.True(detail.ShowMetrics);
        Assert.Equal(2, detail.Metrics.Count);
        Assert.Equal("PRECIO USD", detail.Metrics[0].Label);
        Assert.Equal("$ 3,50", detail.Metrics[0].Value);
        Assert.Equal("PRECIO BS.S", detail.Metrics[1].Label);
        Assert.Equal("Bs.S 175,00", detail.Metrics[1].Value);
    }

    [Fact]
    public void BuildStructuredDetail_ManualPriceOverride_WithBase_SingleModeShowsOnlyPrimaryCurrency()
    {
        var singleCop = new MonetaryProfileDto
        {
            Mode = MonetaryMode.Single,
            PrimaryCurrencyCode = "COP",
            PrimaryCurrencySymbol = "COP",
            SecondaryCurrencyCode = null,
            SecondaryCurrencySymbol = null,
            IsConfigured = true
        };
        using var _ = WithCurrencyProfile(singleCop, MoneyDisplayFormat.Venezuelan);
        using var doc = JsonDocument.Parse(
            """{"productName":"Harina PAN 1kg","quantity":2,"customUnitPriceUsd":3.5,"customUnitPriceLocal":175,"basePriceUsd":1.5,"basePriceLocal":75}""");

        var item = new AuthorizationNotificationItem
        {
            RequestId = 105,
            ActionType = "ManualPriceOverride",
            Context = doc.RootElement.Clone(),
            Message = "fallback"
        };

        var detail = AuthorizationNotificationViewModel.BuildStructuredDetail(item);

        Assert.True(detail.HasPriceComparison);
        var comparison = Assert.IsType<ManualPriceComparisonDisplay>(detail.PriceComparison);
        Assert.Equal("COP 1,50", comparison.BasePriceUsdDisplay);
        Assert.Equal(string.Empty, comparison.BasePriceLocalDisplay);
        Assert.Equal("COP 3,50", comparison.RequestedPriceUsdDisplay);
        Assert.Equal(string.Empty, comparison.RequestedPriceLocalDisplay);
        Assert.Equal("+133,3% · +COP 2,00", comparison.PriceDeltaText);
    }

    [Fact]
    public void BuildStructuredDetail_CreditOverLimit_ShowsMetricsAndExcessCallout()
    {
        using var _ = WithCurrencyProfile(null, MoneyDisplayFormat.Venezuelan);
        using var doc = JsonDocument.Parse(
            """{"customerName":"Comercial Los Andes","financedUSD":1250.5,"availableCreditUSD":250.25}""");

        var h = new Harness();
        h.RaiseRequested(BuildRequested(103, actionType: "CreditOverLimit", context: doc.RootElement.Clone()));

        var detail = h.Vm.CurrentDetail;
        Assert.Equal("Sobregiro de Crédito", h.Vm.CurrentActionTitle);
        Assert.Equal("CreditCardOutline", h.Vm.CurrentActionIconKind);
        Assert.True(detail.HasStructuredContent);
        Assert.Equal("Comercial Los Andes", detail.PrimaryHeading);
        Assert.Equal(2, detail.Metrics.Count);
        Assert.Equal("MONTO FINANCIADO", detail.Metrics[0].Label);
        Assert.Equal("$ 1.250,50", detail.Metrics[0].Value);
        Assert.Equal("CRÉDITO DISPONIBLE", detail.Metrics[1].Label);
        Assert.Equal("$ 250,25", detail.Metrics[1].Value);
        Assert.Equal("Exceso: $ 1.000,25", detail.FooterCalloutText);
    }

    [Fact]
    public void BuildStructuredDetail_PettyCashExpense_NormalAndCancellation_DualAndSingle()
    {
        using var _ = WithCurrencyProfile(null, MoneyDisplayFormat.Venezuelan);
        using var normalDoc = JsonDocument.Parse(
            """{"sessionId":42,"expenseId":18,"category":2,"beneficiary":"Ferretería Central","concept":"Cerradura","isCancellation":false,"amountBsS":3000,"amountUsd":82.5}""");

        var h = new Harness();
        h.RaiseRequested(BuildRequested(104, saleId: null, actionType: "PettyCashExpense", context: normalDoc.RootElement.Clone()));

        var normalDetail = h.Vm.CurrentDetail;
        Assert.Equal("Gasto de Caja Chica", h.Vm.CurrentActionTitle);
        Assert.Equal("CashMinus", h.Vm.CurrentActionIconKind);
        Assert.Equal("Sesión #42", h.Vm.CurrentReferenceDisplay);
        Assert.Equal("Mantenimiento y Reparaciones", normalDetail.PrimaryHeading);
        Assert.Null(normalDetail.PrimaryBadgeText);
        Assert.Equal("Gasto #18", normalDetail.SecondaryHeading);
        Assert.Equal(2, normalDetail.MetadataLines.Count);
        Assert.Equal("Beneficiario", normalDetail.MetadataLines[0].Label);
        Assert.Equal("Ferretería Central", normalDetail.MetadataLines[0].Value);
        Assert.Equal("Concepto", normalDetail.MetadataLines[1].Label);
        Assert.Equal("Cerradura", normalDetail.MetadataLines[1].Value);
        Assert.Equal(2, normalDetail.Metrics.Count);
        Assert.Equal("Bs.S 3.000,00", normalDetail.Metrics[0].Value);
        Assert.Equal("$ 82,50", normalDetail.Metrics[1].Value);

        using var cancelDoc = JsonDocument.Parse(
            """{"sessionId":42,"category":2,"isCancellation":true,"amountBsS":3000,"amountUsd":82.5}""");
        var cancelDetail = AuthorizationNotificationViewModel.BuildStructuredDetail(new AuthorizationNotificationItem
        {
            RequestId = 105,
            ActionType = "PettyCashExpense",
            Context = cancelDoc.RootElement.Clone()
        });
        Assert.Equal("ANULACIÓN", cancelDetail.PrimaryBadgeText);

        var singleCop = new MonetaryProfileDto
        {
            Mode = MonetaryMode.Single,
            PrimaryCurrencyCode = "COP",
            PrimaryCurrencySymbol = "COP",
            IsConfigured = true
        };
        using var __ = WithCurrencyProfile(singleCop, MoneyDisplayFormat.Venezuelan);
        var singleDetail = AuthorizationNotificationViewModel.BuildStructuredDetail(new AuthorizationNotificationItem
        {
            RequestId = 106,
            ActionType = "PettyCashExpense",
            Context = cancelDoc.RootElement.Clone()
        });
        var singleMetric = Assert.Single(singleDetail.Metrics);
        Assert.Equal("COP", singleMetric.Label);
        Assert.Equal("COP 82,50", singleMetric.Value);
    }

    [Fact]
    public void BuildStructuredDetail_SalesReturn_IncludesLinesAndCustomPrices()
    {
        using var _ = WithCurrencyProfile(null, MoneyDisplayFormat.Venezuelan);
        using var doc = JsonDocument.Parse(
            """{"customerName":"Pedro Díaz","totalReturnedBsS":3000.5,"resolutionType":1,"exchangePriceListType":"Wholesale","returnLines":[{"originalOrderItemId":7,"goodConditionQty":1,"damagedMermaQty":2,"custodyReleasedQty":0.5}],"exchangeCustomPrices":[{"productId":9,"quantity":1},{"productId":10,"quantity":2}]}""");

        var h = new Harness();
        h.RaiseRequested(BuildRequested(107, actionType: "SalesReturn", context: doc.RootElement.Clone()));

        var detail = h.Vm.CurrentDetail;
        Assert.Equal("Devolución / Cambio", h.Vm.CurrentActionTitle);
        Assert.Equal("KeyboardReturn", h.Vm.CurrentActionIconKind);
        Assert.Equal("Cambio por Mercancía", detail.PrimaryHeading);
        Assert.Equal("Lista Mayorista", detail.PrimaryBadgeText);
        Assert.Equal("Cliente: Pedro Díaz", detail.SecondaryHeading);
        Assert.Equal(2, detail.MetadataLines.Count);
        Assert.Equal("Unidades", detail.MetadataLines[0].Label);
        Assert.Equal("1 buen estado · 2 merma · 0,5 custodia", detail.MetadataLines[0].Value);
        Assert.Equal("Precios manuales", detail.MetadataLines[1].Label);
        Assert.Equal("2 productos en el cambio", detail.MetadataLines[1].Value);
        var metric = Assert.Single(detail.Metrics);
        Assert.Equal("TOTAL DEVUELTO BS.S", metric.Label);
        Assert.Equal("Bs.S 3.000,50", metric.Value);
    }

    [Fact]
    public void BuildStructuredDetail_CustomerAdvanceRefund_FormatsRefundAmountByCurrency()
    {
        using var _ = WithCurrencyProfile(null, MoneyDisplayFormat.Venezuelan);
        using var doc = JsonDocument.Parse(
            """{"customerName":"María Gómez","currency":"USD","amount":1250.75}""");

        var h = new Harness();
        h.RaiseRequested(BuildRequested(108, saleId: null, actionType: "CustomerAdvanceRefund", context: doc.RootElement.Clone()));

        var detail = h.Vm.CurrentDetail;
        Assert.Equal("Reembolso de Anticipo", h.Vm.CurrentActionTitle);
        Assert.Equal("CashRefund", h.Vm.CurrentActionIconKind);
        Assert.Equal("María Gómez", detail.PrimaryHeading);
        var metric = Assert.Single(detail.Metrics);
        Assert.Equal("MONTO A REEMBOLSAR", metric.Label);
        Assert.Equal("$ 1.250,75", metric.Value);
    }

    [Fact]
    public void BuildStructuredDetail_WithoutContext_FallsBackToMessageAndDefaultActionVisual()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(109, saleId: null, actionType: "UnknownAction", context: null));

        var detail = h.Vm.CurrentDetail;
        Assert.Equal("Autorización", h.Vm.CurrentActionTitle);
        Assert.Equal("ShieldAlertOutline", h.Vm.CurrentActionIconKind);
        Assert.False(detail.HasStructuredContent);
        Assert.Equal(h.Vm.CurrentMessage, detail.FallbackMessage);
    }

    [Fact]
    public void CountdownUrgencyAndProgress_FollowSemaphoreThresholds()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(201, expiresAt: Start.AddSeconds(60)));

        Assert.Equal(AuthorizationCountdownUrgency.Normal, h.Vm.CountdownUrgency);
        Assert.Equal(100d, h.Vm.CountdownProgressPercent, 1);

        // 31s restantes -> Normal (> 30s)
        h.Now = Start.AddSeconds(29);
        h.Timer.RaiseTick();
        Assert.Equal(31, h.Vm.RemainingSeconds);
        Assert.Equal(AuthorizationCountdownUrgency.Normal, h.Vm.CountdownUrgency);

        // 30s restantes -> Warning (15..30s) y 50%
        h.Now = Start.AddSeconds(30);
        h.Timer.RaiseTick();
        Assert.Equal(30, h.Vm.RemainingSeconds);
        Assert.Equal(AuthorizationCountdownUrgency.Warning, h.Vm.CountdownUrgency);
        Assert.Equal(50d, h.Vm.CountdownProgressPercent, 1);

        // 15s restantes -> Warning (límite inferior inclusivo)
        h.Now = Start.AddSeconds(45);
        h.Timer.RaiseTick();
        Assert.Equal(15, h.Vm.RemainingSeconds);
        Assert.Equal(AuthorizationCountdownUrgency.Warning, h.Vm.CountdownUrgency);
        Assert.Equal(25d, h.Vm.CountdownProgressPercent, 1);

        // 14s restantes -> Critical (< 15s)
        h.Now = Start.AddSeconds(46);
        h.Timer.RaiseTick();
        Assert.Equal(14, h.Vm.RemainingSeconds);
        Assert.Equal(AuthorizationCountdownUrgency.Critical, h.Vm.CountdownUrgency);
        Assert.InRange(h.Vm.CountdownProgressPercent, 23d, 24d);
    }

    [Fact]
    public void QueueNavigation_MovesSelectionClearsReasonAndClampsOnRemoval()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(1, cashier: "Cajero 01"));
        h.RaiseRequested(BuildRequested(2, cashier: "Cajero 02", saleId: 446));
        h.RaiseRequested(BuildRequested(3, cashier: "Cajero 03", saleId: 447));

        Assert.Equal(0, h.Vm.SelectedQueueIndex);
        Assert.Equal("1 de 3", h.Vm.QueuePositionText);
        Assert.False(h.Vm.PreviousRequestCommand.CanExecute(null));
        Assert.True(h.Vm.NextRequestCommand.CanExecute(null));

        h.Vm.Reason = "Observación temporal";
        h.Vm.ResolveError = "Error previo";

        h.Vm.NextRequestCommand.Execute(null);
        Assert.Equal(1, h.Vm.SelectedQueueIndex);
        Assert.Equal("2 de 3", h.Vm.QueuePositionText);
        Assert.Equal(2, h.Vm.CurrentRequest!.RequestId);
        Assert.Empty(h.Vm.Reason);
        Assert.Empty(h.Vm.ResolveError);
        Assert.True(h.Vm.PreviousRequestCommand.CanExecute(null));
        Assert.True(h.Vm.NextRequestCommand.CanExecute(null));

        h.Vm.NextRequestCommand.Execute(null);
        Assert.Equal(2, h.Vm.SelectedQueueIndex);
        Assert.Equal("3 de 3", h.Vm.QueuePositionText);
        Assert.False(h.Vm.NextRequestCommand.CanExecute(null));

        // Al remover la solicitud seleccionada en el último índice, hace clamp seguro al nuevo último.
        h.RaiseExpired(3);
        Assert.Equal(1, h.Vm.SelectedQueueIndex);
        Assert.Equal("2 de 2", h.Vm.QueuePositionText);
        Assert.Equal(2, h.Vm.CurrentRequest!.RequestId);

        h.Vm.PreviousRequestCommand.Execute(null);
        Assert.Equal(0, h.Vm.SelectedQueueIndex);
        Assert.Equal("1 de 2", h.Vm.QueuePositionText);
        Assert.Equal(1, h.Vm.CurrentRequest!.RequestId);
    }

    [Fact]
    public async Task IsSubmitting_DisablesCommandsWhileResolutionIsInFlight()
    {
        var h = new Harness();
        h.RaiseRequested(BuildRequested(1));
        h.RaiseRequested(BuildRequested(2, cashier: "Cajero 02"));

        var tcs = new TaskCompletionSource<AuthorizationResolveInfo>();
        h.Hub.Setup(x => x.ResolveAuthorizationAsync(1, true, null)).Returns(tcs.Task);

        Assert.False(h.Vm.IsSubmitting);
        Assert.True(h.Vm.IsNotSubmitting);
        Assert.True(h.Vm.ApproveCommand.CanExecute(null));
        Assert.True(h.Vm.RejectCommand.CanExecute(null));
        Assert.True(h.Vm.NextRequestCommand.CanExecute(null));

        var approveTask = h.Vm.ApproveCommand.ExecuteAsync(null);

        Assert.True(h.Vm.IsSubmitting);
        Assert.False(h.Vm.IsNotSubmitting);
        Assert.False(h.Vm.ApproveCommand.CanExecute(null));
        Assert.False(h.Vm.RejectCommand.CanExecute(null));
        Assert.False(h.Vm.NextRequestCommand.CanExecute(null));

        tcs.SetResult(new AuthorizationResolveInfo("Approved", "Yo Mismo", null));
        await approveTask;

        Assert.False(h.Vm.IsSubmitting);
        Assert.True(h.Vm.IsNotSubmitting);
        Assert.True(h.Vm.ApproveCommand.CanExecute(null));
        Assert.True(h.Vm.RejectCommand.CanExecute(null));
        Assert.Equal(1, h.Vm.QueuedCount);
    }
}
