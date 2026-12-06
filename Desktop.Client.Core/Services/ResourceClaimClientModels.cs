using System;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Core.Common;
using Core.Helpers;
using Core.Logging;

namespace Desktop.Client.Services;

public class ResourceClaimClientDto
{
    public string ResourceType { get; set; } = string.Empty;
    public int ResourceId { get; set; }
    public Guid? ClaimToken { get; set; }
    public string? SessionId { get; set; }
    public int? ClaimedByUserId { get; set; }
    public string? ClaimedByUser { get; set; }
    public string? ClaimedByTerminal { get; set; }
    public string ClaimAction { get; set; } = "Management";
    public DateTime? ClaimedAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public bool IsOwnedByCurrentSession { get; set; }
    public bool IsActive { get; set; }

    public bool HasOwnLock => IsActive && IsOwnedByCurrentSession;
    public bool HasForeignLock => IsActive && !IsOwnedByCurrentSession;

    public string LockBadgeText => !IsActive
        ? string.Empty
        : IsOwnedByCurrentSession
            ? "En gestión (tú)"
            : $"En gestión · {SafeUser} / {SafeTerminal}";

    public string LockTooltipText => !IsActive
        ? string.Empty
        : IsOwnedByCurrentSession
            ? $"Tienes el control exclusivo en {SafeTerminal}{FormatRemainingSuffix()}."
            : $"Gestionado actualmente por {SafeUser} en {SafeTerminal}{FormatRemainingSuffix()}.";

    private string SafeUser => string.IsNullOrWhiteSpace(ClaimedByUser) ? "Otro cajero" : ClaimedByUser.Trim();
    private string SafeTerminal => string.IsNullOrWhiteSpace(ClaimedByTerminal) ? "Otra caja" : ClaimedByTerminal.Trim();

    private string FormatRemainingSuffix()
    {
        if (!ExpiresAt.HasValue)
        {
            return string.Empty;
        }

        var remaining = ExpiresAt.Value.ToUniversalTime() - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            return " (expira pronto)";
        }

        var seconds = (int)Math.Ceiling(remaining.TotalSeconds);
        return $" (~{seconds}s restantes)";
    }
}

public sealed class ClaimConflictException : InvalidOperationException
{
    public ResourceClaimClientDto? ActiveClaim { get; }
    public bool IsLostClaim { get; }

    public ClaimConflictException(
        string message,
        ResourceClaimClientDto? activeClaim = null,
        bool isLostClaim = false)
        : base(message)
    {
        ActiveClaim = activeClaim;
        IsLostClaim = isLostClaim;
    }

