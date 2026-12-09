using System.Globalization;
using System.Text.Json;
using Core.DTOs;
using Desktop.Client.Services;
using Microsoft.Data.Sqlite;

namespace Desktop.Client.Sync;

/// <summary>
/// Store local SQLite del handoff 04-A. SQL explícito y sin migraciones: el esquema es idempotente
/// y el archivo vive fuera del repositorio (%LOCALAPPDATA%), de modo que un despliegue nuevo no
/// pisa datos de catálogo. Los decimales se guardan como TEXT invariante para no perder precisión.
/// </summary>
public sealed partial class SqliteLocalStore : ILocalStore
{
    private const string SnapshotCompleteKey = "snapshot_complete";
    private const string SnapshotVersionKey = "snapshot_version";
    private const string SnapshotChecksumKey = "snapshot_checksum";
    private const string PullCursorKey = "last_pulled_sequence";
    private const string LastSyncKey = "last_sync_utc";
    private const string LastErrorKey = "last_sync_error";

    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly object _initLock = new();
    private Task? _initializeTask;

    public SqliteLocalStore(string? databasePath = null)
    {
        DatabasePath = string.IsNullOrWhiteSpace(databasePath) ? DefaultDatabasePath : databasePath;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();
    }

    public string DatabasePath { get; }

