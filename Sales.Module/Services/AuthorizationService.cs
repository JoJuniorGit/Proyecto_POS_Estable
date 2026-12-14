using Core.Entities;
using Core.Interfaces;
using Core.Security;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using System.Text.RegularExpressions;

namespace Sales.Module.Services;

/// <summary>
/// 8.150 (T2, design D2): maquina de estados de autorizaciones remotas. Toda transicion
/// terminal (Approved/Rejected/Expired) se reclama con un UPDATE condicional sobre
/// Status = Pending y agrega exactamente una fila AuthorizationAudit en la misma transaccion;
/// la primera respuesta gana y el consumo del token es single-use. 8.188-H1 agrega la jerarquia
/// del egreso de caja chica: un Manager puede emitir la solicitud (aprobador derivado Admin) y
/// solo un Admin resuelve las solicitudes creadas por un Manager.
/// </summary>
public partial class AuthorizationService : IAuthorizationService
{
    // Lote 10 residual: las devoluciones con muchas lineas no entran en 4 KB. 16 KB cubre
    // carritos grandes sin abrir un vector de payloads ilimitados.
    private const int MaxContextJsonBytes = 16384;

    // Lote 11 (S2): la auditoria de consumo reutiliza la fila append-only existente; el motivo
    // distingue el evento de consumo de la resolucion del supervisor que habilito el token.
    public const string ConsumptionAuditReason = "TokenConsumed";

    // 8.188-H1 (Paso 13, S4): negacion de autoridad al resolver el egreso de caja chica. El
    // contrato de ResolveAuthorizationOutcome solo expone desenlaces terminales y NotFound: la
    // negacion se reporta con el unico desenlace no terminal y con la solicitud SIN reclamar
    // (falla cerrado), de modo que un Admin todavia pueda aprobarla.
    private const string PettyCashAdminApproverRequiredMessage =
        "Esta solicitud de caja chica fue creada por un Supervisor: solo un Administrador puede autorizarla.";

    // W1: el indice unico parcial de dedupe y las dos formas de nombrarlo que exponen los
    // proveedores (Npgsql: constraint/indice; SQLite: columnas, nunca el nombre del indice).
    private const string PendingDedupeIndexName = "IX_AuthorizationRequests_PendingDedupe";
    private const string SqlitePendingDedupeViolation =
        "UNIQUE constraint failed: AuthorizationRequests.RequestedByUserId, AuthorizationRequests.SaleId, AuthorizationRequests.ActionType";

    private static readonly string _dummyPasswordHash = PasswordHasher.HashPassword("dummy-8.150-local");

    private readonly SalesDbContext _db;
    private readonly TimeSpan _requestTimeout;
    private readonly TimeSpan _tokenTtl;
    private readonly ISystemSettingsService? _settingsService;

    public AuthorizationService(
        SalesDbContext db,
        TimeSpan? requestTimeout = null,
        TimeSpan? tokenTtl = null,
        ISystemSettingsService? settingsService = null)
    {
        ArgumentNullException.ThrowIfNull(db);

        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(60);
        _tokenTtl = tokenTtl ?? TimeSpan.FromSeconds(60);

        if (_requestTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(requestTimeout), "El timeout de la solicitud debe ser positivo.");
        }

