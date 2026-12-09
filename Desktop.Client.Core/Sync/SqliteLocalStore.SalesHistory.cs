using System.Globalization;
using Desktop.Client.Services;
using Microsoft.Data.Sqlite;

namespace Desktop.Client.Sync;

/// <summary>
/// Handoff 04-B: lectura del historial local de ventas y caché de métodos de pago. Las ventas
/// locales usan ids negativos en el historial para no confundirse con ids del hub.
/// </summary>
public sealed partial class SqliteLocalStore
{
    private const int MaxLocalSales = 500;

    public async Task<List<PaymentMethodDto>> GetCachedPaymentMethodsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(
            connection,
            null,
            """
            SELECT id, name, is_cash, is_active, requires_reference, currency, display_order
            FROM payment_methods
            ORDER BY display_order, id
            """);
        var methods = new List<PaymentMethodDto>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = new DbRow(reader);
            methods.Add(new PaymentMethodDto
            {
                Id = row.Int("id"),
                Name = row.Str("name"),
                IsCash = row.Bool("is_cash"),
                IsActive = row.Bool("is_active"),
                RequiresReference = row.Bool("requires_reference"),
                Currency = row.StrOrNull("currency") ?? "Bs.S",
                DisplayOrder = row.Int("display_order")
            });
        }

        return methods;
    }

    public async Task SavePaymentMethodsAsync(
        IReadOnlyList<PaymentMethodDto> methods,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(methods);

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction, "DELETE FROM payment_methods", cancellationToken).ConfigureAwait(false);

            foreach (var method in methods)
            {
                await using var command = CreateCommand(
                    connection,
                    transaction,
                    """
                    INSERT INTO payment_methods (id, name, is_cash, is_active, requires_reference, currency, display_order)
                    VALUES ($id, $name, $isCash, $isActive, $requiresReference, $currency, $displayOrder)
                    """);
                command.Parameters.AddWithValue("$id", method.Id);
                command.Parameters.AddWithValue("$name", method.Name);
                command.Parameters.AddWithValue("$isCash", method.IsCash ? 1 : 0);
                command.Parameters.AddWithValue("$isActive", method.IsActive ? 1 : 0);
                command.Parameters.AddWithValue("$requiresReference", method.RequiresReference ? 1 : 0);
                command.Parameters.AddWithValue("$currency", (object?)method.Currency ?? DBNull.Value);
                command.Parameters.AddWithValue("$displayOrder", method.DisplayOrder);
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<List<LocalSaleSummary>> GetLocalSalesAsync(
        DateTime? startDate,
        DateTime? endDate,
        string? search,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var effectiveLimit = Math.Clamp(limit, 0, MaxLocalSales);
        if (effectiveLimit == 0)
        {
            return new List<LocalSaleSummary>();
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(
            connection,
            null,
            """
            SELECT * FROM local_sales
            WHERE ($start IS NULL OR business_day >= $start)
              AND ($end IS NULL OR business_day <= $end)
              AND ($search IS NULL OR customer_name LIKE $search OR sync_id LIKE $search OR CAST(invoice_number AS TEXT) LIKE $search)
            ORDER BY occurred_at_utc DESC
            LIMIT $limit
            """);
        command.Parameters.AddWithValue(
            "$start",
            startDate is { } start ? start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : DBNull.Value);
        command.Parameters.AddWithValue(
            "$end",
            endDate is { } end ? end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : DBNull.Value);
        command.Parameters.AddWithValue(
            "$search",
            string.IsNullOrWhiteSpace(search) ? DBNull.Value : $"%{search.Trim()}%");
        command.Parameters.AddWithValue("$limit", effectiveLimit);

        var sales = new List<LocalSaleSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            sales.Add(ReadSaleSummary(reader));
        }

        return sales;
    }

    public async Task<LocalSaleDetail?> GetLocalSaleByLocalIdAsync(
        int localId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadLocalSaleDetailAsync(connection, null, "id = $value", localId.ToString(CultureInfo.InvariantCulture), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<LocalSaleDetail?> GetLocalSaleBySyncIdAsync(
        Guid saleSyncId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadLocalSaleDetailAsync(connection, null, "sync_id = $value", saleSyncId.ToString("D"), cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<LocalSaleDetail?> ReadLocalSaleDetailAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string whereClause,
        string value,
        CancellationToken cancellationToken)
    {
        LocalSaleSummary? summary;
        await using (var command = CreateCommand(connection, transaction, $"SELECT * FROM local_sales WHERE {whereClause} LIMIT 1"))
        {
            command.Parameters.AddWithValue("$value", value);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            summary = await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadSaleSummary(reader) : null;
        }

        if (summary is null)
        {
            return null;
        }

        var items = new List<OfflineSaleItemRecord>();
        await using (var command = CreateCommand(
            connection,
            transaction,
            "SELECT * FROM local_sale_items WHERE sale_id = $saleId ORDER BY id"))
        {
            command.Parameters.AddWithValue("$saleId", summary.LocalId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var row = new DbRow(reader);
                items.Add(new OfflineSaleItemRecord(
                    row.Int("product_local_id"),
                    Guid.Parse(row.Str("product_sync_id")),
                    row.Str("product_name"),
                    row.Dec("quantity"),
                    row.Dec("unit_price"),
                    row.Dec("subtotal"),
                    row.Dec("unit_price_bs_s"),
                    row.Dec("subtotal_bs_s"),
                    row.StrOrNull("unit_cost_usd") is { } costUsd ? ToDecimal(costUsd) : null,
                    row.StrOrNull("unit_cost_local") is { } costLocal ? ToDecimal(costLocal) : null,
                    row.StrOrNull("rounding_rule_cash_bs"),
                    row.Bool("is_custom_price")));
            }
        }

        var payments = new List<OfflineSalePaymentRecord>();
        await using (var command = CreateCommand(
            connection,
            transaction,
            "SELECT * FROM local_sale_payments WHERE sale_id = $saleId ORDER BY id"))
        {
            command.Parameters.AddWithValue("$saleId", summary.LocalId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var row = new DbRow(reader);
                payments.Add(new OfflineSalePaymentRecord(
                    row.Str("payment_method_name"),
                    row.Dec("amount"),
                    row.Dec("amount_bs_s"),
                    row.Dec("exchange_rate"),
                    row.StrOrNull("reference_number"),
                    row.StrOrNull("currency_code"),
                    row.StrOrNull("original_amount") is { } original ? ToDecimal(original) : null));
            }
        }

        return new LocalSaleDetail(summary, items, payments);
    }

    private static LocalSaleSummary ReadSaleSummary(SqliteDataReader reader)
    {
        var row = new DbRow(reader);
        return new LocalSaleSummary(
            row.Int("id"),
            Guid.Parse(row.Str("sync_id")),
            row.Str("status"),
            row.Utc("occurred_at_utc"),
            DateOnly.ParseExact(row.Str("business_day"), "yyyy-MM-dd", CultureInfo.InvariantCulture),
            row.Str("price_list_type"),
            row.Dec("applied_rate"),
            row.Dec("subtotal"),
            row.Dec("total_usd"),
            row.Dec("total_bs_s"),
            row.Dec("subtotal_bs_s"),
            row.Dec("final_paid_amount_bs_s"),
            row.IntOrNull("invoice_number"),
            row.StrOrNull("conflict_reason"),
            row.IntOrNull("cashier_id"),
            row.StrOrNull("customer_name"),
            row.StrOrNull("customer_cedula"),
            ParseGuidOrNull(row.StrOrNull("customer_sync_id")),
            row.UtcOrNull("confirmed_at_utc"));
    }
}
