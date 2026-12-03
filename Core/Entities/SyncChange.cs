namespace Core.Entities;

public enum SyncOperation
{
    Upsert = 0,
    Append = 1,
    Delete = 2
}

/// <summary>
/// Journal global del hub. La secuencia (identity) es la única fuente de orden; los cambios
/// propios del dispositivo también se emiten y el cliente los ignora por ClientChangeId.
/// DeviceId = Guid.Empty identifica un cambio originado en el hub (p. ej. settings).
/// </summary>
public class SyncChange
{
    public long Sequence { get; set; }

    public Guid DeviceId { get; set; }

    public Guid ClientChangeId { get; set; }

    public string EntityType { get; set; } = string.Empty;

    public Guid EntitySyncId { get; set; }

    public SyncOperation Operation { get; set; } = SyncOperation.Upsert;

    public string PayloadJson { get; set; } = "{}";

    public DateTime AppliedAtUtc { get; set; } = DateTime.UtcNow;

    public int? AppliedByUserId { get; set; }

    public string? ResultJson { get; set; }
}
