using System;

namespace Core.DTOs;

public static class ClaimResourceTypes
{
    public const string PendingPickup = "PendingPickup";
    public const string CreditCustomer = "CreditCustomer";
}

/// <summary>
/// Estado unificado de un reclamo exclusivo de gestión (lease con terminal, sesión y TTL).
/// </summary>
public class ResourceClaimDto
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
}

public class ClaimResourceRequestDto
{
    public string? Action { get; set; }
    public string? Terminal { get; set; }
    public string? SessionId { get; set; }
    public bool Takeover { get; set; }
    public string? Reason { get; set; }
}

public class HeartbeatClaimRequestDto
{
    public Guid? ClaimToken { get; set; }
    public string? Terminal { get; set; }
    public string? SessionId { get; set; }
}

public class ReleaseClaimRequestDto
{
    public Guid? ClaimToken { get; set; }
    public string? Terminal { get; set; }
    public string? SessionId { get; set; }
    public string? Reason { get; set; }
}
