using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Microsoft.Data.Sqlite;

namespace Desktop.Client.Sync;

/// <summary>
/// 04-C: escrituras locales del catálogo. Toda mutación (producto, versión de precio, outbox) se
/// hace en una única transacción SQLite; el hub sigue siendo la fuente canónica y deduplica por SKU.
/// </summary>
public sealed partial class SqliteLocalStore
{
    private static readonly JsonSerializerOptions PayloadJsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<ProductDto> CreateLocalProductAsync(
        OfflineProductData product,
        IReadOnlyList<int>? categoryLocalIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(product);
        ValidateProduct(product);

        var now = DateTime.UtcNow;
        int localId;
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            await EnsureSkuAvailableAsync(connection, transaction, product.Sku, excludeLocalId: null, cancellationToken).ConfigureAwait(false);
            var rate = await ReadCurrentRateAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            var versionSyncId = Guid.CreateVersion7();
            var categorySyncIds = await ReadCategorySyncIdsAsync(connection, transaction, categoryLocalIds, cancellationToken).ConfigureAwait(false);

            var record = new ProductRecord
            {
                SyncId = Guid.CreateVersion7(),
                Sku = SkuNormalizer.Normalize(product.Sku),
                Name = product.Name.Trim(),
                Description = product.Description?.Trim() ?? string.Empty,
                IsActive = product.IsActive,
                IsFractional = product.IsFractional,
                HasWholesale = product.HasWholesale,
                IsCashAdvance = product.IsCashAdvance,
                IsGroupHeader = product.IsGroupHeader,
                IsStockShared = product.IsStockShared,
                HasIndependentPricing = product.HasIndependentPricing,
                UnitOfMeasure = product.UnitOfMeasure.ToString(),
                MinWholesaleQuantity = product.MinWholesaleQuantity > 0m ? product.MinWholesaleQuantity : 6m,
                ConversionFactor = product.ConversionFactor > 0m ? product.ConversionFactor : 1m,
                GroupKey = product.GroupKey,
                ParentSyncId = product.ParentProductSyncId,
                StockQuantity = product.StockQuantity,
                LowStockThreshold = product.LowStockThreshold,
                PriceUsd = product.PriceRetailUsd,
                PriceRetailUsd = product.PriceRetailUsd,
                PriceWholesaleUsd = product.HasWholesale ? product.PriceWholesaleUsd : product.PriceRetailUsd,
                PriceBsS = rate > 0m ? PricingCalculator.ToBsSCeiling(product.PriceRetailUsd, rate) : 0m,
                ProfitMarginRetail = product.ProfitMarginRetail,
                ProfitMarginWholesale = product.HasWholesale ? product.ProfitMarginWholesale : product.ProfitMarginRetail,
                RoundingRuleUsd = product.RoundingRuleUsd,
                RoundingRuleCashBs = product.RoundingRuleCashBs,
                ActivePriceVersionSyncId = versionSyncId,
                ActivePriceVersionNumber = 1,
                ActiveEffectiveAtUtc = now,
                ActiveCreatedAtUtc = now,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };

            record.Id = await InsertProductAsync(connection, transaction, record, cancellationToken).ConfigureAwait(false);
            await InsertPriceVersionRowAsync(
                connection,
                transaction,
                versionSyncId,
                record.SyncId,
                1,
                product.PriceRetailUsd,
                product.PriceRetailUsd,
                record.PriceWholesaleUsd,
                product.ProfitMarginRetail,
                record.ProfitMarginWholesale,
                product.RoundingRuleUsd,
                product.RoundingRuleCashBs,
                "Manual",
                null,
                null,
                now,
                now,
                isActive: true,
                cancellationToken).ConfigureAwait(false);
            await ReplaceProductCategoriesAsync(connection, transaction, record.Id, categorySyncIds, cancellationToken).ConfigureAwait(false);

            var prices = new PricePayload(
                versionSyncId,
                1,
                product.PriceRetailUsd,
                product.PriceRetailUsd,
                record.PriceWholesaleUsd,
                product.ProfitMarginRetail,
                record.ProfitMarginWholesale,
                product.RoundingRuleUsd,
                product.RoundingRuleCashBs,
                "Manual",
                null,
                null,
                now,
                now);
            await InsertOutboxAsync(
                connection,
                transaction,
                new LocalOutboxItem(
                    Guid.CreateVersion7(),
                    SyncEntityTypes.Product,
                    record.SyncId,
                    "Upsert",
                    BuildProductPayload(record, record.Id, categorySyncIds, prices),
                    null,
                    now,
                    LocalOutboxStatus.Pending,
                    0,
                    null,
                    null),
                cancellationToken).ConfigureAwait(false);

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            localId = record.Id;
        }
        finally
        {
            _writeGate.Release();
        }

