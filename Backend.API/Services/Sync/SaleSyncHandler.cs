using System.Globalization;
using System.Text.Json;
using Core.Common;
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Sales.Module.Data;
using Sales.Module.Entities;

namespace Backend.API.Services.Sync;

/// <summary>
/// Handoff 03 (D4/D6/D7/D8): aplica una venta offline append-only. La identidad es el SyncId de
/// la venta (no los IDs locales ni el reloj): un replay idéntico devuelve el resultado almacenado
/// y un mismo SyncId con payload distinto se rechaza. El stock se descuenta por movimientos una
/// sola vez; con <c>Inventory.AllowNegativeStock</c> apagado, un resultado negativo deja la venta
/// completa en cuarentena (SaleStatus.Quarantined) sin tocar stock, y un reintento posterior la
/// aplica cuando el stock ya lo permite o el setting se habilitó. La numeración es interna y el
/// hub la asigna al aplicar; con facturación apagada no se expone ni se imprime nada.
/// Handoff 06-B (A): antes de tocar stock, cada línea no manual se valida contra la versión de
/// precio declarada. Un precio manipulado se rechaza (no se persiste venta); el replay no
/// revalida. Handoff 06-D (A): una venta anterior al inicio del día de negocio abierto (corte del
/// último cierre) se rechaza antes de precio, cuarentena y stock. Orden: parseo → replay → cota
/// inferior de occurredAt → gate de precio manual → referencias → autenticidad de precio →
/// cuarentena/stock.
/// </summary>
public sealed class SaleSyncHandler : ISyncEntityHandler
{
    private const decimal NegativeTolerance = 0.0001m;
    private const decimal PriceTolerance = 0.0001m;

    // 06-D: tolerancia de reloj contra el corte del último cierre, alineada con la validación
    // existente del cierre (±5 min). Fija: la cota es una política del hub, no del dispositivo.
    private static readonly TimeSpan BackdateSkewTolerance = TimeSpan.FromMinutes(5);

    private readonly SalesDbContext _sales;
    private readonly InventoryDbContext _inventory;
    private readonly IInventoryService _inventoryService;

    public SaleSyncHandler(
        SalesDbContext sales,
        InventoryDbContext inventory,
        IInventoryService inventoryService)
    {
        _sales = sales ?? throw new ArgumentNullException(nameof(sales));
        _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
        _inventoryService = inventoryService ?? throw new ArgumentNullException(nameof(inventoryService));
    }

    public string EntityType => SyncEntityTypes.Sale;

    public async Task<SyncEntityApplyResult> ApplyAsync(
        SyncApplyContext context,
        SyncPushItem item,
        SyncOperation operation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(item);

        if (operation != SyncOperation.Append)
        {
            return SyncEntityApplyResult.Rejected("Sale solo admite la operación Append.");
        }

        if (context.UserRole is not (UserRole.Admin or UserRole.Manager or UserRole.Cashier))
        {
            return SyncEntityApplyResult.Rejected("El rol actual no puede registrar ventas.");
        }

        if (item.Payload is not { ValueKind: JsonValueKind.Object } payloadElement)
        {
            return SyncEntityApplyResult.Rejected("El payload de Sale debe ser un objeto.");
        }

        if (!OfflineSalePayload.TryRead(payloadElement, context.NowUtc, out var payload, out var payloadError))
        {
            return SyncEntityApplyResult.Rejected(payloadError);
        }

        var saleSyncId = item.EntitySyncId;
        var payloadSaleSyncId = CatalogSyncPayload.GetGuid(payloadElement, "saleSyncId");
        if (payloadSaleSyncId.HasValue && payloadSaleSyncId.Value != saleSyncId)
        {
            return SyncEntityApplyResult.Rejected("saleSyncId del payload no coincide con entitySyncId.");
        }

        var existing = await _sales.Sales
            .AsNoTracking()
            .Where(sale => sale.SyncId == saleSyncId)
            .Select(sale => new ExistingSale(
                sale.Id,
                sale.InvoiceNumber,
                sale.BusinessDay,
                sale.SyncStatus,
                sale.SyncPayloadHash,
                sale.SyncConflictReason))
            .FirstOrDefaultAsync(cancellationToken);

        if (existing is not null)
        {
            return await HandleReplayAsync(context, saleSyncId, payload, existing, cancellationToken);
        }

        // 06-D: cota inferior de occurredAt contra el último cierre. Una venta de un día de negocio
        // cerrado no se aplica: se rechaza antes de precio, cuarentena y stock. El replay ya se
        // resolvió arriba como duplicate y no se revalida.
        var backdatedError = await ValidateOccurredAtLowerBoundAsync(payload.OccurredAtUtc, cancellationToken);
        if (backdatedError is not null)
        {
            return SyncEntityApplyResult.Rejected(backdatedError);
        }

        // Zero-Trust: el precio manual es una operación sensible. La UI móvil lo limita a
        // Admin/Gerente, pero el hub no debe confiar en el cliente: un Cajero que fabrique el
        // payload no puede saltarse el gate. Un replay de una venta ya aplicada se resuelve
        // arriba como duplicate y no se ve afectado.
        if (payload.Items.Any(line => line.IsCustomPrice)
            && context.UserRole is not (UserRole.Admin or UserRole.Manager))
        {
            return SyncEntityApplyResult.Rejected(
                "El precio manual requiere rol Administrador o Gerente.");
        }

        if (payload.Movements.Count > 0)
        {
            var movementSyncIds = payload.Movements.Select(movement => movement.SyncId).ToList();
            var reusedMovement = await _inventory.StockMovements
                .AsNoTracking()
                .Where(movement => movementSyncIds.Contains(movement.SyncId))
                .Select(movement => new { movement.SyncId, movement.SaleSyncId })
                .FirstOrDefaultAsync(cancellationToken);

            if (reusedMovement is not null)
            {
                return SyncEntityApplyResult.Rejected(
                    $"El movimiento {reusedMovement.SyncId} ya fue aplicado por otra venta.");
            }
        }

        var resolution = await ResolveReferencesAsync(payload, context, cancellationToken);
        if (resolution.Error is not null)
        {
            return SyncEntityApplyResult.Rejected(resolution.Error);
        }

        // 06-B (A): Zero-Trust del precio. Se valida antes de la cuarentena por stock: una venta
        // con precio manipulado se rechaza sin persistirse ni descontar stock.
        var priceError = await ValidatePriceAuthenticityAsync(payload, resolution, cancellationToken);
        if (priceError is not null)
        {
            return SyncEntityApplyResult.Rejected(priceError);
        }

        var serverBusinessDay = await ResolveServerBusinessDayAsync(payload.OccurredAtUtc, cancellationToken);
        var stockRequests = BuildStockRequests(payload, resolution, saleSyncId, saleId: null, invoiceNumber: null);
        var allowNegativeStock = await IsSettingTrueAsync(SettingKeys.AllowNegativeStock, cancellationToken);

        if (!allowNegativeStock)
        {
            var negativeReason = FindNegativeStockReason(stockRequests, resolution);
            if (negativeReason is not null)
            {
                var quarantined = await PersistSaleAsync(
                    payload,
                    resolution,
                    serverBusinessDay,
                    invoiceNumber: null,
                    saleSyncId,
                    context.UserId,
                    SaleStatus.Quarantined,
                    SaleSyncStatus.Conflict,
                    negativeReason,
                    cancellationToken);

                return SyncEntityApplyResult.Conflict(quarantined.ConflictMessage);
            }
        }

        var applied = await TryApplyAsync(
            context,
            payload,
            resolution,
            serverBusinessDay,
            saleSyncId,
            context.UserId,
            existingSale: null,
            cancellationToken);

        if (applied.ConflictMessage is not null)
        {
            var quarantined = await PersistSaleAsync(
                payload,
                resolution,
                serverBusinessDay,
                invoiceNumber: null,
                saleSyncId,
                context.UserId,
                SaleStatus.Quarantined,
                SaleSyncStatus.Conflict,
                applied.ConflictMessage,
                cancellationToken);

            return SyncEntityApplyResult.Conflict(quarantined.ConflictMessage);
        }

        return SyncEntityApplyResult.Applied(
            CanonicalPayload(payload),
            BuildResult(
                saleSyncId,
                applied.SaleId,
                applied.ResultInvoiceNumber,
                applied.BusinessDay,
                applied.BusinessDayCorrected,
                "applied",
                reason: null),
            saleSyncId);
    }

