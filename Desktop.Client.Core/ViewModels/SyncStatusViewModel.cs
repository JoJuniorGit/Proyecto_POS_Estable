using CommunityToolkit.Mvvm.ComponentModel;
using Desktop.Client.Services;
using Desktop.Client.Sync;

namespace Desktop.Client.ViewModels;

/// <summary>
/// Estado visible del sync (handoff 04-A). El coordinador publica snapshots inmutables desde el
/// hilo de background; este VM solo marshalea etiquetas al dispatcher de UI y nunca hace I/O en el
/// hilo de UI ni bloquea al coordinador.
/// </summary>
public partial class SyncStatusViewModel : ObservableObject, IDisposable
{
    private readonly ISyncCoordinator _coordinator;
    private readonly IDispatcherInvoker _dispatcher;
    private readonly UserSession? _userSession;
    private int _disposed;

    [ObservableProperty]
    private SyncRunState _state = SyncRunState.Idle;

    [ObservableProperty]
    private string _stateLabel = "Sync en espera";

    [ObservableProperty]
    private string _stateKey = "idle";

    [ObservableProperty]
    private string _lastSyncDisplay = "Última sync: —";

    [ObservableProperty]
    private string _detail = string.Empty;

    [ObservableProperty]
    private int _pendingCount;

    [ObservableProperty]
    private int _quarantinedCount;

    [ObservableProperty]
    private bool _isPending;

    [ObservableProperty]
    private bool _isVisible;

    public SyncStatusViewModel(ISyncCoordinator coordinator, IDispatcherInvoker dispatcher, UserSession? userSession = null)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(dispatcher);

        _coordinator = coordinator;
        _dispatcher = dispatcher;
        _userSession = userSession;

        _coordinator.StatusChanged += OnStatusChanged;
        if (_userSession is not null)
        {
            _userSession.SessionChanged += OnSessionChanged;
        }

        Refresh();
    }

    /// <summary>Aplica el snapshot actual sin esperar red. Seguro para llamar desde el ctor o tests.</summary>
    public void Refresh() => _dispatcher.BeginInvoke(() => Apply(_coordinator.Status));

    private void OnStatusChanged(object? sender, SyncStatusSnapshot status)
        => _dispatcher.BeginInvoke(() => Apply(status));

    private void OnSessionChanged()
        => _dispatcher.BeginInvoke(() => Apply(_coordinator.Status));

    private void Apply(SyncStatusSnapshot status)
    {
        State = status.State;
        StateKey = status.State.ToString().ToLowerInvariant();
        PendingCount = status.PendingChanges;
        QuarantinedCount = status.QuarantinedChanges;
        IsPending = status.PendingChanges > 0;
        StateLabel = BuildLabel(status);
        LastSyncDisplay = status.LastSyncedAtUtc is { } lastSynced
            ? $"Última sync: {lastSynced.ToLocalTime():dd/MM HH:mm}"
            : "Última sync: —";
        Detail = BuildDetail(status);
        if (status.MergeNotices > 0)
        {
            Detail = $"{Detail} · {status.MergeNotices} producto(s) fusionado(s) por SKU (sin duplicado)";
        }
        IsVisible = _userSession?.IsLoggedIn == true;
    }

    private static string BuildLabel(SyncStatusSnapshot status) => status.State switch
    {
        SyncRunState.Unlinked => "Sin vincular",
        SyncRunState.Syncing => "Sincronizando…",
        SyncRunState.Synced => status.QuarantinedChanges > 0
            ? $"Cuarentena: {status.QuarantinedChanges}"
            : status.PendingChanges > 0
                ? $"Pendientes: {status.PendingChanges}"
                : "Sincronizado",
        SyncRunState.Offline => status.QuarantinedChanges > 0
            ? $"Offline · cuarentena: {status.QuarantinedChanges}"
            : "Offline",
        SyncRunState.Error => "Error de sync",
        _ => "Sync en espera"
    };

    private static string BuildDetail(SyncStatusSnapshot status)
    {
        var device = string.IsNullOrWhiteSpace(status.DeviceName) ? "equipo" : status.DeviceName;
        var sync = status.LastSyncedAtUtc is { } lastSynced
            ? $"última sync {lastSynced.ToLocalTime():dd/MM/yyyy HH:mm}"
            : "sin sync previa";

        return status.State switch
        {
            SyncRunState.Unlinked => "Vincule este equipo con el hub para descargar el catálogo offline.",
            SyncRunState.Offline => string.IsNullOrWhiteSpace(status.LastError)
                ? $"Hub inalcanzable · {sync}"
                : $"Hub inalcanzable: {status.LastError} · {sync}",
            SyncRunState.Error => string.IsNullOrWhiteSpace(status.LastError)
                ? $"Error de sincronización · {sync}"
                : $"{status.LastError} · {sync}",
            SyncRunState.Synced when status.QuarantinedChanges > 0 =>
                $"{status.QuarantinedChanges} venta(s) en cuarentena; revise el historial y reintente · dispositivo {device} · {sync}",
            SyncRunState.Synced when status.PendingChanges > 0 =>
                $"{status.PendingChanges} cambio(s) pendiente(s) de enviar · dispositivo {device} · {sync}",
            SyncRunState.Synced => $"Catálogo al día · dispositivo {device} · {sync}",
            SyncRunState.Syncing => $"Dispositivo {device} · {sync}",
            _ => $"Dispositivo {device} · {sync}"
        };
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _coordinator.StatusChanged -= OnStatusChanged;
        if (_userSession is not null)
        {
            _userSession.SessionChanged -= OnSessionChanged;
        }
    }
}
