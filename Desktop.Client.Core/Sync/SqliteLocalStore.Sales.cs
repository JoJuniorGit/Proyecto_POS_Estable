using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Desktop.Client.Sync;

/// <summary>
/// Handoff 04-B: persistencia del outbox real de ventas. La venta, sus líneas, los movimientos de
/// stock y el cambio de outbox entran en una única transacción SQLite; el descuento local de stock
/// es solo para la UI (el hub reconcilia por movimientos).
/// </summary>
public sealed partial class SqliteLocalStore
{
    private const string LastBusinessDayKey = "last_business_day";

    public async Task<DateOnly?> GetLastKnownBusinessDayAsync(CancellationToken cancellationToken = default)
    {
        var value = await GetMetaValueAsync(LastBusinessDayKey, cancellationToken).ConfigureAwait(false);
        return DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? day
            : null;
    }

    public async Task SetLastKnownBusinessDayAsync(DateOnly businessDay, CancellationToken cancellationToken = default)
    {
        // El día de negocio abierto solo avanza: corregir una venta vieja no debe retrocederlo.
        var current = await GetLastKnownBusinessDayAsync(cancellationToken).ConfigureAwait(false);
        if (current is { } existing && existing >= businessDay)
        {
            return;
        }

        await SetMetaAsync(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [LastBusinessDayKey] = businessDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> SaveOfflineSaleAsync(OfflineSaleRecord sale, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sale);
        if (sale.SyncId == Guid.Empty)
        {
            throw new ArgumentException("La venta offline requiere SyncId.", nameof(sale));
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            var saleId = await InsertSaleAsync(connection, transaction, sale, cancellationToken).ConfigureAwait(false);
            foreach (var item in sale.Items)
            {
                await InsertSaleItemAsync(connection, transaction, saleId, item, cancellationToken).ConfigureAwait(false);
                await DecrementLocalStockAsync(connection, transaction, item, cancellationToken).ConfigureAwait(false);
            }

            foreach (var payment in sale.Payments)
            {
                await InsertSalePaymentAsync(connection, transaction, saleId, payment, cancellationToken).ConfigureAwait(false);
            }

            foreach (var movement in sale.Movements)
            {
                await InsertStockMovementAsync(connection, transaction, sale.SyncId, movement, cancellationToken).ConfigureAwait(false);
            }

            await InsertOutboxAsync(connection, transaction, sale.Outbox, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return saleId;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task MarkLocalSaleSyncResultAsync(
        Guid saleSyncId,
        string status,
        int? hubSaleId,
        int? invoiceNumber,
        DateOnly? businessDay,
        string? conflictReason,
        DateTime? confirmedAtUtc,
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
                UPDATE local_sales SET
                    status = $status,
                    hub_sale_id = COALESCE($hubSaleId, hub_sale_id),
                    invoice_number = COALESCE($invoiceNumber, invoice_number),
                    business_day = COALESCE($businessDay, business_day),
                    conflict_reason = $conflictReason,
                    confirmed_at_utc = $confirmedAt
                WHERE sync_id = $syncId
                """);
            command.Parameters.AddWithValue("$status", status);
            command.Parameters.AddWithValue("$hubSaleId", (object?)hubSaleId ?? DBNull.Value);
            command.Parameters.AddWithValue("$invoiceNumber", (object?)invoiceNumber ?? DBNull.Value);
            command.Parameters.AddWithValue(
                "$businessDay",
                businessDay is { } day ? day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : DBNull.Value);
            command.Parameters.AddWithValue("$conflictReason", (object?)conflictReason ?? DBNull.Value);
            command.Parameters.AddWithValue(
                "$confirmedAt",
                confirmedAtUtc is { } confirmed ? FormatUtc(confirmed) : DBNull.Value);
            command.Parameters.AddWithValue("$syncId", saleSyncId.ToString("D"));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task ApplySaleBusinessDayCorrectionAsync(
        Guid saleSyncId,
        DateOnly businessDay,
        CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = CreateCommand(
                connection,
                null,
                "UPDATE local_sales SET business_day = $businessDay WHERE sync_id = $syncId");
            command.Parameters.AddWithValue("$businessDay", businessDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$syncId", saleSyncId.ToString("D"));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<bool> RetryLocalSaleAsync(
        Guid saleSyncId,
        DateTime nowUtc,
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
                    status = $pending,
                    next_attempt_at_utc = $now,
                    acknowledged_at_utc = NULL
                WHERE entity_type = $entityType
                  AND entity_sync_id = $syncId
                  AND status IN ($conflict, $rejected)
                """);
            command.Parameters.AddWithValue("$pending", LocalOutboxStatus.Pending);
            command.Parameters.AddWithValue("$now", FormatUtc(nowUtc));
            command.Parameters.AddWithValue("$entityType", Core.Common.SyncEntityTypes.Sale);
            command.Parameters.AddWithValue("$syncId", saleSyncId.ToString("D"));
            command.Parameters.AddWithValue("$conflict", LocalOutboxStatus.Conflict);
            command.Parameters.AddWithValue("$rejected", LocalOutboxStatus.Rejected);
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<int> GetQuarantinedSaleCountAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(connection, null, "SELECT COUNT(*) FROM local_sales WHERE status = $status");
        command.Parameters.AddWithValue("$status", LocalSaleStatus.Quarantined);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    // ── Insert helpers ──────────────────────────────────────────────────────────────────────────

    private static async Task<int> InsertSaleAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        OfflineSaleRecord sale,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(
            connection,
            transaction,
            """
            INSERT INTO local_sales (
                sync_id, status, occurred_at_utc, business_day, price_list_type, sale_type, applied_rate,
                subtotal, total_usd, total_bs_s, subtotal_bs_s, rounding_adjustment, final_paid_amount_bs_s,
                primary_currency_code, secondary_currency_code, monetary_mode, applied_rate_source,
                cashier_id, customer_sync_id, customer_name, customer_cedula, created_at_utc)
            VALUES (
                $syncId, $status, $occurredAt, $businessDay, $priceList, $saleType, $rate,
                $subtotal, $totalUsd, $totalBsS, $subtotalBsS, $rounding, $finalPaid,
                $primaryCurrency, $secondaryCurrency, $monetaryMode, $rateSource,
                $cashierId, $customerSyncId, $customerName, $customerCedula, $createdAt);
            SELECT last_insert_rowid();
            """);
        command.Parameters.AddWithValue("$syncId", sale.SyncId.ToString("D"));
        command.Parameters.AddWithValue("$status", LocalSaleStatus.Pending);
        command.Parameters.AddWithValue("$occurredAt", FormatUtc(sale.OccurredAtUtc));
        command.Parameters.AddWithValue("$businessDay", sale.BusinessDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$priceList", sale.PriceListType);
        command.Parameters.AddWithValue("$saleType", sale.SaleType);
        command.Parameters.AddWithValue("$rate", ToText(sale.AppliedRate));
        command.Parameters.AddWithValue("$subtotal", ToText(sale.Subtotal));
        command.Parameters.AddWithValue("$totalUsd", ToText(sale.TotalUsd));
        command.Parameters.AddWithValue("$totalBsS", ToText(sale.TotalBsS));
        command.Parameters.AddWithValue("$subtotalBsS", ToText(sale.SubtotalBsS));
        command.Parameters.AddWithValue("$rounding", ToText(sale.RoundingAdjustment));
        command.Parameters.AddWithValue("$finalPaid", ToText(sale.FinalPaidAmountBsS));
        command.Parameters.AddWithValue("$primaryCurrency", sale.PrimaryCurrencyCode);
        command.Parameters.AddWithValue("$secondaryCurrency", (object?)sale.SecondaryCurrencyCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$monetaryMode", sale.MonetaryMode);
        command.Parameters.AddWithValue("$rateSource", (object?)sale.AppliedRateSource ?? DBNull.Value);
        command.Parameters.AddWithValue("$cashierId", (object?)sale.CashierId ?? DBNull.Value);
        command.Parameters.AddWithValue(
            "$customerSyncId",
            sale.CustomerSyncId is { } customerSyncId ? customerSyncId.ToString("D") : DBNull.Value);
        command.Parameters.AddWithValue("$customerName", (object?)sale.CustomerName ?? DBNull.Value);
        command.Parameters.AddWithValue("$customerCedula", (object?)sale.CustomerCedula ?? DBNull.Value);
        command.Parameters.AddWithValue("$createdAt", FormatUtc(sale.OccurredAtUtc));
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    private static async Task InsertSaleItemAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        int saleId,
        OfflineSaleItemRecord item,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(
            connection,
            transaction,
            """
            INSERT INTO local_sale_items (
                sale_id, product_local_id, product_sync_id, product_name, quantity, unit_price, subtotal,
                unit_price_bs_s, subtotal_bs_s, unit_cost_usd, unit_cost_local, rounding_rule_cash_bs, is_custom_price)
            VALUES (
                $saleId, $productLocalId, $productSyncId, $productName, $quantity, $unitPrice, $subtotal,
                $unitPriceBsS, $subtotalBsS, $unitCostUsd, $unitCostLocal, $roundingRule, $isCustomPrice)
            """);
        command.Parameters.AddWithValue("$saleId", saleId);
        command.Parameters.AddWithValue("$productLocalId", item.ProductLocalId);
        command.Parameters.AddWithValue("$productSyncId", item.ProductSyncId.ToString("D"));
        command.Parameters.AddWithValue("$productName", item.ProductName);
        command.Parameters.AddWithValue("$quantity", ToText(item.Quantity));
        command.Parameters.AddWithValue("$unitPrice", ToText(item.UnitPrice));
        command.Parameters.AddWithValue("$subtotal", ToText(item.Subtotal));
        command.Parameters.AddWithValue("$unitPriceBsS", ToText(item.UnitPriceBsS));
        command.Parameters.AddWithValue("$subtotalBsS", ToText(item.SubtotalBsS));
        command.Parameters.AddWithValue(
            "$unitCostUsd",
            item.UnitCostUsd is { } costUsd ? ToText(costUsd) : DBNull.Value);
        command.Parameters.AddWithValue(
            "$unitCostLocal",
            item.UnitCostLocal is { } costLocal ? ToText(costLocal) : DBNull.Value);
        command.Parameters.AddWithValue("$roundingRule", (object?)item.RoundingRuleCashBs ?? DBNull.Value);
        command.Parameters.AddWithValue("$isCustomPrice", item.IsCustomPrice ? 1 : 0);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task InsertSalePaymentAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        int saleId,
        OfflineSalePaymentRecord payment,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(
            connection,
            transaction,
            """
            INSERT INTO local_sale_payments (
                sale_id, payment_method_name, amount, amount_bs_s, exchange_rate,
                reference_number, currency_code, original_amount)
            VALUES (
                $saleId, $methodName, $amount, $amountBsS, $rate, $reference, $currency, $originalAmount)
            """);
        command.Parameters.AddWithValue("$saleId", saleId);
        command.Parameters.AddWithValue("$methodName", payment.PaymentMethodName);
        command.Parameters.AddWithValue("$amount", ToText(payment.Amount));
        command.Parameters.AddWithValue("$amountBsS", ToText(payment.AmountBsS));
        command.Parameters.AddWithValue("$rate", ToText(payment.ExchangeRate));
        command.Parameters.AddWithValue("$reference", (object?)payment.ReferenceNumber ?? DBNull.Value);
        command.Parameters.AddWithValue("$currency", (object?)payment.CurrencyCode ?? DBNull.Value);
        command.Parameters.AddWithValue(
            "$originalAmount",
            payment.OriginalAmount is { } original ? ToText(original) : DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task InsertStockMovementAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid saleSyncId,
        OfflineStockMovementRecord movement,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(
            connection,
            transaction,
            """
            INSERT INTO local_stock_movements (
                sync_id, sale_sync_id, product_sync_id, quantity_change, reason, movement_date_utc)
            VALUES ($syncId, $saleSyncId, $productSyncId, $quantityChange, $reason, $movementDate)
            ON CONFLICT(sync_id) DO NOTHING
            """);
        command.Parameters.AddWithValue("$syncId", movement.SyncId.ToString("D"));
        command.Parameters.AddWithValue("$saleSyncId", saleSyncId.ToString("D"));
        command.Parameters.AddWithValue("$productSyncId", movement.ProductSyncId.ToString("D"));
        command.Parameters.AddWithValue("$quantityChange", ToText(movement.QuantityChange));
        command.Parameters.AddWithValue("$reason", movement.Reason);
        command.Parameters.AddWithValue("$movementDate", FormatUtc(movement.MovementDateUtc));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task InsertOutboxAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        LocalOutboxItem item,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(
            connection,
            transaction,
            """
            INSERT OR IGNORE INTO outbox (
                client_change_id, entity_type, entity_sync_id, operation, payload_json, base_sequence,
                created_at_utc, status, attempts, last_error, next_attempt_at_utc, acknowledged_at_utc)
            VALUES (
                $id, $entityType, $entitySyncId, $operation, $payload, $baseSequence,
                $createdAt, $status, $attempts, $lastError, $nextAttempt, NULL)
            """);
        command.Parameters.AddWithValue("$id", item.ClientChangeId.ToString("D"));
        command.Parameters.AddWithValue("$entityType", item.EntityType);
        command.Parameters.AddWithValue("$entitySyncId", item.EntitySyncId.ToString("D"));
        command.Parameters.AddWithValue("$operation", item.Operation);
        command.Parameters.AddWithValue("$payload", item.PayloadJson);
        command.Parameters.AddWithValue("$baseSequence", item.BaseSequence is { } sequence ? sequence : DBNull.Value);
        command.Parameters.AddWithValue("$createdAt", FormatUtc(item.CreatedAtUtc));
        command.Parameters.AddWithValue("$status", item.Status);
        command.Parameters.AddWithValue("$attempts", item.Attempts);
        command.Parameters.AddWithValue("$lastError", (object?)item.LastError ?? DBNull.Value);
        command.Parameters.AddWithValue(
            "$nextAttempt",
            item.NextAttemptAtUtc is { } next ? FormatUtc(next) : DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task DecrementLocalStockAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        OfflineSaleItemRecord item,
        CancellationToken cancellationToken)
    {
        await using var read = CreateCommand(
            connection,
            transaction,
            "SELECT stock_quantity FROM products WHERE sync_id = $syncId LIMIT 1");
        read.Parameters.AddWithValue("$syncId", item.ProductSyncId.ToString("D"));
        var current = await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        if (current is null)
        {
            return;
        }

        var remaining = ToDecimal(current) - item.Quantity;
        await using var update = CreateCommand(
            connection,
            transaction,
            "UPDATE products SET stock_quantity = $stock WHERE sync_id = $syncId");
        update.Parameters.AddWithValue("$stock", ToText(remaining));
        update.Parameters.AddWithValue("$syncId", item.ProductSyncId.ToString("D"));
        await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> GetMetaValueAsync(string key, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(connection, null, "SELECT value FROM meta WHERE key = $key");
        command.Parameters.AddWithValue("$key", key);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    /// <summary>
    /// 04-B: el hub corrigió el día de negocio de una venta aplicada. Se actualiza solo el historial
    /// local; el "día abierto conocido" no retrocede por corregir una venta vieja.
    /// </summary>
    private static async Task ApplySaleBusinessDayCorrectionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Core.DTOs.SyncChangeDto change,
        CancellationToken cancellationToken)
    {
        var payload = LocalJson.RequireObject(change.Payload, Core.Common.SyncEntityTypes.SaleBusinessDayCorrected);
        var saleSyncId = LocalJson.GetGuid(payload, "saleSyncId") ?? change.EntitySyncId;
        var rawBusinessDay = LocalJson.GetString(payload, "businessDay");
        if (!DateOnly.TryParseExact(
                rawBusinessDay,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var businessDay))
        {
            throw new InvalidDataException("El cambio SaleBusinessDayCorrected no trae businessDay válido.");
        }

        await using var command = CreateCommand(
            connection,
            transaction,
            "UPDATE local_sales SET business_day = $businessDay WHERE sync_id = $syncId");
        command.Parameters.AddWithValue("$businessDay", businessDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$syncId", saleSyncId.ToString("D"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
