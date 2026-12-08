using System.Text.Json;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;

namespace Backend.API.Services.Sync;

/// <summary>
/// Handoff 02 (D5/S6): append de una versión de precio creada en otro dispositivo. La versión
/// siempre se conserva; el puntero activo es LWW por EffectiveAtUtc y, en empate, CreatedAtUtc.
/// La tasa y el Bs.S no viajan en la versión: son proyección del hub.
/// </summary>
public sealed class ProductPriceVersionSyncHandler : ISyncEntityHandler
{
    public string EntityType => SyncEntityTypes.ProductPriceVersion;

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
            return SyncEntityApplyResult.Rejected("Solo un administrador o gerente puede replicar precios.");
        }

        if (operation != SyncOperation.Append)
        {
            return SyncEntityApplyResult.Rejected("ProductPriceVersion solo admite la operación Append.");
        }

        if (!CatalogSyncPayload.TryGetObject(item.Payload, out var payload))
        {
            return SyncEntityApplyResult.Rejected("El payload de ProductPriceVersion debe ser un objeto.");
        }

        var productSyncId = CatalogSyncPayload.GetGuid(payload, "productSyncId");
        if (productSyncId is null)
        {
            return SyncEntityApplyResult.Rejected("productSyncId es obligatorio.");
        }

        var product = await context.Context.Products
            .Include(candidate => candidate.ActivePriceVersion)
            .FirstOrDefaultAsync(candidate => candidate.SyncId == productSyncId.Value && !candidate.IsDeleted, cancellationToken);
        if (product is null)
        {
            return SyncEntityApplyResult.Rejected("productSyncId no corresponde a un producto activo.");
        }

        if (!CatalogSyncPayload.TryReadPriceValues(payload, context.NowUtc, out var prices, out var priceError))
        {
            return SyncEntityApplyResult.Rejected(priceError);
        }

        // Idempotencia por identidad de versión (el journal ya dedupe por ClientChangeId, pero un
        // cliente puede reintentar con otro ClientChangeId tras perder estado local).
        var existing = await context.Context.ProductPriceVersions
            .AsNoTracking()
            .FirstOrDefaultAsync(version => version.SyncId == item.EntitySyncId, cancellationToken);
        if (existing is not null)
        {
            return SyncEntityApplyResult.Applied(
                BuildJournalPayload(existing, product),
                Canonical(existing, product.SyncId, activated: product.ActivePriceVersionId == existing.Id),
                existing.SyncId);
        }

        var active = product.ActivePriceVersion;
        var activate = CatalogSyncProjection.IsNewer(prices, active);
        var version = await ProductPriceVersionWriter.AppendVersionAsync(
            context.Context,
            product,
            item.EntitySyncId,
            prices.PriceUsd,
            prices.PriceRetailUsd,
            prices.PriceWholesaleUsd,
            prices.ProfitMarginRetail,
            prices.ProfitMarginWholesale,
            prices.RoundingRuleUsd,
            prices.RoundingRuleCashBs,
            prices.Source,
            prices.SourceRefSyncId,
            prices.BatchSyncId,
            prices.EffectiveAtUtc,
            prices.CreatedAtUtc,
            context.UserId,
            activate,
            cancellationToken: cancellationToken);

        if (activate)
        {
            if (CatalogSyncPayload.TryGetProperty(payload, "hasWholesale", out var hasWholesaleElement)
                && hasWholesaleElement.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                product.HasWholesale = hasWholesaleElement.GetBoolean();
            }

            var minWholesaleQuantity = CatalogSyncPayload.GetDecimal(payload, "minWholesaleQuantity");
            if (minWholesaleQuantity is > 0m)
            {
                product.MinWholesaleQuantity = minWholesaleQuantity.Value;
            }

            await CatalogSyncProjection.RefreshPriceBsSAsync(context.Context, product, cancellationToken);
        }

        return SyncEntityApplyResult.Applied(
            BuildJournalPayload(version, product),
            Canonical(version, product.SyncId, activate),
            version.SyncId);
    }

    /// <summary>
    /// Handoff 04-A: el journal debe llevar la versión completa. Un segundo dispositivo no puede
    /// reconstruir el precio desde un resumen {versionSyncId, effectiveAtUtc}; ese defecto del
    /// handoff 02 dejaba los cambios de precio sin efecto en los demás dispositivos.
    /// </summary>
    private static JsonElement BuildJournalPayload(ProductPriceVersion version, Product product)
        => JsonSerializer.SerializeToElement(new
        {
            productSyncId = product.SyncId,
            versionSyncId = version.SyncId,
            versionNumber = version.VersionNumber,
            priceUsd = version.PriceUsd,
            priceRetailUsd = version.PriceRetailUsd,
            priceWholesaleUsd = version.PriceWholesaleUsd,
            profitMarginRetail = version.ProfitMarginRetail,
            profitMarginWholesale = version.ProfitMarginWholesale,
            roundingRuleUsd = (int?)version.RoundingRuleUsd,
            roundingRuleCashBs = (int?)version.RoundingRuleCashBs,
            source = version.Source.ToString(),
            sourceRefSyncId = version.SourceRefSyncId,
            batchSyncId = version.BatchSyncId,
            effectiveAtUtc = version.EffectiveAtUtc,
            createdAtUtc = version.CreatedAtUtc,
            hasWholesale = product.HasWholesale,
            minWholesaleQuantity = product.MinWholesaleQuantity
        });

    private static JsonElement Canonical(ProductPriceVersion version, Guid productSyncId, bool activated)
        => JsonSerializer.SerializeToElement(new
        {
            versionSyncId = version.SyncId,
            productSyncId,
            versionNumber = version.VersionNumber,
            effectiveAtUtc = version.EffectiveAtUtc,
            createdAtUtc = version.CreatedAtUtc,
            activated
        });
}
