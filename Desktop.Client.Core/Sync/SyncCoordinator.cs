using Desktop.Client.Services;
using Microsoft.Extensions.Hosting;

namespace Desktop.Client.Sync;

public sealed record SyncStatusSnapshot(
    SyncRunState State,
    bool IsLinked,
    int PendingChanges,
    DateTime? LastSyncedAtUtc,
    string? LastError,
    bool HasSnapshot,
    string DeviceName,
    int QuarantinedChanges = 0,
    int MergeNotices = 0);

public interface ISyncCoordinator
{
    SyncStatusSnapshot Status { get; }

    /// <summary>Despierta el ciclo de background sin esperar la red (seguro desde el hilo de UI).</summary>
    Task RequestSyncAsync(CancellationToken cancellationToken = default);

    /// <summary>Ejecuta un ciclo completo (snapshot + deltas). Usado por el loop y por diagnóstico.</summary>
    Task SyncOnceAsync(CancellationToken cancellationToken = default);

    event EventHandler<SyncStatusSnapshot>? StatusChanged;
}

/// <summary>
/// Coordinador de sync del Desktop (handoff 04-A). Un único ciclo a la vez, backoff exponencial con
/// jitter ante hub caído y cancelación ordenada al cerrar. El outbox se purga (solo confirmados)
/// para que no crezca sin límite; el push real llega con 04-B/04-C.
/// </summary>
public sealed class SyncCoordinator : ISyncCoordinator, IHostedService, IDisposable
{
    internal static readonly TimeSpan SyncInterval = TimeSpan.FromSeconds(30);
    internal const int OutboxRetentionDays = 7;
    private const int MaxBackoffExponent = 6;

    private readonly ILocalStore _localStore;
    private readonly ISyncEngine _syncEngine;
    private readonly IClientSettingsStore _settingsStore;
    private readonly UserSession _userSession;
    private readonly IJitterProvider _jitter;
    private readonly PendingSupplierInvoiceSync? _invoiceSync;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private SyncStatusSnapshot _status;

    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private int _disposed;

    public SyncCoordinator(
        ILocalStore localStore,
        ISyncEngine syncEngine,
        IClientSettingsStore settingsStore,
        UserSession userSession,
        IJitterProvider jitter,
        PendingSupplierInvoiceSync? invoiceSync = null)
    {
        ArgumentNullException.ThrowIfNull(localStore);
        ArgumentNullException.ThrowIfNull(syncEngine);
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(userSession);
        ArgumentNullException.ThrowIfNull(jitter);

        _localStore = localStore;
        _syncEngine = syncEngine;
        _settingsStore = settingsStore;
        _userSession = userSession;
        _jitter = jitter;
        _invoiceSync = invoiceSync;
        _status = new SyncStatusSnapshot(
            SyncRunState.Idle,
            IsLinked: false,
            PendingChanges: 0,
            LastSyncedAtUtc: null,
            LastError: null,
            HasSnapshot: false,
            DeviceName: Environment.MachineName);
    }

    public SyncStatusSnapshot Status
    {
        get
        {
            lock (_gate)
            {
                return _status;
            }
        }
    }