    public static string DefaultDatabasePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ProyectoPOS",
        "offline",
        "local.db");

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_initLock)
        {
            _initializeTask ??= InitializeCoreAsync();
            return _initializeTask;
        }
    }

    private async Task InitializeCoreAsync()
    {
        var directory = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(CancellationToken.None).ConfigureAwait(false);

        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;";
        await pragma.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = SchemaSql;
        await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL;";
        await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    // ── Meta / estado ────────────────────────────────────────────────────────────────────────────

    public async Task<LocalSnapshotState> GetSnapshotStateAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var values = await ReadMetaAsync(connection, null, cancellationToken).ConfigureAwait(false);

        values.TryGetValue(SnapshotCompleteKey, out var complete);
        values.TryGetValue(PullCursorKey, out var cursor);
        values.TryGetValue(SnapshotVersionKey, out var version);
        values.TryGetValue(SnapshotChecksumKey, out var checksum);
        values.TryGetValue(LastSyncKey, out var lastSync);
        values.TryGetValue(LastErrorKey, out var error);

        return new LocalSnapshotState(
            HasSnapshot: string.Equals(complete, "1", StringComparison.Ordinal),
            LastPulledSequence: long.TryParse(cursor, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCursor) ? parsedCursor : 0,
            SnapshotVersion: version,
            Checksum: checksum,
            LastSyncedAtUtc: ParseUtc(lastSync),
            LastError: error);
    }

    public async Task SetPullCursorAsync(long sequence, DateTime syncedAtUtc, CancellationToken cancellationToken = default)
    {
        await SetMetaAsync(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [PullCursorKey] = sequence.ToString(CultureInfo.InvariantCulture),
                [LastSyncKey] = FormatUtc(syncedAtUtc)
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task SetSyncErrorAsync(string? error, CancellationToken cancellationToken = default)
    {
        await SetMetaAsync(
            new Dictionary<string, string?>(StringComparer.Ordinal) { [LastErrorKey] = error },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = $key";
        command.Parameters.AddWithValue("$key", key);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result as string;
    }

    private async Task SetMetaAsync(IReadOnlyDictionary<string, string?> values, CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            foreach (var (key, value) in values)
            {
                if (value is null)
                {
                    await using var delete = CreateCommand(connection, transaction, "DELETE FROM meta WHERE key = $key");
                    delete.Parameters.AddWithValue("$key", key);
                    await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                await using var upsert = CreateCommand(
                    connection,
                    transaction,
                    "INSERT INTO meta (key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value");
                upsert.Parameters.AddWithValue("$key", key);
                upsert.Parameters.AddWithValue("$value", value);
                await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static async Task<Dictionary<string, string>> ReadMetaAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var command = CreateCommand(connection, transaction, "SELECT key, value FROM meta");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            values[reader.GetString(0)] = reader.GetString(1);
        }

        return values;
    }

    // ── Snapshot ─────────────────────────────────────────────────────────────────────────────────

    public async Task ApplySnapshotAsync(LocalSnapshotData snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            await ExecuteAsync(connection, transaction, "DELETE FROM product_categories", cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction, "DELETE FROM products", cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction, "DELETE FROM price_versions", cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction, "DELETE FROM categories", cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction, "DELETE FROM settings", cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction, "DELETE FROM exchange_rates", cancellationToken).ConfigureAwait(false);

            var categoryIds = new Dictionary<Guid, int>();
            foreach (var category in snapshot.Categories)
            {
                var localId = await InsertCategoryAsync(connection, transaction, category, cancellationToken).ConfigureAwait(false);
                categoryIds[category.SyncId] = localId;
            }

            var productIds = new Dictionary<Guid, int>();
            foreach (var product in snapshot.Products)
            {
                var localId = await InsertSnapshotProductAsync(connection, transaction, product, cancellationToken).ConfigureAwait(false);
                productIds[product.SyncId] = localId;
            }

            foreach (var product in snapshot.Products)
            {
                if (product.CategorySyncIds.Count == 0 || !productIds.TryGetValue(product.SyncId, out var localProductId))
                {
                    continue;
                }

                foreach (var categorySyncId in product.CategorySyncIds.Distinct())
                {
                    if (!categoryIds.TryGetValue(categorySyncId, out var localCategoryId))
                    {
                        continue;
                    }

                    await using var link = CreateCommand(
                        connection,
                        transaction,
                        "INSERT OR IGNORE INTO product_categories (product_id, category_id) VALUES ($productId, $categoryId)");
                    link.Parameters.AddWithValue("$productId", localProductId);
                    link.Parameters.AddWithValue("$categoryId", localCategoryId);
                    await link.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            foreach (var (key, value) in snapshot.Settings)
            {
                await using var setting = CreateCommand(
                    connection,
                    transaction,
                    "INSERT INTO settings (key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value");
                setting.Parameters.AddWithValue("$key", key);
                setting.Parameters.AddWithValue("$value", value);
                await setting.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            if (snapshot.ExchangeRate is { } rate)
            {
                await InsertExchangeRateAsync(connection, transaction, rate, cancellationToken).ConfigureAwait(false);
            }

            var now = DateTime.UtcNow;
            var meta = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [SnapshotCompleteKey] = "1",
                [SnapshotVersionKey] = snapshot.SnapshotVersion,
                [SnapshotChecksumKey] = snapshot.Checksum,
                [PullCursorKey] = snapshot.ServerSequence.ToString(CultureInfo.InvariantCulture),
                [LastSyncKey] = FormatUtc(now)
            };

            foreach (var (key, value) in meta)
            {
                await using var command = CreateCommand(
                    connection,
                    transaction,
                    "INSERT INTO meta (key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value");
                command.Parameters.AddWithValue("$key", key);
                command.Parameters.AddWithValue("$value", value);
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var clearError = CreateCommand(connection, transaction, "DELETE FROM meta WHERE key = $key"))
            {
                clearError.Parameters.AddWithValue("$key", LastErrorKey);
                await clearError.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static async Task<int> InsertSnapshotProductAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SyncSnapshotProductDto product,
        CancellationToken cancellationToken)
    {
        var active = product.ActivePriceVersion;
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
                $syncId, $sku, $name, $description, $isActive, 0, $isFractional, $hasWholesale,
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

        AddProductParameters(command, product, active);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        var localId = Convert.ToInt32(result, CultureInfo.InvariantCulture);

        if (active is not null)
        {
            await InsertPriceVersionAsync(connection, transaction, product.SyncId, active, isActive: true, cancellationToken).ConfigureAwait(false);
        }

        return localId;
    }

    private static void AddProductParameters(
        SqliteCommand command,
        SyncSnapshotProductDto product,
        SyncSnapshotPriceVersionDto? active)
    {
        command.Parameters.AddWithValue("$syncId", product.SyncId.ToString("D"));
        command.Parameters.AddWithValue("$sku", product.SKU);
        command.Parameters.AddWithValue("$name", product.Name);
        command.Parameters.AddWithValue("$description", product.Description);
        command.Parameters.AddWithValue("$isActive", product.IsActive ? 1 : 0);
        command.Parameters.AddWithValue("$isFractional", product.IsFractional ? 1 : 0);
        command.Parameters.AddWithValue("$hasWholesale", product.HasWholesale ? 1 : 0);
        command.Parameters.AddWithValue("$isCashAdvance", product.IsCashAdvance ? 1 : 0);
        command.Parameters.AddWithValue("$isGroupHeader", product.IsGroupHeader ? 1 : 0);
        command.Parameters.AddWithValue("$isStockShared", product.IsStockShared ? 1 : 0);
        command.Parameters.AddWithValue("$hasIndependentPricing", product.HasIndependentPricing ? 1 : 0);
        command.Parameters.AddWithValue("$unitOfMeasure", product.UnitOfMeasure);
        command.Parameters.AddWithValue("$minWholesaleQuantity", ToText(product.MinWholesaleQuantity));
        command.Parameters.AddWithValue("$conversionFactor", ToText(product.ConversionFactor));
        command.Parameters.AddWithValue("$groupKey", (object?)product.GroupKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$parentSyncId", product.ParentProductSyncId is { } parent ? parent.ToString("D") : DBNull.Value);
        command.Parameters.AddWithValue("$stockQuantity", ToText(product.StockQuantity));
        command.Parameters.AddWithValue("$reservedQuantity", ToText(product.ReservedQuantity));
        command.Parameters.AddWithValue("$lowStockThreshold", ToText(product.LowStockThreshold));
        command.Parameters.AddWithValue("$priceUsd", ToText(product.PriceUsd));
        command.Parameters.AddWithValue("$priceRetailUsd", ToText(product.PriceRetailUsd));
        command.Parameters.AddWithValue("$priceWholesaleUsd", ToText(product.PriceWholesaleUsd));
        command.Parameters.AddWithValue("$priceBsS", ToText(product.PriceBsS));
        command.Parameters.AddWithValue("$marginRetail", ToText(active?.ProfitMarginRetail ?? 0m));
        command.Parameters.AddWithValue("$marginWholesale", ToText(active?.ProfitMarginWholesale ?? 0m));
        command.Parameters.AddWithValue("$roundingUsd", product.RoundingRuleUsd is { } ruleUsd ? (int)ruleUsd : DBNull.Value);
        command.Parameters.AddWithValue("$roundingCash", product.RoundingRuleCashBs is { } ruleCash ? (int)ruleCash : DBNull.Value);
        command.Parameters.AddWithValue("$activeVersionSyncId", active is null ? DBNull.Value : active.SyncId.ToString("D"));
        command.Parameters.AddWithValue("$activeVersionNumber", active?.VersionNumber ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$activeEffectiveAt", active is null ? DBNull.Value : FormatUtc(active.EffectiveAtUtc));
        command.Parameters.AddWithValue("$activeCreatedAt", active is null ? DBNull.Value : FormatUtc(active.CreatedAtUtc));
        command.Parameters.AddWithValue("$createdAt", FormatUtc(product.CreatedAtUtc));
        command.Parameters.AddWithValue("$updatedAt", product.UpdatedAtUtc is { } updated ? FormatUtc(updated) : DBNull.Value);
    }

    private static async Task InsertPriceVersionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid productSyncId,
        SyncSnapshotPriceVersionDto version,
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
                $source, $sourceRef, $batch, $effectiveAt, $createdAt, $createdBy, $isActive)
            ON CONFLICT(sync_id) DO NOTHING
            """);

        command.Parameters.AddWithValue("$syncId", version.SyncId.ToString("D"));
        command.Parameters.AddWithValue("$productSyncId", productSyncId.ToString("D"));
        command.Parameters.AddWithValue("$versionNumber", version.VersionNumber);
        command.Parameters.AddWithValue("$priceUsd", ToText(version.PriceUsd));
        command.Parameters.AddWithValue("$priceRetailUsd", ToText(version.PriceRetailUsd));
        command.Parameters.AddWithValue("$priceWholesaleUsd", ToText(version.PriceWholesaleUsd));
        command.Parameters.AddWithValue("$marginRetail", ToText(version.ProfitMarginRetail));
        command.Parameters.AddWithValue("$marginWholesale", ToText(version.ProfitMarginWholesale));
        command.Parameters.AddWithValue("$roundingUsd", version.RoundingRuleUsd is { } ruleUsd ? (int)ruleUsd : DBNull.Value);
        command.Parameters.AddWithValue("$roundingCash", version.RoundingRuleCashBs is { } ruleCash ? (int)ruleCash : DBNull.Value);
        command.Parameters.AddWithValue("$source", version.Source);
        command.Parameters.AddWithValue("$sourceRef", version.SourceRefSyncId is { } sourceRef ? sourceRef.ToString("D") : DBNull.Value);
        command.Parameters.AddWithValue("$batch", version.BatchSyncId is { } batch ? batch.ToString("D") : DBNull.Value);
        command.Parameters.AddWithValue("$effectiveAt", FormatUtc(version.EffectiveAtUtc));
        command.Parameters.AddWithValue("$createdAt", FormatUtc(version.CreatedAtUtc));
        command.Parameters.AddWithValue("$createdBy", version.CreatedBy is { } createdBy ? createdBy : DBNull.Value);
        command.Parameters.AddWithValue("$isActive", isActive ? 1 : 0);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> InsertCategoryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SyncSnapshotCategoryDto category,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(
            connection,
            transaction,
            """
            INSERT INTO categories (sync_id, name, normalized_name, parent_sync_id)
            VALUES ($syncId, $name, $normalizedName, $parentSyncId);
            SELECT last_insert_rowid();
            """);
        command.Parameters.AddWithValue("$syncId", category.SyncId.ToString("D"));
        command.Parameters.AddWithValue("$name", category.Name);
        command.Parameters.AddWithValue("$normalizedName", category.NormalizedName);
        command.Parameters.AddWithValue("$parentSyncId", category.ParentCategorySyncId is { } parent ? parent.ToString("D") : DBNull.Value);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    private static async Task InsertExchangeRateAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        SyncSnapshotExchangeRateDto rate,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(
            connection,
            transaction,
            """
            INSERT INTO exchange_rates (sync_id, rate, date, effective_at_utc, created_at_utc, source)
            VALUES ($syncId, $rate, $date, $effectiveAt, $createdAt, $source)
            ON CONFLICT(sync_id) DO NOTHING
            """);
        command.Parameters.AddWithValue("$syncId", rate.SyncId.ToString("D"));
        command.Parameters.AddWithValue("$rate", ToText(rate.Rate));
        command.Parameters.AddWithValue("$date", rate.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$effectiveAt", FormatUtc(rate.EffectiveAtUtc));
        command.Parameters.AddWithValue("$createdAt", FormatUtc(rate.CreatedAtUtc));
        command.Parameters.AddWithValue("$source", rate.Source);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────────────────────

    private static SqliteCommand CreateCommand(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    private static async Task ExecuteAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, transaction, sql);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static string ToText(decimal value) => value.ToString(CultureInfo.InvariantCulture);

    internal static decimal ToDecimal(string? value)
        => decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0m;

    internal static string FormatUtc(DateTime value)
        => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    internal static DateTime? ParseUtc(string? value)
        => DateTime.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var parsed)
            ? parsed.ToUniversalTime()
            : null;

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS meta (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS products (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            sync_id TEXT NOT NULL UNIQUE,
            sku TEXT NOT NULL,
            name TEXT NOT NULL,
            description TEXT NOT NULL DEFAULT '',
            is_active INTEGER NOT NULL DEFAULT 1,
            is_deleted INTEGER NOT NULL DEFAULT 0,
            is_fractional INTEGER NOT NULL DEFAULT 0,
            has_wholesale INTEGER NOT NULL DEFAULT 0,
            is_cash_advance INTEGER NOT NULL DEFAULT 0,
            is_group_header INTEGER NOT NULL DEFAULT 0,
            is_stock_shared INTEGER NOT NULL DEFAULT 0,
            has_independent_pricing INTEGER NOT NULL DEFAULT 0,
            unit_of_measure TEXT NOT NULL DEFAULT 'Und',
            min_wholesale_quantity TEXT NOT NULL DEFAULT '6',
            conversion_factor TEXT NOT NULL DEFAULT '1',
            group_key TEXT NULL,
            parent_sync_id TEXT NULL,
            stock_quantity TEXT NOT NULL DEFAULT '0',
            reserved_quantity TEXT NOT NULL DEFAULT '0',
            low_stock_threshold TEXT NOT NULL DEFAULT '0',
            price_usd TEXT NOT NULL DEFAULT '0',
            price_retail_usd TEXT NOT NULL DEFAULT '0',
            price_wholesale_usd TEXT NOT NULL DEFAULT '0',
            price_bs_s TEXT NOT NULL DEFAULT '0',
            profit_margin_retail TEXT NOT NULL DEFAULT '0',
            profit_margin_wholesale TEXT NOT NULL DEFAULT '0',
            rounding_rule_usd INTEGER NULL,
            rounding_rule_cash_bs INTEGER NULL,
            active_price_version_sync_id TEXT NULL,
            active_price_version_number INTEGER NULL,
            active_effective_at_utc TEXT NULL,
            active_created_at_utc TEXT NULL,
            created_at_utc TEXT NOT NULL DEFAULT '',
            updated_at_utc TEXT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_products_sku ON products (sku);
        CREATE INDEX IF NOT EXISTS ix_products_parent ON products (parent_sync_id);

        CREATE TABLE IF NOT EXISTS categories (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            sync_id TEXT NOT NULL UNIQUE,
            name TEXT NOT NULL,
            normalized_name TEXT NOT NULL,
            parent_sync_id TEXT NULL
        );

        CREATE TABLE IF NOT EXISTS product_categories (
            product_id INTEGER NOT NULL,
            category_id INTEGER NOT NULL,
            PRIMARY KEY (product_id, category_id)
        );

        CREATE TABLE IF NOT EXISTS price_versions (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            sync_id TEXT NOT NULL UNIQUE,
            product_sync_id TEXT NOT NULL,
            version_number INTEGER NOT NULL DEFAULT 0,
            price_usd TEXT NOT NULL DEFAULT '0',
            price_retail_usd TEXT NOT NULL DEFAULT '0',
            price_wholesale_usd TEXT NOT NULL DEFAULT '0',
            profit_margin_retail TEXT NOT NULL DEFAULT '0',
            profit_margin_wholesale TEXT NOT NULL DEFAULT '0',
            rounding_rule_usd INTEGER NULL,
            rounding_rule_cash_bs INTEGER NULL,
            source TEXT NOT NULL DEFAULT 'Manual',
            source_ref_sync_id TEXT NULL,
            batch_sync_id TEXT NULL,
            effective_at_utc TEXT NOT NULL DEFAULT '',
            created_at_utc TEXT NOT NULL DEFAULT '',
            created_by INTEGER NULL,
            is_active INTEGER NOT NULL DEFAULT 0
        );

        CREATE INDEX IF NOT EXISTS ix_price_versions_product ON price_versions (product_sync_id);

        CREATE TABLE IF NOT EXISTS settings (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS exchange_rates (
            sync_id TEXT PRIMARY KEY,
            rate TEXT NOT NULL,
            date TEXT NOT NULL,
            effective_at_utc TEXT NOT NULL,
            created_at_utc TEXT NOT NULL,
            source TEXT NOT NULL DEFAULT ''
        );

        CREATE TABLE IF NOT EXISTS aliases (
            device_id TEXT NOT NULL,
            entity_type TEXT NOT NULL,
            local_id INTEGER NOT NULL,
            global_sync_id TEXT NOT NULL,
            PRIMARY KEY (device_id, entity_type, local_id)
        );

        CREATE TABLE IF NOT EXISTS outbox (
            client_change_id TEXT PRIMARY KEY,
            entity_type TEXT NOT NULL,
            entity_sync_id TEXT NOT NULL,
            operation TEXT NOT NULL,
            payload_json TEXT NOT NULL,
            base_sequence INTEGER NULL,
            created_at_utc TEXT NOT NULL,
            status TEXT NOT NULL DEFAULT 'pending',
            attempts INTEGER NOT NULL DEFAULT 0,
            last_error TEXT NULL,
            next_attempt_at_utc TEXT NULL,
            acknowledged_at_utc TEXT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_outbox_status ON outbox (status, next_attempt_at_utc);

        -- 04-B: ventas confirmadas offline. La identidad de sync es sync_id; el id local solo
        -- ordena el historial y enlaza ítems/pagos. Los decimales se guardan como TEXT invariante.
        CREATE TABLE IF NOT EXISTS local_sales (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            sync_id TEXT NOT NULL UNIQUE,
            status TEXT NOT NULL DEFAULT 'pending',
            occurred_at_utc TEXT NOT NULL,
            business_day TEXT NOT NULL,
            price_list_type TEXT NOT NULL DEFAULT 'Retail',
            sale_type TEXT NOT NULL DEFAULT 'Merchandise',
            applied_rate TEXT NOT NULL DEFAULT '0',
            subtotal TEXT NOT NULL DEFAULT '0',
            total_usd TEXT NOT NULL DEFAULT '0',
            total_bs_s TEXT NOT NULL DEFAULT '0',
            subtotal_bs_s TEXT NOT NULL DEFAULT '0',
            rounding_adjustment TEXT NOT NULL DEFAULT '0',
            final_paid_amount_bs_s TEXT NOT NULL DEFAULT '0',
            primary_currency_code TEXT NOT NULL DEFAULT 'USD',
            secondary_currency_code TEXT NULL,
            monetary_mode TEXT NOT NULL DEFAULT 'Dual',
            applied_rate_source TEXT NULL,
            cashier_id INTEGER NULL,
            customer_sync_id TEXT NULL,
            customer_name TEXT NULL,
            customer_cedula TEXT NULL,
            hub_sale_id INTEGER NULL,
            invoice_number INTEGER NULL,
            conflict_reason TEXT NULL,
            created_at_utc TEXT NOT NULL,
            confirmed_at_utc TEXT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_local_sales_business_day ON local_sales (business_day, occurred_at_utc);

        CREATE TABLE IF NOT EXISTS local_sale_items (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            sale_id INTEGER NOT NULL,
            product_local_id INTEGER NOT NULL,
            product_sync_id TEXT NOT NULL,
            product_name TEXT NOT NULL,
            quantity TEXT NOT NULL,
            unit_price TEXT NOT NULL,
            subtotal TEXT NOT NULL,
            unit_price_bs_s TEXT NOT NULL,
            subtotal_bs_s TEXT NOT NULL,
            unit_cost_usd TEXT NULL,
            unit_cost_local TEXT NULL,
            rounding_rule_cash_bs TEXT NULL,
            is_custom_price INTEGER NOT NULL DEFAULT 0
        );

        CREATE INDEX IF NOT EXISTS ix_local_sale_items_sale ON local_sale_items (sale_id);

        CREATE TABLE IF NOT EXISTS local_sale_payments (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            sale_id INTEGER NOT NULL,
            payment_method_name TEXT NOT NULL,
            amount TEXT NOT NULL,
            amount_bs_s TEXT NOT NULL,
            exchange_rate TEXT NOT NULL,
            reference_number TEXT NULL,
            currency_code TEXT NULL,
            original_amount TEXT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_local_sale_payments_sale ON local_sale_payments (sale_id);

        CREATE TABLE IF NOT EXISTS local_stock_movements (
            sync_id TEXT PRIMARY KEY,
            sale_sync_id TEXT NOT NULL,
            product_sync_id TEXT NOT NULL,
            quantity_change TEXT NOT NULL,
            reason TEXT NOT NULL,
            movement_date_utc TEXT NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_local_stock_movements_sale ON local_stock_movements (sale_sync_id);

        -- 04-B: caché de los métodos de pago activos para cobrar sin hub.
        CREATE TABLE IF NOT EXISTS payment_methods (
            id INTEGER PRIMARY KEY,
            name TEXT NOT NULL,
            is_cash INTEGER NOT NULL DEFAULT 0,
            is_active INTEGER NOT NULL DEFAULT 1,
            requires_reference INTEGER NOT NULL DEFAULT 0,
            currency TEXT NULL,
            display_order INTEGER NOT NULL DEFAULT 0
        );

        -- 04-C: proveedores cacheados para capturar facturas sin hub.
        CREATE TABLE IF NOT EXISTS suppliers (
            id INTEGER PRIMARY KEY,
            rif_or_nit TEXT NULL,
            commercial_name TEXT NOT NULL,
            invoice_currency TEXT NULL,
            updated_at_utc TEXT NOT NULL
        );

        -- 04-C: facturas de proveedor capturadas/capturadas-en-espejo. Los ids locales usan un
        -- piso alto para no confundirse con los ids del hub; hub_invoice_id queda null hasta el
        -- stage remoto y stage_idempotency_key hace el reintento idempotente.
        CREATE TABLE IF NOT EXISTS local_supplier_invoices (
            id INTEGER PRIMARY KEY,
            sync_id TEXT NOT NULL UNIQUE,
            status TEXT NOT NULL,
            supplier_id INTEGER NULL,
            supplier_rif TEXT NULL,
            supplier_name TEXT NULL,
            invoice_number TEXT NULL,
            currency TEXT NOT NULL,
            applied_rate TEXT NOT NULL,
            stage_idempotency_key TEXT NOT NULL,
            hub_invoice_id INTEGER NULL,
            confirm_currency TEXT NULL,
            confirm_rate TEXT NULL,
            confirm_rounding_rule INTEGER NULL,
            error TEXT NULL,
            created_at_utc TEXT NOT NULL,
            updated_at_utc TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS local_supplier_invoice_lines (
            id INTEGER PRIMARY KEY,
            invoice_id INTEGER NOT NULL,
            sync_id TEXT NOT NULL UNIQUE,
            hub_line_id INTEGER NULL,
            supplier_code TEXT NULL,
            barcode TEXT NULL,
            name TEXT NULL,
            quantity TEXT NOT NULL,
            unit_cost_document TEXT NOT NULL,
            unit_cost_usd TEXT NOT NULL,
            conversion_factor TEXT NOT NULL DEFAULT '1',
            resolved_product_local_id INTEGER NULL,
            match_method TEXT NOT NULL DEFAULT '',
            margin_retail_override TEXT NULL,
            margin_wholesale_override TEXT NULL,
            is_approved INTEGER NOT NULL DEFAULT 0,
            rounding_rule INTEGER NULL,
            confirm_name TEXT NULL,
            confirm_quantity TEXT NULL,
            confirm_unit_cost_document TEXT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_local_supplier_invoice_lines_invoice
            ON local_supplier_invoice_lines (invoice_id);

        -- 04-C: avisos de merge por SKU para mostrarlos una vez en la UI.
        CREATE TABLE IF NOT EXISTS merge_notices (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            local_sync_id TEXT NOT NULL,
            global_sync_id TEXT NOT NULL,
            sku TEXT NULL,
            created_at_utc TEXT NOT NULL,
            acknowledged INTEGER NOT NULL DEFAULT 0
        );

        CREATE INDEX IF NOT EXISTS ix_merge_notices_pending ON merge_notices (acknowledged);
        """;
}