    private async Task<SyncEntityApplyResult> HandleReplayAsync(
        SyncApplyContext context,
        Guid saleSyncId,
        OfflineSalePayload payload,
        ExistingSale existing,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(existing.SyncPayloadHash, payload.Hash, StringComparison.Ordinal))
        {
            return SyncEntityApplyResult.Rejected(
                "El SyncId de la venta ya fue aplicado con un payload distinto (mismatch).");
        }

        if (existing.SyncStatus == SaleSyncStatus.Conflict)
        {
            // Cuarentena reversible: el reintento re-evalúa el stock con la verdad actual. Si ya
            // puede aplicarse, la venta pasa a aplicada; si no, devuelve el conflicto almacenado.
            var resolution = await ResolveReferencesAsync(payload, context, cancellationToken);
            if (resolution.Error is not null)
            {
                return SyncEntityApplyResult.Rejected(resolution.Error);
            }

            var serverBusinessDay = await ResolveServerBusinessDayAsync(payload.OccurredAtUtc, cancellationToken);
            var allowNegativeStock = await IsSettingTrueAsync(SettingKeys.AllowNegativeStock, cancellationToken);
            if (!allowNegativeStock)
            {
                var requests = BuildStockRequests(payload, resolution, saleSyncId, existing.Id, existing.InvoiceNumber);
                var negativeReason = FindNegativeStockReason(requests, resolution);
                if (negativeReason is not null)
                {
                    return SyncEntityApplyResult.Conflict(existing.SyncConflictReason ?? negativeReason);
                }
            }

            var applied = await TryApplyAsync(
                context,
                payload,
                resolution,
                serverBusinessDay,
                saleSyncId,
                context.UserId,
                existing,
                cancellationToken);

            if (applied.ConflictMessage is not null)
            {
                return SyncEntityApplyResult.Conflict(existing.SyncConflictReason ?? applied.ConflictMessage);
            }

            return SyncEntityApplyResult.Applied(
                CanonicalPayload(payload),
                BuildResult(
                    saleSyncId,
                    applied.SaleId,
                    applied.ResultInvoiceNumber,
                    applied.BusinessDay,
                    applied.BusinessDayCorrected,
                    "applied",
                    reason: null),
                saleSyncId);
        }

        var stored = await _inventory.SyncChanges
            .AsNoTracking()
            .Where(change => change.EntityType == SyncEntityTypes.Sale && change.EntitySyncId == saleSyncId)
            .OrderBy(change => change.Sequence)
            .Select(change => new { change.Sequence, change.ResultJson })
            .FirstOrDefaultAsync(cancellationToken);

