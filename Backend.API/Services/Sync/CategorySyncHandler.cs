using System.Text.Json;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Backend.API.Services.Sync;

/// <summary>
/// Handoff 02 (S10): upsert de categorías por SyncId con jerarquía. La unicidad de nombre por
/// padre se mantiene; una colisión entre dos SyncId distintos se rechaza para no fusionar
/// categorías en silencio (v1 no crea categorías desde el móvil).
/// </summary>
public sealed class CategorySyncHandler : ISyncEntityHandler
{
    private const int MaxNameLength = 60;

    public string EntityType => SyncEntityTypes.Category;

    public async Task<SyncEntityApplyResult> ApplyAsync(
        SyncApplyContext context,
        SyncPushItem item,
        SyncOperation operation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(item);

        if (context.UserRole is not (UserRole.Admin or UserRole.Manager))
        {
            return SyncEntityApplyResult.Rejected("Solo un administrador o gerente puede replicar categorías.");
        }

        if (operation != SyncOperation.Upsert)
        {
            return SyncEntityApplyResult.Rejected("Category solo admite la operación Upsert.");
        }

        if (!CatalogSyncPayload.TryGetObject(item.Payload, out var payload))
        {
            return SyncEntityApplyResult.Rejected("El payload de Category debe ser un objeto.");
        }

        var name = CatalogSyncPayload.GetString(payload, "name")?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxNameLength)
        {
            return SyncEntityApplyResult.Rejected($"El nombre de la categoría es obligatorio y no puede exceder {MaxNameLength} caracteres.");
        }

        var normalized = name.ToUpperInvariant();
        Category? parent = null;
        var parentSyncId = CatalogSyncPayload.GetGuid(payload, "parentCategorySyncId");
        if (parentSyncId is { } parentId)
        {
            parent = await context.Context.Categories
                .FirstOrDefaultAsync(category => category.SyncId == parentId, cancellationToken);
            if (parent is null)
            {
                return SyncEntityApplyResult.Rejected("parentCategorySyncId no corresponde a una categoría existente.");
            }
        }

        var category = await context.Context.Categories
            .FirstOrDefaultAsync(candidate => candidate.SyncId == item.EntitySyncId, cancellationToken);

        var parentIdValue = parent?.Id;
        var collision = await context.Context.Categories
            .AnyAsync(candidate => candidate.ParentCategoryId == parentIdValue
                && candidate.NormalizedName == normalized
                && candidate.SyncId != item.EntitySyncId, cancellationToken);
        if (collision)
        {
            return SyncEntityApplyResult.Rejected(
                "category_name_conflict: ya existe una categoría con el mismo nombre bajo el mismo padre.");
        }

        if (category is null)
        {
            category = new Category { SyncId = item.EntitySyncId };
            context.Context.Categories.Add(category);
        }

        category.Name = name;
        category.NormalizedName = normalized;
        category.ParentCategory = parent;
        category.ParentCategoryId = parent?.Id;
        category.UpdatedAt = context.NowUtc;

        var localId = CatalogSyncPayload.GetInt(payload, "localId");
        if (localId is { } local && local > 0)
        {
            await new SyncAliasService(context.Context).RegisterTrackedAsync(
                context.DeviceId,
                SyncEntityTypes.Category,
                local,
                category.SyncId,
                cancellationToken);
        }

        var canonical = JsonSerializer.SerializeToElement(new
        {
            syncId = category.SyncId,
            name = category.Name,
            normalizedName = category.NormalizedName,
            parentCategorySyncId = parent?.SyncId
        });

        return SyncEntityApplyResult.Applied(canonical, canonical, category.SyncId);
    }
}