    public static bool TryParseFromBody(string body, out ClaimConflictException? exception)
    {
        exception = null;
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var root = doc.RootElement;
            var errorCode = TryGetString(root, "error");
            var isLostClaim = TryGetBool(root, "isLostClaim")
                || string.Equals(errorCode, "ClaimLost", StringComparison.OrdinalIgnoreCase);

            var claimedByUser = TryGetString(root, "claimedByUser") ?? TryGetString(root, "claimedByUserName");
            var claimedByTerminal = TryGetString(root, "claimedByTerminal");
            var claimAction = TryGetString(root, "claimAction");
            var claimedByUserId = TryGetInt(root, "claimedByUserId");
            var claimedAt = TryGetDateTime(root, "claimedAt") ?? TryGetDateTime(root, "claimedAtUtc");
            var expiresAt = TryGetDateTime(root, "expiresAt");

            bool looksLikeClaimConflict = isLostClaim
                || string.Equals(errorCode, "ResourceLocked", StringComparison.OrdinalIgnoreCase)
                || !string.IsNullOrWhiteSpace(claimedByUser)
                || !string.IsNullOrWhiteSpace(claimedByTerminal)
                || claimedByUserId.HasValue;

            if (!looksLikeClaimConflict)
            {
                return false;
            }

            var message = ApiErrorParser.FromBody(body, "Este registro está siendo gestionado por otra caja.");
            var claim = (!string.IsNullOrWhiteSpace(claimedByUser) || !string.IsNullOrWhiteSpace(claimedByTerminal) || claimedByUserId.HasValue)
                ? new ResourceClaimClientDto
                {
                    ClaimedByUserId = claimedByUserId,
                    ClaimedByUser = claimedByUser,
                    ClaimedByTerminal = claimedByTerminal,
                    ClaimAction = claimAction ?? "Management",
                    ClaimedAt = claimedAt,
                    ExpiresAt = expiresAt,
                    IsOwnedByCurrentSession = false,
                    IsActive = !isLostClaim
                }
                : null;

            exception = new ClaimConflictException(message, claim, isLostClaim);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? TryGetString(JsonElement root, string name)
    {
        if (TryGetPropertyIgnoreCase(root, name, out var el) && el.ValueKind == JsonValueKind.String)
        {
            return el.GetString();
        }
        return null;
    }

    private static bool TryGetBool(JsonElement root, string name)
    {
        if (TryGetPropertyIgnoreCase(root, name, out var el))
        {
            if (el.ValueKind == JsonValueKind.True) return true;
            if (el.ValueKind == JsonValueKind.False) return false;
        }
        return false;
    }

    private static int? TryGetInt(JsonElement root, string name)
    {
        if (TryGetPropertyIgnoreCase(root, name, out var el) && el.TryGetInt32(out var val))
        {
            return val;
        }
        return null;
    }

    private static DateTime? TryGetDateTime(JsonElement root, string name)
    {
        if (TryGetPropertyIgnoreCase(root, name, out var el) && el.ValueKind == JsonValueKind.String)
        {
            if (DateTime.TryParse(el.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt))
            {
                return dt;
            }
        }
        return null;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement root, string name, out JsonElement value)
    {
        if (root.TryGetProperty(name, out value))
        {
            return true;
        }
        foreach (var prop in root.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }
}

/// <summary>
/// Controlador reutilizable de lease (Acquire -> Heartbeat periódico -> Release) para módulos WPF.
/// Evita timers huérfanos o bloqueos colgados cuando cambia el ítem, se cierra el modal o termina la sesión.
/// </summary>
public sealed class ClaimLeaseController : IDisposable
{
    private static readonly TimeSpan DefaultHeartbeatInterval = TimeSpan.FromSeconds(25);

    private readonly Func<int, CancellationToken, Task<ResourceClaimClientDto?>> _acquireAsync;
    private readonly Func<int, Guid?, CancellationToken, Task<ResourceClaimClientDto?>> _heartbeatAsync;
    private readonly Func<int, Guid?, bool, CancellationToken, Task> _releaseAsync;
    private readonly TimeSpan _heartbeatInterval;
    private readonly SemaphoreSlim _sync = new(1, 1);

    private CancellationTokenSource? _heartbeatCts;
    private Task? _heartbeatTask;
    private bool _disposed;

    public int? ActiveResourceId { get; private set; }
    public Guid? ActiveClaimToken { get; private set; }
    public ResourceClaimClientDto? CurrentClaim { get; private set; }

    public event Action<int, ClaimConflictException>? LeaseLost;

    public ClaimLeaseController(
        Func<int, CancellationToken, Task<ResourceClaimClientDto?>> acquireAsync,
        Func<int, Guid?, CancellationToken, Task<ResourceClaimClientDto?>> heartbeatAsync,
        Func<int, Guid?, bool, CancellationToken, Task> releaseAsync,
        TimeSpan? heartbeatInterval = null)
    {
        _acquireAsync = acquireAsync ?? throw new ArgumentNullException(nameof(acquireAsync));
        _heartbeatAsync = heartbeatAsync ?? throw new ArgumentNullException(nameof(heartbeatAsync));
        _releaseAsync = releaseAsync ?? throw new ArgumentNullException(nameof(releaseAsync));
        _heartbeatInterval = heartbeatInterval is { TotalMilliseconds: > 0 } interval
            ? interval
            : DefaultHeartbeatInterval;
    }

    public async Task<ResourceClaimClientDto?> AcquireAsync(int resourceId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _sync.WaitAsync(cancellationToken);
        try
        {
            if (ActiveResourceId.HasValue && ActiveResourceId.Value != resourceId)
            {
                await ReleaseCoreAsync(cancellationToken);
            }

            StopHeartbeatNoLock();
            var claim = await _acquireAsync(resourceId, cancellationToken);
            if (claim == null)
            {
                ActiveResourceId = null;
                ActiveClaimToken = null;
                CurrentClaim = null;
                return null;
            }

            ActiveResourceId = resourceId;
            ActiveClaimToken = claim.ClaimToken;
            CurrentClaim = claim;
            StartHeartbeatNoLock(resourceId, claim.ClaimToken);
            return claim;
        }
        catch (ClaimConflictException)
        {
            StopHeartbeatNoLock();
            ActiveResourceId = null;
            ActiveClaimToken = null;
            CurrentClaim = null;
            throw;
        }
        finally
        {
            _sync.Release();
        }
    }

    public async Task ReleaseAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        await _sync.WaitAsync(cancellationToken);
        try
        {
            await ReleaseCoreAsync(cancellationToken);
        }
        finally
        {
            _sync.Release();
        }
    }

    public async Task ForceReleaseAsync(int resourceId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _sync.WaitAsync(cancellationToken);
        try
        {
            StopHeartbeatNoLock();
            await _releaseAsync(resourceId, null, true, cancellationToken);
            if (ActiveResourceId == resourceId)
            {
                ActiveResourceId = null;
                ActiveClaimToken = null;
                CurrentClaim = null;
            }
        }
        finally
        {
            _sync.Release();
        }
    }

    public void ClearAfterServerCompletion(int resourceId)
    {
        if (ActiveResourceId != resourceId)
        {
            return;
        }

        StopHeartbeatNoLock();
        ActiveResourceId = null;
        ActiveClaimToken = null;
        CurrentClaim = null;
    }

    private async Task ReleaseCoreAsync(CancellationToken cancellationToken)
    {
        StopHeartbeatNoLock();
        var resourceId = ActiveResourceId;
        var token = ActiveClaimToken;
        ActiveResourceId = null;
        ActiveClaimToken = null;
        CurrentClaim = null;

        if (!resourceId.HasValue)
        {
            return;
        }

        try
        {
            await _releaseAsync(resourceId.Value, token, false, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ClientStateLogger.LogWarning($"[LOCK] No se pudo liberar reclamo #{resourceId.Value}: {ex.Message}", nameof(ClaimLeaseController));
        }
    }

    private void StartHeartbeatNoLock(int resourceId, Guid? claimToken)
    {
        var cts = new CancellationTokenSource();
        _heartbeatCts = cts;
        _heartbeatTask = RunHeartbeatLoopAsync(resourceId, claimToken, cts.Token);
    }

    private async Task RunHeartbeatLoopAsync(int resourceId, Guid? claimToken, CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(_heartbeatInterval);
            while (await timer.WaitForNextTickAsync(token))
            {
                try
                {
                    var renewed = await _heartbeatAsync(resourceId, claimToken, token);
                    if (renewed != null && ActiveResourceId == resourceId)
                    {
                        CurrentClaim = renewed;
                    }
                }
                catch (ClaimConflictException ex)
                {
                    StopHeartbeatNoLock();
                    if (ActiveResourceId == resourceId)
                    {
                        ActiveResourceId = null;
                        ActiveClaimToken = null;
                        CurrentClaim = null;
                    }
                    LeaseLost?.Invoke(resourceId, ex);
                    break;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    ClientStateLogger.LogWarning($"[LOCK] Fallo temporal en heartbeat #{resourceId}: {ex.Message}", nameof(ClaimLeaseController));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelado limpiamente al cerrar o cambiar de registro
        }
    }

    private void StopHeartbeatNoLock()
    {
        try
        {
            _heartbeatCts?.Cancel();
            _heartbeatCts?.Dispose();
        }
        catch
        {
            // Ignore disposal races
        }
        finally
        {
            _heartbeatCts = null;
            _heartbeatTask = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        var pendingId = ActiveResourceId;
        var pendingToken = ActiveClaimToken;
        StopHeartbeatNoLock();
        ActiveResourceId = null;
        ActiveClaimToken = null;
        CurrentClaim = null;

        if (pendingId.HasValue)
        {
            _releaseAsync(pendingId.Value, pendingToken, false, CancellationToken.None)
                .SafeFireAndForget("ClaimLeaseController.DisposeRelease");
        }

        _sync.Dispose();
    }
}