        if (_tokenTtl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(tokenTtl), "El TTL del token debe ser positivo.");
        }

        _db = db;
        _settingsService = settingsService;
    }

    public static bool IsElevatedRole(UserRole role) => role is UserRole.Admin or UserRole.Manager;

    /// <summary>
    /// 8.188-H1 (Paso 13, S4): excepcion explicita por accion al cortocircuito historico de
    /// elevacion. La solicitud de caja chica creada por un Manager (sobre el umbral) debe poder
    /// emitirse: su aprobador derivado es un Admin y sin la solicitud la espera degrada a Failed.
    /// Admin conserva la auto-autorizacion (no requiere solicitud) y las acciones historicas
    /// (ManualPriceOverride/CreditOverLimit) mantienen la semantica intacta para todo rol elevado.
    /// </summary>
    private static bool AllowsElevatedRequester(UserRole role, AuthorizationActionType actionType)
        => role == UserRole.Manager && actionType is AuthorizationActionType.PettyCashExpense or AuthorizationActionType.CustomerAdvanceRefund;

    private async Task<IReadOnlyList<UserRole>> GetManualPriceAllowedRolesAsync(CancellationToken cancellationToken)
    {
        if (_settingsService is null)
        {
            return Core.Services.ManualPricePolicy.DefaultAllowedRoles;
        }

        var raw = await _settingsService.GetSettingAsync(Core.Constants.SettingKeys.ManualPriceOverrideAllowedRoles);
        return Core.Services.ManualPricePolicy.ParseStoredOrDefault(raw);
    }

    /// <summary>
    /// Rol y estado activo persistidos del usuario (fuente de verdad para resolver): la fila
    /// ausente devuelve null y la regla falla cerrado.
    /// </summary>
    private async Task<(UserRole Role, bool IsActive)?> FindUserStateAsync(int userId, CancellationToken cancellationToken)
    {
        var user = await _db.Users
            .AsNoTracking()
            .Where(candidate => candidate.Id == userId)
            .Select(candidate => new { candidate.Role, candidate.IsActive })
            .FirstOrDefaultAsync(cancellationToken);

        return user is null ? null : (user.Role, user.IsActive);
    }

    /// <summary>
    /// Rol persistido del usuario (fuente de verdad para la jerarquia de caja chica): la fila
    /// ausente devuelve null y la regla falla cerrado.
    /// </summary>
    private async Task<UserRole?> FindUserRoleAsync(int userId, CancellationToken cancellationToken)
    {
        var user = await _db.Users
            .AsNoTracking()
            .Where(candidate => candidate.Id == userId)
            .Select(candidate => new { candidate.Role })
            .FirstOrDefaultAsync(cancellationToken);

        return user?.Role;
    }

    private async Task<User?> FindUserAsync(string searchInput, CancellationToken cancellationToken)
    {
        var searchLower = searchInput.ToLower();
        var withV = searchInput.StartsWith("V-", StringComparison.OrdinalIgnoreCase) ? searchLower : "v-" + searchLower;
        var digitsOnly = Regex.Replace(searchInput, @"[^\d]", "");

        // Lote 10 (S4): igualdad exacta case-insensitive (aprovecha ix_users_username_lower).
        // ILIKE interpretaba % y _ como wildcards y permitia resolver un usuario arbitrario.
        return await _db.Users.FirstOrDefaultAsync(user =>
            user.Username.ToLower() == searchLower ||
            user.Cedula.ToLower() == searchLower ||
            user.Cedula.ToLower() == withV ||
            (digitsOnly.Length > 0 && (user.Cedula.ToLower() == "v-" + digitsOnly || user.Cedula == digitsOnly)),
            cancellationToken);
    }

    private Task<AuthorizationRequest?> LoadRequestAsync(int requestId, CancellationToken cancellationToken)
        => _db.AuthorizationRequests.AsNoTracking().FirstOrDefaultAsync(candidate => candidate.Id == requestId, cancellationToken);

    private Task<int> ClaimExpiryAsync(int requestId, DateTime now, CancellationToken cancellationToken)
    {
        var tokenFloor = now.Subtract(_tokenTtl);

        return _db.AuthorizationRequests
            .Where(candidate => candidate.Id == requestId
                && ((candidate.Status == AuthorizationStatus.Pending && candidate.ExpiresAt <= now)
                    || (candidate.Status == AuthorizationStatus.Approved
                        && candidate.ConsumedAt == null
                        && candidate.ResolvedAt != null
                        && candidate.ResolvedAt <= tokenFloor)))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(candidate => candidate.Status, AuthorizationStatus.Expired)
                .SetProperty(candidate => candidate.ResolvedAt, now), cancellationToken);
    }

    private static AuthorizationAudit BuildAudit(
        AuthorizationRequest request,
        AuthorizationStatus status,
        AuthorizationResolutionMode? mode,
        int? resolverUserId,
        string? resolverName,
        string? reason,
        DateTime resolvedAt)
        => new()
        {
            RequestId = request.Id,
            ActionType = request.ActionType,
            SaleId = request.SaleId,
            Terminal = request.Terminal,
            RequestedByUserId = request.RequestedByUserId,
            RequestedByName = request.RequestedByName,
            Status = status,
            ResolutionMode = mode,
            ResolvedByUserId = resolverUserId,
            ResolvedByName = resolverName,
            Reason = reason,
            ContextJson = request.ContextJson,
            RequestedAt = request.CreatedAt,
            ResolvedAt = resolvedAt
        };

    private enum CurrentRequestState
    {
        NotFound,
        Terminal,
        Expired,
        Open
    }

    private static CurrentRequestState ClassifyCurrent(AuthorizationRequest? current, DateTime now)
    {
        if (current is null)
        {
            return CurrentRequestState.NotFound;
        }

        if (current.Status is AuthorizationStatus.Approved or AuthorizationStatus.Rejected or AuthorizationStatus.Cancelled)
        {
            return CurrentRequestState.Terminal;
        }

        return current.Status == AuthorizationStatus.Expired || now >= current.ExpiresAt
            ? CurrentRequestState.Expired
            : CurrentRequestState.Open;
    }

    private static AuthorizationRequestDto ToDto(AuthorizationRequest request, DateTime now)
    {
        var remainingLifetimeSeconds = request.Status == AuthorizationStatus.Pending
            ? (int)Math.Max(0, Math.Ceiling((request.ExpiresAt - now).TotalSeconds))
            : 0;

        return new AuthorizationRequestDto
        {
            Id = request.Id,
            ActionType = request.ActionType,
            SaleId = request.SaleId,
            RequestedByUserId = request.RequestedByUserId,
            RequestedByName = request.RequestedByName,
            Terminal = request.Terminal,
            Status = request.Status,
            RemainingLifetimeSeconds = remainingLifetimeSeconds,
            ResolutionMode = request.ResolutionMode,
            ResolvedByUserId = request.ResolvedByUserId,
            ResolvedByName = request.ResolvedByName,
            ResolutionReason = request.ResolutionReason,
            ContextJson = request.ContextJson,
            ContextHash = request.ContextHash,
            CreatedAt = request.CreatedAt,
            ExpiresAt = request.ExpiresAt,
            ResolvedAt = request.ResolvedAt,
            ConsumedAt = request.ConsumedAt
        };
    }

    private static DateTime UtcNowSeconds()
    {
        var utcNow = DateTime.UtcNow;
        return utcNow.AddTicks(-(utcNow.Ticks % TimeSpan.TicksPerSecond));
    }
}
