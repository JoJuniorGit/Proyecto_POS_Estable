namespace Core.Entities;

/// <summary>
/// Alias id local (int) del dispositivo -> SyncId global del hub. Permite enlazar entidades
/// legadas sin reescribir sus PK y resuelve el dedupe por clave natural (handoff 02).
/// </summary>
public class SyncEntityAlias
{
    public Guid DeviceId { get; set; }

    public string EntityType { get; set; } = string.Empty;

    public int LocalId { get; set; }

    public Guid GlobalSyncId { get; set; }
}
