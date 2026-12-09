using System.Globalization;
using Core.Common;
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Desktop.Client.Helpers;
using Desktop.Client.Services;
using Microsoft.Data.Sqlite;

namespace Desktop.Client.Sync;

public sealed partial class SqliteLocalStore
{
    private sealed class CatalogContext
    {
        public decimal Rate { get; init; }
        public RoundingRuleType? GlobalCashRule { get; init; }
        public bool NeverRoundDown { get; init; } = true;
        public Dictionary<Guid, ProductRecord> BySyncId { get; init; } = new();
        public Dictionary<int, ProductRecord> ById { get; init; } = new();
        public Dictionary<Guid, List<ProductRecord>> ChildrenByParentSyncId { get; init; } = new();
        public Dictionary<int, List<CategoryRecord>> CategoriesByProductId { get; init; } = new();
        public Dictionary<int, CategoryRecord> CategoriesById { get; init; } = new();
    }

    public async Task<decimal?> GetCurrentRateAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(
            connection,
            null,
            "SELECT rate FROM exchange_rates ORDER BY effective_at_utc DESC LIMIT 1");
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        var rate = ToDecimal(value);
        return rate > 0m ? rate : null;
    }

    public async Task<DateTime?> GetCurrentRateUpdatedAtUtcAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(
            connection,
            null,
            "SELECT created_at_utc FROM exchange_rates ORDER BY effective_at_utc DESC LIMIT 1");
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return ParseUtc(value);
    }

    public async Task<List<ExchangeRateHistoryDto>> GetRateHistoryAsync(int max, CancellationToken cancellationToken = default)
    {
        if (max <= 0)
        {
            return new List<ExchangeRateHistoryDto>();
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(
            connection,
            null,
            "SELECT rate, date, created_at_utc FROM exchange_rates ORDER BY effective_at_utc DESC LIMIT $max");
        command.Parameters.AddWithValue("$max", max);

        var result = new List<ExchangeRateHistoryDto>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = new DbRow(reader);
            var dateText = row.Str("date");
            result.Add(new ExchangeRateHistoryDto
            {
                Date = DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    ? date
                    : DateOnly.FromDateTime(DateTime.UtcNow),
                Rate = row.Dec("rate"),
                UpdatedAt = row.Utc("created_at_utc")
            });
        }

        return result;
    }

    public async Task<ProductQuickInfoDto?> GetQuickInfoBySkuAsync(string sku, CancellationToken cancellationToken = default)
    {
        var normalized = SkuNormalizer.Normalize(sku);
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

        ProductRecord? record;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            record = await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadProductRecord(reader) : null;
        }

        if (record is null)
        {
            return null;
        }

        var context = await LoadCatalogContextAsync(connection, cancellationToken).ConfigureAwait(false);
        return BuildQuickInfo(record, context);
    }

    public async Task<List<ProductQuickInfoDto>> SearchProductsAsync(
        string filter,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var term = filter?.Trim() ?? string.Empty;
        if (term.Length == 0 || limit <= 0)
        {
            return new List<ProductQuickInfoDto>();
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var context = await LoadCatalogContextAsync(connection, cancellationToken).ConfigureAwait(false);

        var matches = context.BySyncId.Values
            .Where(product => product.IsActive && !product.IsDeleted)
            .Where(product => product.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                || product.Sku.Contains(term, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(product => product.Sku.Equals(term, StringComparison.OrdinalIgnoreCase))
            .ThenBy(product => product.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(limit)
            .Select(product => BuildQuickInfo(product, context))
            .ToList();

        return matches;
    }

    public async Task<ProductDto?> GetProductByLocalIdAsync(int localId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var context = await LoadCatalogContextAsync(connection, cancellationToken).ConfigureAwait(false);
        return context.ById.TryGetValue(localId, out var record) ? BuildProduct(record, context) : null;
    }

    public async Task<LocalSaleProductSnapshot?> GetProductSaleSnapshotAsync(
        int localId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var context = await LoadCatalogContextAsync(connection, cancellationToken).ConfigureAwait(false);
        return context.ById.TryGetValue(localId, out var record)
            ? new LocalSaleProductSnapshot(BuildProduct(record, context), record.ActivePriceVersionSyncId)
            : null;
    }

    public async Task<PagedResultDto<ProductDto>> GetProductsPagedAsync(
        string? filter,
        int page,
        int pageSize,
        string? statusFilter,
        string? sortBy,
        bool isDescending,
        int? categoryLocalId,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var context = await LoadCatalogContextAsync(connection, cancellationToken).ConfigureAwait(false);

        IEnumerable<ProductRecord> query = context.BySyncId.Values;

        var status = (statusFilter ?? string.Empty).Trim().ToLowerInvariant();
        query = status switch
        {
            "active" => query.Where(product => product.IsActive && !product.IsDeleted),
            "inactive" => query.Where(product => !product.IsActive && !product.IsDeleted),
            "deleted" or "archived" => query.Where(product => product.IsDeleted),
            _ => query
        };

        var term = filter?.Trim();
        if (!string.IsNullOrWhiteSpace(term))
        {
            query = query.Where(product =>
                product.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                || product.Sku.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        if (categoryLocalId is > 0)
        {
            var subtree = await ResolveCategorySubtreeAsync(connection, categoryLocalId.Value, cancellationToken).ConfigureAwait(false);
            query = query.Where(product =>
                context.CategoriesByProductId.TryGetValue(product.Id, out var categories)
                && categories.Any(category => subtree.Contains(category.Id)));
        }

        var ordered = ApplySort(query, sortBy, isDescending).ToList();
        var total = ordered.Count;
        var items = ordered
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(product => BuildProduct(product, context))
            .ToList();

        return new PagedResultDto<ProductDto>(items, total, hasMore: page * pageSize < total);
    }

    public async Task<List<ProductDto>> GetVariantsAsync(int parentLocalId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var context = await LoadCatalogContextAsync(connection, cancellationToken).ConfigureAwait(false);
        if (!context.ById.TryGetValue(parentLocalId, out var parent))
        {
            return new List<ProductDto>();
        }

        return context.ChildrenByParentSyncId.TryGetValue(parent.SyncId, out var children)
            ? children.OrderBy(child => child.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(child => BuildProduct(child, context))
                .ToList()
            : new List<ProductDto>();
    }

    public async Task<List<ProductDto>> GetParentsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var context = await LoadCatalogContextAsync(connection, cancellationToken).ConfigureAwait(false);
        return context.BySyncId.Values
            .Where(product => product.IsGroupHeader && !product.IsDeleted)
            .OrderBy(product => product.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(product => BuildProduct(product, context))
            .ToList();
    }

    public async Task<List<CategoryDto>> GetCategoriesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var categories = await LoadAllCategoriesAsync(connection, null, cancellationToken).ConfigureAwait(false);
        var bySyncId = categories.ToDictionary(category => category.SyncId);

        int? ParentLocalId(CategoryRecord category)
            => category.ParentSyncId is { } parent && bySyncId.TryGetValue(parent, out var parentCategory)
                ? parentCategory.Id
                : null;

        var result = new List<CategoryDto>(categories.Count);
        foreach (var category in categories)
        {
            var names = new List<string>();
            var current = category;
            var guard = 0;
            while (guard++ < 64)
            {
                names.Insert(0, current.Name);
                if (current.ParentSyncId is not { } parentSyncId || !bySyncId.TryGetValue(parentSyncId, out current))
                {
                    break;
                }
            }

            result.Add(new CategoryDto(
                category.Id,
                category.Name,
                ParentLocalId(category),
                names.Count - 1,
                string.Join(" > ", names)));
        }

        return result.OrderBy(category => category.Path, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public async Task<Guid?> GetProductSyncIdAsync(int localId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(connection, null, "SELECT sync_id FROM products WHERE id = $id LIMIT 1");
        command.Parameters.AddWithValue("$id", localId);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return ParseGuidOrNull(value);
    }

    public async Task<Guid?> ResolveAliasAsync(
        Guid deviceId,
        string entityType,
        int localId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(
            connection,
            null,
            "SELECT global_sync_id FROM aliases WHERE device_id = $deviceId AND entity_type = $entityType AND local_id = $localId LIMIT 1");
        command.Parameters.AddWithValue("$deviceId", deviceId.ToString("D"));
        command.Parameters.AddWithValue("$entityType", entityType);
        command.Parameters.AddWithValue("$localId", localId);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return ParseGuidOrNull(value);
    }

    // ── Outbox ───────────────────────────────────────────────────────────────────────────────────

    public async Task<int> GetPendingOutboxCountAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(connection, null, "SELECT COUNT(*) FROM outbox WHERE status = $status");
        command.Parameters.AddWithValue("$status", LocalOutboxStatus.Pending);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    public async Task<int> GetOutboxCountAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(connection, null, "SELECT COUNT(*) FROM outbox");
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    public async Task EnqueueOutboxAsync(LocalOutboxItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.ClientChangeId == Guid.Empty)
        {
            throw new ArgumentException("El cambio de outbox requiere ClientChangeId.", nameof(item));
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = CreateCommand(
                connection,
                null,
                """
                INSERT OR IGNORE INTO outbox (
                    client_change_id, entity_type, entity_sync_id, operation, payload_json, base_sequence,
                    created_at_utc, status, attempts, last_error, next_attempt_at_utc, acknowledged_at_utc)
                VALUES (
                    $id, $entityType, $entitySyncId, $operation, $payload, $baseSequence,
                    $createdAt, $status, $attempts, $lastError, $nextAttempt, $acknowledgedAt)
                """);
            command.Parameters.AddWithValue("$id", item.ClientChangeId.ToString("D"));
            command.Parameters.AddWithValue("$entityType", item.EntityType);
            command.Parameters.AddWithValue("$entitySyncId", item.EntitySyncId.ToString("D"));
            command.Parameters.AddWithValue("$operation", item.Operation);
            command.Parameters.AddWithValue("$payload", item.PayloadJson);
            command.Parameters.AddWithValue("$baseSequence", item.BaseSequence is { } sequence ? sequence : DBNull.Value);
            command.Parameters.AddWithValue(
                "$createdAt",
                FormatUtc(item.CreatedAtUtc == default ? DateTime.UtcNow : item.CreatedAtUtc));
            command.Parameters.AddWithValue("$status", item.Status);
            command.Parameters.AddWithValue("$attempts", item.Attempts);
            command.Parameters.AddWithValue("$lastError", (object?)item.LastError ?? DBNull.Value);
            command.Parameters.AddWithValue(
                "$nextAttempt",
                item.NextAttemptAtUtc is { } next ? FormatUtc(next) : DBNull.Value);
            command.Parameters.AddWithValue("$acknowledgedAt", DBNull.Value);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<List<LocalOutboxItem>> GetDueOutboxAsync(
        DateTime nowUtc,
        int limit,
        CancellationToken cancellationToken = default)
        => await ReadDueOutboxAsync(nowUtc, limit, entityType: null, cancellationToken).ConfigureAwait(false);

    public async Task<List<LocalOutboxItem>> GetDueOutboxForEntityTypeAsync(
        DateTime nowUtc,
        int limit,
        string entityType,
        CancellationToken cancellationToken = default)
        => await ReadDueOutboxAsync(nowUtc, limit, entityType, cancellationToken).ConfigureAwait(false);

    private async Task<List<LocalOutboxItem>> ReadDueOutboxAsync(
        DateTime nowUtc,
        int limit,
        string? entityType,
        CancellationToken cancellationToken)
    {
        if (limit <= 0)
        {
            return new List<LocalOutboxItem>();
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(
            connection,
            null,
            """
            SELECT client_change_id, entity_type, entity_sync_id, operation, payload_json, base_sequence,
                   created_at_utc, status, attempts, last_error, next_attempt_at_utc
            FROM outbox
            WHERE status = $status
              AND ($entityType IS NULL OR entity_type = $entityType)
              AND (next_attempt_at_utc IS NULL OR next_attempt_at_utc <= $now)
            ORDER BY created_at_utc
            LIMIT $limit
            """);
        command.Parameters.AddWithValue("$status", LocalOutboxStatus.Pending);
        command.Parameters.AddWithValue("$entityType", (object?)entityType ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", FormatUtc(nowUtc));
        command.Parameters.AddWithValue("$limit", limit);

        var result = new List<LocalOutboxItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = new DbRow(reader);
            result.Add(new LocalOutboxItem(
                Guid.Parse(row.Str("client_change_id")),
                row.Str("entity_type"),
                Guid.Parse(row.Str("entity_sync_id")),
                row.Str("operation"),
                row.Str("payload_json"),
                row.LongOrNull("base_sequence"),
                row.Utc("created_at_utc"),
                row.Str("status"),
                row.Int("attempts"),
                row.StrOrNull("last_error"),
                row.UtcOrNull("next_attempt_at_utc")));
        }

        return result;
    }

    public async Task MarkOutboxAttemptAsync(
        Guid clientChangeId,
        string status,
        string? error,
        DateTime? nextAttemptAtUtc,
        DateTime? acknowledgedAtUtc,
        CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = CreateCommand(
                connection,
                null,
                """
                UPDATE outbox SET
                    status = $status,
                    attempts = attempts + 1,
                    last_error = $error,
                    next_attempt_at_utc = $nextAttempt,
                    acknowledged_at_utc = $acknowledgedAt
                WHERE client_change_id = $id
                """);
            command.Parameters.AddWithValue("$status", status);
            command.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value);
            command.Parameters.AddWithValue(
                "$nextAttempt",
                nextAttemptAtUtc is { } next ? FormatUtc(next) : DBNull.Value);
            command.Parameters.AddWithValue(
                "$acknowledgedAt",
                acknowledgedAtUtc is { } acknowledged ? FormatUtc(acknowledged) : DBNull.Value);
            command.Parameters.AddWithValue("$id", clientChangeId.ToString("D"));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<int> PurgeAcknowledgedOutboxAsync(DateTime olderThanUtc, CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = CreateCommand(
                connection,
                null,
                """
                DELETE FROM outbox
                WHERE status IN ($applied, $duplicate)
                  AND acknowledged_at_utc IS NOT NULL
                  AND acknowledged_at_utc < $cutoff
                """);
            command.Parameters.AddWithValue("$applied", LocalOutboxStatus.Applied);
            command.Parameters.AddWithValue("$duplicate", LocalOutboxStatus.Duplicate);
            command.Parameters.AddWithValue("$cutoff", FormatUtc(olderThanUtc));
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    // ── Carga y mapeo ───────────────────────────────────────────────────────────────────────────

    private async Task<CatalogContext> LoadCatalogContextAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var products = new List<ProductRecord>();
        await using (var command = CreateCommand(connection, null, "SELECT * FROM products ORDER BY id"))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                products.Add(ReadProductRecord(reader));
            }
        }

        var categories = await LoadAllCategoriesAsync(connection, null, cancellationToken).ConfigureAwait(false);
        var links = new Dictionary<int, List<int>>();
        await using (var command = CreateCommand(connection, null, "SELECT product_id, category_id FROM product_categories"))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var row = new DbRow(reader);
                var productId = row.Int("product_id");
                if (!links.TryGetValue(productId, out var list))
                {
                    list = new List<int>();
                    links[productId] = list;
                }

                list.Add(row.Int("category_id"));
            }
        }

        var categoriesById = categories.ToDictionary(category => category.Id);
        var categoriesByProduct = new Dictionary<int, List<CategoryRecord>>();
        foreach (var (productId, categoryIds) in links)
        {
            categoriesByProduct[productId] = categoryIds
                .Where(categoriesById.ContainsKey)
                .Select(id => categoriesById[id])
                .ToList();
        }

        var rate = await GetCurrentRateAsync(cancellationToken).ConfigureAwait(false) ?? 0m;
        var cashRuleText = await GetSettingAsync(SettingKeys.Pricing.DefaultCashBsRoundingRule, cancellationToken).ConfigureAwait(false);
        var neverRoundDownText = await GetSettingAsync(SettingKeys.Pricing.DefaultEnforceMinimumMarginFloor, cancellationToken).ConfigureAwait(false);
        var globalCashRule = Enum.TryParse<RoundingRuleType>(cashRuleText, ignoreCase: true, out var parsedRule)
            && Enum.IsDefined(parsedRule)
                ? parsedRule
                : RoundingRuleType.ExactMath;
        var neverRoundDown = !bool.TryParse(neverRoundDownText, out var parsedNever) || parsedNever;

        return new CatalogContext
        {
            Rate = rate,
            GlobalCashRule = globalCashRule,
            NeverRoundDown = neverRoundDown,
            BySyncId = products.ToDictionary(product => product.SyncId),
            ById = products.ToDictionary(product => product.Id),
            ChildrenByParentSyncId = products
                .Where(product => product.ParentSyncId is not null)
                .GroupBy(product => product.ParentSyncId!.Value)
                .ToDictionary(group => group.Key, group => group.ToList()),
            CategoriesByProductId = categoriesByProduct,
            CategoriesById = categoriesById
        };
    }

    private static async Task<List<CategoryRecord>> LoadAllCategoriesAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var categories = new List<CategoryRecord>();
        await using var command = CreateCommand(connection, transaction, "SELECT * FROM categories ORDER BY id");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            categories.Add(ReadCategoryRecord(reader));
        }

        return categories;
    }

    private static IEnumerable<ProductRecord> ApplySort(
        IEnumerable<ProductRecord> query,
        string? sortBy,
        bool isDescending)
    {
        var key = (sortBy ?? "name").Trim().ToLowerInvariant();
        IOrderedEnumerable<ProductRecord> ordered = key switch
        {
            "sku" => query.OrderBy(product => product.Sku, StringComparer.CurrentCultureIgnoreCase),
            "stock" => query.OrderBy(product => product.StockQuantity).ThenBy(product => product.Name, StringComparer.CurrentCultureIgnoreCase),
            "price" => query.OrderBy(product => product.PriceRetailUsd).ThenBy(product => product.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => query.OrderBy(product => product.Name, StringComparer.CurrentCultureIgnoreCase)
        };

        return isDescending ? ordered.Reverse() : ordered;
    }

    private static async Task<HashSet<int>> ResolveCategorySubtreeAsync(
        SqliteConnection connection,
        int categoryLocalId,
        CancellationToken cancellationToken)
    {
        var categories = await LoadAllCategoriesAsync(connection, null, cancellationToken).ConfigureAwait(false);
        var selected = categories.FirstOrDefault(category => category.Id == categoryLocalId);
        var result = new HashSet<int>();
        if (selected is null)
        {
            return result;
        }

        var childrenByParent = categories
            .Where(category => category.ParentSyncId is not null)
            .GroupBy(category => category.ParentSyncId!.Value)
            .ToDictionary(group => group.Key, group => group.ToList());

        var queue = new Queue<CategoryRecord>();
        queue.Enqueue(selected);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!result.Add(current.Id))
            {
                continue;
            }

            if (childrenByParent.TryGetValue(current.SyncId, out var children))
            {
                foreach (var child in children)
                {
                    queue.Enqueue(child);
                }
            }
        }

        return result;
    }

    private static ProductQuickInfoDto BuildQuickInfo(ProductRecord product, CatalogContext context)
    {
        var unit = ParseUnit(product.UnitOfMeasure);
        var retailUsd = product.PriceRetailUsd > 0m ? product.PriceRetailUsd : product.PriceUsd;
        var priceBsS = context.Rate > 0m
            ? PricingCalculator.ToBsSCeiling(retailUsd, context.Rate)
            : product.PriceBsS;
        var effectiveBsS = context.Rate > 0m
            ? EffectivePriceVesHelper.EffectiveBsS(retailUsd, context.Rate, product.RoundingRuleCashBs ?? context.GlobalCashRule, context.NeverRoundDown)
            : priceBsS;
        var wholesaleUsd = product.PriceWholesaleUsd > 0m ? product.PriceWholesaleUsd : retailUsd;
        var effectiveWholesaleBsS = product.HasWholesale && context.Rate > 0m
            ? EffectivePriceVesHelper.EffectiveBsS(wholesaleUsd, context.Rate, product.RoundingRuleCashBs ?? context.GlobalCashRule, context.NeverRoundDown)
            : 0m;
        var children = context.ChildrenByParentSyncId.TryGetValue(product.SyncId, out var list) ? list : new List<ProductRecord>();

        return new ProductQuickInfoDto
        {
            Id = product.Id,
            SKU = product.Sku,
            Name = product.Name,
            PriceUSD = product.PriceUsd,
            PriceRetailUSD = product.PriceRetailUsd,
            PriceWholesaleUSD = product.PriceWholesaleUsd,
            PriceBsS = priceBsS,
            HasWholesale = product.HasWholesale,
            IsFractional = product.IsFractional,
            UnitOfMeasure = unit,
            MinWholesaleQuantity = product.MinWholesaleQuantity,
            StockQuantity = product.StockQuantity,
            IsCashAdvance = product.IsCashAdvance,
            IsActive = product.IsActive,
            ProfitPercentage = product.ProfitMarginRetail,
            ReservedQuantity = product.ReservedQuantity,
            ParentProductId = ResolveParentLocalId(product, context),
            ParentIsStockShared = ResolveParentProduct(product, context)?.IsStockShared == true,
            IsGroupHeader = product.IsGroupHeader,
            IsStockShared = product.IsStockShared,
            HasIndependentPricing = product.HasIndependentPricing,
            ConversionFactor = product.ConversionFactor,
            VariantCount = children.Count,
            ConsolidatedStock = product.StockQuantity + children.Sum(child => child.StockQuantity),
            RoundingRuleCashBs = product.RoundingRuleCashBs ?? context.GlobalCashRule,
            EffectivePriceBsS = effectiveBsS,
            EffectiveWholesalePriceBsS = effectiveWholesaleBsS
        };
    }

    private static ProductDto BuildProduct(ProductRecord product, CatalogContext context)
    {
        var unit = ParseUnit(product.UnitOfMeasure);
        var retailUsd = product.PriceRetailUsd > 0m ? product.PriceRetailUsd : product.PriceUsd;
        var priceBsS = context.Rate > 0m
            ? PricingCalculator.ToBsSCeiling(retailUsd, context.Rate)
            : product.PriceBsS;
        var effectiveBsS = context.Rate > 0m
            ? EffectivePriceVesHelper.EffectiveBsS(retailUsd, context.Rate, product.RoundingRuleCashBs ?? context.GlobalCashRule, context.NeverRoundDown)
            : priceBsS;
        var wholesaleUsd = product.PriceWholesaleUsd > 0m ? product.PriceWholesaleUsd : retailUsd;
        var effectiveWholesaleBsS = product.HasWholesale && context.Rate > 0m
            ? EffectivePriceVesHelper.EffectiveBsS(wholesaleUsd, context.Rate, product.RoundingRuleCashBs ?? context.GlobalCashRule, context.NeverRoundDown)
            : 0m;
        var children = context.ChildrenByParentSyncId.TryGetValue(product.SyncId, out var list) ? list : new List<ProductRecord>();
        var parent = ResolveParentProduct(product, context);

        var categories = context.CategoriesByProductId.TryGetValue(product.Id, out var links)
            ? links.Select(category => new CategoryRefDto(category.Id, category.Name)).ToList()
            : new List<CategoryRefDto>();

        return new ProductDto
        {
            Id = product.Id,
            Name = product.Name,
            SKU = product.Sku,
            Description = product.Description,
            PriceUSD = product.PriceUsd,
            PriceRetailUSD = product.PriceRetailUsd,
            PriceWholesaleUSD = product.PriceWholesaleUsd,
            CostPriceUSD = 0m,
            ProfitMarginRetail = product.ProfitMarginRetail,
            ProfitMarginWholesale = product.ProfitMarginWholesale,
            MinWholesaleQuantity = product.MinWholesaleQuantity,
            HasWholesale = product.HasWholesale,
            IsFractional = product.IsFractional,
            UnitOfMeasure = unit,
            PriceBsS = priceBsS,
            Cost = 0m,
            StockQuantity = product.StockQuantity,
            ProfitPercentage = product.ProfitMarginRetail,
            LowStockThreshold = product.LowStockThreshold,
            IsCashAdvance = product.IsCashAdvance,
            IsActive = product.IsActive,
            IsDeleted = product.IsDeleted,
            ReservedQuantity = product.ReservedQuantity,
            ParentProductId = parent?.Id,
            ParentIsStockShared = parent?.IsStockShared == true,
            IsGroupHeader = product.IsGroupHeader,
            IsStockShared = product.IsStockShared,
            HasIndependentPricing = product.HasIndependentPricing,
            ConversionFactor = product.ConversionFactor,
            GroupKey = product.GroupKey,
            VariantCount = children.Count,
            ConsolidatedStock = product.StockQuantity + children.Sum(child => child.StockQuantity),
            Categories = categories,
            RoundingRuleUsd = product.RoundingRuleUsd,
            RoundingRuleCashBs = product.RoundingRuleCashBs ?? context.GlobalCashRule,
            EffectivePriceBsS = effectiveBsS,
            EffectiveWholesalePriceBsS = effectiveWholesaleBsS
        };
    }

    private static ProductRecord? ResolveParentProduct(ProductRecord product, CatalogContext context)
        => product.ParentSyncId is { } parentSyncId && context.BySyncId.TryGetValue(parentSyncId, out var parent)
            ? parent
            : null;

    private static int? ResolveParentLocalId(ProductRecord product, CatalogContext context)
        => ResolveParentProduct(product, context)?.Id;
}
