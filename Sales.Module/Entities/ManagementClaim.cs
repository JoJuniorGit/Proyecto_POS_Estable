using System;
using System.ComponentModel.DataAnnotations;

namespace Sales.Module.Entities;

/// <summary>
/// Lease exclusivo de gestión concurrente sobre un recurso operativo (Retiros Pendientes por
/// SaleId o Cartera CxC por CustomerId) con expiración por TTL, heartbeat y terminal.
/// </summary>
public class ManagementClaim
{
    public int Id { get; set; }

    [Required]
    [MaxLength(40)]
    public string ResourceType { get; set; } = string.Empty;

    public int ResourceId { get; set; }

    public Guid ClaimToken { get; set; }

    [Required]
    [MaxLength(120)]
    public string SessionId { get; set; } = string.Empty;

    public int ClaimedByUserId { get; set; }

    [Required]
    [MaxLength(150)]
    public string ClaimedByUserName { get; set; } = string.Empty;

    [Required]
    [MaxLength(120)]
    public string ClaimedByTerminal { get; set; } = string.Empty;

    [Required]
    [MaxLength(40)]
    public string ClaimAction { get; set; } = "Management";

    public DateTime ClaimedAtUtc { get; set; }

    public DateTime LastHeartbeatAtUtc { get; set; }

    public DateTime ExpiresAtUtc { get; set; }
}
