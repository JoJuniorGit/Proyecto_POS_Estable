using System.Text.Json;
using Core.Common;
using Core.Constants;
using Core.DTOs;
using Core.Entities;

namespace Backend.API.Services.Sync;

/// <summary>
/// Política LWW para settings: el último valor recibido gana y queda auditado por el SyncChange
/// (usuario + timestamp). La tasa BCV no entra aquí: tiene su flujo append-only (handoff 02).
/// </summary>
public sealed class SystemSettingSyncHandler : ISyncEntityHandler
{
    private const int MaxKeyLength = 100;
    private const int MaxValueLength = 500;

    public string EntityType => SyncEntityTypes.SystemSetting;

    public async Task<SyncEntityApplyResult> ApplyAsync(
        SyncApplyContext context,
        SyncPushItem item,
        SyncOperation operation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(item);

        // D14: settings son una operación sensible; solo un Admin autenticado puede replicarlos.
        if (context.UserRole != UserRole.Admin)
        {
            return SyncEntityApplyResult.Rejected("Solo un administrador puede replicar settings.");
        }

        if (operation != SyncOperation.Upsert)
        {
            return SyncEntityApplyResult.Rejected("SystemSetting solo admite la operación Upsert.");
        }

        if (item.Payload is not { ValueKind: JsonValueKind.Object } payload
            || !payload.TryGetProperty("key", out var keyElement)
            || !payload.TryGetProperty("value", out var valueElement)
            || keyElement.ValueKind != JsonValueKind.String
            || valueElement.ValueKind != JsonValueKind.String)
        {
            return SyncEntityApplyResult.Rejected("El payload de SystemSetting debe ser { key, value } con strings.");
        }

        var key = keyElement.GetString() ?? string.Empty;
        var value = valueElement.GetString() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(key) || key.Length > MaxKeyLength)
        {
            return SyncEntityApplyResult.Rejected($"La key del setting es obligatoria y no puede exceder {MaxKeyLength} caracteres.");
        }

        if (value.Length > MaxValueLength)
        {
            return SyncEntityApplyResult.Rejected($"El valor del setting no puede exceder {MaxValueLength} caracteres.");
        }

        if (string.Equals(key, SettingKeys.ExchangeRate, StringComparison.Ordinal))
        {
            return SyncEntityApplyResult.Rejected("La tasa BCV se replica por su flujo append-only (handoff 02), no como setting genérico.");
        }

        var expectedSyncId = SyncIdentity.ForSystemSetting(key);
        if (item.EntitySyncId != expectedSyncId)
        {
            return SyncEntityApplyResult.Rejected("entitySyncId no corresponde a la key del setting.");
        }

        var setting = await context.Context.SystemSettings.FindAsync(new object?[] { key }, cancellationToken);
        if (setting is null)
        {
            context.Context.SystemSettings.Add(new SystemSetting
            {
                Key = key,
                Value = value,
                LastUpdated = context.NowUtc
            });
        }
        else
        {
            setting.Value = value;
            setting.LastUpdated = context.NowUtc;
        }

        var canonical = JsonSerializer.SerializeToElement(new { key, value });
        return SyncEntityApplyResult.Applied(canonical, canonical, expectedSyncId);
    }
}
