using System.Text.Json;
using Core.DTOs;
using Core.Entities;
using Inventory.Module.Data;

namespace Backend.API.Services.Sync;

/// <summary>
/// Contexto compartido que recibe un handler durante la aplicación de un cambio. El handoff 01
/// expone el contexto de inventario (settings/catálogo); el handoff 03 extenderá la coordinación
/// transaccional para ventas.
/// </summary>
public sealed class SyncApplyContext
{
    public SyncApplyContext(
        InventoryDbContext context,
        Guid deviceId,
        UserRole? userRole,
        int? userId,
        DateTime nowUtc)
    {
        Context = context;
        DeviceId = deviceId;
        UserRole = userRole;
        UserId = userId;
        NowUtc = nowUtc;
    }

    public InventoryDbContext Context { get; }

    public Guid DeviceId { get; }

    public UserRole? UserRole { get; }

    public int? UserId { get; }

    public DateTime NowUtc { get; }
}

public enum SyncEntityApplyStatus
{
    Applied = 0,
    Conflict = 1,
    Rejected = 2,
    /// <summary>
    /// El handler reconoció su propia identidad de negocio (p. ej. SyncId de venta) y el cambio
    /// ya estaba aplicado con el mismo contenido. El servicio responde duplicate con el resultado
    /// y la secuencia almacenados, sin reescribir el journal.
    /// </summary>
    Duplicate = 3
}

public sealed class SyncEntityApplyResult
{
    public SyncEntityApplyStatus Status { get; private init; }

    /// <summary>Payload canónico que se persiste en el journal (sin campos espurios del cliente).</summary>
    public JsonElement? Payload { get; private init; }

    public JsonElement? Result { get; private init; }

    public string? Error { get; private init; }

    /// <summary>Identidad global resuelta por el handler (merge por clave natural en el handoff 02).</summary>
    public Guid? EntitySyncId { get; private init; }

    /// <summary>Secuencia del journal original cuando el resultado es <see cref="SyncEntityApplyStatus.Duplicate"/>.</summary>
    public long? Sequence { get; private init; }

    public static SyncEntityApplyResult Applied(JsonElement payload, JsonElement? result = null, Guid? entitySyncId = null)
        => new()
        {
            Status = SyncEntityApplyStatus.Applied,
            Payload = payload,
            Result = result ?? payload,
            EntitySyncId = entitySyncId
        };

    public static SyncEntityApplyResult Duplicate(JsonElement? result, long? sequence, Guid? entitySyncId = null)
        => new()
        {
            Status = SyncEntityApplyStatus.Duplicate,
            Result = result,
            Sequence = sequence,
            EntitySyncId = entitySyncId
        };

    public static SyncEntityApplyResult Conflict(string error)
        => new() { Status = SyncEntityApplyStatus.Conflict, Error = error };

    public static SyncEntityApplyResult Rejected(string error)
        => new() { Status = SyncEntityApplyStatus.Rejected, Error = error };
}

/// <summary>
/// Hook de política por entidad (Append, VersionAppend, Lww, MergeByNaturalKey). El hub resuelve
/// el handler por <see cref="EntityType"/>; un tipo sin handler se rechaza por ítem.
/// </summary>
public interface ISyncEntityHandler
{
    string EntityType { get; }

    Task<SyncEntityApplyResult> ApplyAsync(
        SyncApplyContext context,
        SyncPushItem item,
        SyncOperation operation,
        CancellationToken cancellationToken);
}
