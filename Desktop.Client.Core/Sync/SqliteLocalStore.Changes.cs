using System.Globalization;
using System.Text.Json;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Microsoft.Data.Sqlite;

namespace Desktop.Client.Sync;

public sealed partial class SqliteLocalStore
{
    private sealed record PriceVersionData(
        Guid SyncId,
        Guid ProductSyncId,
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

    public async Task ApplyChangeAsync(SyncChangeDto change, Guid ownDeviceId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);

            if (await IsQueuedOwnChangeAsync(connection, change.ClientChangeId, cancellationToken).ConfigureAwait(false))
            {
                // El cambio nació en este dispositivo y ya está aplicado localmente; el pull solo
                // confirma la secuencia global. Reaplicarlo duplicaría ventas (04-B) o versiones.
                return;
            }

            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            switch (change.EntityType)
            {
                case SyncEntityTypes.Product:
                    await ApplyProductAsync(connection, transaction, change, cancellationToken).ConfigureAwait(false);
                    break;
                case SyncEntityTypes.Category:
                    await ApplyCategoryAsync(connection, transaction, change, cancellationToken).ConfigureAwait(false);
                    break;
                case SyncEntityTypes.ProductPriceVersion:
                    await ApplyPriceVersionAsync(connection, transaction, change, cancellationToken).ConfigureAwait(false);
                    break;
                case SyncEntityTypes.SystemSetting:
                    await ApplySettingAsync(connection, transaction, change, cancellationToken).ConfigureAwait(false);
                    break;
                case SyncEntityTypes.ExchangeRate:
                    await ApplyExchangeRateAsync(connection, transaction, change, cancellationToken).ConfigureAwait(false);
                    break;
                case SyncEntityTypes.ProductMerge:
                    await ApplyProductMergeAsync(connection, transaction, change, cancellationToken).ConfigureAwait(false);
                    break;
                case SyncEntityTypes.SaleBusinessDayCorrected:
                    await ApplySaleBusinessDayCorrectionAsync(connection, transaction, change, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    // Sale de otros dispositivos y los tipos de fases posteriores no se aplican al
                    // POS local; se ignoran sin bloquear el cursor de este dispositivo.
                    break;
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static async Task<bool> IsQueuedOwnChangeAsync(
        SqliteConnection connection,
        Guid clientChangeId,
        CancellationToken cancellationToken)
    {
        if (clientChangeId == Guid.Empty)
        {
            return false;
        }

        await using var command = CreateCommand(connection, null, "SELECT 1 FROM outbox WHERE client_change_id = $id LIMIT 1");
        command.Parameters.AddWithValue("$id", clientChangeId.ToString("D"));
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is not null;
    }

    // ── Product ──────────────────────────────────────────────────────────────────────────────────

    private static async Task ApplyProductAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SyncChangeDto change,
        CancellationToken cancellationToken)
    {
        var payload = LocalJson.RequireObject(change.Payload, SyncEntityTypes.Product);
        if (LocalJson.GetBool(payload, "merged"))
        {
            // El evento ProductMerge (siguiente cambio) resuelve el alias; el payload del merge no
            // representa el estado del producto global y no debe pisarlo.
            return;
        }

        var existing = await ReadProductBySyncIdAsync(connection, transaction, change.EntitySyncId, cancellationToken).ConfigureAwait(false);
        var isNew = existing is null;
        ProductRecord product;
        if (existing is null)
        {
            var sku = LocalJson.GetString(payload, "sku")?.Trim();
            var name = LocalJson.GetString(payload, "name")?.Trim();
            if (string.IsNullOrWhiteSpace(sku) || string.IsNullOrWhiteSpace(name))
            {
                throw new InvalidDataException($"El cambio Product {change.EntitySyncId} no trae SKU/nombre para crear el producto.");
            }

            product = new ProductRecord
            {
                SyncId = change.EntitySyncId,
                Sku = sku,
                Name = name,
                CreatedAtUtc = DateTime.UtcNow
            };
        }
        else
        {
            product = existing;
        }

        product.Sku = LocalJson.GetString(payload, "sku")?.Trim() ?? product.Sku;
        product.Name = LocalJson.GetString(payload, "name")?.Trim() ?? product.Name;
        product.Description = LocalJson.GetString(payload, "description") ?? product.Description;
        product.IsFractional = LocalJson.GetBool(payload, "isFractional", product.IsFractional);
        product.HasWholesale = LocalJson.GetBool(payload, "hasWholesale", product.HasWholesale);
        product.IsCashAdvance = LocalJson.GetBool(payload, "isCashAdvance", product.IsCashAdvance);
        product.IsGroupHeader = LocalJson.GetBool(payload, "isGroupHeader", product.IsGroupHeader);
        product.IsStockShared = LocalJson.GetBool(payload, "isStockShared", product.IsStockShared);
        product.HasIndependentPricing = LocalJson.GetBool(payload, "hasIndependentPricing", product.HasIndependentPricing);
        product.UnitOfMeasure = LocalJson.GetString(payload, "unitOfMeasure") ?? product.UnitOfMeasure;
        product.MinWholesaleQuantity = LocalJson.GetDecimal(payload, "minWholesaleQuantity") ?? product.MinWholesaleQuantity;
        product.ConversionFactor = LocalJson.GetDecimal(payload, "conversionFactor") ?? product.ConversionFactor;
        product.GroupKey = LocalJson.Has(payload, "groupKey") ? LocalJson.GetString(payload, "groupKey") : product.GroupKey;
        product.LowStockThreshold = LocalJson.GetDecimal(payload, "lowStockThreshold") ?? product.LowStockThreshold;

        if (LocalJson.Has(payload, "parentProductSyncId"))
        {
            product.ParentSyncId = LocalJson.GetGuid(payload, "parentProductSyncId");
        }

        product.UpdatedAtUtc = LocalJson.GetDateTimeUtc(payload, "updatedAtUtc") ?? product.UpdatedAtUtc;

        var deleted = string.Equals(change.Operation, "Delete", StringComparison.OrdinalIgnoreCase)
            || LocalJson.GetBool(payload, "isDeleted");
        if (deleted)
        {
            product.IsDeleted = true;
            product.IsActive = false;
        }
        else
        {
            product.IsDeleted = LocalJson.GetBool(payload, "isDeleted", product.IsDeleted);
            product.IsActive = LocalJson.GetBool(payload, "isActive", product.IsActive);
        }

        if (LocalJson.TryGet(payload, "prices", out var pricesElement) && pricesElement.ValueKind == JsonValueKind.Object
            && TryReadPriceVersion(pricesElement, change.EntitySyncId, out var prices))
        {
            product = await ApplyPriceDataAsync(connection, transaction, product, prices, payload, cancellationToken).ConfigureAwait(false);
        }

        if (isNew)
        {
            product.Id = await InsertProductAsync(connection, transaction, product, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await UpdateProductAsync(connection, transaction, product, cancellationToken).ConfigureAwait(false);
        }

        var categorySyncIds = LocalJson.GetGuidList(payload, "categorySyncIds");
        if (categorySyncIds is not null)
        {
            await ReplaceProductCategoriesAsync(connection, transaction, product.Id, categorySyncIds, cancellationToken).ConfigureAwait(false);
        }
    }

    // ── Category / settings / rate / merge ─────────────────────────────────────────────────────

    private static async Task ApplyCategoryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SyncChangeDto change,
        CancellationToken cancellationToken)
    {
        var payload = LocalJson.RequireObject(change.Payload, SyncEntityTypes.Category);
        var name = LocalJson.GetString(payload, "name")?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidDataException($"El cambio Category {change.EntitySyncId} no trae nombre.");
        }

        var normalized = LocalJson.GetString(payload, "normalizedName")?.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            normalized = name.ToUpperInvariant();
        }

        await using var command = CreateCommand(
            connection,
            transaction,
            """
            INSERT INTO categories (sync_id, name, normalized_name, parent_sync_id)
            VALUES ($syncId, $name, $normalized, $parentSyncId)
            ON CONFLICT(sync_id) DO UPDATE SET
                name = excluded.name,
                normalized_name = excluded.normalized_name,
                parent_sync_id = excluded.parent_sync_id
            """);
        command.Parameters.AddWithValue("$syncId", change.EntitySyncId.ToString("D"));
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$normalized", normalized);
        command.Parameters.AddWithValue(
            "$parentSyncId",
            LocalJson.GetGuid(payload, "parentCategorySyncId") is { } parent ? parent.ToString("D") : DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplySettingAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SyncChangeDto change,
        CancellationToken cancellationToken)
    {
        var payload = LocalJson.RequireObject(change.Payload, SyncEntityTypes.SystemSetting);
        var key = LocalJson.GetString(payload, "key");
        var value = LocalJson.GetString(payload, "value");
        if (string.IsNullOrWhiteSpace(key) || value is null)
        {
            throw new InvalidDataException("El cambio SystemSetting no trae key/value.");
        }

        await using var command = CreateCommand(
            connection,
            transaction,
            "INSERT INTO settings (key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value");
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyExchangeRateAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SyncChangeDto change,
        CancellationToken cancellationToken)
    {
        var payload = LocalJson.RequireObject(change.Payload, SyncEntityTypes.ExchangeRate);
        var rate = LocalJson.GetDecimal(payload, "rate");
        var effectiveAt = LocalJson.GetDateTimeUtc(payload, "effectiveAtUtc");
        if (rate is null or <= 0m || effectiveAt is null)
        {
            throw new InvalidDataException("El cambio ExchangeRate no trae rate/effectiveAtUtc válidos.");
        }

        await using var command = CreateCommand(
            connection,
            transaction,
            """
            INSERT INTO exchange_rates (sync_id, rate, date, effective_at_utc, created_at_utc, source)
            VALUES ($syncId, $rate, $date, $effectiveAt, $createdAt, $source)
            ON CONFLICT(sync_id) DO NOTHING
            """);
        command.Parameters.AddWithValue("$syncId", change.EntitySyncId.ToString("D"));
        command.Parameters.AddWithValue("$rate", ToText(rate.Value));
        command.Parameters.AddWithValue("$date", LocalJson.GetString(payload, "date") ?? string.Empty);
        command.Parameters.AddWithValue("$effectiveAt", FormatUtc(effectiveAt.Value));
        command.Parameters.AddWithValue("$createdAt", FormatUtc(LocalJson.GetDateTimeUtc(payload, "createdAtUtc") ?? effectiveAt.Value));
        command.Parameters.AddWithValue("$source", LocalJson.GetString(payload, "source") ?? string.Empty);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ApplyProductMergeAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SyncChangeDto change,
        CancellationToken cancellationToken)
    {
        var payload = LocalJson.RequireObject(change.Payload, SyncEntityTypes.ProductMerge);
        var localId = LocalJson.GetInt(payload, "localId");
        var localSyncId = LocalJson.GetGuid(payload, "localSyncId");
        var globalSyncId = LocalJson.GetGuid(payload, "globalSyncId");
        if (globalSyncId is null)
        {
            throw new InvalidDataException("El cambio ProductMerge no trae globalSyncId.");
        }

        if (localId is > 0)
        {
            await using var alias = CreateCommand(
                connection,
                transaction,
                """
                INSERT INTO aliases (device_id, entity_type, local_id, global_sync_id)
                VALUES ($deviceId, $entityType, $localId, $globalSyncId)
                ON CONFLICT(device_id, entity_type, local_id) DO UPDATE SET global_sync_id = excluded.global_sync_id
                """);
            alias.Parameters.AddWithValue("$deviceId", change.DeviceId.ToString("D"));
            alias.Parameters.AddWithValue("$entityType", SyncEntityTypes.Product);
            alias.Parameters.AddWithValue("$localId", localId.Value);
            alias.Parameters.AddWithValue("$globalSyncId", globalSyncId.Value.ToString("D"));
            await alias.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // 04-C: cuando exista un producto local creado con localSyncId, se fusionará con el global
        // conservando el alias. En 04-A no hay altas locales.
        _ = localSyncId;
    }

    // ── Price versions ──────────────────────────────────────────────────────────────────────────

    private static async Task ApplyPriceVersionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SyncChangeDto change,
        CancellationToken cancellationToken)
    {
        var payload = LocalJson.RequireObject(change.Payload, SyncEntityTypes.ProductPriceVersion);
        var productSyncId = LocalJson.GetGuid(payload, "productSyncId");
        if (productSyncId is null)
        {
            throw new InvalidDataException("El cambio ProductPriceVersion no trae productSyncId.");
        }

        if (!TryReadPriceVersion(payload, change.EntitySyncId, out var prices))
        {
            // La versión canónica antigua (sin precios) no permite reconstruir el valor. Se omite
            // en lugar de inventar un precio; el snapshot del catálogo sigue siendo la verdad.
            return;
        }

        var record = await ReadProductBySyncIdAsync(connection, transaction, productSyncId.Value, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return;
        }

        record = await ApplyPriceDataAsync(connection, transaction, record, prices, payload, cancellationToken).ConfigureAwait(false);
        await UpdateProductAsync(connection, transaction, record, cancellationToken).ConfigureAwait(false);
    }

    private static bool TryReadPriceVersion(JsonElement payload, Guid fallbackSyncId, out PriceVersionData data)
    {
        data = null!;
        var retail = LocalJson.GetDecimal(payload, "priceRetailUsd");
        if (retail is null)
        {
            return false;
        }

        var now = DateTime.UtcNow;
        data = new PriceVersionData(
            LocalJson.GetGuid(payload, "versionSyncId") ?? fallbackSyncId,
            LocalJson.GetGuid(payload, "productSyncId") ?? Guid.Empty,
            LocalJson.GetInt(payload, "versionNumber") ?? 0,
            LocalJson.GetDecimal(payload, "priceUsd") ?? retail.Value,
            retail.Value,
            LocalJson.GetDecimal(payload, "priceWholesaleUsd") ?? retail.Value,
            LocalJson.GetDecimal(payload, "profitMarginRetail") ?? 0m,
            LocalJson.GetDecimal(payload, "profitMarginWholesale") ?? 0m,
            LocalJson.GetRoundingRule(payload, "roundingRuleUsd"),
            LocalJson.GetRoundingRule(payload, "roundingRuleCashBs"),
            LocalJson.GetString(payload, "source") ?? "Manual",
            LocalJson.GetGuid(payload, "sourceRefSyncId"),
            LocalJson.GetGuid(payload, "batchSyncId"),
            LocalJson.GetDateTimeUtc(payload, "effectiveAtUtc") ?? now,
            LocalJson.GetDateTimeUtc(payload, "createdAtUtc") ?? now);
        return true;
    }

    private static async Task<ProductRecord> ApplyPriceDataAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ProductRecord record,
        PriceVersionData prices,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        if (prices.SyncId != Guid.Empty)
        {
            await using var insert = CreateCommand(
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
                    $source, $sourceRef, $batch, $effectiveAt, $createdAt, NULL, 0)
                ON CONFLICT(sync_id) DO NOTHING
                """);
            insert.Parameters.AddWithValue("$syncId", prices.SyncId.ToString("D"));
            insert.Parameters.AddWithValue("$productSyncId", record.SyncId.ToString("D"));
            insert.Parameters.AddWithValue("$versionNumber", prices.VersionNumber);
            insert.Parameters.AddWithValue("$priceUsd", ToText(prices.PriceUsd));
            insert.Parameters.AddWithValue("$priceRetailUsd", ToText(prices.PriceRetailUsd));
            insert.Parameters.AddWithValue("$priceWholesaleUsd", ToText(prices.PriceWholesaleUsd));
            insert.Parameters.AddWithValue("$marginRetail", ToText(prices.ProfitMarginRetail));
            insert.Parameters.AddWithValue("$marginWholesale", ToText(prices.ProfitMarginWholesale));
            insert.Parameters.AddWithValue("$roundingUsd", prices.RoundingRuleUsd is { } ruleUsd ? (int)ruleUsd : DBNull.Value);
            insert.Parameters.AddWithValue("$roundingCash", prices.RoundingRuleCashBs is { } ruleCash ? (int)ruleCash : DBNull.Value);
            insert.Parameters.AddWithValue("$source", prices.Source);
            insert.Parameters.AddWithValue("$sourceRef", prices.SourceRefSyncId is { } sourceRef ? sourceRef.ToString("D") : DBNull.Value);
            insert.Parameters.AddWithValue("$batch", prices.BatchSyncId is { } batch ? batch.ToString("D") : DBNull.Value);
            insert.Parameters.AddWithValue("$effectiveAt", FormatUtc(prices.EffectiveAtUtc));
            insert.Parameters.AddWithValue("$createdAt", FormatUtc(prices.CreatedAtUtc));
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!IsNewer(prices.EffectiveAtUtc, prices.CreatedAtUtc, record))
        {
            return record;
        }

        record.PriceUsd = prices.PriceUsd;
        record.PriceRetailUsd = prices.PriceRetailUsd;
        record.HasWholesale = LocalJson.GetBool(payload, "hasWholesale", record.HasWholesale);
        record.PriceWholesaleUsd = record.HasWholesale ? prices.PriceWholesaleUsd : prices.PriceRetailUsd;
        record.ProfitMarginRetail = prices.ProfitMarginRetail;
        record.ProfitMarginWholesale = prices.ProfitMarginWholesale;
        record.RoundingRuleUsd = prices.RoundingRuleUsd;
        record.RoundingRuleCashBs = prices.RoundingRuleCashBs;
        record.ActivePriceVersionSyncId = prices.SyncId == Guid.Empty ? record.ActivePriceVersionSyncId : prices.SyncId;
        record.ActivePriceVersionNumber = prices.VersionNumber;
        record.ActiveEffectiveAtUtc = prices.EffectiveAtUtc;
        record.ActiveCreatedAtUtc = prices.CreatedAtUtc;

        var minWholesale = LocalJson.GetDecimal(payload, "minWholesaleQuantity");
        if (minWholesale is > 0m)
        {
            record.MinWholesaleQuantity = minWholesale.Value;
        }

        if (prices.SyncId != Guid.Empty)
        {
            await using var deactivate = CreateCommand(
                connection,
                transaction,
                "UPDATE price_versions SET is_active = 0 WHERE product_sync_id = $productSyncId");
            deactivate.Parameters.AddWithValue("$productSyncId", record.SyncId.ToString("D"));
            await deactivate.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            await using var activate = CreateCommand(
                connection,
                transaction,
                "UPDATE price_versions SET is_active = 1 WHERE sync_id = $syncId");
            activate.Parameters.AddWithValue("$syncId", prices.SyncId.ToString("D"));
            await activate.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return record;
    }

    private static bool IsNewer(DateTime effectiveAtUtc, DateTime createdAtUtc, ProductRecord record)
    {
        if (record.ActivePriceVersionSyncId is null)
        {
            return true;
        }

        var currentEffective = record.ActiveEffectiveAtUtc ?? DateTime.MinValue;
        if (effectiveAtUtc != currentEffective)
        {
            return effectiveAtUtc > currentEffective;
        }

        return createdAtUtc > (record.ActiveCreatedAtUtc ?? DateTime.MinValue);
    }

    // ── Persistencia ────────────────────────────────────────────────────────────────────────────

    private static async Task<ProductRecord?> ReadProductBySyncIdAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        Guid syncId,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, transaction, "SELECT * FROM products WHERE sync_id = $syncId LIMIT 1");
        command.Parameters.AddWithValue("$syncId", syncId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadProductRecord(reader) : null;
    }

    private static async Task<int> InsertProductAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ProductRecord record,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(
            connection,
            transaction,
            """
            INSERT INTO products (
                sync_id, sku, name, description, is_active, is_deleted, is_fractional, has_wholesale,
                is_cash_advance, is_group_header, is_stock_shared, has_independent_pricing,
                unit_of_measure, min_wholesale_quantity, conversion_factor, group_key, parent_sync_id,
                stock_quantity, reserved_quantity, low_stock_threshold,
                price_usd, price_retail_usd, price_wholesale_usd, price_bs_s,
                profit_margin_retail, profit_margin_wholesale,
                rounding_rule_usd, rounding_rule_cash_bs,
                active_price_version_sync_id, active_price_version_number,
                active_effective_at_utc, active_created_at_utc,
                created_at_utc, updated_at_utc)
            VALUES (
                $syncId, $sku, $name, $description, $isActive, $isDeleted, $isFractional, $hasWholesale,
                $isCashAdvance, $isGroupHeader, $isStockShared, $hasIndependentPricing,
                $unitOfMeasure, $minWholesaleQuantity, $conversionFactor, $groupKey, $parentSyncId,
                $stockQuantity, $reservedQuantity, $lowStockThreshold,
                $priceUsd, $priceRetailUsd, $priceWholesaleUsd, $priceBsS,
                $marginRetail, $marginWholesale,
                $roundingUsd, $roundingCash,
                $activeVersionSyncId, $activeVersionNumber,
                $activeEffectiveAt, $activeCreatedAt,
                $createdAt, $updatedAt);
            SELECT last_insert_rowid();
            """);
        AddProductRecordParameters(command, record);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    private static async Task UpdateProductAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ProductRecord record,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(
            connection,
            transaction,
            """
            UPDATE products SET
                sku = $sku, name = $name, description = $description,
                is_active = $isActive, is_deleted = $isDeleted, is_fractional = $isFractional,
                has_wholesale = $hasWholesale, is_cash_advance = $isCashAdvance,
                is_group_header = $isGroupHeader, is_stock_shared = $isStockShared,
                has_independent_pricing = $hasIndependentPricing,
                unit_of_measure = $unitOfMeasure, min_wholesale_quantity = $minWholesaleQuantity,
                conversion_factor = $conversionFactor, group_key = $groupKey, parent_sync_id = $parentSyncId,
                stock_quantity = $stockQuantity, reserved_quantity = $reservedQuantity,
                low_stock_threshold = $lowStockThreshold,
                price_usd = $priceUsd, price_retail_usd = $priceRetailUsd, price_wholesale_usd = $priceWholesaleUsd,
                price_bs_s = $priceBsS, profit_margin_retail = $marginRetail, profit_margin_wholesale = $marginWholesale,
                rounding_rule_usd = $roundingUsd, rounding_rule_cash_bs = $roundingCash,
                active_price_version_sync_id = $activeVersionSyncId,
                active_price_version_number = $activeVersionNumber,
                active_effective_at_utc = $activeEffectiveAt, active_created_at_utc = $activeCreatedAt,
                updated_at_utc = $updatedAt
            WHERE id = $id
            """);
        AddProductRecordParameters(command, record);
        command.Parameters.AddWithValue("$id", record.Id);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void AddProductRecordParameters(SqliteCommand command, ProductRecord record)
    {
        command.Parameters.AddWithValue("$syncId", record.SyncId.ToString("D"));
        command.Parameters.AddWithValue("$sku", record.Sku);
        command.Parameters.AddWithValue("$name", record.Name);
        command.Parameters.AddWithValue("$description", record.Description);
        command.Parameters.AddWithValue("$isActive", record.IsActive ? 1 : 0);
        command.Parameters.AddWithValue("$isDeleted", record.IsDeleted ? 1 : 0);
        command.Parameters.AddWithValue("$isFractional", record.IsFractional ? 1 : 0);
        command.Parameters.AddWithValue("$hasWholesale", record.HasWholesale ? 1 : 0);
        command.Parameters.AddWithValue("$isCashAdvance", record.IsCashAdvance ? 1 : 0);
        command.Parameters.AddWithValue("$isGroupHeader", record.IsGroupHeader ? 1 : 0);
        command.Parameters.AddWithValue("$isStockShared", record.IsStockShared ? 1 : 0);
        command.Parameters.AddWithValue("$hasIndependentPricing", record.HasIndependentPricing ? 1 : 0);
        command.Parameters.AddWithValue("$unitOfMeasure", record.UnitOfMeasure);
        command.Parameters.AddWithValue("$minWholesaleQuantity", ToText(record.MinWholesaleQuantity));
        command.Parameters.AddWithValue("$conversionFactor", ToText(record.ConversionFactor));
        command.Parameters.AddWithValue("$groupKey", (object?)record.GroupKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$parentSyncId", record.ParentSyncId is { } parent ? parent.ToString("D") : DBNull.Value);
        command.Parameters.AddWithValue("$stockQuantity", ToText(record.StockQuantity));
        command.Parameters.AddWithValue("$reservedQuantity", ToText(record.ReservedQuantity));
        command.Parameters.AddWithValue("$lowStockThreshold", ToText(record.LowStockThreshold));
        command.Parameters.AddWithValue("$priceUsd", ToText(record.PriceUsd));
        command.Parameters.AddWithValue("$priceRetailUsd", ToText(record.PriceRetailUsd));
        command.Parameters.AddWithValue("$priceWholesaleUsd", ToText(record.PriceWholesaleUsd));
        command.Parameters.AddWithValue("$priceBsS", ToText(record.PriceBsS));
        command.Parameters.AddWithValue("$marginRetail", ToText(record.ProfitMarginRetail));
        command.Parameters.AddWithValue("$marginWholesale", ToText(record.ProfitMarginWholesale));
        command.Parameters.AddWithValue("$roundingUsd", record.RoundingRuleUsd is { } ruleUsd ? (int)ruleUsd : DBNull.Value);
        command.Parameters.AddWithValue("$roundingCash", record.RoundingRuleCashBs is { } ruleCash ? (int)ruleCash : DBNull.Value);
        command.Parameters.AddWithValue(
            "$activeVersionSyncId",
            record.ActivePriceVersionSyncId is { } version ? version.ToString("D") : DBNull.Value);
        command.Parameters.AddWithValue("$activeVersionNumber", record.ActivePriceVersionNumber is { } number ? number : DBNull.Value);
        command.Parameters.AddWithValue(
            "$activeEffectiveAt",
            record.ActiveEffectiveAtUtc is { } effective ? FormatUtc(effective) : DBNull.Value);
        command.Parameters.AddWithValue(
            "$activeCreatedAt",
            record.ActiveCreatedAtUtc is { } created ? FormatUtc(created) : DBNull.Value);
        command.Parameters.AddWithValue("$createdAt", FormatUtc(record.CreatedAtUtc));
        command.Parameters.AddWithValue("$updatedAt", record.UpdatedAtUtc is { } updated ? FormatUtc(updated) : DBNull.Value);
    }

    private static async Task ReplaceProductCategoriesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        int productId,
        IReadOnlyCollection<Guid> categorySyncIds,
        CancellationToken cancellationToken)
    {
        await using (var delete = CreateCommand(
            connection,
            transaction,
            "DELETE FROM product_categories WHERE product_id = $productId"))
        {
            delete.Parameters.AddWithValue("$productId", productId);
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var syncId in categorySyncIds.Distinct())
        {
            await using var command = CreateCommand(
                connection,
                transaction,
                """
                INSERT OR IGNORE INTO product_categories (product_id, category_id)
                SELECT $productId, id FROM categories WHERE sync_id = $syncId
                """);
            command.Parameters.AddWithValue("$productId", productId);
            command.Parameters.AddWithValue("$syncId", syncId.ToString("D"));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
