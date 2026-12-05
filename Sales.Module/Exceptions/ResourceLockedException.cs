using System;

namespace Sales.Module.Exceptions;

/// <summary>
/// Conflicto de exclusividad sobre un reclamo de gestión (recurso tomado por otra caja o
/// reclamo perdido por expiración/liberación forzada).
/// </summary>
public class ResourceLockedException : InvalidOperationException
{
    public const string LostClaimMessage =
        "Perdiste el control de gestión sobre este registro porque fue liberado o tomado por otra caja.";

    public string ResourceType { get; }
    public int ResourceId { get; }
    public int? ClaimedByUserId { get; }
    public string? ClaimedByUser { get; }
    public string? ClaimedByTerminal { get; }
    public string ClaimAction { get; }
    public DateTime? ClaimedAtUtc { get; }
    public DateTime? ExpiresAtUtc { get; }
    public bool IsLostClaim { get; }

    public ResourceLockedException(
        string resourceType,
        int resourceId,
        int? claimedByUserId,
        string? claimedByUser,
        string? claimedByTerminal,
        string claimAction,
        DateTime? claimedAtUtc,
        DateTime? expiresAtUtc,
        bool isLostClaim = false,
        string? customMessage = null)
        : base(customMessage ?? BuildMessage(isLostClaim, claimedByUser, claimedByTerminal))
    {
        ResourceType = resourceType;
        ResourceId = resourceId;
        ClaimedByUserId = claimedByUserId;
        ClaimedByUser = claimedByUser;
        ClaimedByTerminal = claimedByTerminal;
        ClaimAction = claimAction;
        ClaimedAtUtc = claimedAtUtc;
        ExpiresAtUtc = expiresAtUtc;
        IsLostClaim = isLostClaim;
    }

    private static string BuildMessage(bool isLostClaim, string? user, string? terminal)
    {
        if (isLostClaim)
        {
            return LostClaimMessage;
        }

        var safeUser = string.IsNullOrWhiteSpace(user) ? "otro cajero" : user.Trim();
        var safeTerminal = string.IsNullOrWhiteSpace(terminal) ? "otra caja" : terminal.Trim();
        return $"Este registro está siendo gestionado actualmente por {safeUser} ({safeTerminal}).";
    }
}