        var result = stored?.ResultJson is { Length: > 0 } resultJson
            ? JsonSerializer.Deserialize<JsonElement>(resultJson)
            : BuildResult(
                saleSyncId,
                existing.Id,
                existing.InvoiceNumber,
                existing.BusinessDay,
                businessDayCorrected: false,
                "applied",
                reason: null);

        if (stored is null)
        {
            // Venta comprometida pero journal ausente (caída entre commits): se re-emite el
            // cambio para reparar el protocolo sin volver a tocar stock ni caja.
            return SyncEntityApplyResult.Applied(CanonicalPayload(payload), result, saleSyncId);
        }

        return SyncEntityApplyResult.Duplicate(result, stored.Sequence, saleSyncId);
    }

    private async Task<ApplyOutcome> TryApplyAsync(
        SyncApplyContext context,
        OfflineSalePayload payload,
        ResolvedSaleReferences resolution,
        DateOnly serverBusinessDay,
        Guid saleSyncId,
        int? userId,
        ExistingSale? existingSale,
        CancellationToken cancellationToken)
    {
        // Producción configura NpgsqlRetryingExecutionStrategy: la transacción y TODAS sus
        // operaciones deben ejecutarse dentro de la estrategia, igual que el checkout de ventas.
        var strategy = _sales.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async _ =>
        {
            // En un reintento no deben quedar entidades del intento anterior trackeadas.
            _sales.ChangeTracker.Clear();
            _inventory.ChangeTracker.Clear();

            var hasTransaction = _sales.Database.IsRelational();
            await using var transaction = hasTransaction
                ? await _sales.Database.BeginTransactionAsync(cancellationToken)
                : null;

            try
            {
                if (hasTransaction)
                {
                    var rawTransaction = transaction!.GetDbTransaction();
                    await _inventoryService.EnrollInTransactionAsync(rawTransaction, cancellationToken);
                }

                int invoiceNumber;
                int saleId;
                if (existingSale is null)
                {
                    invoiceNumber = await GenerateNextInvoiceNumberAsync(cancellationToken);
                    var sale = BuildSale(
                        payload,
                        resolution,
                        serverBusinessDay,
                        invoiceNumber,
                        saleSyncId,
                        userId,
                        SaleStatus.Completed,
                        SaleSyncStatus.Applied,
                        conflictReason: null);

                    _sales.Sales.Add(sale);
                    await _sales.SaveChangesAsync(cancellationToken);
                    saleId = sale.Id;
                }
                else
                {
                    var sale = await _sales.Sales.FirstAsync(candidate => candidate.Id == existingSale.Id, cancellationToken);
                    invoiceNumber = sale.InvoiceNumber ?? await GenerateNextInvoiceNumberAsync(cancellationToken);
                    sale.InvoiceNumber = invoiceNumber;
                    sale.Status = SaleStatus.Completed;
                    sale.SyncStatus = SaleSyncStatus.Applied;
                    sale.SyncConflictReason = null;
                    sale.BusinessDay = serverBusinessDay;
                    await _sales.SaveChangesAsync(cancellationToken);
                    saleId = sale.Id;
                }

                var stockRequests = BuildStockRequests(payload, resolution, saleSyncId, saleId, invoiceNumber);
                if (stockRequests.Count > 0)
                {
                    var allowNegativeStock = await IsSettingTrueAsync(SettingKeys.AllowNegativeStock, cancellationToken);
                    await _inventoryService.UpdateStockBatchAsync(
                        stockRequests,
                        userId: userId?.ToString(CultureInfo.InvariantCulture),
                        allowNegativeStock: allowNegativeStock,
                        cancellationToken);
                }

                var corrected = serverBusinessDay != payload.DeclaredBusinessDay;

                if (transaction is not null)
                {
                    await transaction.CommitAsync(cancellationToken);
                    await _inventoryService.DetachFromTransactionAsync(cancellationToken);
                }

                // La corrección entra al journal después del commit de la venta: si el proceso cae
                // entre ambos, el replay repara el journal y nunca queda una corrección huérfana.
                if (corrected)
                {
                    _inventory.SyncChanges.Add(BuildBusinessDayCorrection(
                        saleSyncId,
                        saleId,
                        payload.DeclaredBusinessDay!.Value,
                        serverBusinessDay));
                }

                var invoicingEnabled = await IsSettingTrueAsync(SettingKeys.Invoicing.Enabled, cancellationToken);

                return new ApplyOutcome(
                    saleId,
                    invoicingEnabled ? invoiceNumber : null,
                    serverBusinessDay,
                    corrected,
                    ConflictMessage: null);
            }
            catch (InvalidOperationException exception) when (IsStockConflict(exception))
            {
                if (transaction is not null)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    await _inventoryService.DetachFromTransactionAsync(CancellationToken.None);
                }

                _sales.ChangeTracker.Clear();
                return new ApplyOutcome(0, null, serverBusinessDay, false, exception.Message);
            }
            catch
            {
                if (transaction is not null)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    await _inventoryService.DetachFromTransactionAsync(CancellationToken.None);
                }

                throw;
            }
        }, cancellationToken);
    }

    private async Task<QuarantineOutcome> PersistSaleAsync(
        OfflineSalePayload payload,
        ResolvedSaleReferences resolution,
        DateOnly serverBusinessDay,
        int? invoiceNumber,
        Guid saleSyncId,
        int? userId,
        SaleStatus status,
        SaleSyncStatus syncStatus,
        string conflictMessage,
        CancellationToken cancellationToken)
    {
        var sale = BuildSale(
            payload,
            resolution,
            serverBusinessDay,
            invoiceNumber,
            saleSyncId,
            userId,
            status,
            syncStatus,
            conflictMessage);

        _sales.Sales.Add(sale);
        await _sales.SaveChangesAsync(cancellationToken);
        return new QuarantineOutcome(conflictMessage);
    }

    private Sale BuildSale(
        OfflineSalePayload payload,
        ResolvedSaleReferences resolution,
        DateOnly businessDay,
        int? invoiceNumber,
        Guid saleSyncId,
        int? userId,
        SaleStatus status,
        SaleSyncStatus syncStatus,
        string? conflictReason)
    {
        var sale = new Sale
        {
            SyncId = saleSyncId,
            SyncStatus = syncStatus,
            SyncPayloadHash = payload.Hash,
            SyncConflictReason = conflictReason is { Length: > 500 } ? conflictReason[..500] : conflictReason,
            Status = status,
            InvoiceNumber = invoiceNumber,
            Date = payload.OccurredAtUtc,
            BusinessDay = businessDay,
            CustomerId = resolution.Customer.Id,
            CustomerName = payload.CustomerName ?? resolution.Customer.Name,
            CustomerCedula = payload.CustomerCedula ?? resolution.Customer.CedulaOrRif,
            PriceListType = payload.PriceListType,
            SaleType = payload.SaleType,
            AppliedRate = payload.AppliedRate,
            Subtotal = payload.Subtotal,
            TotalUSD = payload.TotalUsd,
            TotalBsS = payload.TotalBsS,
            SubtotalBsS = payload.SubtotalBsS,
            RoundingAdjustment = payload.RoundingAdjustment,
            FinalPaidAmountBsS = payload.FinalPaidAmountBsS,
            PrimaryCurrencyCode = payload.PrimaryCurrencyCode,
            SecondaryCurrencyCode = payload.MonetaryMode == "Dual" ? payload.SecondaryCurrencyCode : null,
            MonetaryMode = payload.MonetaryMode,
            PrimaryAmount = payload.TotalUsd,
            SecondaryAmount = payload.MonetaryMode == "Dual" ? payload.TotalBsS : null,
            AppliedRateSource = payload.AppliedRateSource,
            CashierId = userId,
            DeliveryStatus = SaleDeliveryStatus.Delivered
        };

        foreach (var item in payload.Items)
        {
            var product = resolution.Products[item.ProductSyncId];
            sale.Items.Add(new SaleItem
            {
                ProductId = product.Id,
                ProductName = item.ProductName ?? product.Name,
                Quantity = item.Quantity,
                UnitPrice = item.UnitPrice,
                Subtotal = item.Subtotal,
                UnitPriceBsS = item.UnitPriceBsS,
                SubtotalBsS = item.SubtotalBsS,
                UnitCostUSD = item.UnitCostUsd ?? product.CostPriceUSD,
                UnitCostLocal = item.UnitCostLocal,
                RoundingRuleCashBs = item.RoundingRuleCashBs,
                IsCustomPrice = item.IsCustomPrice
            });
        }

        foreach (var payment in payload.Payments)
        {
            var method = resolution.PaymentMethods[payment.PaymentMethodName];
            // La moneda del medio es dato del hub; el cliente solo puede aportarla cuando el
            // método legado no la tiene persistida. Evita reclasificar pagos con un payload falso.
            var currencyCode = string.IsNullOrWhiteSpace(method.Currency)
                ? payment.CurrencyCode
                : method.Currency;
            sale.Payments.Add(new SalePayment
            {
                PaymentMethodId = method.Id,
                Amount = payment.Amount,
                AmountBsS = payment.AmountBsS,
                ExchangeRate = payment.ExchangeRate,
                ReferenceNumber = payment.ReferenceNumber,
                CurrencyCode = currencyCode,
                OriginalAmount = payment.OriginalAmount
                    ?? (string.Equals(currencyCode, "USD", StringComparison.Ordinal) ? payment.Amount : payment.AmountBsS),
                CreatedAt = payload.OccurredAtUtc
            });
        }

        return sale;
    }

    private List<StockDeductionRequest> BuildStockRequests(
        OfflineSalePayload payload,
        ResolvedSaleReferences resolution,
        Guid saleSyncId,
        int? saleId,
        int? invoiceNumber)
    {
        var reason = invoiceNumber.HasValue ? $"Sale #{invoiceNumber.Value}" : "Venta sync";
        if (payload.Movements.Count > 0)
        {
            return payload.Movements
                .Select(movement => new StockDeductionRequest(
                    resolution.Products[movement.ProductSyncId].Id,
                    movement.QuantityChange,
                    string.IsNullOrWhiteSpace(movement.Reason) ? reason : movement.Reason,
                    saleId,
                    StockMovementOriginType.System,
                    StockMovementReason.Sale,
                    Observation: null,
                    SyncId: movement.SyncId,
                    SaleSyncId: saleSyncId,
                    MovementDateUtc: movement.MovementDateUtc ?? payload.OccurredAtUtc))
                .ToList();
        }

        return payload.Items
            .Select(item => new StockDeductionRequest(
                resolution.Products[item.ProductSyncId].Id,
                -item.Quantity,
                reason,
                saleId,
                StockMovementOriginType.System,
                StockMovementReason.Sale,
                Observation: null,
                SaleSyncId: saleSyncId,
                MovementDateUtc: payload.OccurredAtUtc))
            .ToList();
    }

    private static string? FindNegativeStockReason(
        IReadOnlyCollection<StockDeductionRequest> requests,
        ResolvedSaleReferences resolution)
    {
        if (requests.Count == 0)
        {
            return null;
        }

        var plan = StockDeductionConsolidator.ResolveAndConsolidate(requests, resolution.ProductInfo);
        foreach (var deduction in plan.Deductions)
        {
            if (deduction.QuantityChange >= 0)
            {
                continue;
            }

            if (!resolution.ProductInfo.TryGetValue(deduction.TargetProductId, out var info))
            {
                continue;
            }

            var resultingStock = info.StockQuantity - info.ReservedQuantity + deduction.QuantityChange;
            if (resultingStock < -NegativeTolerance)
            {
                return $"Stock insuficiente para '{info.Name}' (SKU: {info.SKU}). "
                    + $"Stock actual: {info.StockQuantity.ToString(CultureInfo.InvariantCulture)}, "
                    + $"deducción requerida: {Math.Abs(deduction.QuantityChange).ToString(CultureInfo.InvariantCulture)}.";
            }
        }

        return null;
    }

    private async Task<ResolvedSaleReferences> ResolveReferencesAsync(
        OfflineSalePayload payload,
        SyncApplyContext context,
        CancellationToken cancellationToken)
    {
        var productSyncIds = payload.Items.Select(item => item.ProductSyncId)
            .Concat(payload.Movements.Select(movement => movement.ProductSyncId))
            .Distinct()
            .ToList();

        var products = await _inventory.Products
            .AsNoTracking()
            .Include(product => product.ParentProduct)
            .Where(product => productSyncIds.Contains(product.SyncId))
            .ToListAsync(cancellationToken);

        // Un producto creado offline puede haberse fusionado por SKU (handoff 02) antes de que
        // llegue la venta: el journal ProductMerge enseña localSyncId -> globalSyncId. Se resuelve
        // la identidad global para no rechazar una venta legítima del dispositivo.
        var aliasMap = await ReadProductMergeAliasesAsync(productSyncIds, cancellationToken);
        var missingIds = productSyncIds
            .Where(syncId => products.All(product => product.SyncId != syncId))
            .ToList();

        if (missingIds.Count > 0)
        {
            var mergedGlobalIds = missingIds
                .Select(syncId => aliasMap.TryGetValue(syncId, out var globalId) ? globalId : Guid.Empty)
                .Where(globalId => globalId != Guid.Empty && products.All(product => product.SyncId != globalId))
                .Distinct()
                .ToList();

            if (mergedGlobalIds.Count > 0)
            {
                var mergedProducts = await _inventory.Products
                    .AsNoTracking()
                    .Include(product => product.ParentProduct)
                    .Where(product => mergedGlobalIds.Contains(product.SyncId))
                    .ToListAsync(cancellationToken);
                products.AddRange(mergedProducts);
            }
        }

        var productByRequestedSyncId = new Dictionary<Guid, Product>();
        var missingProduct = Guid.Empty;
        foreach (var requestedSyncId in productSyncIds)
        {
            var direct = products.FirstOrDefault(product => product.SyncId == requestedSyncId);
            if (direct is not null)
            {
                productByRequestedSyncId[requestedSyncId] = direct;
                continue;
            }

            if (aliasMap.TryGetValue(requestedSyncId, out var mergedSyncId))
            {
                var merged = products.FirstOrDefault(product => product.SyncId == mergedSyncId);
                if (merged is not null)
                {
                    productByRequestedSyncId[requestedSyncId] = merged;
                    continue;
                }
            }

            missingProduct = requestedSyncId;
            break;
        }

        if (missingProduct != Guid.Empty)
        {
            return ResolvedSaleReferences.Failed($"El producto {missingProduct} no existe en el hub.");
        }

        var cashAdvance = products.FirstOrDefault(product => product.IsCashAdvance);
        if (cashAdvance is not null)
        {
            return ResolvedSaleReferences.Failed(
                $"El producto '{cashAdvance.Name}' es un adelanto de efectivo y no se sincroniza en v1.");
        }

        var productInfo = await BuildStockProductInfoAsync(products, cancellationToken);

        var paymentMethodNames = payload.Payments.Select(payment => payment.PaymentMethodName).Distinct().ToList();
        var methods = await _sales.PaymentMethods
            .AsNoTracking()
            .Where(method => !method.IsDeleted && method.IsActive)
            .ToListAsync(cancellationToken);

        var resolutionMethods = new Dictionary<string, PaymentMethod>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in paymentMethodNames)
        {
            var method = methods.FirstOrDefault(candidate =>
                string.Equals(candidate.Name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (method is null)
            {
                return ResolvedSaleReferences.Failed($"El método de pago '{name}' no existe o está inactivo en el hub.");
            }

            resolutionMethods[name] = method;
        }

        Customer? customer;
        if (payload.CustomerSyncId.HasValue)
        {
            customer = await _sales.Customers
                .AsNoTracking()
                .FirstOrDefaultAsync(candidate => candidate.SyncId == payload.CustomerSyncId.Value, cancellationToken);
            if (customer is null)
            {
                return ResolvedSaleReferences.Failed(
                    $"El cliente {payload.CustomerSyncId.Value} no existe en el hub.");
            }
        }
        else
        {
            customer = await _sales.Customers
                .AsNoTracking()
                .FirstOrDefaultAsync(candidate => candidate.IsDefault, cancellationToken);
            if (customer is null)
            {
                return ResolvedSaleReferences.Failed("El hub no tiene un cliente por defecto configurado.");
            }
        }

        return new ResolvedSaleReferences(
            Error: null,
            Products: productByRequestedSyncId,
            ProductInfo: productInfo,
            PaymentMethods: resolutionMethods,
            Customer: customer);
    }

    /// <summary>
    /// 06-B (A) + 06-C: valida que cada línea con isCustomPrice=false corresponda a una versión de
    /// precio del producto, que el precio coincida con retail/wholesale según la lista, la cantidad
    /// y las reglas del producto (HasWholesale/MinWholesaleQuantity), y que la versión sea la última
    /// efectiva al occurredAt de la venta (EffectiveAtUtc &lt;= occurredAt, desempate CreatedAtUtc).
    /// Una versión futura respecto de la venta se rechaza: un snapshot viejo solo es legítimo si no
    /// existía otra versión efectiva cuando se vendió. Una línea manual (Admin/Manager) no requiere
    /// versión, pero debe tener precio > 0.
    /// </summary>
    private async Task<string?> ValidatePriceAuthenticityAsync(
        OfflineSalePayload payload,
        ResolvedSaleReferences resolution,
        CancellationToken cancellationToken)
    {
        var versionSyncIds = payload.Items
            .Where(item => !item.IsCustomPrice && item.PriceVersionSyncId.HasValue)
            .Select(item => item.PriceVersionSyncId!.Value)
            .Distinct()
            .ToList();

        var versions = versionSyncIds.Count == 0
            ? new Dictionary<Guid, ProductPriceVersion>()
            : await _inventory.ProductPriceVersions
                .AsNoTracking()
                .Where(version => versionSyncIds.Contains(version.SyncId))
                .ToDictionaryAsync(version => version.SyncId, cancellationToken);

        // 06-C: la versión declarada debe ser la última efectiva al occurredAt. Se resuelve una vez
        // por producto; varios ítems del mismo producto comparten el resultado.
        var effectiveVersionByProduct = new Dictionary<int, ProductPriceVersion>();

        foreach (var item in payload.Items)
        {
            var product = resolution.Products[item.ProductSyncId];
            if (item.IsCustomPrice)
            {
                // El gate Admin/Manager ya se aplicó; el rango protege contra un precio manual 0.
                if (item.UnitPrice <= 0m)
                {
                    return $"El precio manual de '{product.Name}' debe ser mayor a 0.";
                }

                continue;
            }

            if (item.PriceVersionSyncId is not { } versionSyncId)
            {
                return $"items[].priceVersionSyncId es obligatorio para '{product.Name}' cuando isCustomPrice=false.";
            }

            if (!versions.TryGetValue(versionSyncId, out var version))
            {
                return $"La versión de precio {versionSyncId} de '{product.Name}' no existe en el hub.";
            }

            if (version.ProductId != product.Id)
            {
                return $"La versión de precio {versionSyncId} no pertenece al producto '{product.Name}'.";
            }

            if (!effectiveVersionByProduct.TryGetValue(product.Id, out var expectedVersion))
            {
                expectedVersion = await ReadLatestEffectivePriceVersionAsync(
                    product.Id,
                    payload.OccurredAtUtc,
                    cancellationToken);
                if (expectedVersion is null)
                {
                    return $"No hay una versión de precio efectiva al {payload.OccurredAtUtc:O} "
                        + $"para '{product.Name}' (recibida {versionSyncId}, "
                        + $"efectiva {version.EffectiveAtUtc:O}).";
                }

                effectiveVersionByProduct[product.Id] = expectedVersion;
            }

            if (version.EffectiveAtUtc > payload.OccurredAtUtc)
            {
                return $"La versión de precio {versionSyncId} de '{product.Name}' entra en vigencia "
                    + $"el {version.EffectiveAtUtc:O}, posterior a la venta ({payload.OccurredAtUtc:O}): "
                    + $"la última efectiva al vender era {expectedVersion.SyncId} "
                    + $"(versión {expectedVersion.VersionNumber}, "
                    + $"efectiva {expectedVersion.EffectiveAtUtc:O}).";
            }

            if (expectedVersion.SyncId != versionSyncId)
            {
                return $"La versión de precio {versionSyncId} de '{product.Name}' no está vigente "
                    + $"al {payload.OccurredAtUtc:O}: la última efectiva es {expectedVersion.SyncId} "
                    + $"(versión {expectedVersion.VersionNumber}, "
                    + $"efectiva {expectedVersion.EffectiveAtUtc:O}).";
            }

            var expectedUnitPrice = ExpectedUnitPrice(payload.PriceListType, item.Quantity, product, version);
            if (Math.Abs(item.UnitPrice - expectedUnitPrice) > PriceTolerance)
            {
                return $"El precio de '{product.Name}' no coincide con la versión {versionSyncId}: "
                    + $"recibido {item.UnitPrice.ToString(CultureInfo.InvariantCulture)}, "
                    + $"esperado {expectedUnitPrice.ToString(CultureInfo.InvariantCulture)} "
                    + $"({payload.PriceListType}).";
            }
        }

        return null;
    }

    /// <summary>
    /// 06-C (A): última versión de precio del producto efectiva al momento de la venta. El orden
    /// replica el LWW de la versión activa (EffectiveAtUtc y, en empate, CreatedAtUtc); VersionNumber
    /// desempata de forma determinista si dos versiones comparten ambas fechas.
    /// </summary>
    private async Task<ProductPriceVersion?> ReadLatestEffectivePriceVersionAsync(
        int productId,
        DateTime occurredAtUtc,
        CancellationToken cancellationToken)
        => await _inventory.ProductPriceVersions
            .AsNoTracking()
            .Where(version => version.ProductId == productId && version.EffectiveAtUtc <= occurredAtUtc)
            .OrderByDescending(version => version.EffectiveAtUtc)
            .ThenByDescending(version => version.CreatedAtUtc)
            .ThenByDescending(version => version.VersionNumber)
            .FirstOrDefaultAsync(cancellationToken);

    private static decimal ExpectedUnitPrice(
        string priceListType,
        decimal quantity,
        Product product,
        ProductPriceVersion version)
    {
        var retail = version.PriceRetailUsd > 0m ? version.PriceRetailUsd : version.PriceUsd;
        var wholesale = version.PriceWholesaleUsd > 0m ? version.PriceWholesaleUsd : retail;
        var minWholesale = product.MinWholesaleQuantity > 0m ? product.MinWholesaleQuantity : 6m;

        return string.Equals(priceListType, "Wholesale", StringComparison.OrdinalIgnoreCase)
            && product.HasWholesale
            && quantity >= minWholesale
                ? wholesale
                : retail;
    }

    /// <summary>
    /// Lee los alias localSyncId -> globalSyncId que dejaron los merges por SKU. Acotado a los
    /// SyncId buscados; los merges son poco frecuentes y el payload es pequeño.
    /// </summary>
    private async Task<Dictionary<Guid, Guid>> ReadProductMergeAliasesAsync(
        IReadOnlyCollection<Guid> requestedSyncIds,
        CancellationToken cancellationToken)
    {
        var aliases = new Dictionary<Guid, Guid>();
        var payloads = await _inventory.SyncChanges
            .AsNoTracking()
            .Where(change => change.EntityType == SyncEntityTypes.ProductMerge)
            .Select(change => change.PayloadJson)
            .ToListAsync(cancellationToken);

        foreach (var payloadJson in payloads)
        {
            try
            {
                using var document = JsonDocument.Parse(payloadJson);
                var root = document.RootElement;
                if (!CatalogSyncPayload.TryGetProperty(root, "localSyncId", out var localElement)
                    || localElement.ValueKind != JsonValueKind.String
                    || !Guid.TryParse(localElement.GetString(), out var localSyncId)
                    || !CatalogSyncPayload.TryGetProperty(root, "globalSyncId", out var globalElement)
                    || globalElement.ValueKind != JsonValueKind.String
                    || !Guid.TryParse(globalElement.GetString(), out var globalSyncId))
                {
                    continue;
                }

                if (requestedSyncIds.Contains(localSyncId))
                {
                    aliases[localSyncId] = globalSyncId;
                }
            }
            catch (JsonException)
            {
                // Un payload histórico corrupto no debe bloquear la resolución del resto.
            }
        }

        return aliases;
    }

    private async Task<Dictionary<int, StockDeductionProductInfo>> BuildStockProductInfoAsync(
        List<Product> products,
        CancellationToken cancellationToken)
    {
        var byId = products.ToDictionary(product => product.Id);
        var missingParentIds = products
            .Where(product => product.ParentProductId.HasValue && !byId.ContainsKey(product.ParentProductId.Value))
            .Select(product => product.ParentProductId!.Value)
            .Distinct()
            .ToList();

        if (missingParentIds.Count > 0)
        {
            var parents = await _inventory.Products
                .AsNoTracking()
                .Where(product => missingParentIds.Contains(product.Id))
                .ToListAsync(cancellationToken);
            foreach (var parent in parents)
            {
                byId[parent.Id] = parent;
            }
        }

        return byId.Values.ToDictionary(
            product => product.Id,
            product => new StockDeductionProductInfo
            {
                Id = product.Id,
                Name = product.Name,
                SKU = product.SKU,
                IsCashAdvance = product.IsCashAdvance,
                ConversionFactor = product.ConversionFactor,
                ParentId = product.ParentProductId,
                ParentIsStockShared = product.ParentProduct?.IsStockShared ?? false,
                ParentName = product.ParentProduct?.Name,
                ParentSKU = product.ParentProduct?.SKU,
                StockQuantity = product.StockQuantity,
                ReservedQuantity = product.ReservedQuantity,
                CostPriceUSD = product.CostPriceUSD
            });
    }

    /// <summary>
    /// 06-D (A): el occurredAt lo propone el cliente y hasta ahora solo se acotaba por arriba.
    /// Una venta anterior al inicio del día de negocio abierto pertenece a un día ya cerrado: se
    /// rechaza sin persistirse ni tocar stock. El inicio del día abierto es el corte del último
    /// cierre, con una tolerancia chica de skew de reloj. Sin cierres (instalación nueva) no hay
    /// cota inferior de confianza; la única cota sigue siendo MinOccurredAt del payload.
    /// </summary>
    private async Task<string?> ValidateOccurredAtLowerBoundAsync(
        DateTime occurredAtUtc,
        CancellationToken cancellationToken)
    {
        var lastClosure = await ReadLastClosureAsync(cancellationToken);
        if (lastClosure is null)
        {
            return null;
        }

        var openDayStartUtc = lastClosure.ClosureDate - BackdateSkewTolerance;
        if (occurredAtUtc >= openDayStartUtc)
        {
            return null;
        }

        return $"occurredAt {occurredAtUtc:O} es anterior al inicio del día de negocio abierto "
            + $"({openDayStartUtc:O}): el último cierre cortó el {lastClosure.ClosureDate:O} "
            + $"(día {lastClosure.BusinessDay:yyyy-MM-dd}) y la tolerancia de reloj es "
            + $"{BackdateSkewTolerance.TotalMinutes.ToString("0", CultureInfo.InvariantCulture)} min. "
            + "Una venta de un día de negocio cerrado no se aplica: revise la fecha de la venta.";
    }

    private async Task<LastClosure?> ReadLastClosureAsync(CancellationToken cancellationToken)
    {
        // 06-D: el "último cierre" es el del día de negocio más nuevo, no el último insertado.
        // Un cierre retroactivo (Admin, hasta 24 h) puede tener Id mayor y no debe reabrir un
        // día posterior ya cerrado. Desempate determinista por corte e Id.
        var last = await _sales.DailyClosures
            .AsNoTracking()
            .OrderByDescending(closure => closure.BusinessDay)
            .ThenByDescending(closure => closure.ClosureDate)
            .ThenByDescending(closure => closure.Id)
            .Select(closure => new { closure.ClosureDate, closure.BusinessDay })
            .FirstOrDefaultAsync(cancellationToken);

        return last is null ? null : new LastClosure(last.ClosureDate, last.BusinessDay);
    }

    private async Task<DateOnly> ResolveServerBusinessDayAsync(
        DateTime occurredAtUtc,
        CancellationToken cancellationToken)
    {
        var lastClosure = await ReadLastClosureAsync(cancellationToken);
        if (lastClosure is null)
        {
            return Core.Helpers.TimeZoneHelper.GetVenezuelaDate(occurredAtUtc);
        }

        // Modelo del handoff 0: una venta anterior al corte del último cierre pertenece al día
        // cerrado; una venta posterior pertenece al día siguiente, sin importar cuándo sincroniza.
        return occurredAtUtc < lastClosure.ClosureDate
            ? lastClosure.BusinessDay
            : lastClosure.BusinessDay.AddDays(1);
    }

    private async Task<int> GenerateNextInvoiceNumberAsync(CancellationToken cancellationToken)
    {
        if (_sales.Database.IsNpgsql())
        {
            var nextValue = await _sales.Database
                .SqlQueryRaw<long>("SELECT nextval('factura_number_seq') AS \"Value\"")
                .FirstAsync(cancellationToken);
            return (int)nextValue;
        }

        var lastInvoice = await _sales.Sales
            .Where(sale => sale.InvoiceNumber.HasValue)
            .MaxAsync(sale => (int?)sale.InvoiceNumber, cancellationToken);
        return (lastInvoice ?? 0) + 1;
    }

    private async Task<bool> IsSettingTrueAsync(string key, CancellationToken cancellationToken)
    {
        var value = await _inventory.SystemSettings
            .AsNoTracking()
            .Where(setting => setting.Key == key)
            .Select(setting => setting.Value)
            .FirstOrDefaultAsync(cancellationToken);

        return bool.TryParse(value, out var parsed) && parsed;
    }

    private static SyncChange BuildBusinessDayCorrection(
        Guid saleSyncId,
        int saleId,
        DateOnly declaredBusinessDay,
        DateOnly correctedBusinessDay)
        => new()
        {
            DeviceId = Guid.Empty,
            ClientChangeId = Guid.CreateVersion7(),
            EntityType = SyncEntityTypes.SaleBusinessDayCorrected,
            EntitySyncId = saleSyncId,
            Operation = SyncOperation.Append,
            PayloadJson = JsonSerializer.Serialize(new
            {
                saleSyncId,
                saleId,
                declaredBusinessDay = declaredBusinessDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                businessDay = correctedBusinessDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            }),
            AppliedAtUtc = DateTime.UtcNow
        };

    private static JsonElement BuildResult(
        Guid saleSyncId,
        int saleId,
        int? invoiceNumber,
        DateOnly businessDay,
        bool businessDayCorrected,
        string status,
        string? reason)
        => JsonSerializer.SerializeToElement(new
        {
            saleSyncId,
            saleId,
            invoiceNumber,
            businessDay = businessDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            businessDayCorrected,
            status,
            reason
        });

    private static bool IsStockConflict(InvalidOperationException exception)
        => exception.Message.Contains("Stock insuficiente", StringComparison.OrdinalIgnoreCase);

    private sealed record ExistingSale(
        int Id,
        int? InvoiceNumber,
        DateOnly BusinessDay,
        SaleSyncStatus? SyncStatus,
        string? SyncPayloadHash,
        string? SyncConflictReason);

    private sealed record LastClosure(DateTime ClosureDate, DateOnly BusinessDay);

    private sealed record ApplyOutcome(
        int SaleId,
        int? ResultInvoiceNumber,
        DateOnly BusinessDay,
        bool BusinessDayCorrected,
        string? ConflictMessage);

    private sealed record QuarantineOutcome(string ConflictMessage);

    private sealed record ResolvedSaleReferences(
        string? Error,
        Dictionary<Guid, Product> Products,
        Dictionary<int, StockDeductionProductInfo> ProductInfo,
        Dictionary<string, PaymentMethod> PaymentMethods,
        Customer Customer)
    {
        public static ResolvedSaleReferences Failed(string error)
            => new(
                error,
                new Dictionary<Guid, Product>(),
                new Dictionary<int, StockDeductionProductInfo>(),
                new Dictionary<string, PaymentMethod>(StringComparer.OrdinalIgnoreCase),
                null!);
    }

    private static JsonElement CanonicalPayload(OfflineSalePayload payload)
        => JsonSerializer.Deserialize<JsonElement>(payload.CanonicalJson);
}
