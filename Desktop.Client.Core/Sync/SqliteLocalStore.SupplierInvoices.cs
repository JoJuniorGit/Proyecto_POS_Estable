using Core.Interfaces;
using System.Globalization;
using Core.Common;
using Core.DTOs;
using Core.Helpers;
using Microsoft.Data.Sqlite;

namespace Desktop.Client.Sync;

/// <summary>
/// 04-C: facturas de proveedor capturadas sin hub. El confirm local no toca precios ni stock: queda
/// pendiente y el replay reejecuta stage → link → confirm contra el hub, preservando las validaciones
/// server-side (perfil monetario, tasa, stock y alias de proveedor).
/// </summary>
public sealed partial class SqliteLocalStore
{
    /// <summary>Piso de ids locales para no confundirlos con ids del hub (mismo patrón que ventas).</summary>
    public const int LocalSupplierInvoiceIdFloor = 1_600_000_000;

    private const int LocalSupplierInvoiceLineIdFloor = 1_700_000_000;

    public async Task<SupplierInvoiceDetailDto> StageLocalSupplierInvoiceAsync(
        LocalSupplierInvoiceDraft draft,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (draft.Lines is null || draft.Lines.Count == 0)
        {
            throw new InvalidOperationException("La factura no tiene líneas para preparar.");
        }

        if (string.IsNullOrWhiteSpace(draft.StageIdempotencyKey))
        {
            throw new ArgumentException("El staging local requiere idempotency key.", nameof(draft));
        }

        var now = DateTime.UtcNow;
        int localId;
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            localId = await NextIdAsync(connection, transaction, "local_supplier_invoices", LocalSupplierInvoiceIdFloor, cancellationToken).ConfigureAwait(false);
            await using (var invoice = CreateCommand(
                connection,
                transaction,
                """
                INSERT INTO local_supplier_invoices (
                    id, sync_id, status, supplier_id, supplier_rif, supplier_name, invoice_number,
                    currency, applied_rate, stage_idempotency_key, hub_invoice_id,
                    confirm_currency, confirm_rate, confirm_rounding_rule, error, created_at_utc, updated_at_utc)
                VALUES (
                    $id, $syncId, $status, $supplierId, $supplierRif, $supplierName, $invoiceNumber,
                    $currency, $appliedRate, $idempotencyKey, NULL,
                    NULL, NULL, NULL, NULL, $createdAt, $updatedAt)
                """))
            {
                invoice.Parameters.AddWithValue("$id", localId);
                invoice.Parameters.AddWithValue("$syncId", Guid.CreateVersion7().ToString("D"));
                invoice.Parameters.AddWithValue("$status", "Staged");
                invoice.Parameters.AddWithValue("$supplierId", draft.SupplierId is > 0 ? draft.SupplierId.Value : DBNull.Value);
                invoice.Parameters.AddWithValue("$supplierRif", (object?)draft.SupplierRifOrNit ?? DBNull.Value);
                invoice.Parameters.AddWithValue("$supplierName", (object?)draft.SupplierCommercialName ?? DBNull.Value);
                invoice.Parameters.AddWithValue("$invoiceNumber", (object?)draft.InvoiceNumber ?? DBNull.Value);
                invoice.Parameters.AddWithValue("$currency", NormalizeCurrency(draft.Currency));
                invoice.Parameters.AddWithValue("$appliedRate", ToText(draft.AppliedRate));
                invoice.Parameters.AddWithValue("$idempotencyKey", draft.StageIdempotencyKey);
                invoice.Parameters.AddWithValue("$createdAt", FormatUtc(now));
                invoice.Parameters.AddWithValue("$updatedAt", FormatUtc(now));
                await invoice.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            foreach (var line in draft.Lines)
            {
                var match = await FindLocalProductForInvoiceAsync(connection, transaction, line.Barcode, cancellationToken).ConfigureAwait(false);
                var unitCostUsd = PricingCalculator.CalculateInvoiceUnitCostUsd(
                    line.UnitCostDocument,
                    line.ConversionFactor > 0m ? line.ConversionFactor : 1m,
                    NormalizeCurrency(draft.Currency),
                    draft.AppliedRate);

                await InsertLocalSupplierInvoiceLineAsync(
                    connection,
                    transaction,
                    localId,
                    line.SupplierCode,
                    line.Barcode,
                    line.Name,
                    line.Quantity,
                    line.UnitCostDocument,
                    unitCostUsd,
                    line.ConversionFactor > 0m ? line.ConversionFactor : 1m,
                    match?.LocalId,
                    match is null ? string.Empty : "Barcode",
                    match?.ProfitMarginRetail,
                    match?.ProfitMarginWholesale,
                    isApproved: false,
                    roundingRule: match?.RoundingRuleCashBs,
                    cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }

        return (await GetLocalSupplierInvoiceAsync(localId, cancellationToken).ConfigureAwait(false))!;
    }

    public async Task SaveSupplierInvoiceMirrorAsync(
        SupplierInvoiceDetailDto invoice,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        var existing = await GetLocalSupplierInvoiceByHubIdAsync(invoice.Id, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return;
        }

        var now = DateTime.UtcNow;
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            var localId = await NextIdAsync(connection, transaction, "local_supplier_invoices", LocalSupplierInvoiceIdFloor, cancellationToken).ConfigureAwait(false);
            await using (var insert = CreateCommand(
                connection,
                transaction,
                """
                INSERT INTO local_supplier_invoices (
                    id, sync_id, status, supplier_id, supplier_rif, supplier_name, invoice_number,
                    currency, applied_rate, stage_idempotency_key, hub_invoice_id,
                    confirm_currency, confirm_rate, confirm_rounding_rule, error, created_at_utc, updated_at_utc)
                VALUES (
                    $id, $syncId, $status, $supplierId, NULL, NULL, NULL,
                    $currency, $appliedRate, $idempotencyKey, $hubInvoiceId,
                    NULL, NULL, NULL, NULL, $createdAt, $updatedAt)
                """))
            {
                insert.Parameters.AddWithValue("$id", localId);
                insert.Parameters.AddWithValue("$syncId", Guid.CreateVersion7().ToString("D"));
                insert.Parameters.AddWithValue("$status", invoice.Status);
                insert.Parameters.AddWithValue("$supplierId", invoice.SupplierId > 0 ? invoice.SupplierId : DBNull.Value);
                insert.Parameters.AddWithValue("$currency", NormalizeCurrency(invoice.Currency));
                insert.Parameters.AddWithValue("$appliedRate", ToText(invoice.AppliedRate));
                insert.Parameters.AddWithValue("$idempotencyKey", Guid.NewGuid().ToString("N"));
                insert.Parameters.AddWithValue("$hubInvoiceId", invoice.Id);
                insert.Parameters.AddWithValue("$createdAt", FormatUtc(now));
                insert.Parameters.AddWithValue("$updatedAt", FormatUtc(now));
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            foreach (var line in invoice.Lines)
            {
                // Los ids del hub no son ids locales: el espejo resuelve el producto por código
                // contra el catálogo local para que un confirm offline no enlace el producto erróneo.
                var match = await FindLocalProductForInvoiceAsync(connection, transaction, line.Barcode, cancellationToken).ConfigureAwait(false);
                await InsertLocalSupplierInvoiceLineAsync(
                    connection,
                    transaction,
                    localId,
                    line.SupplierCode,
                    line.Barcode,
                    line.Name,
                    line.Quantity,
                    line.UnitCostDocument,
                    line.UnitCostUSD,
                    line.ConversionFactor > 0m ? line.ConversionFactor : 1m,
                    match?.LocalId,
                    match is null ? string.Empty : "Barcode",
                    line.MarginRetailOverride ?? line.OldProfitMarginRetail,
                    line.MarginWholesaleOverride ?? line.OldProfitMarginWholesale,
                    line.IsApproved,
                    line.RoundingRule,
                    cancellationToken,
                    hubLineId: line.Id).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public Task<SupplierInvoiceDetailDto?> GetLocalSupplierInvoiceAsync(
        int localId,
        CancellationToken cancellationToken = default)
        => ReadLocalSupplierInvoiceAsync("id", localId, cancellationToken);

    public Task<SupplierInvoiceDetailDto?> GetLocalSupplierInvoiceByHubIdAsync(
        int hubInvoiceId,
        CancellationToken cancellationToken = default)
        => ReadLocalSupplierInvoiceAsync("hub_invoice_id", hubInvoiceId, cancellationToken);

    public async Task<SupplierInvoiceDetailDto> ConfirmLocalSupplierInvoiceAsync(
        int localId,
        ConfirmSupplierInvoiceRequestDto request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            var status = await ReadInvoiceStatusAsync(connection, transaction, localId, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"La factura local #{localId} no existe.");
            if (!string.Equals(status, "Staged", StringComparison.OrdinalIgnoreCase))
            {
                // Segundo confirm: idempotente, no reescribe la solicitud ya diferida.
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return (await GetLocalSupplierInvoiceAsync(localId, cancellationToken).ConfigureAwait(false))!;
            }

            await using (var header = CreateCommand(
                connection,
                transaction,
                """
                UPDATE local_supplier_invoices SET
                    status = 'PendingSync',
                    confirm_currency = $currency,
                    confirm_rate = $rate,
                    confirm_rounding_rule = $rule,
                    error = NULL,
                    updated_at_utc = $updatedAt
                WHERE id = $id
                """))
            {
                header.Parameters.AddWithValue("$currency", (object?)request.Currency ?? DBNull.Value);
                header.Parameters.AddWithValue("$rate", request.AppliedRate is { } rate ? ToText(rate) : DBNull.Value);
                header.Parameters.AddWithValue("$rule", request.RoundingRule is { } rule ? (int)rule : DBNull.Value);
                header.Parameters.AddWithValue("$updatedAt", FormatUtc(DateTime.UtcNow));
                header.Parameters.AddWithValue("$id", localId);
                await header.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            foreach (var line in request.Lines)
            {
                await using var update = CreateCommand(
                    connection,
                    transaction,
                    """
                    UPDATE local_supplier_invoice_lines SET
                        is_approved = $approved,
                        margin_retail_override = $marginRetail,
                        margin_wholesale_override = $marginWholesale,
                        confirm_name = $name,
                        confirm_quantity = $quantity,
                        confirm_unit_cost_document = $unitCost,
                        conversion_factor = COALESCE($conversionFactor, conversion_factor)
                    WHERE invoice_id = $invoiceId AND (id = $lineId OR hub_line_id = $lineId)
                    """);
                update.Parameters.AddWithValue("$approved", line.IsApproved ? 1 : 0);
                update.Parameters.AddWithValue("$marginRetail", line.MarginRetailOverride is { } marginRetail ? ToText(marginRetail) : DBNull.Value);
                update.Parameters.AddWithValue("$marginWholesale", line.MarginWholesaleOverride is { } marginWholesale ? ToText(marginWholesale) : DBNull.Value);
                update.Parameters.AddWithValue("$name", (object?)line.Name ?? DBNull.Value);
                update.Parameters.AddWithValue("$quantity", line.Quantity is { } quantity ? ToText(quantity) : DBNull.Value);
                update.Parameters.AddWithValue("$unitCost", line.UnitCostDocument is { } unitCost ? ToText(unitCost) : DBNull.Value);
                update.Parameters.AddWithValue(
                    "$conversionFactor",
                    line.ConversionFactor is { } factor ? ToText(factor) : DBNull.Value);
                update.Parameters.AddWithValue("$invoiceId", localId);
                update.Parameters.AddWithValue("$lineId", line.LineId);
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }

        return (await GetLocalSupplierInvoiceAsync(localId, cancellationToken).ConfigureAwait(false))!;
    }

    public async Task<List<LocalPendingSupplierInvoice>> GetPendingSupplierInvoicesAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<LocalPendingSupplierInvoice>();

        var invoiceIds = new List<int>();
        await using (var ids = CreateCommand(
            connection,
            null,
            "SELECT id FROM local_supplier_invoices WHERE status = 'PendingSync' ORDER BY created_at_utc"))
        {
            await using var reader = await ids.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                invoiceIds.Add(reader.GetInt32(0));
            }
        }

        foreach (var invoiceId in invoiceIds)
        {
            LocalPendingSupplierInvoice? pending;
            await using (var command = CreateCommand(
                connection,
                null,
                """
                SELECT id, sync_id, hub_invoice_id, supplier_id, supplier_rif, supplier_name, currency,
                       applied_rate, stage_idempotency_key, confirm_currency, confirm_rate, confirm_rounding_rule
                FROM local_supplier_invoices WHERE id = $id
                """))
            {
                command.Parameters.AddWithValue("$id", invoiceId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                var row = new DbRow(reader);
                pending = new LocalPendingSupplierInvoice(
                    row.Int("id"),
                    Guid.Parse(row.Str("sync_id")),
                    row.IntOrNull("hub_invoice_id"),
                    row.IntOrNull("supplier_id"),
                    row.StrOrNull("supplier_rif"),
                    row.StrOrNull("supplier_name"),
                    row.Str("currency"),
                    row.Dec("applied_rate"),
                    row.Str("stage_idempotency_key"),
                    row.StrOrNull("confirm_currency"),
                    row.StrOrNull("confirm_rate") is { } rateText ? ToDecimal(rateText) : null,
                    ParseRule(row.IntOrNull("confirm_rounding_rule")),
                    new List<LocalPendingSupplierInvoiceLine>());
            }

            if (pending is null)
            {
                continue;
            }

            var lines = new List<LocalPendingSupplierInvoiceLine>();
            await using (var lineCommand = CreateCommand(
                connection,
                null,
                """
                SELECT l.id, l.sync_id, l.hub_line_id, l.supplier_code, l.barcode, l.name, l.quantity,
                       l.unit_cost_document, l.conversion_factor, l.resolved_product_local_id,
                       p.sync_id AS product_sync_id, p.sku AS product_sku, l.match_method,
                       l.margin_retail_override, l.margin_wholesale_override,
                       l.is_approved, l.rounding_rule, l.confirm_name, l.confirm_quantity, l.confirm_unit_cost_document
                FROM local_supplier_invoice_lines l
                LEFT JOIN products p ON p.id = l.resolved_product_local_id
                WHERE l.invoice_id = $invoiceId
                ORDER BY l.id
                """))
            {
                lineCommand.Parameters.AddWithValue("$invoiceId", invoiceId);
                await using var reader = await lineCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var row = new DbRow(reader);
                    lines.Add(new LocalPendingSupplierInvoiceLine(
                        row.Int("id"),
                        Guid.Parse(row.Str("sync_id")),
                        row.IntOrNull("hub_line_id"),
                        row.StrOrNull("supplier_code"),
                        row.StrOrNull("barcode"),
                        row.StrOrNull("name"),
                        row.Dec("quantity"),
                        row.Dec("unit_cost_document"),
                        row.Dec("conversion_factor"),
                        row.IntOrNull("resolved_product_local_id"),
                        ParseGuidOrNull(row.StrOrNull("product_sync_id")),
                        row.StrOrNull("product_sku"),
                        row.Str("match_method"),
                        row.StrOrNull("margin_retail_override") is { } retail ? ToDecimal(retail) : null,
                        row.StrOrNull("margin_wholesale_override") is { } wholesale ? ToDecimal(wholesale) : null,
                        row.Bool("is_approved"),
                        ParseRule(row.IntOrNull("rounding_rule")),
                        row.StrOrNull("confirm_name"),
                        row.StrOrNull("confirm_quantity") is { } quantity ? ToDecimal(quantity) : null,
                        row.StrOrNull("confirm_unit_cost_document") is { } unitCost ? ToDecimal(unitCost) : null));
                }
            }

            result.Add(pending with { Lines = lines });
        }

        return result;
    }

    public async Task<int> GetPendingSupplierInvoiceCountAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(
            connection,
            null,
            "SELECT COUNT(*) FROM local_supplier_invoices WHERE status = 'PendingSync'");
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    public async Task MarkSupplierInvoiceHubAsync(
        int localId,
        int hubInvoiceId,
        IReadOnlyList<HubLineMapping> lineMappings,
        CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            await using (var header = CreateCommand(
                connection,
                transaction,
                "UPDATE local_supplier_invoices SET hub_invoice_id = $hubId, updated_at_utc = $now WHERE id = $id"))
            {
                header.Parameters.AddWithValue("$hubId", hubInvoiceId);
                header.Parameters.AddWithValue("$now", FormatUtc(DateTime.UtcNow));
                header.Parameters.AddWithValue("$id", localId);
                await header.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            foreach (var mapping in lineMappings)
            {
                await using var update = CreateCommand(
                    connection,
                    transaction,
                    "UPDATE local_supplier_invoice_lines SET hub_line_id = $hubLineId WHERE id = $localLineId AND invoice_id = $invoiceId");
                update.Parameters.AddWithValue("$hubLineId", mapping.HubLineId);
                update.Parameters.AddWithValue("$localLineId", mapping.LocalLineId);
                update.Parameters.AddWithValue("$invoiceId", localId);
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task MarkSupplierInvoiceConfirmedAsync(int localId, CancellationToken cancellationToken = default)
        => await SetSupplierInvoiceStatusAsync(localId, "Confirmed", error: null, cancellationToken).ConfigureAwait(false);

    public async Task MarkSupplierInvoiceFailedAsync(
        int localId,
        string error,
        CancellationToken cancellationToken = default)
        => await SetSupplierInvoiceStatusAsync(localId, "Failed", error, cancellationToken).ConfigureAwait(false);

    public async Task<List<SupplierSummaryDto>> GetCachedSuppliersAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(
            connection,
            null,
            "SELECT id, rif_or_nit, commercial_name, invoice_currency FROM suppliers ORDER BY commercial_name");
        var result = new List<SupplierSummaryDto>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = new DbRow(reader);
            result.Add(new SupplierSummaryDto(
                row.Int("id"),
                row.StrOrNull("rif_or_nit"),
                row.Str("commercial_name"),
                ColumnMapping: null,
                row.StrOrNull("invoice_currency")));
        }

        return result;
    }

    public async Task SaveSuppliersAsync(
        IReadOnlyList<SupplierSummaryDto> suppliers,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(suppliers);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction, "DELETE FROM suppliers WHERE id > 0", cancellationToken).ConfigureAwait(false);

            foreach (var supplier in suppliers.Where(candidate => candidate.Id > 0))
            {
                await using var insert = CreateCommand(
                    connection,
                    transaction,
                    """
                    INSERT INTO suppliers (id, rif_or_nit, commercial_name, invoice_currency, updated_at_utc)
                    VALUES ($id, $rif, $name, $currency, $updatedAt)
                    ON CONFLICT(id) DO UPDATE SET
                        rif_or_nit = excluded.rif_or_nit,
                        commercial_name = excluded.commercial_name,
                        invoice_currency = excluded.invoice_currency,
                        updated_at_utc = excluded.updated_at_utc
                    """);
                insert.Parameters.AddWithValue("$id", supplier.Id);
                insert.Parameters.AddWithValue("$rif", (object?)supplier.RifOrNit ?? DBNull.Value);
                insert.Parameters.AddWithValue("$name", supplier.CommercialName);
                insert.Parameters.AddWithValue("$currency", (object?)supplier.InvoiceCurrency ?? DBNull.Value);
                insert.Parameters.AddWithValue("$updatedAt", FormatUtc(DateTime.UtcNow));
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<SupplierInvoiceDetailDto> LinkLocalInvoiceLineAsync(
        int localInvoiceId,
        int localLineId,
        int productLocalId,
        decimal? marginRetail,
        decimal? marginWholesale,
        RoundingRuleType? roundingRule,
        CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using var update = CreateCommand(
                connection,
                transaction,
                """
                UPDATE local_supplier_invoice_lines SET
                    resolved_product_local_id = $productId,
                    match_method = 'Manual',
                    margin_retail_override = $marginRetail,
                    margin_wholesale_override = $marginWholesale,
                    rounding_rule = $rounding
                WHERE invoice_id = $invoiceId AND id = $lineId
                """);
            update.Parameters.AddWithValue("$productId", productLocalId);
            update.Parameters.AddWithValue("$marginRetail", marginRetail is { } retail ? ToText(retail) : DBNull.Value);
            update.Parameters.AddWithValue("$marginWholesale", marginWholesale is { } wholesale ? ToText(wholesale) : DBNull.Value);
            update.Parameters.AddWithValue("$rounding", roundingRule is { } rule ? (int)rule : DBNull.Value);
            update.Parameters.AddWithValue("$invoiceId", localInvoiceId);
            update.Parameters.AddWithValue("$lineId", localLineId);
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }

        return (await GetLocalSupplierInvoiceAsync(localInvoiceId, cancellationToken).ConfigureAwait(false))!;
    }

    public async Task<int> CreateLocalProductFromInvoiceLineAsync(
        int localInvoiceId,
        int localLineId,
        string barcode,
        string name,
        CancellationToken cancellationToken = default)
    {
        var invoice = await GetLocalSupplierInvoiceAsync(localInvoiceId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"La factura local #{localInvoiceId} no existe.");
        var line = invoice.Lines.FirstOrDefault(candidate => candidate.Id == localLineId)
            ?? throw new KeyNotFoundException($"La línea #{localLineId} no pertenece a la factura #{localInvoiceId}.");
        if (line.ResolvedProductId is not null)
        {
            return line.ResolvedProductId.Value;
        }

        // Mismo criterio que el hub: el producto nace en cero y el confirm de la factura fija
        // costo/precio. Offline el confirm está diferido, así que el precio se aplica al sincronizar.
        var product = await CreateLocalProductAsync(
            new OfflineProductData
            {
                Name = name,
                Sku = barcode,
                Description = line.Name ?? name,
                IsActive = true,
                UnitOfMeasure = Core.Entities.UnitOfMeasureType.Und
            },
            categoryLocalIds: null,
            cancellationToken).ConfigureAwait(false);

        await LinkLocalInvoiceLineAsync(
            localInvoiceId,
            localLineId,
            product.Id,
            line.MarginRetailOverride,
            line.MarginWholesaleOverride,
            line.RoundingRule,
            cancellationToken).ConfigureAwait(false);
        return product.Id;
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────────────────────

    private async Task<SupplierInvoiceDetailDto?> ReadLocalSupplierInvoiceAsync(
        string keyColumn,
        int keyValue,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var keyProjection = string.Equals(keyColumn, "id", StringComparison.Ordinal) ? "id" : "hub_invoice_id";
        await using var command = CreateCommand(
            connection,
            null,
            $"""
            SELECT id, supplier_id, status, currency, applied_rate, supplier_name, supplier_rif,
                   invoice_number, hub_invoice_id
            FROM local_supplier_invoices
            WHERE {keyProjection} = $value
            LIMIT 1
            """);
        command.Parameters.AddWithValue("$value", keyValue);

        int localId;
        int supplierId;
        string status;
        string currency;
        decimal appliedRate;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            var row = new DbRow(reader);
            localId = row.Int("id");
            supplierId = row.IntOrNull("supplier_id") ?? 0;
            status = row.Str("status");
            currency = row.Str("currency");
            appliedRate = row.Dec("applied_rate");
        }

        var lines = new List<SupplierInvoiceLineDto>();
        await using (var lineCommand = CreateCommand(
            connection,
            null,
            """
            SELECT l.id, l.supplier_code, l.barcode, l.name, l.quantity, l.unit_cost_document, l.unit_cost_usd,
                   l.conversion_factor, l.resolved_product_local_id, l.match_method,
                   l.margin_retail_override, l.margin_wholesale_override, l.is_approved, l.rounding_rule,
                   p.profit_margin_retail AS product_margin_retail,
                   p.profit_margin_wholesale AS product_margin_wholesale,
                   p.stock_quantity AS product_stock
            FROM local_supplier_invoice_lines l
            LEFT JOIN products p ON p.id = l.resolved_product_local_id
            WHERE l.invoice_id = $invoiceId
            ORDER BY l.id
            """))
        {
            lineCommand.Parameters.AddWithValue("$invoiceId", localId);
            await using var reader = await lineCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var row = new DbRow(reader);
                var resolved = row.IntOrNull("resolved_product_local_id");
                var retailMargin = row.StrOrNull("margin_retail_override") is { } retailText
                    ? ToDecimal(retailText)
                    : row.StrOrNull("product_margin_retail") is { } productRetail ? ToDecimal(productRetail) : 0m;
                var wholesaleMargin = row.StrOrNull("margin_wholesale_override") is { } wholesaleText
                    ? ToDecimal(wholesaleText)
                    : row.StrOrNull("product_margin_wholesale") is { } productWholesale ? ToDecimal(productWholesale) : retailMargin;
                var unitCost = row.Dec("unit_cost_usd");

                lines.Add(new SupplierInvoiceLineDto(
                    row.Int("id"),
                    row.StrOrNull("supplier_code"),
                    row.StrOrNull("barcode"),
                    row.StrOrNull("name"),
                    row.Dec("quantity"),
                    row.Dec("unit_cost_document"),
                    unitCost,
                    resolved is null ? "New" : "Update",
                    resolved,
                    OldCostPriceUSD: 0m,
                    row.StrOrNull("product_margin_retail") is { } oldRetail ? ToDecimal(oldRetail) : null,
                    row.StrOrNull("product_margin_wholesale") is { } oldWholesale ? ToDecimal(oldWholesale) : null,
                    row.StrOrNull("product_stock") is { } stock ? ToDecimal(stock) : null,
                    MarginRetailOverride: row.StrOrNull("margin_retail_override") is { } overrideRetail ? ToDecimal(overrideRetail) : null,
                    MarginWholesaleOverride: row.StrOrNull("margin_wholesale_override") is { } overrideWholesale ? ToDecimal(overrideWholesale) : null,
                    SuggestedRetailPriceUSD: PricingCalculator.RoundPriceUp(unitCost * (1m + retailMargin / 100m)),
                    SuggestedWholesalePriceUSD: PricingCalculator.RoundPriceUp(unitCost * (1m + wholesaleMargin / 100m)),
                    IsApproved: row.Bool("is_approved"),
                    MatchMethod: row.Str("match_method"),
                    OcrNameConfidence: null,
                    OcrQuantityConfidence: null,
                    OcrUnitCostConfidence: null,
                    ConversionFactor: row.Dec("conversion_factor"),
                    RoundingRule: ParseRule(row.IntOrNull("rounding_rule"))));
            }
        }

        return new SupplierInvoiceDetailDto(localId, supplierId, status, currency, appliedRate, lines);
    }

    private static async Task InsertLocalSupplierInvoiceLineAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        int invoiceLocalId,
        string? supplierCode,
        string? barcode,
        string? name,
        decimal quantity,
        decimal unitCostDocument,
        decimal unitCostUsd,
        decimal conversionFactor,
        int? resolvedProductLocalId,
        string matchMethod,
        decimal? marginRetail,
        decimal? marginWholesale,
        bool isApproved,
        RoundingRuleType? roundingRule,
        CancellationToken cancellationToken,
        int? hubLineId = null)
    {
        var lineId = await NextIdAsync(connection, transaction, "local_supplier_invoice_lines", LocalSupplierInvoiceLineIdFloor, cancellationToken).ConfigureAwait(false);
        await using var command = CreateCommand(
            connection,
            transaction,
            """
            INSERT INTO local_supplier_invoice_lines (
                id, invoice_id, sync_id, hub_line_id, supplier_code, barcode, name, quantity,
                unit_cost_document, unit_cost_usd, conversion_factor, resolved_product_local_id, match_method,
                margin_retail_override, margin_wholesale_override, is_approved, rounding_rule,
                confirm_name, confirm_quantity, confirm_unit_cost_document)
            VALUES (
                $id, $invoiceId, $syncId, $hubLineId, $supplierCode, $barcode, $name, $quantity,
                $unitCostDocument, $unitCostUsd, $conversionFactor, $resolvedProductId, $matchMethod,
                $marginRetail, $marginWholesale, $isApproved, $rounding,
                NULL, NULL, NULL)
            """);
        command.Parameters.AddWithValue("$id", lineId);
        command.Parameters.AddWithValue("$invoiceId", invoiceLocalId);
        command.Parameters.AddWithValue("$syncId", Guid.CreateVersion7().ToString("D"));
        command.Parameters.AddWithValue("$hubLineId", hubLineId is { } hub ? hub : DBNull.Value);
        command.Parameters.AddWithValue("$supplierCode", (object?)supplierCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$barcode", (object?)barcode ?? DBNull.Value);
        command.Parameters.AddWithValue("$name", (object?)name ?? DBNull.Value);
        command.Parameters.AddWithValue("$quantity", ToText(quantity));
        command.Parameters.AddWithValue("$unitCostDocument", ToText(unitCostDocument));
        command.Parameters.AddWithValue("$unitCostUsd", ToText(unitCostUsd));
        command.Parameters.AddWithValue("$conversionFactor", ToText(conversionFactor));
        command.Parameters.AddWithValue("$resolvedProductId", resolvedProductLocalId is { } resolved ? resolved : DBNull.Value);
        command.Parameters.AddWithValue("$matchMethod", matchMethod);
        command.Parameters.AddWithValue("$marginRetail", marginRetail is { } retail ? ToText(retail) : DBNull.Value);
        command.Parameters.AddWithValue("$marginWholesale", marginWholesale is { } wholesale ? ToText(wholesale) : DBNull.Value);
        command.Parameters.AddWithValue("$isApproved", isApproved ? 1 : 0);
        command.Parameters.AddWithValue("$rounding", roundingRule is { } rule ? (int)rule : DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<ProductForInvoiceMatch?> FindLocalProductForInvoiceAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string? barcode,
        CancellationToken cancellationToken)
    {
        var normalized = Core.Common.SkuNormalizer.Normalize(barcode ?? string.Empty);
        if (normalized.Length == 0)
        {
            return null;
        }

        await using var command = CreateCommand(
            connection,
            transaction,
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

    private async Task<string?> ReadInvoiceStatusAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        int localId,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(connection, transaction, "SELECT status FROM local_supplier_invoices WHERE id = $id");
        command.Parameters.AddWithValue("$id", localId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    private async Task SetSupplierInvoiceStatusAsync(
        int localId,
        string status,
        string? error,
        CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = CreateCommand(
                connection,
                null,
                "UPDATE local_supplier_invoices SET status = $status, error = $error, updated_at_utc = $now WHERE id = $id");
            command.Parameters.AddWithValue("$status", status);
            command.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value);
            command.Parameters.AddWithValue("$now", FormatUtc(DateTime.UtcNow));
            command.Parameters.AddWithValue("$id", localId);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static async Task<int> NextIdAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        int floor,
        CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(
            connection,
            transaction,
            $"SELECT COALESCE(MAX(id), $floor) + 1 FROM {table} WHERE id >= $floor");
        command.Parameters.AddWithValue("$floor", floor);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    private static string NormalizeCurrency(string? currency)
        => string.IsNullOrWhiteSpace(currency) ? CurrencyCodes.Usd : currency.Trim();
}
