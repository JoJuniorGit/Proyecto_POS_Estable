namespace Core.Entities;

/// <summary>Última secuencia global ya entregada al dispositivo en un pull.</summary>
public class SyncCursor
{
    public Guid DeviceId { get; set; }

    public long LastPulledSequence { get; set; }

    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
