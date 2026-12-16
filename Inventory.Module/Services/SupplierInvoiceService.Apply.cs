using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Inventory.Module.Services;

public partial class SupplierInvoiceService
{
    private const int MaxConcurrencyAttempts = 3;

    public Task<SupplierInvoiceDetailDto> ConfirmAsync(
        int invoiceId,
        ConfirmSupplierInvoiceRequestDto request,
        CancellationToken cancellationToken = default)
        => ConfirmAsync(invoiceId, request, cancellationToken, idempotency: null);

    public async Task<SupplierInvoiceDetailDto> ConfirmAsync(
        int invoiceId,
        ConfirmSupplierInvoiceRequestDto request,
        CancellationToken cancellationToken,
        SupplierInvoiceStageIdempotency? idempotency)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Lines);
        if (request.Lines.Any(line => line is null))
        {
            throw new ArgumentException("The confirmation contains a null line.", nameof(request));
        }

        if (request.Lines.Select(line => line.LineId).Distinct().Count() != request.Lines.Count)
        {
            throw new ArgumentException("The confirmation contains duplicate supplier invoice line IDs.", nameof(request));
        }

        // 8.176: la moneda viva de la cabecera en revisión viaja opcional; si viene, debe ser canónica.
        // 8.211-T3d: the live header currency travels optionally; only a non-ISO code is rejected
        // here. Profile-specific validity is checked inside the transaction after loading the invoice.
        if (request.Currency is not null
            && CurrencyCodeNormalizer.NormalizeToIso(request.Currency) is null)
        {
            throw new ArgumentException(
                "The supplier invoice currency must be a supported ISO 4217 code.",
                nameof(request));
        }

        if (request.AppliedRate is decimal requestedRate &&
            (requestedRate <= 0m || requestedRate > MaxInvoiceNumericValue))
        {
            throw new ArgumentException("The applied exchange rate must be positive and within the supported range.", nameof(request));
        }

        // 8.211-T3d (F3d): the profile is read once per confirm. A read failure fails closed before
        // any mutation; an unconfigured profile keeps the legacy USD/Bs.S/BCV behavior.
        var monetaryProfile = await ReadMonetaryProfileAsync(cancellationToken);

        // 8.203 (auditoría H-01): la tasa de una corrección no es autoridad del cliente. Se
        // contrasta contra la fuente del perfil dentro de la transacción, después de resolver la
        // moneda objetivo; si la fuente no está disponible se falla cerrado (no se confirma con
        // una tasa sin validar).
        // 8.182-T3 (S7): validación de la regla de redondeo del confirm. ExactMath (default) y
        // UsdPsychological operan sobre el USD recalculado; las reglas VES operan sobre el Bs.S del
        // canal y este flujo no tiene conversión viva aplicable (las facturas Bs.S renormalizan con
        // el snapshot, no con la tasa del día), por lo que se rechazan de forma explícita.
        if (!Enum.IsDefined(request.RoundingRule))
        {
            throw new ArgumentException("The rounding rule is not recognized.", nameof(request));
        }

        if (IsVesCashFriendlyRule(request.RoundingRule))
        {
            throw new ArgumentException(
                "VesCashFriendly rounding rules are not supported when confirming supplier invoices (v1); use ExactMath or UsdPsychological.",
                nameof(request));
        }

        // 8.184-T4 (S7): la regla efectiva de cada línea aprobada es line.RoundingRule ?? request.RoundingRule,
        // así que una regla VES persistida en la línea (elegida al resolverla contra el catálogo) también se
        // rechaza con el mismo contrato, ANTES de abrir la transacción (sin efectos). Se validan solo las
        // líneas aprobadas del request: las no aprobadas no participan del apply.
        var approvedLineIds = request.Lines
            .Where(line => line.IsApproved)
            .Select(line => line.LineId)
            .ToList();
        if (approvedLineIds.Count > 0)
        {
            var storedLineRules = await _context.SupplierInvoiceLines
                .AsNoTracking()
                .Where(line => line.SupplierInvoiceId == invoiceId
                    && approvedLineIds.Contains(line.Id)
                    && line.RoundingRule != null)
                .Select(line => new { line.Id, Rule = line.RoundingRule!.Value })
                .ToListAsync(cancellationToken);

            var offendingLine = storedLineRules.FirstOrDefault(line => IsVesCashFriendlyRule(line.Rule));
            if (offendingLine is not null)
            {
                throw new ArgumentException(
                    $"VesCashFriendly rounding rules are not supported when confirming supplier invoices (v1); line {offendingLine.Id} has a stored VES rule. Use ExactMath or UsdPsychological.",
                    nameof(request));
            }
        }

        SupplierInvoiceDetailDto? result = null;

        await _context.Database.CreateExecutionStrategy().ExecuteAsync(async _ =>
        {
            if (idempotency is not null)
            {
                idempotency.IsMismatch = false;
                idempotency.WasReplay = false;
                idempotency.PersistedInTransaction = false;
            }

            for (var attempt = 0; attempt < MaxConcurrencyAttempts; attempt++)
            {
                _context.ChangeTracker.Clear();

                await using var transaction = _context.Database.IsRelational()
                    ? await _context.Database.BeginTransactionAsync(cancellationToken)
                    : null;

                try
                {
                    if (transaction is not null && idempotency is not null)
                    {
                        var (handled, replay) = await TryBeginIdempotentTransactionAsync(
                            idempotency,
                            transaction,
                            statusCode: 200,
                            cancellationToken);
                        if (handled)
                        {
                            result = replay;
                            return;
                        }
                    }

                    var invoice = await _context.SupplierInvoices
                        .AsSplitQuery()
                        .Include(candidate => candidate.Lines)
                        .Include(candidate => candidate.Supplier)
                        .FirstOrDefaultAsync(candidate => candidate.Id == invoiceId, cancellationToken)
                        ?? throw new KeyNotFoundException($"Supplier invoice {invoiceId} was not found.");

                    if (invoice.Status != SupplierInvoiceStatus.Draft)
                    {
                        throw new InvalidOperationException($"Supplier invoice {invoiceId} is not a draft.");
                    }

                    var lineIds = invoice.Lines.Select(line => line.Id).ToHashSet();
                    if (request.Lines.Any(confirmation => !lineIds.Contains(confirmation.LineId)))
                    {
                        throw new ArgumentException("A confirmed line does not belong to this supplier invoice.", nameof(request));
                    }

                    // 8.172/8.176: el revisor puede ajustar la tasa y la moneda del documento durante
                    // la revisión; el confirm conmuta el snapshot del draft (moneda y/o tasa) y fuerza
                    // la renormalización de los costos aprobados con la interpretación final.
                    // 8.211-T3d (F3d): resolve the target currency and its effective snapshot rate
                    // against the profile (or the legacy USD/Bs.S contract) BEFORE mutating the
                    // invoice. A secondary validates its effective rate against the profile source.
                    var currencyResolution = await ResolveConfirmCurrencyAsync(
                        invoice,
                        request,
                        monetaryProfile,
                        cancellationToken);
                    var targetCurrency = currencyResolution.Currency;
                    var targetAppliedRate = currencyResolution.AppliedRate;
                    var interpretationChanged = !string.Equals(
                        CurrencyCodeNormalizer.NormalizeToIso(invoice.Currency),
                        CurrencyCodeNormalizer.NormalizeToIso(targetCurrency),
                        StringComparison.Ordinal);
                    var appliedRateChanged = interpretationChanged || invoice.AppliedRate != targetAppliedRate;
                    if (appliedRateChanged)
                    {
                        invoice.AppliedRate = targetAppliedRate;
                    }

                    if (!string.Equals(invoice.Currency, targetCurrency, StringComparison.Ordinal))
                    {
                        invoice.Currency = targetCurrency;
                    }

                    var confirmationsByLineId = request.Lines.ToDictionary(confirmation => confirmation.LineId);
                    var orderedLines = SupplierInvoiceApplyOrdering.OrderForApply(invoice.Lines);
                    // Lote 7: la cotización Bs.S del catálogo se recalcula una vez por confirm
                    // cuando el precio detal cambia (misma regla de techo que ProductCrud).
                    // S8: en Dual no-VES la tasa local es la del par activo (validada/manual),
                    // nunca la histórica BCV; en Dual USD/VES y legacy se conserva la BCV.
                    var todayBsSRate = currencyResolution.ValidatedProfileRate
                        ?? await ResolveActiveLocalRateAsync(monetaryProfile, cancellationToken);

                    // 8.155 (REQ-AIO-01): precargas batch antes del loop.
                    var applicableLines = orderedLines
                        .Where(line => confirmationsByLineId.TryGetValue(line.Id, out var confirmation)
                            && confirmation.IsApproved
                            && line.Status != SupplierInvoiceLineStatus.Conflict)
                        .ToList();

                    var applicableProductIds = applicableLines
                        .Where(line => line.ResolvedProductId is not null)
                        .Select(line => line.ResolvedProductId!.Value)
                        .Distinct()
                        .ToList();

                    var productsById = new Dictionary<int, Product>();
                    var placeholderProductIds = new HashSet<int>();
                    if (applicableProductIds.Count > 0)
                    {
                        productsById = await _context.Products
                            .Include(product => product.ParentProduct)
                            .Where(product => !product.IsDeleted && applicableProductIds.Contains(product.Id))
                            .ToDictionaryAsync(product => product.Id, cancellationToken);

                        if (productsById.Values.Any(product =>
                            !product.IsActive
                            || (product.ParentProduct is not null && !product.ParentProduct.IsActive)))
                        {
                            var placeholderIdsList = await _context.SupplierInvoiceLines
                                .AsNoTracking()
                                .Where(candidate => candidate.ResolvedProductId.HasValue
                                    && applicableProductIds.Contains(candidate.ResolvedProductId.Value)
                                    && candidate.MatchMethod == MatchMethod.None)
                                .Select(candidate => candidate.ResolvedProductId!.Value)
                                .Distinct()
                                .ToListAsync(cancellationToken);
                            placeholderProductIds = placeholderIdsList.ToHashSet();
                        }
                    }

                    // 8.155 (REQ-AIO-02): alias existentes del proveedor para los códigos candidatos en
                    // UNA lectura trackeada; el upsert se resuelve en memoria y se persiste con el
                    // guardado final (una sola escritura), sin cambios para el flujo de creación.
                    var candidateAliasCodes = applicableLines
                        .Where(line => !string.IsNullOrWhiteSpace(line.SupplierCode))
                        .Select(line => line.SupplierCode!.Trim())
                        .Distinct()
                        .ToList();

                    var aliasesByCode = new Dictionary<string, List<SupplierProductCode>>(StringComparer.Ordinal);
                    if (candidateAliasCodes.Count > 0)
                    {
                        // Orden por Id: si el arnés no aplica el índice único, el primer elemento es el de menor Id.
                        var existingAliases = await _context.SupplierProductCodes
                            .Where(alias => alias.SupplierId == invoice.SupplierId
                                && alias.Code != null
                                && candidateAliasCodes.Contains(alias.Code))
                            .OrderBy(alias => alias.Id)
                            .ToListAsync(cancellationToken);
                        foreach (var alias in existingAliases)
                        {
                            if (!aliasesByCode.TryGetValue(alias.Code!, out var list))
                            {
                                list = new List<SupplierProductCode>();
                                aliasesByCode[alias.Code!] = list;
                            }

                            list.Add(alias);
                        }
                    }

                    // 8.166: factores recordados por proveedor+producto para los candidatos del apply
                    // (upsert en memoria; se persiste con el guardado final de la transacción).
                    var factorsByProductId = new Dictionary<int, SupplierProductFactor>();
                    if (applicableProductIds.Count > 0)
                    {
                        var existingFactors = await _context.SupplierProductFactors
                            .Where(factor => factor.SupplierId == invoice.SupplierId
                                && applicableProductIds.Contains(factor.ProductId))
                            .ToListAsync(cancellationToken);
                        foreach (var factor in existingFactors)
                        {
                            factorsByProductId.TryAdd(factor.ProductId, factor);
                        }
                    }

                    var aliasPlan = new Dictionary<string, int>(StringComparer.Ordinal);
                    var multiProductAliasPlan = new Dictionary<string, List<int>>(StringComparer.Ordinal);
                    var parentsToPropagate = new Dictionary<int, Product>();
                    foreach (var line in orderedLines)
                    {
                        if (!confirmationsByLineId.TryGetValue(line.Id, out var confirmation))
                        {
                            line.IsApproved = false;
                            continue;
                        }

                        line.IsApproved = confirmation.IsApproved;
                        if (!confirmation.IsApproved)
                        {
                            continue;
                        }

                        ValidateApprovedLine(line, confirmation);
                        line.MarginRetailOverride = confirmation.MarginRetailOverride;
                        line.MarginWholesaleOverride = confirmation.MarginWholesaleOverride;
                        if (line.Status == SupplierInvoiceLineStatus.Conflict || line.ResolvedProductId is not int productId)
                        {
                            continue;
                        }

                        ApplyCorrections(line, invoice, confirmation);
                        ApplyConversionFactor(line, invoice, confirmation, appliedRateChanged);
                        if (!productsById.TryGetValue(productId, out var product))
                        {
                            throw new KeyNotFoundException($"Product {productId} was not found or has been deleted.");
                        }

                        // 8.184-T4 (S7): precedencia línea ?? factura — la regla persistida al
                        // resolver la línea contra el catálogo pisa la regla elegida en el confirm.
                        // Lote 7: una corrección del revisor puede volver el costo 0 después de
                        // ValidateApprovedLine; se revalida antes de tocar stock/costos.
                        EnsurePositiveUnitCost(line);
                        ValidateInventoriableProduct(product, line);
                        ApplyApprovedLine(
                            invoice.Id,
                            line,
                            product,
                            confirmation,
                            line.RoundingRule ?? request.RoundingRule,
                            todayBsSRate,
                            placeholderProductIds,
                            parentsToPropagate);
                        // 8.166: aprende/actualiza el factor caja→unidad por proveedor+producto.
                        UpdateRememberedFactor(factorsByProductId, invoice.SupplierId, productId, line.ConversionFactor);
                        if (!string.IsNullOrWhiteSpace(line.SupplierCode))
                        {
                            var normalizedCode = line.SupplierCode.Trim();
                            if (line.MatchMethod == MatchMethod.SupplierCode)
                            {
                                if (!multiProductAliasPlan.TryGetValue(normalizedCode, out var multiProductIds))
                                {
                                    multiProductIds = new List<int>();
                                    multiProductAliasPlan[normalizedCode] = multiProductIds;
                                }

                                if (!multiProductIds.Contains(productId))
                                {
                                    multiProductIds.Add(productId);
                                }
                            }
                            else
                            {
                                // 8.146-S5/D8: aprendizaje de alias dentro de la misma transacción;
                                // el rollback del confirm no deja cambios de alias.
                                aliasPlan[normalizedCode] = productId;
                            }
                        }
                    }

                    foreach (var aliasPlanEntry in aliasPlan.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                    {
                        if (aliasesByCode.TryGetValue(aliasPlanEntry.Key, out var existingList) && existingList.Count > 0)
                        {
                            var alias = existingList[0];
                            if (alias.ProductId != aliasPlanEntry.Value)
                            {
                                alias.ProductId = aliasPlanEntry.Value;
                            }
                        }
                        else
                        {
                            _context.SupplierProductCodes.Add(new SupplierProductCode
                            {
                                SupplierId = invoice.SupplierId,
                                Code = aliasPlanEntry.Key,
                                ProductId = aliasPlanEntry.Value
                            });
                        }
                    }

                    foreach (var multiAliasEntry in multiProductAliasPlan.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                    {
                        aliasesByCode.TryGetValue(multiAliasEntry.Key, out var existingList);
                        foreach (var targetProductId in multiAliasEntry.Value)
                        {
                            if (existingList is not null && existingList.Any(alias => alias.ProductId == targetProductId))
                            {
                                continue;
                            }

                            var createdAlias = new SupplierProductCode
                            {
                                SupplierId = invoice.SupplierId,
                                Code = multiAliasEntry.Key,
                                ProductId = targetProductId
                            };
                            _context.SupplierProductCodes.Add(createdAlias);
                            existingList ??= new List<SupplierProductCode>();
                            aliasesByCode[multiAliasEntry.Key] = existingList;
                            existingList.Add(createdAlias);
                        }
                    }

                    // 8.167: recuerda la moneda facturada por el proveedor (prefijo de la próxima factura).
                    if (invoice.Supplier is not null
                        && !string.Equals(invoice.Supplier.InvoiceCurrency, invoice.Currency, StringComparison.Ordinal))
                    {
                        invoice.Supplier.InvoiceCurrency = invoice.Currency;
                        invoice.Supplier.UpdatedAt = DateTime.UtcNow;
                    }

                    var propagatedVariants = parentsToPropagate.Count > 0
                        ? await PropagateSharedPricesToVariantsBatchAsync(parentsToPropagate, cancellationToken)
                        : [];

                    invoice.Status = SupplierInvoiceStatus.Applied;
                    invoice.AppliedAt = DateTime.UtcNow;
                    await _context.SaveChangesAsync(cancellationToken);

                    var detailDto = ToDetailDto(invoice);
                    if (transaction is not null)
                    {
                        if (idempotency is not null)
                        {
                            await CompleteSupplierInvoiceIdempotencyAsync(
                                idempotency,
                                detailDto,
                                statusCode: 200,
                                cancellationToken);
                        }

                        await transaction.CommitAsync(cancellationToken);
                        if (idempotency is not null)
                        {
                            idempotency.PersistedInTransaction = true;
                        }
                    }

                    InvalidateProductCache(productsById.Values
                        .Concat(productsById.Values
                            .Where(product => product.ParentProduct is not null)
                            .Select(product => product.ParentProduct!))
                        .Concat(propagatedVariants));
                    _logger.LogInformation(
                        "Confirmed supplier invoice {InvoiceId} for supplier {SupplierId} ({ApprovedCount} approved lines).",
                        invoice.Id,
                        invoice.SupplierId,
                        applicableLines.Count);

                    result = detailDto;
                    return;
                }
                catch (Exception ex) when (transaction is not null && idempotency is not null && IsSupplierInvoiceIdempotencyUniqueViolation(ex))
                {
                    var (handled, replay) = await TryResolveIdempotencyCollisionAsync(idempotency, transaction);
                    if (handled)
                    {
                        result = replay;
                        return;
                    }

                    throw;
                }
                catch (DbUpdateConcurrencyException exception) when (
                    attempt + 1 < MaxConcurrencyAttempts && exception.Entries.Any(entry => entry.Entity is Product))
                {
                    if (transaction is not null)
                    {
                        await transaction.RollbackAsync(CancellationToken.None);
                    }

                    _context.ChangeTracker.Clear();
                    _logger.LogWarning(
                        exception,
                        "Optimistic concurrency conflict applying supplier invoice {InvoiceId} (attempt {Attempt}/{MaxAttempts}).",
                        invoiceId,
                        attempt + 1,
                        MaxConcurrencyAttempts);
                    await Task.Delay(25 * (attempt + 1), cancellationToken);
                }
                catch
                {
                    if (transaction is not null)
                    {
                        await transaction.RollbackAsync(CancellationToken.None);
                    }
                    else
                    {
                        _context.ChangeTracker.Clear();
                    }

                    throw;
                }
            }

            throw new InvalidOperationException("8.155/W1: el bucle de retry del apply salió sin resultado.");
        }, cancellationToken);

        if (idempotency?.IsMismatch == true)
        {
            throw new InvalidOperationException(SupplierInvoiceStageIdempotency.PayloadMismatchMessage);
        }

        return result!;
    }

    /// <summary>8.184-T4 (S7): las reglas VES operan sobre el Bs.S y no están soportadas en el confirm (v1).</summary>
    private static bool IsVesCashFriendlyRule(RoundingRuleType rule) =>
        rule is RoundingRuleType.VesCashFriendlyInteger
            or RoundingRuleType.VesCashFriendlyStep5
            or RoundingRuleType.VesCashFriendlyStep10;

    private void ApplyApprovedLine(
        int invoiceId,
        SupplierInvoiceLine line,
        Product product,
        ConfirmLineDto confirmation,
        RoundingRuleType roundingRule,
        decimal todayBsSRate,
        HashSet<int> placeholderProductIds,
        Dictionary<int, Product> parentsToPropagate)
    {
        // SRE-09 / Lote 7: una variante con stock compartido incrementa el stock del padre y su
        // costo se expresa en unidades base del padre (costo del paquete / factor de la variante).
        var sharedParent = product.ParentProduct is { IsDeleted: false, IsStockShared: true } parent
            ? parent
            : null;
        var sharesParentPricing = sharedParent is not null && !sharedParent.HasIndependentPricing;
        var pricingSource = sharesParentPricing ? sharedParent! : product;

        var retailMargin = confirmation.MarginRetailOverride ?? pricingSource.ProfitMarginRetail;
        var wholesaleMargin = confirmation.MarginWholesaleOverride
            ?? (pricingSource.HasWholesale ? pricingSource.ProfitMarginWholesale : retailMargin);
        var enableWholesale = pricingSource.HasWholesale
            || (confirmation.MarginWholesaleOverride.HasValue
                && confirmation.MarginWholesaleOverride.Value != retailMargin);

        var appliedQuantity = line.Quantity * line.ConversionFactor;
        var movementUnitCost = line.UnitCostUSD;
        if (sharedParent is not null)
        {
            appliedQuantity = InventoryService.ApplyConversion(appliedQuantity, product.ConversionFactor, false);
            movementUnitCost = DivideUnitCost(line.UnitCostUSD, product.ConversionFactor);
        }

        if (!string.IsNullOrWhiteSpace(confirmation.Name)
            && !string.IsNullOrWhiteSpace(line.Name)
            && line.OldCostPriceUSD == 0m
            && line.OldStockQuantity == 0m)
        {
            product.Name = line.Name;
        }

        if (sharedParent is null)
        {
            ApplyWeightedAverageCost(product, movementUnitCost, appliedQuantity);
        }
        else if (!sharedParent.HasIndependentPricing)
        {
            // Con precios compartidos el padre centraliza WAC, precios y costo base de las variantes.
            ApplyWeightedAverageCost(sharedParent, movementUnitCost, appliedQuantity);
        }
        else
        {
            // Con precios independientes la variante conserva su costo por paquete y el padre el WAC base.
            var roundedPackCost = Math.Round(line.UnitCostUSD, 4, MidpointRounding.AwayFromZero);
            product.Cost = roundedPackCost;
            product.CostPriceUSD = roundedPackCost;
            product.UpdatedAt = DateTime.UtcNow;
            ApplyWeightedAverageCost(sharedParent, movementUnitCost, appliedQuantity);
        }

        // 8.182-T3 (S7): precios finales de la línea (redondeo del confirm + salvaguarda Detal/Mayor).
        // 8.183 (R3): los márgenes persistidos son SIEMPRE los del revisor/operados (verbatim); el
        // redondeo solo mueve precios. Con ExactMath = flujo vigente byte a byte.
        // Lote 7: con precios compartidos el dueño del pricing es el padre; la variante solo espeja.
        var pricingTarget = sharesParentPricing ? sharedParent! : product;
        var pricingCost = sharesParentPricing ? movementUnitCost : line.UnitCostUSD;
        var pricing = ResolveApprovedLinePricing(
            pricingCost,
            retailMargin,
            wholesaleMargin,
            enableWholesale,
            roundingRule);
        pricingTarget.ProfitMarginRetail = pricing.RetailMargin;
        pricingTarget.ProfitMarginWholesale = pricing.WholesaleMargin;
        // Legacy: ProfitPercentage espeja el margen retail del revisor (nunca el efectivo del redondeo).
        pricingTarget.ProfitPercentage = pricing.RetailMargin;
        pricingTarget.PriceRetailUSD = pricing.RetailPrice;
        pricingTarget.PriceUSD = pricing.RetailPrice;
        pricingTarget.PriceWholesaleUSD = pricing.WholesalePrice;
        pricingTarget.HasWholesale = enableWholesale;
        var isInvoicePlaceholder = line.MatchMethod == MatchMethod.None
            || placeholderProductIds.Contains(pricingTarget.Id);
        if (isInvoicePlaceholder
            && !pricingTarget.IsActive
            && !pricingTarget.IsDeleted
            && pricingTarget.PriceRetailUSD > 0m
            && line.OldCostPriceUSD == 0m
            && line.OldStockQuantity == 0m)
        {
            pricingTarget.IsActive = true;
        }
        // Lote 7: el precio etiquetado en Bs.S se deriva del nuevo detal con la tasa vigente
        // (misma regla de techo del catálogo); sin tasa se conserva el valor previo.
        if (todayBsSRate > 0m)
        {
            pricingTarget.PriceBsS = PricingCalculator.ToBsSCeiling(pricing.RetailPrice, todayBsSRate);
        }
        pricingTarget.UpdatedAt = DateTime.UtcNow;
        line.SuggestedRetailPriceUSD = pricingTarget.PriceRetailUSD;
        line.SuggestedWholesalePriceUSD = pricingTarget.PriceWholesaleUSD;

        var shouldPropagateToVariants = sharesParentPricing
            || (sharedParent is null
                && product.IsGroupHeader
                && product.IsStockShared
                && !product.HasIndependentPricing);
        if (shouldPropagateToVariants)
        {
            var propagationParent = sharedParent ?? product;
            parentsToPropagate[propagationParent.Id] = propagationParent;
        }

        if (appliedQuantity > 0m)
        {
            var stockTarget = sharedParent ?? product;
            stockTarget.StockQuantity += appliedQuantity;
            stockTarget.UpdatedAt = DateTime.UtcNow;

            var movement = new StockMovement
            {
                Product = stockTarget,
                ProductId = stockTarget.Id,
                QuantityChange = appliedQuantity,
                NewStockLevel = stockTarget.StockQuantity,
                Reason = $"Supplier invoice {invoiceId} applied",
                MovementDate = DateTime.UtcNow,
                UserId = _currentUserService?.UserId,
                // 8.177-T1: entrada por factura proveedor = Importación / Entrada por Compra, con
                // referencia cruzada a la factura y costo unitario renormalizado de la línea
                // (snapshot Currency/AppliedRate de la factura, nunca la tasa BCV vigente).
                OriginType = StockMovementOriginType.Import,
                ReasonCode = StockMovementReason.PurchaseEntry,
                SupplierInvoiceId = invoiceId,
                UnitCostUSD = movementUnitCost
            };
            _context.StockMovements.Add(movement);
        }
    }

    /// <summary>
    /// Lote 7: WAC de 4 decimales. Si no hay stock/costo previo válido, el costo entrante manda.
    /// </summary>
    private static void ApplyWeightedAverageCost(Product target, decimal incomingUnitCost, decimal appliedQuantity)
    {
        var oldStock = target.StockQuantity;
        var oldCost = target.CostPriceUSD;
        var newCost = oldStock > 0m && appliedQuantity > 0m && oldCost > 0m
            ? Math.Round(
                ((oldStock * oldCost) + (appliedQuantity * incomingUnitCost)) / (oldStock + appliedQuantity),
                4,
                MidpointRounding.AwayFromZero)
            : Math.Round(incomingUnitCost, 4, MidpointRounding.AwayFromZero);

        target.CostPriceUSD = newCost;
        target.Cost = newCost;
        target.UpdatedAt = DateTime.UtcNow;
    }

    private static decimal DivideUnitCost(decimal unitCost, decimal conversionFactor) =>
        conversionFactor <= 0m || conversionFactor == 1m
            ? unitCost
            : Math.Round(unitCost / conversionFactor, 4, MidpointRounding.AwayFromZero);

    /// <summary>
    /// Lote 7 / Round 5 #2: con precios compartidos el padre es la autoridad; propaga en un único
    /// lote al cierre del bucle los precios y el costo base final de cada padre a sus variantes.
    /// </summary>
    private async Task<List<Product>> PropagateSharedPricesToVariantsBatchAsync(
        Dictionary<int, Product> parentsToPropagate,
        CancellationToken cancellationToken)
    {
        var parentIds = parentsToPropagate.Keys.ToList();
        var variantsToUpdate = await _context.Products
            .Where(candidate => candidate.ParentProductId.HasValue
                && parentIds.Contains(candidate.ParentProductId.Value)
                && !candidate.IsDeleted)
            .ToListAsync(cancellationToken);

        var now = DateTime.UtcNow;
        foreach (var variant in variantsToUpdate)
        {
            if (!variant.ParentProductId.HasValue
                || !parentsToPropagate.TryGetValue(variant.ParentProductId.Value, out var parent))
            {
                continue;
            }

            variant.CostPriceUSD = parent.CostPriceUSD;
            variant.Cost = parent.Cost;
            variant.PriceRetailUSD = parent.PriceRetailUSD;
            variant.PriceWholesaleUSD = parent.PriceWholesaleUSD;
            variant.ProfitMarginRetail = parent.ProfitMarginRetail;
            variant.ProfitMarginWholesale = parent.ProfitMarginWholesale;
            variant.HasWholesale = parent.HasWholesale;
            variant.MinWholesaleQuantity = parent.MinWholesaleQuantity;
            variant.PriceUSD = parent.PriceRetailUSD;
            variant.PriceBsS = parent.PriceBsS;
            variant.ProfitPercentage = parent.ProfitMarginRetail;
            variant.UpdatedAt = now;
        }

        return variantsToUpdate;
    }

    private static void EnsurePositiveUnitCost(SupplierInvoiceLine line)
    {
        if (line.UnitCostUSD <= 0m)
        {
            throw new ArgumentException(
                "Approved supplier invoice unit cost must be greater than zero.",
                nameof(line));
        }
    }

    private static void ValidateInventoriableProduct(Product product, SupplierInvoiceLine line)
    {
        if (product.IsCashAdvance)
        {
            throw new ArgumentException(
                $"Supplier invoice line {line.Id} is linked to a cash advance product, which cannot receive inventory.",
                nameof(line));
        }

        if (product.IsGroupHeader && (!product.IsStockShared || product.HasIndependentPricing))
        {
            throw new ArgumentException(
                $"Supplier invoice line {line.Id} is linked to a non-inventoriable group header product.",
                nameof(line));
        }
    }

    // 8.183 (R3): el margen efectivo del redondeo NUNCA se persiste ni se recalcula al confirmar:
    // los márgenes de la entidad son los del revisor/operados (verbatim). La regla y la salvaguarda
    // Detal/Mayor solo mueven PRECIOS.

    /// <summary>
    /// 8.182-T3 (S7) / 8.183 (R3) / 8.184-T4 (S7): resuelve los precios finales de una línea
    /// aprobada a partir de la regla EFECTIVA (línea ?? factura — la precedencia la resuelve el
    /// llamador). Los matemáticos usan el techo vigente (RoundPriceUp, 8.104); la regla de redondeo
    /// y la salvaguarda Detal/Mayor solo mueven PRECIOS — los márgenes devueltos son verbatim los
    /// del revisor (el margen efectivo del redondeo no se persiste: raíz del Efecto Trinquete
    /// corregida en 8.183). Con ExactMath el resultado es idéntico al flujo actual. El piso de
    /// margen no aplica en facturas v1 (el margen del revisor manda): enforceFloor = false.
    /// </summary>
    private static (decimal RetailPrice, decimal WholesalePrice, decimal RetailMargin, decimal WholesaleMargin) ResolveApprovedLinePricing(
        decimal unitCostUsd,
        decimal retailMargin,
        decimal wholesaleMargin,
        bool hasWholesale,
        RoundingRuleType roundingRule)
    {
        var retailMath = PricingCalculator.RoundPriceUp(unitCostUsd * (1m + retailMargin / 100m));
        var wholesaleMath = PricingCalculator.RoundPriceUp(unitCostUsd * (1m + wholesaleMargin / 100m));
        if (roundingRule == RoundingRuleType.ExactMath)
        {
            return (retailMath, wholesaleMath, retailMargin, wholesaleMargin);
        }

        var retailRounding = PricingRoundingPolicy.Round(retailMath, roundingRule, unitCostUsd, null, false);
        var wholesaleRounding = PricingRoundingPolicy.Round(wholesaleMath, roundingRule, unitCostUsd, null, false);
        var retailMoved = retailRounding.RoundedValue != retailMath;
        var wholesaleMoved = wholesaleRounding.RoundedValue != wholesaleMath;

        var guard = ApplyWholesaleCollisionGuard(
            retailRounding.RoundedValue,
            wholesaleRounding.RoundedValue,
            unitCostUsd,
            roundingRule,
            hasWholesale,
            retailMoved || wholesaleMoved);
        if (!guard.Held)
        {
            // Degradación determinista: la línea vuelve a los matemáticos con los márgenes del
            // revisor intactos (el confirm nunca se rompe por la política de redondeo).
            return (retailMath, wholesaleMath, retailMargin, wholesaleMargin);
        }

        // 8.183 (R3): los márgenes del revisor viajan verbatim; la regla —o la salvaguarda, que puede
        // bajar el precio al mayor— solo afecta a los precios del canal.
        return (retailRounding.RoundedValue, guard.WholesalePrice, retailMargin, wholesaleMargin);
    }

    /// <summary>
    /// 8.182-T3 (S7): salvaguarda Detal/Mayor (mismo patrón que el motor bulk). Si el Mayor
    /// redondeado queda ≥ al Detal redondeado se baja al escalón inmediato inferior siempre que
    /// quede por encima del costo; Held = false cuando el invariante no puede mantenerse (la línea
    /// degrada a sin redondeo). Sin mayor habilitado o sin movimiento de la regla no interviene.
    /// </summary>
    private static (decimal WholesalePrice, bool Held, bool Lowered) ApplyWholesaleCollisionGuard(
        decimal retailPrice,
        decimal wholesalePrice,
        decimal unitCostUsd,
        RoundingRuleType roundingRule,
        bool hasWholesale,
        bool anyChannelMoved)
    {
        if (!hasWholesale || !anyChannelMoved || wholesalePrice < retailPrice)
        {
            return (wholesalePrice, true, false);
        }

        var lowered = PricingRoundingPolicy.FindLowerStep(wholesalePrice, roundingRule);
        return lowered is > 0m && (unitCostUsd <= 0m || lowered.Value > unitCostUsd)
            ? (lowered.Value, true, true)
            : (wholesalePrice, false, false);
    }

    /// <summary>
    /// 8.211-T3d (F3d): resolves the final document currency and snapshot rate for the confirm.
    /// Single accepts only its primary (identity rate); Dual accepts the primary (identity) or the
    /// secondary (positive rate validated against the profile source); no configured profile keeps
    /// the historical USD/Bs.S contract. A target primary/USD always forces rate 1.
    /// </summary>
    private async Task<(string Currency, decimal AppliedRate, decimal? ValidatedProfileRate)> ResolveConfirmCurrencyAsync(
        SupplierInvoice invoice,
        ConfirmSupplierInvoiceRequestDto request,
        MonetaryProfileDto? profile,
        CancellationToken cancellationToken)
    {
        var targetIso = CurrencyCodeNormalizer.NormalizeToIso(request.Currency ?? invoice.Currency)
            ?? throw new ArgumentException(
                "The supplier invoice currency is not a supported ISO 4217 code.",
                nameof(request));

        if (profile is null)
        {
            return await ResolveLegacyConfirmCurrencyAsync(invoice, request, targetIso, cancellationToken);
        }

        var primaryIso = CurrencyCodeNormalizer.NormalizeToIso(profile.PrimaryCurrencyCode)
            ?? throw new InvalidOperationException("The active monetary profile has an invalid primary currency.");

        if (profile.Mode == MonetaryMode.Single)
        {
            if (!string.Equals(targetIso, primaryIso, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"The supplier invoice currency must be {ToPresentationCurrency(primaryIso)} for the active monetary profile.",
                    nameof(request));
            }

            // Single is an identity regime: any request rate is ignored and the snapshot stays 1.
            return (ToPresentationCurrency(primaryIso), 1m, null);
        }

        var secondaryIso = CurrencyCodeNormalizer.NormalizeToIso(profile.SecondaryCurrencyCode)
            ?? throw new InvalidOperationException("The active monetary profile has no valid secondary currency.");

        if (string.Equals(targetIso, primaryIso, StringComparison.Ordinal))
        {
            return (ToPresentationCurrency(primaryIso), 1m, null);
        }

        if (!string.Equals(targetIso, secondaryIso, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"The supplier invoice currency must be {ToPresentationCurrency(primaryIso)} or {ToPresentationCurrency(secondaryIso)} for the active monetary profile.",
                nameof(request));
        }

        var presentation = ToPresentationCurrency(secondaryIso);
        var currencyChanged = !string.Equals(
            CurrencyCodeNormalizer.NormalizeToIso(invoice.Currency),
            targetIso,
            StringComparison.Ordinal);
        var appliedRate = request.AppliedRate is decimal overrideRate
            ? PricingCalculator.RoundExchangeRate(overrideRate, PricingCalculator.RateSnapshotDecimals)
            : currencyChanged
                ? throw new ArgumentException(GetSecondaryRateRequiredMessage(presentation), nameof(request))
                : PricingCalculator.RoundExchangeRate(invoice.AppliedRate, PricingCalculator.RateSnapshotDecimals);

        if (appliedRate <= 0m)
        {
            throw new ArgumentException(GetSecondaryRateRequiredMessage(presentation), nameof(request));
        }

        // 8.211-T3d: a Dual secondary validates its effective rate against the profile source:
        // VES stays on BCV, the other secondaries use the exact daily manual pair (fail-closed).
        var validatedProfileRate = await ValidateSecondaryRateAgainstProfileAsync(
            appliedRate,
            primaryIso,
            secondaryIso,
            cancellationToken);

        return (presentation, appliedRate, validatedProfileRate);
    }

    /// <summary>
    /// 8.211-T3d (F3d): legacy/no-profile confirm. USD keeps rate 1; Bs.S (VES aliases included)
    /// requires a positive rate and keeps the historical BCV ±10% validation only when the client
    /// sends a correction (the staged snapshot was already accepted at creation time).
    /// </summary>
    private async Task<(string Currency, decimal AppliedRate, decimal? ValidatedProfileRate)> ResolveLegacyConfirmCurrencyAsync(
        SupplierInvoice invoice,
        ConfirmSupplierInvoiceRequestDto request,
        string targetIso,
        CancellationToken cancellationToken)
    {
        if (string.Equals(targetIso, CurrencyCodes.Usd, StringComparison.Ordinal))
        {
            return (CurrencyCodes.Usd, 1m, null);
        }

        if (!string.Equals(targetIso, "VES", StringComparison.Ordinal))
        {
            throw new ArgumentException("The supplier invoice currency must be USD or Bs.S.", nameof(request));
        }

        var currencyChanged = !string.Equals(
            CurrencyCodeNormalizer.NormalizeToIso(invoice.Currency),
            targetIso,
            StringComparison.Ordinal);
        var appliedRate = request.AppliedRate is decimal overrideRate
            ? PricingCalculator.RoundExchangeRate(overrideRate, PricingCalculator.RateSnapshotDecimals)
            : currencyChanged
                ? throw new ArgumentException(GetSecondaryRateRequiredMessage(CurrencyCodes.BsS), nameof(request))
                : PricingCalculator.RoundExchangeRate(invoice.AppliedRate, PricingCalculator.RateSnapshotDecimals);

        if (appliedRate <= 0m)
        {
            throw new ArgumentException(GetSecondaryRateRequiredMessage(CurrencyCodes.BsS), nameof(request));
        }

        if (request.AppliedRate is not null)
        {
            await ValidateRequestedRateAgainstOfficialAsync(appliedRate, cancellationToken);
        }

        return (CurrencyCodes.BsS, appliedRate, null);
    }

    /// <summary>
    /// 8.211-T3d (F3d): Dual VES keeps BCV; COP/MXN/EUR resolve the exact daily manual pair.
    /// A missing service or quote fails closed, and the 18,4 invoice rate is compared with the
    /// same ±10% tolerance as BCV.
    /// </summary>
    private async Task<decimal?> ValidateSecondaryRateAgainstProfileAsync(
        decimal effectiveRate,
        string primaryIso,
        string secondaryIso,
        CancellationToken cancellationToken)
    {
        if (string.Equals(secondaryIso, "VES", StringComparison.Ordinal))
        {
            await ValidateRequestedRateAgainstOfficialAsync(effectiveRate, cancellationToken);
            return null;
        }

        if (_currencyRateService is null)
        {
            throw new InvalidOperationException(
                $"No hay servicio de tasas manuales configurado para el par {primaryIso}/{secondaryIso}.");
        }

        CurrencyRateQuote quote;
        try
        {
            quote = await _currencyRateService.GetRateAsync(
                primaryIso,
                secondaryIso,
                null,
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "[SupplierInvoice] No se pudo obtener la tasa manual del par {Pair} para validar el confirm.",
                $"{primaryIso}/{secondaryIso}");
            throw new InvalidOperationException(
                $"No se pudo validar la tasa de la factura contra la tasa manual del par {primaryIso}/{secondaryIso}. Verifique la cotización manual del día.",
                ex);
        }

        var officialRate = PricingCalculator.RoundExchangeRate(
            quote.Rate,
            PricingCalculator.RateSnapshotDecimals);
        if (officialRate <= 0m)
        {
            throw new InvalidOperationException(
                $"No hay una tasa manual del día registrada para validar la tasa de la factura (par {primaryIso}/{secondaryIso}).");
        }

        decimal deviation = Math.Abs(effectiveRate - officialRate) / officialRate;
        if (deviation > MaxConfirmRateDeviation)
        {
            throw new ArgumentException(
                $"La tasa {effectiveRate:0.####} excede ±{MaxConfirmRateDeviation:P0} de la tasa manual del par {primaryIso}/{secondaryIso} ({officialRate:0.####}). " +
                "Corrija la tasa o solicite autorización antes de confirmar la factura.",
                nameof(effectiveRate));
        }

        return officialRate;
    }

    /// <summary>
    /// S8: tasa local del catálogo según el perfil activo. Dual no-VES resuelve el par manual
    /// del día; cualquier otro régimen conserva la histórica BCV. Sin fuente disponible devuelve
    /// 0 y el confirm conserva el PriceBsS previo (la validación de la factura ya es fail-closed).
    /// </summary>
    private async Task<decimal> ResolveActiveLocalRateAsync(
        MonetaryProfileDto? profile,
        CancellationToken cancellationToken)
    {
        if (profile is null || profile.Mode != MonetaryMode.Dual)
        {
            return await GetCurrentBsSRateAsync(cancellationToken);
        }

        var primaryIso = CurrencyCodeNormalizer.NormalizeToIso(profile.PrimaryCurrencyCode);
        var secondaryIso = CurrencyCodeNormalizer.NormalizeToIso(profile.SecondaryCurrencyCode);
        if (primaryIso is null || secondaryIso is null
            || string.Equals(secondaryIso, "VES", StringComparison.Ordinal))
        {
            return await GetCurrentBsSRateAsync(cancellationToken);
        }

        if (_currencyRateService is null)
        {
            return 0m;
        }

        try
        {
            var quote = await _currencyRateService.GetRateAsync(primaryIso, secondaryIso, null, cancellationToken);
            return quote.Rate > 0m
                ? PricingCalculator.RoundExchangeRate(quote.Rate, PricingCalculator.RateSnapshotDecimals)
                : 0m;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "[SupplierInvoice] No se pudo obtener la tasa manual del par {Pair} para el precio local del catálogo.",
                $"{primaryIso}/{secondaryIso}");
            return 0m;
        }
    }

    /// <summary>
    /// Lote 7: tasa Bs.S vigente para recalcular el precio etiquetado del catálogo. Sin tasa
    /// registrada devuelve 0 y el confirm conserva el PriceBsS previo. No invoca _rateProvider
    /// para no alterar la semántica de validación BCV en facturas USD o pruebas con mocks estrictos.
    /// </summary>
    private async Task<decimal> GetCurrentBsSRateAsync(CancellationToken cancellationToken)
    {
        var today = TimeZoneHelper.GetVenezuelaDate();
        var rate = await _context.ExchangeRateHistory
            .AsNoTracking()
            .Where(record => record.Date <= today && record.Rate > 0m)
            .OrderByDescending(record => record.Date)
            .Select(record => record.Rate)
            .FirstOrDefaultAsync(cancellationToken);

        return rate > 0m ? PricingCalculator.RoundExchangeRateCeiling(rate) : 0m;
    }

    private static string GetSecondaryRateRequiredMessage(string presentationCurrency) =>
        $"An applied exchange rate greater than zero is required for supplier invoices in {presentationCurrency}.";

    /// <summary>
    /// 8.203: una corrección de tasa solo se admite dentro de ±10% de la tasa oficial del día.
    /// Sin proveedor (tests directos/legacy) se conserva el contrato previo; en DI de producción
    /// el proveedor siempre está registrado.
    /// </summary>
    private async Task ValidateRequestedRateAgainstOfficialAsync(
        decimal requestedRate,
        CancellationToken cancellationToken)
    {
        if (_rateProvider is null)
        {
            return;
        }

        decimal officialRate;
        try
        {
            officialRate = await _rateProvider.GetEffectiveTodayRateAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[SupplierInvoice] No se pudo obtener la tasa oficial para validar el confirm de la factura.");
            throw new InvalidOperationException(
                "No se pudo validar la tasa de la factura contra la tasa oficial del día. Reintente cuando la tasa esté disponible.",
                ex);
        }

        if (officialRate <= 0m)
        {
            throw new InvalidOperationException(
                "No hay una tasa oficial del día registrada para validar la tasa de la factura.");
        }

        decimal deviation = Math.Abs(requestedRate - officialRate) / officialRate;
        if (deviation > MaxConfirmRateDeviation)
        {
            throw new ArgumentException(
                $"La tasa {requestedRate:0.####} excede ±{MaxConfirmRateDeviation:P0} de la tasa oficial del día ({officialRate:0.####}). " +
                "Corrija la tasa o solicite autorización antes de confirmar la factura.",
                nameof(requestedRate));
        }
    }

    private static void ValidateApprovedLine(SupplierInvoiceLine line, ConfirmLineDto confirmation)
    {
        // Lote 7: un costo 0 no puede borrar el costo/precios del producto (línea promocional o
        // error de carga). El chequeo positivo vive tras las correcciones (antes de tocar
        // stock/costos) para que una corrección del revisor pueda rescatar una línea en 0.
        if (line.UnitCostUSD > MaxInvoiceNumericValue)
        {
            throw new ArgumentException("Approved supplier invoice unit cost exceeds the maximum supported value.", nameof(line));
        }

        if (line.Quantity < 0m)
        {
            throw new ArgumentException("Approved supplier invoice quantity cannot be negative.", nameof(line));
        }

        if (line.Quantity > MaxInvoiceNumericValue)
        {
            throw new ArgumentException("Approved supplier invoice quantity exceeds the maximum supported value.", nameof(line));
        }

        if (confirmation.MarginRetailOverride is < 0m || confirmation.MarginWholesaleOverride is < 0m)
        {
            throw new ArgumentException("Approved supplier invoice margin overrides cannot be negative.", nameof(confirmation));
        }

        if (confirmation.MarginRetailOverride > MaxMarginOverrideValue ||
            confirmation.MarginWholesaleOverride > MaxMarginOverrideValue)
        {
            throw new ArgumentException("Approved supplier invoice margin overrides exceed the maximum supported value.", nameof(confirmation));
        }

        // 8.165: el factor de conversión caja→unidad es un divisor: debe ser positivo y acotado.
        if (confirmation.ConversionFactor is decimal conversionFactor &&
            (conversionFactor <= 0m || conversionFactor > 10000m))
        {
            throw new ArgumentException("The conversion factor must be positive (0 < factor <= 10000).", nameof(confirmation));
        }
    }

    /// <summary>
    /// 8.147-T7b/S6: correcciones del revisor sobre campos OCR verificados contra la imagen.
    /// Solo datos: no re-clasifica ni re-matchea (la línea ya está resuelta) y ApplyApprovedLineAsync
    /// consume Quantity/UnitCostUSD corregidos. El costo documental se renormaliza con el snapshot
    /// de la factura (Currency/AppliedRate), nunca con la tasa BCV vigente. Todos los rechazos se
    /// validan antes de mutar la línea.
    /// </summary>
    private static void ApplyCorrections(
        SupplierInvoiceLine line,
        SupplierInvoice invoice,
        ConfirmLineDto confirmation)
    {
        var correctedName = confirmation.Name?.Trim();
        if (confirmation.Name is not null && string.IsNullOrEmpty(correctedName))
        {
            throw new ArgumentException("The corrected product name cannot be blank.");
        }

        if (correctedName is { Length: > 100 })
        {
            throw new ArgumentException("The corrected product name cannot exceed 100 characters.");
        }

        if (confirmation.Quantity is < 0m)
        {
            throw new ArgumentException("The corrected quantity cannot be negative.");
        }

        if (confirmation.Quantity > MaxInvoiceNumericValue)
        {
            throw new ArgumentException("The corrected quantity exceeds the maximum supported value.");
        }

        if (confirmation.UnitCostDocument is < 0m)
        {
            throw new ArgumentException("The corrected unit cost cannot be negative.");
        }

        if (confirmation.UnitCostDocument > MaxInvoiceNumericValue)
        {
            throw new ArgumentException("The corrected unit cost exceeds the maximum supported value.");
        }

        if (correctedName is not null)
        {
            line.Name = correctedName;
            // El campo fue verificado/corregido por el revisor: su confianza OCR deja de aplicar.
            line.OcrNameConfidence = null;
        }

        if (confirmation.Quantity is decimal correctedQuantity)
        {
            line.Quantity = correctedQuantity;
            line.OcrQuantityConfidence = null;
        }

        if (confirmation.UnitCostDocument is decimal correctedUnitCostDocument)
        {
            line.UnitCostDocument = correctedUnitCostDocument;
            line.UnitCostUSD = PricingCalculator.CalculateInvoiceUnitCostUsd(
                correctedUnitCostDocument,
                1m,
                invoice.Currency,
                invoice.AppliedRate);
            line.OcrUnitCostConfidence = null;
        }
    }

    /// <summary>
    /// 8.165/8.172: factor de conversión caja→unidad (divisor) y renormalización cuando cambia la
    /// tasa aplicada de una factura Bs.S. El costo unitario aplicado al producto se divide por el
    /// factor (renormalizado con el snapshot de la factura) y ApplyApprovedLine multiplica la
    /// cantidad que entra a stock.
    /// </summary>
    private static void ApplyConversionFactor(
        SupplierInvoiceLine line,
        SupplierInvoice invoice,
        ConfirmLineDto confirmation,
        bool appliedRateChanged = false)
    {
        // 8.166: null = "sin cambio": conserva el factor ya prefijado en la línea (recordado).
        var factor = confirmation.ConversionFactor ?? line.ConversionFactor;
        line.ConversionFactor = factor;
        if (factor == 1m && !appliedRateChanged)
        {
            return;
        }

        line.UnitCostUSD = PricingCalculator.CalculateInvoiceUnitCostUsd(
            line.UnitCostDocument,
            factor,
            invoice.Currency,
            invoice.AppliedRate);
    }

    /// <summary>
    /// 8.166: recuerda el factor caja→unidad por proveedor+producto dentro de la misma transacción
    /// (el rollback del confirm no deja cambios). Se actualiza también cuando el revisor vuelve a 1
    /// (cambio de facturación); un 1 sin registro previo no crea una fila nueva.
    /// </summary>
    private void UpdateRememberedFactor(
        Dictionary<int, SupplierProductFactor> factorsByProductId,
        int supplierId,
        int productId,
        decimal conversionFactor)
    {
        if (factorsByProductId.TryGetValue(productId, out var existing))
        {
            if (existing.ConversionFactor != conversionFactor)
            {
                existing.ConversionFactor = conversionFactor;
                existing.UpdatedAt = DateTime.UtcNow;
            }

            return;
        }

        if (conversionFactor == 1m)
        {
            return;
        }

        var created = new SupplierProductFactor
        {
            SupplierId = supplierId,
            ProductId = productId,
            ConversionFactor = conversionFactor
        };
        factorsByProductId[productId] = created;
        _context.SupplierProductFactors.Add(created);
    }
}
