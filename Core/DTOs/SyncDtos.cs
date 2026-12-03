using System.Text.Json;

namespace Core.DTOs;

/// <summary>Estados por ítem del push. El cliente decide reintentos con este contrato.</summary>
public static class SyncPushStatuses
{
    public const string Applied = "applied";
    public const string Duplicate = "duplicate";
    public const string Conflict = "conflict";
    public const string Rejected = "rejected";
}

public sealed class SyncPushRequest
{
    public Guid DeviceId { get; set; }

    public List<SyncPushItem> Changes { get; set; } = new();
}

public sealed class SyncPushItem
{
    public Guid ClientChangeId { get; set; }

    public string EntityType { get; set; } = string.Empty;

    public Guid EntitySyncId { get; set; }

    /// <summary>Upsert | Append | Delete (el handler de cada entidad valida cuáles acepta).</summary>
    public string Operation { get; set; } = "Upsert";

    public JsonElement? Payload { get; set; }

    /// <summary>Secuencia base que el dispositivo conocía al crear el cambio (política de conflicto).</summary>
    public long? BaseSequence { get; set; }
}

public sealed class SyncPushItemResult
{
    public Guid ClientChangeId { get; set; }

    public string Status { get; set; } = SyncPushStatuses.Rejected;

    public long? Sequence { get; set; }

    public JsonElement? Result { get; set; }

    public string? Error { get; set; }
}

public sealed class SyncPushResponse
{
    public List<SyncPushItemResult> Items { get; set; } = new();
}

public sealed class SyncChangeDto
{
    public long Sequence { get; set; }

    public Guid DeviceId { get; set; }

    public Guid ClientChangeId { get; set; }

    public string EntityType { get; set; } = string.Empty;

    public Guid EntitySyncId { get; set; }

    public string Operation { get; set; } = string.Empty;

    public JsonElement? Payload { get; set; }

    public DateTime AppliedAtUtc { get; set; }
}

public sealed class SyncPullResponse
{
    public List<SyncChangeDto> Changes { get; set; } = new();

    public long NextSequence { get; set; }

    public bool HasMore { get; set; }
}

/// <summary>
/// Snapshot inicial del hub. El handoff 02 agrega catálogo y tasas; aquí viajan los settings
/// replicables para que un dispositivo nuevo arranque sin esperar el primer pull.
/// </summary>
public sealed class SyncSnapshotDto
{
    public string SnapshotVersion { get; set; } = "0";

    public long ServerSequence { get; set; }

    public Dictionary<string, string> Settings { get; set; } = new(StringComparer.Ordinal);
}

public sealed class SyncDeviceDto
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Platform { get; set; } = string.Empty;

    public string Status { get; set; } = string.Empty;

    public int UserId { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public DateTime? LastSeenAtUtc { get; set; }

    public DateTime? RevokedAtUtc { get; set; }

    public int? RevokedByUserId { get; set; }
}
