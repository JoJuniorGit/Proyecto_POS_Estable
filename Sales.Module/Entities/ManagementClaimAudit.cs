using System;
using System.ComponentModel.DataAnnotations;

namespace Sales.Module.Entities;

/// <summary>
/// Bitácora persistente de liberaciones forzadas y tomas de control administrativas sobre
/// reclamos exclusivos activos.
/// </summary>
public class ManagementClaimAudit
{
    public int Id { get; set; }

    [Required]
    [MaxLength(40)]
    public string ResourceType { get; set; } = string.Empty;

    public int ResourceId { get; set; }

    [Required]
    [MaxLength(40)]
    public string EventType { get; set; } = string.Empty;

    public int ActorUserId { get; set; }

    [Required]
    [MaxLength(150)]
    public string ActorUserName { get; set; } = string.Empty;

    [MaxLength(120)]
    public string? ActorTerminal { get; set; }

    public int? PreviousUserId { get; set; }

    [MaxLength(150)]
    public string? PreviousUserName { get; set; }

    [MaxLength(120)]
    public string? PreviousTerminal { get; set; }

    [MaxLength(300)]
    public string? Reason { get; set; }

    public DateTime OccurredAtUtc { get; set; }
}
