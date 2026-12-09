using Core.DTOs;
using Core.Logging;
using Desktop.Client.Services;

namespace Desktop.Client.Sync;

/// <summary>
/// 04-C: replay de facturas capturadas sin hub. Reejecuta stage → link → confirm contra el hub con
/// la misma clave de idempotencia y el mapeo de líneas persistido; las validaciones financieras
/// (perfil monetario, tasa, stock y alias de proveedor) siguen siendo autoridad del servidor.
/// </summary>
public sealed class PendingSupplierInvoiceSync
{
    private readonly ILocalStore _store;
    private readonly SupplierInvoiceService _invoices;

    public PendingSupplierInvoiceSync(ILocalStore store, SupplierInvoiceService invoices)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(invoices);
        _store = store;
        _invoices = invoices;
    }

    /// <summary>Reintenta las facturas PendingSync. Devuelve cuántas quedaron confirmadas.</summary>
    public async Task<int> PushPendingAsync(CancellationToken cancellationToken = default)
    {
        var pending = await _store.GetPendingSupplierInvoicesAsync(cancellationToken).ConfigureAwait(false);
        var confirmed = 0;

        foreach (var invoice in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var current = invoice;
                var detail = await EnsureStagedAsync(current, cancellationToken).ConfigureAwait(false);
                // El stage pudo persistir el mapeo de líneas; se relee para usarlo en link/confirm.
                var refreshed = await _store.GetPendingSupplierInvoicesAsync(cancellationToken).ConfigureAwait(false);
                current = refreshed.FirstOrDefault(candidate => candidate.LocalId == current.LocalId) ?? current;
                await LinkResolvedLinesAsync(current, detail, cancellationToken).ConfigureAwait(false);
                await ConfirmAsync(current, detail, cancellationToken).ConfigureAwait(false);
                await _store.MarkSupplierInvoiceConfirmedAsync(current.LocalId, cancellationToken).ConfigureAwait(false);
                confirmed++;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (OfflineFallback.IsTransportFailure(exception))
            {
                // Hub inalcanzable: la factura sigue PendingSync para el próximo ciclo.
                break;
            }
            catch (Exception exception)
            {
                ClientStateLogger.LogWarning(
                    $"[SYNC] Factura offline #{invoice.LocalId} rechazada: {exception.Message}",
                    nameof(PendingSupplierInvoiceSync));
                await _store.MarkSupplierInvoiceFailedAsync(invoice.LocalId, exception.Message, cancellationToken).ConfigureAwait(false);
            }
        }

        return confirmed;
    }

    private async Task<SupplierInvoiceDetailDto> EnsureStagedAsync(
        LocalPendingSupplierInvoice invoice,
        CancellationToken cancellationToken)
    {
        if (invoice.HubInvoiceId is { } hubId)
        {
            var existing = await _invoices.GetInvoiceAsync(hubId, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                return existing;
            }
        }

        var staged = await _invoices.StageWithIdempotencyKeyAsync(
            BuildStageRequest(invoice),
            invoice.StageIdempotencyKey,
            cancellationToken).ConfigureAwait(false);

        var mappings = MapHubLines(invoice, staged);
        await _store.MarkSupplierInvoiceHubAsync(invoice.LocalId, staged.Id, mappings, cancellationToken).ConfigureAwait(false);
        return staged;
    }

    private static StageSupplierInvoiceRequestDto BuildStageRequest(LocalPendingSupplierInvoice invoice)
        => new(
            invoice.SupplierId is > 0 ? invoice.SupplierId : null,
            invoice.SupplierRifOrNit,
            invoice.SupplierCommercialName,
            null,
            invoice.Lines
                .Select(line => new StageLineDto(
                    line.SupplierCode,
                    line.Barcode,
                    line.Name,
                    line.Quantity,
                    line.UnitCostDocument,
                    ConversionFactor: line.ConversionFactor > 0m ? line.ConversionFactor : 1m))
                .ToList(),
            invoice.Currency,
            invoice.AppliedRate);

    private async Task LinkResolvedLinesAsync(
        LocalPendingSupplierInvoice invoice,
        SupplierInvoiceDetailDto staged,
        CancellationToken cancellationToken)
    {
        foreach (var line in invoice.Lines)
        {
            if (line.ResolvedProductSyncId is null || string.IsNullOrWhiteSpace(line.ResolvedProductSku))
            {
                continue;
            }

            var hubLineId = line.HubLineId ?? MatchHubLineId(staged, line);
            if (hubLineId is null)
            {
                continue;
            }

            var candidates = await _invoices.SearchCatalogProductsAsync(line.ResolvedProductSku, cancellationToken).ConfigureAwait(false);
            var normalized = Core.Common.SkuNormalizer.Normalize(line.ResolvedProductSku);
            var product = candidates.FirstOrDefault(candidate =>
                string.Equals(Core.Common.SkuNormalizer.Normalize(candidate.SKU), normalized, StringComparison.Ordinal));
            if (product is null)
            {
                // El stage del hub puede resolverlo por código de proveedor/nombre; el confirm sigue.
                continue;
            }

            var overrides = line.MarginRetailOverride is null && line.MarginWholesaleOverride is null
                ? null
                : new[]
                {
                    new LinkedProductMarginOverrideDto(
                        product.Id,
                        line.MarginRetailOverride ?? 0m,
                        line.MarginWholesaleOverride ?? line.MarginRetailOverride ?? 0m)
                };

            await _invoices.LinkProductToLineAsync(
                staged.Id,
                hubLineId.Value,
                new LinkInvoiceProductRequestDto(
                    product.Id,
                    InvoiceDescription: line.Name,
                    MarginOverrides: overrides,
                    RoundingRule: line.RoundingRule),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ConfirmAsync(
        LocalPendingSupplierInvoice invoice,
        SupplierInvoiceDetailDto staged,
        CancellationToken cancellationToken)
    {
        var approved = invoice.Lines.Where(line => line.IsApproved).ToList();
        if (approved.Count == 0)
        {
            throw new InvalidOperationException("La factura offline no tiene líneas aprobadas para confirmar.");
        }

        var confirmLines = new List<ConfirmLineDto>(approved.Count);
        foreach (var line in approved)
        {
            var hubLineId = line.HubLineId ?? MatchHubLineId(staged, line)
                ?? throw new InvalidOperationException(
                    $"No se pudo mapear al hub la línea '{line.Name ?? line.Barcode ?? line.SyncId.ToString("D")}'.");
            confirmLines.Add(new ConfirmLineDto(
                hubLineId,
                true,
                line.MarginRetailOverride,
                line.MarginWholesaleOverride,
                line.ConfirmName,
                line.ConfirmQuantity,
                line.ConfirmUnitCostDocument,
                line.ConversionFactor > 0m ? line.ConversionFactor : null));
        }

        var request = new ConfirmSupplierInvoiceRequestDto(
            confirmLines,
            invoice.ConfirmRate,
            invoice.ConfirmCurrency,
            invoice.ConfirmRoundingRule ?? RoundingRuleType.ExactMath);

        try
        {
            await _invoices.ConfirmAsync(staged.Id, request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!OfflineFallback.IsTransportFailure(exception))
        {
            // Un confirm reintentado tras perder la respuesta puede encontrar la factura ya aplicada.
            var current = await _invoices.GetInvoiceAsync(staged.Id, cancellationToken).ConfigureAwait(false);
            if (current is not null && !string.Equals(current.Status, "Draft", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            throw;
        }
    }

    private static List<HubLineMapping> MapHubLines(
        LocalPendingSupplierInvoice invoice,
        SupplierInvoiceDetailDto staged)
    {
        var used = new HashSet<int>();
        var mappings = new List<HubLineMapping>(invoice.Lines.Count);

        foreach (var line in invoice.Lines)
        {
            var hubLine = MatchHubLine(staged, line, used);
            if (hubLine is null)
            {
                continue;
            }

            used.Add(hubLine.Id);
            mappings.Add(new HubLineMapping(line.LocalLineId, hubLine.Id));
        }

        return mappings;
    }

    private static int? MatchHubLineId(SupplierInvoiceDetailDto staged, LocalPendingSupplierInvoiceLine line)
        => MatchHubLine(staged, line, usedLineIds: null)?.Id;

    private static SupplierInvoiceLineDto? MatchHubLine(
        SupplierInvoiceDetailDto staged,
        LocalPendingSupplierInvoiceLine line,
        IReadOnlySet<int>? usedLineIds)
    {
        IEnumerable<SupplierInvoiceLineDto> candidates = staged.Lines;
        if (usedLineIds is not null)
        {
            candidates = candidates.Where(candidate => !usedLineIds.Contains(candidate.Id));
        }

        var list = candidates.ToList();
        var barcode = Core.Common.SkuNormalizer.Normalize(line.Barcode ?? string.Empty);
        if (barcode.Length > 0)
        {
            var byBarcode = list.FirstOrDefault(candidate =>
                string.Equals(Core.Common.SkuNormalizer.Normalize(candidate.Barcode ?? string.Empty), barcode, StringComparison.Ordinal));
            if (byBarcode is not null)
            {
                return byBarcode;
            }
        }

        if (!string.IsNullOrWhiteSpace(line.SupplierCode))
        {
            var bySupplierCode = list.FirstOrDefault(candidate =>
                string.Equals(candidate.SupplierCode?.Trim(), line.SupplierCode.Trim(), StringComparison.Ordinal));
            if (bySupplierCode is not null)
            {
                return bySupplierCode;
            }
        }

        // Fallback posicional: el stage conserva el orden salvo líneas 1:N del mismo código.
        return list.Count == 0 ? null : list[0];
    }
}