    public event EventHandler<SyncStatusSnapshot>? StatusChanged;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_loopTask is not null)
        {
            return Task.CompletedTask;
        }

        _loopCts = new CancellationTokenSource();
        var token = _loopCts.Token;
        _loopTask = Task.Run(() => RunLoopAsync(token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var cts = _loopCts;
        if (cts is null)
        {
            return;
        }

        cts.Cancel();
        var loop = _loopTask;
        if (loop is not null)
        {
            try
            {
                await loop.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // El host limita el teardown; el ciclo terminará al liberarse la red/DB.
            }
            catch (OperationCanceledException)
            {
            }
        }

        cts.Dispose();
        _loopCts = null;
        _loopTask = null;
    }

    public Task RequestSyncAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (_wake.CurrentCount == 0)
            {
                _wake.Release();
            }
        }
        catch (SemaphoreFullException)
        {
        }

        return Task.CompletedTask;
    }

    public async Task SyncOnceAsync(CancellationToken cancellationToken = default)
    {
        var settings = _settingsStore.LoadSettings();
        var deviceId = settings.SyncDeviceId ?? Guid.Empty;
        var deviceName = string.IsNullOrWhiteSpace(settings.SyncDeviceName)
            ? Environment.MachineName
            : settings.SyncDeviceName!.Trim();
        var linked = deviceId != Guid.Empty;

        if (!linked)
        {
            var state = await _localStore.GetSnapshotStateAsync(cancellationToken).ConfigureAwait(false);
            var pending = await ReadPendingCountAsync(cancellationToken).ConfigureAwait(false);
            var quarantined = await _localStore.GetQuarantinedSaleCountAsync(cancellationToken).ConfigureAwait(false);
            UpdateStatus(new SyncStatusSnapshot(
                SyncRunState.Unlinked,
                IsLinked: false,
                PendingChanges: pending,
                LastSyncedAtUtc: state.LastSyncedAtUtc,
                LastError: null,
                HasSnapshot: state.HasSnapshot,
                DeviceName: deviceName,
                QuarantinedChanges: quarantined));
            return;
        }

        if (!_userSession.IsLoggedIn)
        {
            var state = await _localStore.GetSnapshotStateAsync(cancellationToken).ConfigureAwait(false);
            var pending = await ReadPendingCountAsync(cancellationToken).ConfigureAwait(false);
            var quarantined = await _localStore.GetQuarantinedSaleCountAsync(cancellationToken).ConfigureAwait(false);
            UpdateStatus(new SyncStatusSnapshot(
                SyncRunState.Idle,
                IsLinked: true,
                PendingChanges: pending,
                LastSyncedAtUtc: state.LastSyncedAtUtc,
                LastError: null,
                HasSnapshot: state.HasSnapshot,
                DeviceName: deviceName,
                QuarantinedChanges: quarantined));
            return;
        }

        UpdateStatus(Status with { State = SyncRunState.Syncing, IsLinked = true, DeviceName = deviceName });

        try
        {
            await _syncEngine.SyncAsync(deviceId, cancellationToken).ConfigureAwait(false);
            if (_invoiceSync is not null)
            {
                // 04-C: después del push de productos, para que el stage encuentre el catálogo global.
                await _invoiceSync.PushPendingAsync(cancellationToken).ConfigureAwait(false);
            }

            await _localStore
                .PurgeAcknowledgedOutboxAsync(DateTime.UtcNow.AddDays(-OutboxRetentionDays), cancellationToken)
                .ConfigureAwait(false);

            var state = await _localStore.GetSnapshotStateAsync(cancellationToken).ConfigureAwait(false);
            var pending = await ReadPendingCountAsync(cancellationToken).ConfigureAwait(false);
            var quarantined = await _localStore.GetQuarantinedSaleCountAsync(cancellationToken).ConfigureAwait(false);
            var mergeNotices = (await _localStore.GetMergeNoticesAsync(includeAcknowledged: false, cancellationToken).ConfigureAwait(false)).Count;
            UpdateStatus(new SyncStatusSnapshot(
                SyncRunState.Synced,
                IsLinked: true,
                PendingChanges: pending,
                LastSyncedAtUtc: state.LastSyncedAtUtc ?? DateTime.UtcNow,
                LastError: null,
                HasSnapshot: state.HasSnapshot,
                DeviceName: deviceName,
                QuarantinedChanges: quarantined,
                MergeNotices: mergeNotices));
        }
        catch (SyncHubUnavailableException ex)
        {
            var state = await _localStore.GetSnapshotStateAsync(cancellationToken).ConfigureAwait(false);
            var pending = await ReadPendingCountAsync(cancellationToken).ConfigureAwait(false);
            var quarantined = await _localStore.GetQuarantinedSaleCountAsync(cancellationToken).ConfigureAwait(false);
            UpdateStatus(new SyncStatusSnapshot(
                SyncRunState.Offline,
                IsLinked: true,
                PendingChanges: pending,
                LastSyncedAtUtc: state.LastSyncedAtUtc,
                LastError: ex.Message,
                HasSnapshot: state.HasSnapshot,
                DeviceName: deviceName,
                QuarantinedChanges: quarantined));
            throw;
        }
        catch (SyncHubRejectedException ex) when (IsRevokedDevice(ex))
        {
            // Handoff 05: el hub revocó el dispositivo. Borrar la identidad local en el
            // siguiente contacto detiene los reintentos; se requiere un código nuevo para
            // volver a vincular esta instalación.
            var current = _settingsStore.LoadSettings();
            current.SyncDeviceId = null;
            _settingsStore.SaveSettings(current);

            var state = await _localStore.GetSnapshotStateAsync(cancellationToken).ConfigureAwait(false);
            var pending = await ReadPendingCountAsync(cancellationToken).ConfigureAwait(false);
            var quarantined = await _localStore.GetQuarantinedSaleCountAsync(cancellationToken).ConfigureAwait(false);
            UpdateStatus(new SyncStatusSnapshot(
                SyncRunState.Unlinked,
                IsLinked: false,
                PendingChanges: pending,
                LastSyncedAtUtc: state.LastSyncedAtUtc,
                LastError: ex.Message,
                HasSnapshot: state.HasSnapshot,
                DeviceName: deviceName,
                QuarantinedChanges: quarantined));
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var state = await _localStore.GetSnapshotStateAsync(cancellationToken).ConfigureAwait(false);
            var pending = await ReadPendingCountAsync(cancellationToken).ConfigureAwait(false);
            var quarantined = await _localStore.GetQuarantinedSaleCountAsync(cancellationToken).ConfigureAwait(false);
            UpdateStatus(new SyncStatusSnapshot(
                SyncRunState.Error,
                IsLinked: true,
                PendingChanges: pending,
                LastSyncedAtUtc: state.LastSyncedAtUtc,
                LastError: ex.Message,
                HasSnapshot: state.HasSnapshot,
                DeviceName: deviceName,
                QuarantinedChanges: quarantined));
            throw;
        }
    }

    private async Task<int> ReadPendingCountAsync(CancellationToken cancellationToken)
    {
        var outbox = await _localStore.GetPendingOutboxCountAsync(cancellationToken).ConfigureAwait(false);
        var invoices = await _localStore.GetPendingSupplierInvoiceCountAsync(cancellationToken).ConfigureAwait(false);
        return outbox + invoices;
    }

    private static bool IsRevokedDevice(SyncHubRejectedException exception)
        => exception.StatusCode == System.Net.HttpStatusCode.Forbidden
           && exception.Message.Contains(Core.Common.SyncDeviceMessages.Revoked, StringComparison.OrdinalIgnoreCase);

    public static TimeSpan ComputeBackoffDelay(int consecutiveFailures, IJitterProvider jitter)
    {
        var exponent = Math.Clamp(consecutiveFailures, 1, MaxBackoffExponent);
        var baseMilliseconds = (int)Math.Min(60_000d, 1_000d * Math.Pow(2, exponent));
        var jitterMilliseconds = jitter.GetJitterDelayMs(0, 1_000);
        return TimeSpan.FromMilliseconds(baseMilliseconds + jitterMilliseconds);
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        var consecutiveFailures = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                await SyncOnceAsync(cancellationToken).ConfigureAwait(false);
                consecutiveFailures = 0;
                delay = SyncInterval;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                consecutiveFailures++;
                delay = ComputeBackoffDelay(consecutiveFailures, _jitter);
                Core.Logging.ClientStateLogger.LogWarning(
                    $"[SYNC] Ciclo fallido ({consecutiveFailures}): {ex.Message}. Reintento en {delay.TotalSeconds:0.0}s.",
                    nameof(SyncCoordinator));
            }

            try
            {
                await _wake.WaitAsync(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
        }
    }

    private void UpdateStatus(SyncStatusSnapshot status)
    {
        lock (_gate)
        {
            _status = status;
        }

        var handler = StatusChanged;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler(this, status);
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogWarning(
                $"[SYNC] Un suscriptor de StatusChanged falló: {ex.Message}",
                nameof(SyncCoordinator));
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _loopCts?.Cancel();
        _loopCts?.Dispose();
        _loopCts = null;
        _wake.Dispose();
    }
}
