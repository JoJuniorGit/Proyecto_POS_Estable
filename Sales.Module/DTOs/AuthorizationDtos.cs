using Core.Entities;
using Sales.Module.Entities;

namespace Sales.Module.DTOs;

public sealed record CreateAuthorizationRequestDto
{
    public int RequestedByUserId { get; init; }
    public string RequestedByName { get; init; } = string.Empty;
    public UserRole RequesterRole { get; init; }
    public AuthorizationActionType ActionType { get; init; }
    public int? SaleId { get; init; }
    public string ContextJson { get; init; } = string.Empty;
    public string ContextHash { get; init; } = string.Empty;
    public string? Terminal { get; init; }
}

public enum CreateAuthorizationOutcome
{
    Created,
    Deduplicated,
    ElevationNotRequired,
    DriverBlocked,
    SaleAccessDenied,
    UnknownAction,
    ContextTooLarge
}

public sealed record AuthorizationRequestDto
{
    public int Id { get; init; }
    public AuthorizationActionType ActionType { get; init; }
    public int? SaleId { get; init; }
    public int RequestedByUserId { get; init; }
    public string RequestedByName { get; init; } = string.Empty;
    public string? Terminal { get; init; }
    public AuthorizationStatus Status { get; init; }
    public int RemainingLifetimeSeconds { get; init; }
    public AuthorizationResolutionMode? ResolutionMode { get; init; }
    public int? ResolvedByUserId { get; init; }
    public string? ResolvedByName { get; init; }
    public string? ResolutionReason { get; init; }
    public string ContextJson { get; init; } = string.Empty;
    public string ContextHash { get; init; } = string.Empty;
    public DateTime CreatedAt { get; init; }
    public DateTime ExpiresAt { get; init; }
    public DateTime? ResolvedAt { get; init; }
    public DateTime? ConsumedAt { get; init; }
}

public sealed record CreateAuthorizationResult(
    CreateAuthorizationOutcome Outcome,
    AuthorizationRequestDto? Request = null,
    string? Message = null);

public enum ResolveAuthorizationOutcome
{
    Resolved,
    AlreadyResolved,
    Expired,
    NotFound
}

public sealed record ResolveAuthorizationResult(
    ResolveAuthorizationOutcome Outcome,
    AuthorizationRequestDto? Request = null,
    string? Message = null);

public enum LocalResolveOutcome
{
    Resolved,
    InvalidCredentials,
    LockedOut,
    AlreadyResolved,
    Expired,
    NotFound
}

public sealed record LocalResolveResult(
    LocalResolveOutcome Outcome,
    AuthorizationRequestDto? Request = null,
    int? SupervisorUserId = null,
    string? SupervisorName = null,
    string? Message = null);

public enum ConsumeAuthorizationOutcome
{
    Consumed,
    NotFound,
    NotApproved,
    AlreadyConsumed,
    WrongUser,
    WrongAction,
    WrongSale,
    ContextMismatch,
    TokenExpired
}

public sealed record ConsumeAuthorizationResult(
    ConsumeAuthorizationOutcome Outcome,
    string? Message = null,
    int? RequestId = null,
    int? AuthorizedByUserId = null);

/// <summary>
/// Lote 11 (S1): el token de autorización no pudo reclamarse dentro de la transacción financiera.
/// El servicio de dominio la lanza y el controlador la traduce al 403 del contrato de la acción
/// protegida; la transacción ya se revirtió, por lo que el token no quedó consumido.
/// </summary>
public sealed class AuthorizationConsumeFailedException : Exception
{
    public AuthorizationConsumeFailedException(ConsumeAuthorizationOutcome outcome, string? message = null)
        : base(message ?? "La autorización presentada no es válida o ya fue utilizada.")
    {
        Outcome = outcome;
    }

    public ConsumeAuthorizationOutcome Outcome { get; }
}

/// <summary>
/// Lote 11 (S1): contexto de caja chica calculado DENTRO de la transaccion del servicio (la tasa y
/// la valoracion bimonetaria son server-side). El controlador lo traduce al contexto canonico de
/// Backend.API para consumir el token con el binding exacto.
/// </summary>
public sealed record PettyCashAuthorizationInput(
    int SessionId,
    PettyCashCurrency Currency,
    decimal AmountBsS,
    decimal AmountUsd,
    PettyCashCategory Category,
    bool IsCancellation,
    int? ExpenseId,
    string? Beneficiary,
    string? Concept);

/// <summary>
/// Lote 11 (S1): contexto de sobregiro calculado por la evaluacion de solvencia dentro de la
/// transaccion de cierre; el controlador lo traduce al contexto canonico de consumo.
/// </summary>
public sealed record CreditOverLimitAuthorizationInput(
    int CustomerId,
    int SaleId,
    decimal FinancedUSD,
    decimal AvailableCreditUSD,
    string? CustomerName,
    string Message);

// 8.151 (W1, design D4): desenlaces de la cancelacion del solicitante. La transicion
// Pending -> Cancelled es atomica y solo el dueno de la solicitud puede reclamarla.
public enum CancelAuthorizationOutcome
{
    Cancelled,
    AlreadyResolved,
    Expired,
    NotFound,
    Forbidden
}

public sealed record CancelAuthorizationResult(
    CancelAuthorizationOutcome Outcome,
    AuthorizationRequestDto? Request = null,
    string? Message = null);