        return await GetRequiredProductDtoAsync(localId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ProductDto> UpdateLocalProductAsync(
        int localId,
        OfflineProductData product,
        IReadOnlyList<int>? categoryLocalIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(product);
        ValidateProduct(product);

        var now = DateTime.UtcNow;
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            var record = await ReadProductByLocalIdAsync(connection, transaction, localId, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"El producto local #{localId} no existe.");
            await EnsureSkuAvailableAsync(connection, transaction, product.Sku, excludeLocalId: localId, cancellationToken).ConfigureAwait(false);

            var categorySyncIds = await ReadCategorySyncIdsAsync(connection, transaction, categoryLocalIds, cancellationToken).ConfigureAwait(false);
            var rate = await ReadCurrentRateAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            var active = await ReadActivePriceVersionAsync(connection, transaction, record.SyncId, cancellationToken).ConfigureAwait(false);
            var wholesale = product.HasWholesale ? product.PriceWholesaleUsd : product.PriceRetailUsd;
            var wholesaleMargin = product.HasWholesale ? product.ProfitMarginWholesale : product.ProfitMarginRetail;
            var priceChanged = active is null
                || active.PriceUsd != product.PriceRetailUsd
                || active.PriceRetailUsd != product.PriceRetailUsd
                || active.PriceWholesaleUsd != wholesale
                || active.ProfitMarginRetail != product.ProfitMarginRetail
                || active.ProfitMarginWholesale != wholesaleMargin
                || active.RoundingRuleUsd != product.RoundingRuleUsd
                || active.RoundingRuleCashBs != product.RoundingRuleCashBs
                || record.HasWholesale != product.HasWholesale;

            record.Sku = SkuNormalizer.Normalize(product.Sku);
            record.Name = product.Name.Trim();
            record.Description = product.Description?.Trim() ?? string.Empty;
            record.IsActive = product.IsActive;
            record.IsFractional = product.IsFractional;
            record.HasWholesale = product.HasWholesale;
            record.IsCashAdvance = product.IsCashAdvance;
            record.IsGroupHeader = product.IsGroupHeader;
            record.IsStockShared = product.IsStockShared;
            record.HasIndependentPricing = product.HasIndependentPricing;
            record.UnitOfMeasure = product.UnitOfMeasure.ToString();
            record.MinWholesaleQuantity = product.MinWholesaleQuantity > 0m ? product.MinWholesaleQuantity : 6m;
            record.ConversionFactor = product.ConversionFactor > 0m ? product.ConversionFactor : 1m;
            record.GroupKey = product.GroupKey;
            record.ParentSyncId = product.ParentProductSyncId;
            record.LowStockThreshold = product.LowStockThreshold;
            record.ProfitMarginRetail = product.ProfitMarginRetail;
            record.ProfitMarginWholesale = wholesaleMargin;
            record.RoundingRuleUsd = product.RoundingRuleUsd;
            record.RoundingRuleCashBs = product.RoundingRuleCashBs;
            record.UpdatedAtUtc = now;

            if (priceChanged)
            {
                var nextNumber = (active?.VersionNumber ?? 0) + 1;
                var versionSyncId = Guid.CreateVersion7();
                record.PriceUsd = product.PriceRetailUsd;
                record.PriceRetailUsd = product.PriceRetailUsd;
                record.PriceWholesaleUsd = wholesale;
                record.PriceBsS = rate > 0m ? PricingCalculator.ToBsSCeiling(product.PriceRetailUsd, rate) : 0m;
                record.ActivePriceVersionSyncId = versionSyncId;
                record.ActivePriceVersionNumber = nextNumber;
                record.ActiveEffectiveAtUtc = now;
                record.ActiveCreatedAtUtc = now;

                await using (var deactivate = CreateCommand(
                    connection,
                    transaction,
                    "UPDATE price_versions SET is_active = 0 WHERE product_sync_id = $productSyncId"))
                {
                    deactivate.Parameters.AddWithValue("$productSyncId", record.SyncId.ToString("D"));
                    await deactivate.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
                await InsertPriceVersionRowAsync(
                    connection,
                    transaction,
                    versionSyncId,
                    record.SyncId,
                    nextNumber,
                    product.PriceRetailUsd,
                    product.PriceRetailUsd,
                    wholesale,
                    product.ProfitMarginRetail,
                    wholesaleMargin,
                    product.RoundingRuleUsd,
                    product.RoundingRuleCashBs,
                    "Manual",
                    null,
                    null,
                    now,
                    now,
                    isActive: true,
                    cancellationToken).ConfigureAwait(false);

                await InsertOutboxAsync(
                    connection,
                    transaction,
                    new LocalOutboxItem(
                        Guid.CreateVersion7(),
                        SyncEntityTypes.ProductPriceVersion,
                        versionSyncId,
                        "Append",
                        BuildPriceVersionPayload(
                            record.SyncId,
                            versionSyncId,
                            nextNumber,
                            product.PriceRetailUsd,
                            product.PriceRetailUsd,
                            wholesale,
                            product.ProfitMarginRetail,
                            wholesaleMargin,
                            product.RoundingRuleUsd,
                            product.RoundingRuleCashBs,
                            "Manual",
                            null,
                            null,
                            now,
                            now,
                            product.HasWholesale,
                            record.MinWholesaleQuantity),
                        null,
                        now.AddMilliseconds(1),
                        LocalOutboxStatus.Pending,
                        0,
                        null,
                        null),
                    cancellationToken).ConfigureAwait(false);
            }

            await UpdateProductAsync(connection, transaction, record, cancellationToken).ConfigureAwait(false);
            await InsertOutboxAsync(
                connection,
                transaction,
                new LocalOutboxItem(
                    Guid.CreateVersion7(),
                    SyncEntityTypes.Product,
                    record.SyncId,
                    "Upsert",
                    BuildProductPayload(record, record.Id, categorySyncIds, prices: null),
                    null,
                    now,
                    LocalOutboxStatus.Pending,
                    0,
                    null,
                    null),
                cancellationToken).ConfigureAwait(false);
            await ReplaceProductCategoriesAsync(connection, transaction, record.Id, categorySyncIds, cancellationToken).ConfigureAwait(false);

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }

        return await GetRequiredProductDtoAsync(localId, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetLocalProductStatusAsync(
        int localId,
        bool isActive,
        bool isDeleted,
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            var record = await ReadProductByLocalIdAsync(connection, transaction, localId, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"El producto local #{localId} no existe.");
            record.IsActive = isActive && !isDeleted;
            record.IsDeleted = isDeleted;
            record.UpdatedAtUtc = now;
            await UpdateProductAsync(connection, transaction, record, cancellationToken).ConfigureAwait(false);

            await InsertOutboxAsync(
                connection,
                transaction,
                new LocalOutboxItem(
                    Guid.CreateVersion7(),
                    SyncEntityTypes.Product,
                    record.SyncId,
                    isDeleted ? "Delete" : "Upsert",
                    BuildProductPayload(record, record.Id, categorySyncIds: null, prices: null),
                    null,
                    now,
                    LocalOutboxStatus.Pending,
                    0,
                    null,
                    null),
                cancellationToken).ConfigureAwait(false);

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<List<LocalPriceVersionInfo>> GetLocalPriceHistoryAsync(
        int productLocalId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var product = await ReadProductByLocalIdAsync(connection, null, productLocalId, cancellationToken).ConfigureAwait(false);
        if (product is null)
        {
            return new List<LocalPriceVersionInfo>();
        }

        await using var command = CreateCommand(
            connection,
            null,
            """
            SELECT sync_id, version_number, price_usd, price_retail_usd, price_wholesale_usd,
                   profit_margin_retail, profit_margin_wholesale, rounding_rule_usd, rounding_rule_cash_bs,
                   source, source_ref_sync_id, batch_sync_id, effective_at_utc, created_at_utc, is_active
            FROM price_versions
            WHERE product_sync_id = $productSyncId
            ORDER BY version_number DESC, created_at_utc DESC
            """);
        command.Parameters.AddWithValue("$productSyncId", product.SyncId.ToString("D"));

        var result = new List<LocalPriceVersionInfo>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = new DbRow(reader);
            result.Add(new LocalPriceVersionInfo(
                Guid.Parse(row.Str("sync_id")),
                row.Int("version_number"),
                row.Dec("price_usd"),
                row.Dec("price_retail_usd"),
                row.Dec("price_wholesale_usd"),
                row.Dec("profit_margin_retail"),
                row.Dec("profit_margin_wholesale"),
                ParseRule(row.IntOrNull("rounding_rule_usd")),
                ParseRule(row.IntOrNull("rounding_rule_cash_bs")),
                row.Str("source"),
                ParseGuidOrNull(row.StrOrNull("source_ref_sync_id")),
                ParseGuidOrNull(row.StrOrNull("batch_sync_id")),
                row.Utc("effective_at_utc"),
                row.Utc("created_at_utc"),
                row.Bool("is_active")));
        }

        return result;
    }

    public async Task MergeLocalProductAsync(
        Guid localSyncId,
        Guid globalSyncId,
        CancellationToken cancellationToken = default)
    {
        if (localSyncId == Guid.Empty || globalSyncId == Guid.Empty || localSyncId == globalSyncId)
        {
            return;
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            var local = await ReadProductBySyncIdAsync(connection, transaction, localSyncId, cancellationToken).ConfigureAwait(false);
            if (local is null)
            {
                // Ya fusionado o nunca existió localmente: nada que reescribir.
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            var global = await ReadProductBySyncIdAsync(connection, transaction, globalSyncId, cancellationToken).ConfigureAwait(false);

            if (global is not null)
            {
                await RepointProductReferencesAsync(connection, transaction, local.Id, localSyncId, global.Id, globalSyncId, cancellationToken).ConfigureAwait(false);
                await using (var delete = CreateCommand(connection, transaction, "DELETE FROM products WHERE id = $id"))
                {
                    delete.Parameters.AddWithValue("$id", local.Id);
                    await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                await using var rename = CreateCommand(
                    connection,
                    transaction,
                    "UPDATE products SET sync_id = $globalSyncId, updated_at_utc = $now WHERE id = $id");
                rename.Parameters.AddWithValue("$globalSyncId", globalSyncId.ToString("D"));
                rename.Parameters.AddWithValue("$now", FormatUtc(DateTime.UtcNow));
                rename.Parameters.AddWithValue("$id", local.Id);
                await rename.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                await using var versions = CreateCommand(
                    connection,
                    transaction,
                    "UPDATE price_versions SET product_sync_id = $globalSyncId WHERE product_sync_id = $localSyncId");
                versions.Parameters.AddWithValue("$globalSyncId", globalSyncId.ToString("D"));
                versions.Parameters.AddWithValue("$localSyncId", localSyncId.ToString("D"));
                await versions.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                await using var sales = CreateCommand(
                    connection,
                    transaction,
                    "UPDATE local_sale_items SET product_sync_id = $globalSyncId WHERE product_sync_id = $localSyncId");
                sales.Parameters.AddWithValue("$globalSyncId", globalSyncId.ToString("D"));
                sales.Parameters.AddWithValue("$localSyncId", localSyncId.ToString("D"));
                await sales.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                await using var movements = CreateCommand(
                    connection,
                    transaction,
                    "UPDATE local_stock_movements SET product_sync_id = $globalSyncId WHERE product_sync_id = $localSyncId");
                movements.Parameters.AddWithValue("$globalSyncId", globalSyncId.ToString("D"));
                movements.Parameters.AddWithValue("$localSyncId", localSyncId.ToString("D"));
                await movements.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                await using var parents = CreateCommand(
                    connection,
                    transaction,
                    "UPDATE products SET parent_sync_id = $globalSyncId WHERE parent_sync_id = $localSyncId");
                parents.Parameters.AddWithValue("$globalSyncId", globalSyncId.ToString("D"));
                parents.Parameters.AddWithValue("$localSyncId", localSyncId.ToString("D"));
                await parents.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await RewritePendingOutboxProductAsync(connection, transaction, localSyncId, globalSyncId, cancellationToken).ConfigureAwait(false);

            await using (var notice = CreateCommand(
                connection,
                transaction,
                """
                INSERT INTO merge_notices (local_sync_id, global_sync_id, sku, created_at_utc, acknowledged)
                VALUES ($local, $global, $sku, $createdAt, 0)
                """))
            {
                notice.Parameters.AddWithValue("$local", localSyncId.ToString("D"));
                notice.Parameters.AddWithValue("$global", globalSyncId.ToString("D"));
                notice.Parameters.AddWithValue("$sku", (object?)local.Sku ?? DBNull.Value);
                notice.Parameters.AddWithValue("$createdAt", FormatUtc(DateTime.UtcNow));
                await notice.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public Task RequestSnapshotRefreshAsync(CancellationToken cancellationToken = default)
        => SetMetaAsync(
            new Dictionary<string, string?>(StringComparer.Ordinal) { [SnapshotCompleteKey] = "0" },
            cancellationToken);

    public async Task<List<LocalMergeNotice>> GetMergeNoticesAsync(
        bool includeAcknowledged,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(
            connection,
            null,
            includeAcknowledged
                ? "SELECT id, local_sync_id, global_sync_id, sku, created_at_utc FROM merge_notices ORDER BY id"
                : "SELECT id, local_sync_id, global_sync_id, sku, created_at_utc FROM merge_notices WHERE acknowledged = 0 ORDER BY id");
        var result = new List<LocalMergeNotice>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = new DbRow(reader);
            result.Add(new LocalMergeNotice(
                row.Long("id"),
                Guid.Parse(row.Str("local_sync_id")),
                Guid.Parse(row.Str("global_sync_id")),
                row.StrOrNull("sku"),
                row.Utc("created_at_utc")));
        }

        return result;
    }

    public async Task AcknowledgeMergeNoticesAsync(CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = CreateCommand(connection, null, "UPDATE merge_notices SET acknowledged = 1 WHERE acknowledged = 0");
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<ProductForInvoiceMatch?> FindLocalProductForInvoiceAsync(
        string barcode,
        CancellationToken cancellationToken = default)
    {
        var normalized = SkuNormalizer.Normalize(barcode);
        if (normalized.Length == 0)
        {
            return null;
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(
            connection,
            null,
            """
            SELECT * FROM products
            WHERE is_deleted = 0 AND replace(upper(trim(sku)), ' ', '') = $sku
            ORDER BY id
            LIMIT 1
            """);
        command.Parameters.AddWithValue("$sku", normalized);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var product = ReadProductRecord(reader);
        return new ProductForInvoiceMatch(
            product.Id,
            product.SyncId,
            product.Sku,
            product.Name,
            CostPriceUsd: 0m,
            product.ProfitMarginRetail,
            product.ProfitMarginWholesale,
            product.HasWholesale,
            product.StockQuantity,
            product.RoundingRuleCashBs);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────────────────────

    private sealed record PricePayload(
        Guid VersionSyncId,
        int VersionNumber,
        decimal PriceUsd,
        decimal PriceRetailUsd,
        decimal PriceWholesaleUsd,
        decimal ProfitMarginRetail,
        decimal ProfitMarginWholesale,
        RoundingRuleType? RoundingRuleUsd,
        RoundingRuleType? RoundingRuleCashBs,
        string Source,
        Guid? SourceRefSyncId,
        Guid? BatchSyncId,
        DateTime EffectiveAtUtc,
        DateTime CreatedAtUtc);

    private sealed record ActivePriceRow(
        int VersionNumber,
        decimal PriceUsd,
        decimal PriceRetailUsd,
        decimal PriceWholesaleUsd,
        decimal ProfitMarginRetail,
        decimal ProfitMarginWholesale,
        RoundingRuleType? RoundingRuleUsd,
        RoundingRuleType? RoundingRuleCashBs);

    private static void ValidateProduct(OfflineProductData product)
    {
        if (string.IsNullOrWhiteSpace(product.Name) || product.Name.Trim().Length > 200)
        {
            throw new InvalidOperationException("El nombre del producto es obligatorio y no puede exceder 200 caracteres.");
        }

        if (string.IsNullOrWhiteSpace(product.Sku) || SkuNormalizer.Normalize(product.Sku).Length > 50)
        {
            throw new InvalidOperationException("El SKU es obligatorio y no puede exceder 50 caracteres.");
        }

        if (product.PriceRetailUsd < 0m || product.PriceWholesaleUsd < 0m || product.ProfitMarginRetail < 0m || product.ProfitMarginWholesale < 0m)
        {
            throw new InvalidOperationException("Precios y márgenes no pueden ser negativos.");
        }
    }

    private static async Task EnsureSkuAvailableAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sku,
        int? excludeLocalId,
        CancellationToken cancellationToken)
    {
        var normalized = SkuNormalizer.Normalize(sku);
        await using var command = CreateCommand(
            connection,
            transaction,
            """
            SELECT id FROM products
            WHERE is_deleted = 0
              AND replace(upper(trim(sku)), ' ', '') = $sku
              AND ($excludeId IS NULL OR id <> $excludeId)
            LIMIT 1
            """);
        command.Parameters.AddWithValue("$sku", normalized);
        command.Parameters.AddWithValue("$excludeId", excludeLocalId is { } id ? id : DBNull.Value);
        var existing = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            throw new InvalidOperationException("El SKU ya existe en el catálogo local; un producto activo no puede duplicarlo.");
        }
    }

    private static async Task<decimal> ReadCurrentRateAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(
            connection,
            transaction,
            "SELECT rate FROM exchange_rates ORDER BY effective_at_utc DESC LIMIT 1");
        return ToDecimal(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string);
    }

    private static async Task<List<Guid>> ReadCategorySyncIdsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<int>? categoryLocalIds,
        CancellationToken cancellationToken)
    {
        var result = new List<Guid>();
        if (categoryLocalIds is null || categoryLocalIds.Count == 0)
        {
            return result;
        }

        foreach (var localId in categoryLocalIds.Distinct())
        {
            await using var command = CreateCommand(connection, transaction, "SELECT sync_id FROM categories WHERE id = $id LIMIT 1");
            command.Parameters.AddWithValue("$id", localId);
            var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            if (Guid.TryParse(value, out var syncId))
            {
                result.Add(syncId);
            }
        }

        return result;
    }

    private static async Task<ProductRecord?> ReadProductByLocalIdAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        int localId,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, transaction, "SELECT * FROM products WHERE id = $id LIMIT 1");
        command.Parameters.AddWithValue("$id", localId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadProductRecord(reader) : null;
    }

    private static async Task<ActivePriceRow?> ReadActivePriceVersionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid productSyncId,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(
            connection,
            transaction,
            """
            SELECT version_number, price_usd, price_retail_usd, price_wholesale_usd,
                   profit_margin_retail, profit_margin_wholesale, rounding_rule_usd, rounding_rule_cash_bs, is_active
            FROM price_versions
            WHERE product_sync_id = $productSyncId AND is_active = 1
            ORDER BY version_number DESC
            LIMIT 1
            """);
        command.Parameters.AddWithValue("$productSyncId", productSyncId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var row = new DbRow(reader);
        return new ActivePriceRow(
            row.Int("version_number"),
            row.Dec("price_usd"),
            row.Dec("price_retail_usd"),
            row.Dec("price_wholesale_usd"),
            row.Dec("profit_margin_retail"),
            row.Dec("profit_margin_wholesale"),
            ParseRule(row.IntOrNull("rounding_rule_usd")),
            ParseRule(row.IntOrNull("rounding_rule_cash_bs")));
    }

    private static async Task InsertPriceVersionRowAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid syncId,
        Guid productSyncId,
        int versionNumber,
        decimal priceUsd,
        decimal priceRetailUsd,
        decimal priceWholesaleUsd,
        decimal marginRetail,
        decimal marginWholesale,
        RoundingRuleType? roundingUsd,
        RoundingRuleType? roundingCash,
        string source,
        Guid? sourceRef,
        Guid? batch,
        DateTime effectiveAtUtc,
        DateTime createdAtUtc,
        bool isActive,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(
            connection,
            transaction,
            """
            INSERT INTO price_versions (
                sync_id, product_sync_id, version_number, price_usd, price_retail_usd, price_wholesale_usd,
                profit_margin_retail, profit_margin_wholesale, rounding_rule_usd, rounding_rule_cash_bs,
                source, source_ref_sync_id, batch_sync_id, effective_at_utc, created_at_utc, created_by, is_active)
            VALUES (
                $syncId, $productSyncId, $versionNumber, $priceUsd, $priceRetailUsd, $priceWholesaleUsd,
                $marginRetail, $marginWholesale, $roundingUsd, $roundingCash,
                $source, $sourceRef, $batch, $effectiveAt, $createdAt, NULL, $isActive)
            ON CONFLICT(sync_id) DO NOTHING
            """);
        command.Parameters.AddWithValue("$syncId", syncId.ToString("D"));
        command.Parameters.AddWithValue("$productSyncId", productSyncId.ToString("D"));
        command.Parameters.AddWithValue("$versionNumber", versionNumber);
        command.Parameters.AddWithValue("$priceUsd", ToText(priceUsd));
        command.Parameters.AddWithValue("$priceRetailUsd", ToText(priceRetailUsd));
        command.Parameters.AddWithValue("$priceWholesaleUsd", ToText(priceWholesaleUsd));
        command.Parameters.AddWithValue("$marginRetail", ToText(marginRetail));
        command.Parameters.AddWithValue("$marginWholesale", ToText(marginWholesale));
        command.Parameters.AddWithValue("$roundingUsd", roundingUsd is { } ruleUsd ? (int)ruleUsd : DBNull.Value);
        command.Parameters.AddWithValue("$roundingCash", roundingCash is { } ruleCash ? (int)ruleCash : DBNull.Value);
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$sourceRef", sourceRef is { } sourceRefValue ? sourceRefValue.ToString("D") : DBNull.Value);
        command.Parameters.AddWithValue("$batch", batch is { } batchValue ? batchValue.ToString("D") : DBNull.Value);
        command.Parameters.AddWithValue("$effectiveAt", FormatUtc(effectiveAtUtc));
        command.Parameters.AddWithValue("$createdAt", FormatUtc(createdAtUtc));
        command.Parameters.AddWithValue("$isActive", isActive ? 1 : 0);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string BuildProductPayload(
        ProductRecord product,
        int localId,
        IReadOnlyList<Guid>? categorySyncIds,
        PricePayload? prices)
    {
        var payload = new
        {
            localId,
            sku = product.Sku,
            name = product.Name,
            description = product.Description,
            isActive = product.IsActive,
            isDeleted = product.IsDeleted,
            isFractional = product.IsFractional,
            unitOfMeasure = product.UnitOfMeasure,
            hasWholesale = product.HasWholesale,
            minWholesaleQuantity = product.MinWholesaleQuantity,
            isCashAdvance = product.IsCashAdvance,
            isGroupHeader = product.IsGroupHeader,
            isStockShared = product.IsStockShared,
            hasIndependentPricing = product.HasIndependentPricing,
            parentProductSyncId = product.ParentSyncId,
            conversionFactor = product.ConversionFactor,
            groupKey = product.GroupKey,
            lowStockThreshold = product.LowStockThreshold,
            categorySyncIds,
            updatedAtUtc = product.UpdatedAtUtc ?? product.CreatedAtUtc,
            prices = prices is null
                ? null
                : new
                {
                    versionSyncId = prices.VersionSyncId,
                    versionNumber = prices.VersionNumber,
                    priceUsd = prices.PriceUsd,
                    priceRetailUsd = prices.PriceRetailUsd,
                    priceWholesaleUsd = prices.PriceWholesaleUsd,
                    profitMarginRetail = prices.ProfitMarginRetail,
                    profitMarginWholesale = prices.ProfitMarginWholesale,
                    roundingRuleUsd = (int?)prices.RoundingRuleUsd,
                    roundingRuleCashBs = (int?)prices.RoundingRuleCashBs,
                    source = prices.Source,
                    sourceRefSyncId = prices.SourceRefSyncId,
                    batchSyncId = prices.BatchSyncId,
                    effectiveAtUtc = prices.EffectiveAtUtc,
                    createdAtUtc = prices.CreatedAtUtc
                }
        };

        return JsonSerializer.Serialize(payload, PayloadJsonOptions);
    }

    private static string BuildPriceVersionPayload(
        Guid productSyncId,
        Guid versionSyncId,
        int versionNumber,
        decimal priceUsd,
        decimal priceRetailUsd,
        decimal priceWholesaleUsd,
        decimal marginRetail,
        decimal marginWholesale,
        RoundingRuleType? roundingUsd,
        RoundingRuleType? roundingCash,
        string source,
        Guid? sourceRef,
        Guid? batch,
        DateTime effectiveAtUtc,
        DateTime createdAtUtc,
        bool hasWholesale,
        decimal minWholesaleQuantity)
    {
        var payload = new
        {
            productSyncId,
            versionSyncId,
            versionNumber,
            priceUsd,
            priceRetailUsd,
            priceWholesaleUsd,
            profitMarginRetail = marginRetail,
            profitMarginWholesale = marginWholesale,
            roundingRuleUsd = (int?)roundingUsd,
            roundingRuleCashBs = (int?)roundingCash,
            source,
            sourceRefSyncId = sourceRef,
            batchSyncId = batch,
            effectiveAtUtc,
            createdAtUtc,
            hasWholesale,
            minWholesaleQuantity
        };

        return JsonSerializer.Serialize(payload, PayloadJsonOptions);
    }

    private async Task<ProductDto> GetRequiredProductDtoAsync(int localId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var context = await LoadCatalogContextAsync(connection, cancellationToken).ConfigureAwait(false);
        if (!context.ById.TryGetValue(localId, out var record))
        {
            throw new KeyNotFoundException($"El producto local #{localId} no existe.");
        }

        return BuildProduct(record, context);
    }

    private static async Task RepointProductReferencesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        int localLocalId,
        Guid localSyncId,
        int globalLocalId,
        Guid globalSyncId,
        CancellationToken cancellationToken)
    {
        var globalText = globalSyncId.ToString("D");
        var localText = localSyncId.ToString("D");

        await RepointAsync(
            connection,
            transaction,
            "UPDATE price_versions SET product_sync_id = $global WHERE product_sync_id = $local",
            new (string, object)[] { ("$global", globalText), ("$local", localText) },
            cancellationToken).ConfigureAwait(false);
        await RepointAsync(
            connection,
            transaction,
            "UPDATE local_sale_items SET product_sync_id = $global, product_local_id = $globalId WHERE product_sync_id = $local",
            new (string, object)[] { ("$global", globalText), ("$local", localText), ("$globalId", globalLocalId) },
            cancellationToken).ConfigureAwait(false);
        await RepointAsync(
            connection,
            transaction,
            "UPDATE local_stock_movements SET product_sync_id = $global WHERE product_sync_id = $local",
            new (string, object)[] { ("$global", globalText), ("$local", localText) },
            cancellationToken).ConfigureAwait(false);
        await RepointAsync(
            connection,
            transaction,
            "UPDATE products SET parent_sync_id = $global WHERE parent_sync_id = $local",
            new (string, object)[] { ("$global", globalText), ("$local", localText) },
            cancellationToken).ConfigureAwait(false);
        await RepointAsync(
            connection,
            transaction,
            "UPDATE local_supplier_invoice_lines SET resolved_product_local_id = $globalId WHERE resolved_product_local_id = $localId",
            new (string, object)[] { ("$globalId", globalLocalId), ("$localId", localLocalId) },
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task RepointAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        IReadOnlyList<(string Name, object Value)> parameters,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, transaction, sql);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task RewritePendingOutboxProductAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid localSyncId,
        Guid globalSyncId,
        CancellationToken cancellationToken)
    {
        await using (var productRows = CreateCommand(
            connection,
            transaction,
            "UPDATE outbox SET entity_sync_id = $global WHERE entity_type = $type AND status = $status AND entity_sync_id = $local"))
        {
            productRows.Parameters.AddWithValue("$global", globalSyncId.ToString("D"));
            productRows.Parameters.AddWithValue("$type", SyncEntityTypes.Product);
            productRows.Parameters.AddWithValue("$status", LocalOutboxStatus.Pending);
            productRows.Parameters.AddWithValue("$local", localSyncId.ToString("D"));
            await productRows.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await RewriteOutboxPayloadsAsync(
            connection,
            transaction,
            SyncEntityTypes.ProductPriceVersion,
            localSyncId,
            globalSyncId,
            rewriteSaleArray: false,
            cancellationToken).ConfigureAwait(false);
        await RewriteOutboxPayloadsAsync(
            connection,
            transaction,
            SyncEntityTypes.Sale,
            localSyncId,
            globalSyncId,
            rewriteSaleArray: true,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task RewriteOutboxPayloadsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string entityType,
        Guid localSyncId,
        Guid globalSyncId,
        bool rewriteSaleArray,
        CancellationToken cancellationToken)
    {
        var rows = new List<(string Id, string Payload)>();
        await using (var select = CreateCommand(
            connection,
            transaction,
            "SELECT client_change_id, payload_json FROM outbox WHERE entity_type = $type AND status = $status"))
        {
            select.Parameters.AddWithValue("$type", entityType);
            select.Parameters.AddWithValue("$status", LocalOutboxStatus.Pending);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        foreach (var (id, payload) in rows)
        {
            JsonNode? node;
            try
            {
                node = JsonNode.Parse(payload);
            }
            catch (JsonException)
            {
                continue;
            }

            if (node is not JsonObject root)
            {
                continue;
            }

            var changed = false;
            if (rewriteSaleArray)
            {
                changed |= RewriteProductSyncIds(root["items"] as JsonArray, localSyncId, globalSyncId);
                changed |= RewriteProductSyncIds(root["movements"] as JsonArray, localSyncId, globalSyncId);
            }
            else
            {
                changed |= RewriteProductSyncId(root, localSyncId, globalSyncId);
            }

            if (!changed)
            {
                continue;
            }

            await using var update = CreateCommand(
                connection,
                transaction,
                "UPDATE outbox SET payload_json = $payload WHERE client_change_id = $id");
            update.Parameters.AddWithValue("$payload", root.ToJsonString(PayloadJsonOptions));
            update.Parameters.AddWithValue("$id", id);
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool RewriteProductSyncIds(JsonArray? array, Guid localSyncId, Guid globalSyncId)
    {
        if (array is null)
        {
            return false;
        }

        var changed = false;
        foreach (var item in array)
        {
            if (item is JsonObject element)
            {
                changed |= RewriteProductSyncId(element, localSyncId, globalSyncId);
            }
        }

        return changed;
    }

    private static bool RewriteProductSyncId(JsonObject element, Guid localSyncId, Guid globalSyncId)
    {
        if (!element.TryGetPropertyValue("productSyncId", out var value)
            || value is null
            || !Guid.TryParse(value.ToString(), out var current)
            || current != localSyncId)
        {
            return false;
        }

        element["productSyncId"] = globalSyncId.ToString("D");
        return true;
    }
}
