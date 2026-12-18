using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Sales.Module.DTOs;
using Sales.Module.Entities;

namespace Sales.Module.Services;

public partial class SalesReturnService
{
    public async Task<SalesReturnResultDto> ExecuteReturnAsync(
        int saleId,
        CreateSalesReturnRequest request,
        int actorUserId,
        int? authorizedByUserId = null,
        ClaimExecutionContext? claimContext = null,
        bool isPriceOverrideAuthorized = false,
        CancellationToken cancellationToken = default,
        int? effectiveResolution = null,
        byte[]? idempotencyPayloadHash = null,
        string? requestPath = null,
        Func<CancellationToken, Task<ConsumeAuthorizationResult>>? consumeAuthorization = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        await _shiftOperationalLockGuard.EnsureSalesOperationsAllowedAsync(cancellationToken);

        if (!Enum.IsDefined(request.ReasonCategory))
        {
            throw new ArgumentException("El motivo de devolución seleccionado no es válido.");
        }

        if (!Enum.IsDefined(request.ResolutionType))
        {
            throw new ArgumentException("La modalidad de resolución de devolución no es válida.");
        }

        // Unified closure control center (cash lock): refund payout routes that hand physical cash
        // are blocked; explicit electronic payout methods stay usable. Legacy null payout method
        // resolves the physical cash route. Merchandise exchange inspects its payment legs
        // (cash payouts/change are also guarded by CashDrawerService.RecordSaleChangeAsync).
        if (request.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund)
        {
            if (!request.RefundPayoutMethodId.HasValue)
            {
                await _shiftOperationalLockGuard.EnsureCashOperationsAllowedAsync(cancellationToken);
            }
            else
            {
                int payoutMethodId = request.RefundPayoutMethodId.Value;
                bool payoutIsPhysicalCash = await _context.PaymentMethods
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .Where(method => method.Id == payoutMethodId)
                    .Select(method => (bool?)method.IsCash)
                    .FirstOrDefaultAsync(cancellationToken) ?? false;
                if (payoutIsPhysicalCash)
                {
                    await _shiftOperationalLockGuard.EnsureCashOperationsAllowedAsync(cancellationToken);
                }
            }
        }
        else if (request.ResolutionType == SalesReturnResolutionType.MerchandiseExchange)
        {
            var exchangePayments = request.ExchangeOrder?.Payments;
            if (exchangePayments is not null)
            {
                var exchangePaymentMethodIds = exchangePayments
                    .Where(payment => payment is not null
                        && (payment.Amount > 0m || payment.AmountLocal > 0m)
                        && string.IsNullOrWhiteSpace(payment.CustomerCreditCurrency)
                        && payment.PaymentMethodId > 0)
                    .Select(payment => (int?)payment.PaymentMethodId)
                    .ToList();
                await _shiftOperationalLockGuard.EnsureCashOperationsAllowedForPaymentMethodsAsync(
                    exchangePaymentMethodIds,
                    cancellationToken);
            }
        }

        string? normalizedNotes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim();
        if (normalizedNotes is { Length: > 500 })
        {
            throw new ArgumentException("Las observaciones exceden la longitud máxima permitida (500 caracteres).");
        }

        string? idempotencyKey = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? null : request.IdempotencyKey.Trim();
        if (idempotencyKey is { Length: > 100 })
        {
            throw new ArgumentException("La clave de idempotencia excede la longitud máxima permitida (100 caracteres).");
        }

        int attempt = 0;
        var strategy = _context.Database.CreateExecutionStrategy();
        SalesReturnResultDto result = null!;
        bool notifyPickups = false;
        bool notifyReceivables = false;
        bool notifyWallet = false;
        int? createdCashShiftId = null;

        result = await strategy.ExecuteAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (attempt++ > 0 || _context.Database.IsRelational())
            {
                _context.ChangeTracker.Clear();
            }

            await using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
                : null;

            if (transaction != null)
            {
                await _inventoryService.EnrollInTransactionAsync(transaction.GetDbTransaction(), cancellationToken);
            }

            bool committed = false;

            try
            {
                if (!string.IsNullOrEmpty(idempotencyKey))
                {
                    var existingReturn = await _context.SalesReturns
                        .AsNoTracking()
                        .AsSplitQuery()
                        .Include(r => r.Items)
                        .Include(r => r.OriginalOrder)
                        .Include(r => r.ExchangeOrder)
                        .Include(r => r.CreditLot)
                        .Include(r => r.Receivable)
                        .Include(r => r.CreatedByUser)
                        .Include(r => r.AuthorizedByUser)
                        .FirstOrDefaultAsync(r => r.IdempotencyKey == idempotencyKey, cancellationToken);

                    if (existingReturn != null)
                    {
                        if (existingReturn.OriginalOrderId != saleId)
                        {
                            throw new InvalidOperationException("La clave de idempotencia ya fue utilizada en otra factura.");
                        }

                        if (transaction != null)
                        {
                            await transaction.CommitAsync(cancellationToken);
                            committed = true;
                            await DetachInventorySafelyAsync();
                        }

                        var replayCashRefund = existingReturn.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund
                            ? await LoadCashRefundInfoAsync(existingReturn.OriginalOrderId, existingReturn.ReturnNumber, cancellationToken)
                            : null;

                        return BuildResultDto(
                            existingReturn,
                            existingReturn.OriginalOrder,
                            existingReturn.ExchangeOrder,
                            existingReturn.CreditLot,
                            existingReturn.Receivable,
                            newPocketBalance: null,
                            isReplay: true,
                            replayCashRefund);
                    }
                }

                // Orden estricto de locks: secuencia (4,0) -> factura (2,saleId) -> cartera/cliente (3,customerId) -> gaveta.
                if (_context.Database.IsNpgsql())
                {
                    await _context.Database.ExecuteSqlRawAsync(
                        "SELECT pg_advisory_xact_lock({0}, {1})",
                        new object[] { ReturnSequenceLockClass, 0 },
                        cancellationToken);
                    await _context.Database.ExecuteSqlRawAsync(
                        "SELECT pg_advisory_xact_lock({0}, {1})",
                        new object[] { SaleLockClass, saleId },
                        cancellationToken);

                    // Re-chequeo de idempotencia bajo el lock para resolver carreras concurrentes sin 500/409.
                    if (!string.IsNullOrEmpty(idempotencyKey))
                    {
                        var lockedExistingReturn = await _context.SalesReturns
                            .AsNoTracking()
                            .AsSplitQuery()
                            .Include(r => r.Items)
                            .Include(r => r.OriginalOrder)
                            .Include(r => r.ExchangeOrder)
                            .Include(r => r.CreditLot)
                            .Include(r => r.Receivable)
                            .Include(r => r.CreatedByUser)
                            .Include(r => r.AuthorizedByUser)
                            .FirstOrDefaultAsync(r => r.IdempotencyKey == idempotencyKey, cancellationToken);

                        if (lockedExistingReturn != null)
                        {
                            if (lockedExistingReturn.OriginalOrderId != saleId)
                            {
                                throw new InvalidOperationException("La clave de idempotencia ya fue utilizada en otra factura.");
                            }

                            if (transaction != null)
                            {
                                await transaction.CommitAsync(cancellationToken);
                                committed = true;
                                await DetachInventorySafelyAsync();
                            }

                            var lockedReplayCashRefund = lockedExistingReturn.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund
                                ? await LoadCashRefundInfoAsync(lockedExistingReturn.OriginalOrderId, lockedExistingReturn.ReturnNumber, cancellationToken)
                                : null;

                            return BuildResultDto(
                                lockedExistingReturn,
                                lockedExistingReturn.OriginalOrder,
                                lockedExistingReturn.ExchangeOrder,
                                lockedExistingReturn.CreditLot,
                                lockedExistingReturn.Receivable,
                                newPocketBalance: null,
                                isReplay: true,
                                lockedReplayCashRefund);
                        }
                    }

                    // Lote 11 (S1): el replay ya se descarto bajo el lock; recien ahora se reclama
                    // el token dentro de la transaccion. Un fallo revierte sin quemar la aprobacion.
                    if (consumeAuthorization is not null)
                    {
                        var consumed = await consumeAuthorization(cancellationToken);
                        if (consumed.Outcome != ConsumeAuthorizationOutcome.Consumed)
                        {
                            throw new AuthorizationConsumeFailedException(consumed.Outcome, consumed.Message);
                        }

                        if (consumed.AuthorizedByUserId.HasValue)
                        {
                            authorizedByUserId = consumed.AuthorizedByUserId.Value;
                        }
                    }

                    await _context.Database.ExecuteSqlRawAsync(
                        "SELECT 1 FROM \"Sales\" WHERE \"Id\" = {0} FOR UPDATE",
                        new object[] { saleId },
                        cancellationToken);
                }
                else if (consumeAuthorization is not null)
                {
                    // Lote 11 (S1): en proveedores de test (SQLite) no hay advisory locks; el
                    // replay ya se resolvio y el token se reclama antes de cualquier mutacion.
                    var consumed = await consumeAuthorization(cancellationToken);
                    if (consumed.Outcome != ConsumeAuthorizationOutcome.Consumed)
                    {
                        throw new AuthorizationConsumeFailedException(consumed.Outcome, consumed.Message);
                    }

                    if (consumed.AuthorizedByUserId.HasValue)
                    {
                        authorizedByUserId = consumed.AuthorizedByUserId.Value;
                    }
                }

                var sale = await _context.Sales
                    .AsSplitQuery()
                    .Include(s => s.Items)
                    .Include(s => s.Customer)
                    .Include(s => s.Cashier)
                    .FirstOrDefaultAsync(s => s.Id == saleId, cancellationToken)
                    ?? throw new KeyNotFoundException($"Factura / Venta #{saleId} no encontrada.");

                if (sale.Status == SaleStatus.Cancelled)
                {
                    throw new InvalidOperationException("No se puede devolver una factura anulada.");
                }

                if (sale.Status != SaleStatus.Completed || sale.SaleType != SaleType.Merchandise)
                {
                    throw new InvalidOperationException("Solo las facturas de mercancía completadas admiten devoluciones.");
                }

                int? lockCustomerId = request.ReassignCustomerId ?? sale.CustomerId;
                if (lockCustomerId.HasValue && _context.Database.IsNpgsql())
                {
                    await _context.Database.ExecuteSqlRawAsync(
                        "SELECT pg_advisory_xact_lock({0}, {1})",
                        new object[] { CustomerLockClass, lockCustomerId.Value },
                        cancellationToken);
                }

                if (sale.CustomerId.HasValue && request.ReassignCustomerId.HasValue && request.ReassignCustomerId.Value != sale.CustomerId.Value && _context.Database.IsNpgsql())
                {
                    await _context.Database.ExecuteSqlRawAsync(
                        "SELECT pg_advisory_xact_lock({0}, {1})",
                        new object[] { CustomerLockClass, sale.CustomerId.Value },
                        cancellationToken);
                }

                if (_context.Database.IsNpgsql())
                {
                    await _context.Database.ExecuteSqlRawAsync(
                        "SELECT 1 FROM \"SaleItems\" WHERE \"SaleId\" = {0} FOR UPDATE",
                        new object[] { saleId },
                        cancellationToken);
                    await _context.Database.ExecuteSqlRawAsync(
                        "SELECT 1 FROM \"Receivables\" WHERE \"SaleId\" = {0} FOR UPDATE",
                        new object[] { saleId },
                        cancellationToken);
                }

                var receivable = await _context.Receivables
                    .FirstOrDefaultAsync(r => r.SaleId == saleId, cancellationToken);

                // Validar reclamos exclusivos de multi-caja antes de mutar custodia o cartera CxC.
                bool hasPendingCustody = sale.DeliveryStatus is SaleDeliveryStatus.PendingPickup or SaleDeliveryStatus.PartiallyDelivered;
                if (hasPendingCustody)
                {
                    var pickupClaimCtx = await ResolveScopedClaimContextAsync(
                        ClaimResourceTypes.PendingPickup,
                        saleId,
                        claimContext,
                        actorUserId,
                        cancellationToken);
                    await ManagementClaimService.ValidateAndConsumeInContextAsync(
                        _context,
                        ClaimResourceTypes.PendingPickup,
                        saleId,
                        pickupClaimCtx,
                        consumeOnCommit: false,
                        cancellationToken: cancellationToken);
                }

                if (receivable != null && OpenCreditStatuses.Contains(receivable.Status))
                {
                    var cxcClaimCtx = await ResolveScopedClaimContextAsync(
                        ClaimResourceTypes.CreditCustomer,
                        receivable.CustomerId,
                        claimContext,
                        actorUserId,
                        cancellationToken);
                    await ManagementClaimService.ValidateAndConsumeInContextAsync(
                        _context,
                        ClaimResourceTypes.CreditCustomer,
                        receivable.CustomerId,
                        cxcClaimCtx,
                        consumeOnCommit: false,
                        cancellationToken: cancellationToken);
                }

                // Plazo configurable de devolución.
                int windowDays = await GetReturnWindowDaysAsync(cancellationToken);
                var deadlineUtc = await ComputeReturnWindowDeadlineUtcAsync(sale.Date, windowDays, cancellationToken);
                var nowUtc = DateTime.UtcNow;
                if (deadlineUtc.HasValue && nowUtc > deadlineUtc.Value)
                {
                    throw new InvalidOperationException($"El plazo máximo de devolución ({windowDays} días) venció para esta factura.");
                }

                // Cargar histórico acumulado de devoluciones previas.
                decimal effectiveRate = sale.AppliedRate > 0m ? sale.AppliedRate : 1m;
                var cumulativeReturns = await LoadCumulativeReturnedQuantitiesAsync(saleId, effectiveRate, cancellationToken);

                // Excluir productos de servicio de adelanto de efectivo si existiera alguno.
                var saleProductIds = sale.Items.Select(i => i.ProductId).Distinct().ToList();
                var saleProducts = saleProductIds.Count > 0
                    ? (await _inventoryService.GetSaleProductsByIdsAsync(saleProductIds, cancellationToken)).ToDictionary(p => p.Id)
                    : new Dictionary<int, SaleProductInfoDto>();

                foreach (var reqLine in request.Items)
                {
                    var si = sale.Items.FirstOrDefault(i => i.Id == reqLine.OriginalOrderItemId);
                    if (si != null && saleProducts.TryGetValue(si.ProductId, out var sp))
                    {
                        if (sp.IsCashAdvance)
                        {
                            throw new ArgumentException($"El servicio '{si.ProductName}' no admite devolución de mercancía.");
                        }

                        // S2: validar la cantidad cruda antes del redondeo de ComputeReturnImpact,
                        // para que valores como 0.99995 no pasen como 1 en productos por unidad.
                        if (!sp.IsFractional)
                        {
                            string productName = string.IsNullOrWhiteSpace(sp.Name) ? si.ProductName : sp.Name;
                            ValidateUnitProductQuantities(reqLine, productName);
                        }
                    }
                }

                var impact = ComputeReturnImpact(sale, receivable, cumulativeReturns, request.Items);
                var paidCap = await ComputeNetPaidBySaleAsync(sale, receivable, cancellationToken);
                decimal refundableCapLocal = PricingCalculator.RoundToDigital(
                    Math.Min(impact.TotalReturnedBsS, paidCap.RemainingLocal));
                decimal unpaidShortfallLocal = PricingCalculator.RoundToDigital(
                    Math.Max(0m, impact.TotalReturnedBsS - refundableCapLocal));
                decimal effectiveAvailableCreditBsS = PricingCalculator.RoundToDigital(
                    Math.Min(impact.AvailableCreditBsS, paidCap.RemainingLocal));

                // Money Refund Wave 1 gate: evaluated on the locked OpenDebtBeforeUsd, after
                // FOR UPDATE and claim validation, before any plan creation. Resolution 3 is
                // refused outright (400) with pending debt; it never silently downgrades.
                if ((request.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund
                        || effectiveResolution == (int)SalesReturnResolutionType.CxCDebtReductionWithCashRefund)
                    && impact.OpenDebtBeforeUsd > BalanceToleranceUsd)
                {
                    throw new ArgumentException(
                        "Las ventas a crédito con deuda pendiente solo permiten rebaja de deuda; no admiten devolución de dinero.");
                }

                if ((request.ReasonCategory == SalesReturnReasonCategory.Other || impact.TotalDamagedUnits > 0m)
                    && string.IsNullOrWhiteSpace(normalizedNotes))
                {
                    throw new ArgumentException("Debe ingresar una observación cuando el motivo es 'Otro' o reporta mercancía dañada/merma.");
                }

                SalesReturnResolutionType resolvedResolution = request.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund
                    ? SalesReturnResolutionType.CxCDebtReductionWithCashRefund
                    : impact.AvailableCreditBsS <= 0m
                        ? SalesReturnResolutionType.CxCDebtReductionOnly
                        : request.ResolutionType;

                if (impact.AvailableCreditBsS > 0m && resolvedResolution == SalesReturnResolutionType.CxCDebtReductionOnly)
                {
                    throw new ArgumentException("Existe crédito disponible para el cliente: debe elegir 'Saldo a Favor' o 'Cambio por Mercancía'.");
                }

                // Lote 10 (S2): TOCTOU por pago CxC concurrente. La resolucion autorizada fuera del
                // lock debe seguir siendo la misma que el impacto real; si un cobro dejo la deuda en
                // cero, resolvedResolution degrada a CxCDebtReductionOnly y NO se debe ejecutar la
                // nota de credito/cambio aprobada.
                if (effectiveResolution.HasValue && effectiveResolution.Value != (int)resolvedResolution)
                {
                    throw new InvalidOperationException(
                        "La resolución autorizada cambió porque la deuda de la factura fue modificada por otra operación. Genere una nueva autorización.");
                }

                // Step 2 Wave 1 (S2): physical cash out requires an elevated actor — the controller
                // sets authorizedByUserId for Admin/Manager or consumes a supervisor token in-tx
                // (which stamps it here); no stamp means a Cashier acted without authorization.
                CashRefundPlan? cashRefundPlan = null;
                RefundPayoutSelection? refundPayoutSelection = null;
                if (resolvedResolution == SalesReturnResolutionType.CxCDebtReductionWithCashRefund)
                {
                    if (!authorizedByUserId.HasValue)
                    {
                        throw new UnauthorizedAccessException(
                            "El reembolso en efectivo de la devolución requiere autorización de un Administrador o Supervisor.");
                    }

                    if (request.RefundPayoutMethodId.HasValue)
                    {
                        refundPayoutSelection = await ResolveRefundPayoutSelectionAsync(
                            request.RefundPayoutMethodId.Value,
                            request.RefundReferenceNumber,
                            cancellationToken);
                    }

                    cashRefundPlan = await ResolveCashRefundPlanAsync(
                        sale,
                        receivable,
                        impact.ExcessUsd,
                        impact.AvailableCreditBsS,
                        paidCap.RemainingLocal,
                        cancellationToken)
                        ?? throw new ArgumentException(
                            "No existe un excedente efectivamente pagado elegible para reembolsar en efectivo.");
                }

                if (resolvedResolution == SalesReturnResolutionType.MerchandiseExchange
                    && (request.ExchangeOrder == null || request.ExchangeOrder.Items == null || request.ExchangeOrder.Items.Count == 0))
                {
                    throw new ArgumentException("El Cambio por Mercancía requiere al menos un producto en el nuevo carrito.");
                }

                Customer? targetCustomer = request.ReassignCustomerId.HasValue
                    ? await _context.Customers.FirstOrDefaultAsync(c => c.Id == request.ReassignCustomerId.Value, cancellationToken)
                        ?? throw new KeyNotFoundException($"Cliente con ID {request.ReassignCustomerId.Value} no encontrado.")
                    : sale.Customer;

                string customerName = targetCustomer?.Name ?? sale.CustomerName ?? "CLIENTE GENERAL";
                string customerCedula = targetCustomer?.CedulaOrRif ?? sale.CustomerCedula ?? "V-00000000";

                if (resolvedResolution == SalesReturnResolutionType.StoreCredit)
                {
                    if (targetCustomer == null || !CustomerCreditService.IsCustomerEligibleForAdvance(targetCustomer))
                    {
                        throw new ArgumentException("No se puede acreditar Saldo a Favor a CLIENTE GENERAL. Seleccione o cree un cliente registrado.");
                    }
                }

                var profile = await ResolveProfileContextAsync(cancellationToken);
                string returnNumber = await GenerateNextReturnNumberAsync(cancellationToken);

                var salesReturn = new SalesReturn
                {
                    ReturnNumber = returnNumber,
                    OriginalOrderId = sale.Id,
                    CustomerId = targetCustomer?.Id ?? sale.CustomerId,
                    CustomerName = customerName,
                    CustomerCedula = customerCedula,
                    ResolutionType = resolvedResolution,
                    ReceivableId = receivable?.Id,
                    TotalReturnedBsS = impact.TotalReturnedBsS,
                    TotalReturnedUsd = impact.TotalReturnedUsd,
                    OriginalExchangeRate = sale.AppliedRate > 0m ? sale.AppliedRate : 1m,
                    CxcDebtReducedUsd = impact.DebtReductionUsd,
                    ReasonCategory = request.ReasonCategory,
                    Notes = normalizedNotes,
                    CreatedByUserId = actorUserId,
                    AuthorizedByUserId = authorizedByUserId ?? actorUserId,
                    IdempotencyKey = idempotencyKey,
                    PrimaryCurrencyCode = profile.PrimaryCurrencyCode,
                    SecondaryCurrencyCode = profile.IsDual ? profile.SecondaryCurrencyCode : null,
                    MonetaryMode = profile.IsDual ? "Dual" : "Single",
                    CreatedAtUtc = nowUtc
                };

                var itemEntities = new List<SalesReturnItem>(impact.Lines.Count);
                foreach (var lineDto in impact.Lines)
                {
                    var saleItem = sale.Items.First(i => i.Id == lineDto.OriginalOrderItemId);
                    if (lineDto.CustodyReleasedQty > 0m)
                    {
                        saleItem.ReturnedFromCustodyQuantity += lineDto.CustodyReleasedQty;
                        notifyPickups = true;
                    }

                    var srItem = new SalesReturnItem
                    {
                        SalesReturn = salesReturn,
                        OriginalOrderItemId = lineDto.OriginalOrderItemId,
                        ProductId = lineDto.ProductId,
                        ProductName = lineDto.ProductName,
                        GoodConditionQty = lineDto.GoodConditionQty,
                        DamagedMermaQty = lineDto.DamagedMermaQty,
                        CustodyReleasedQty = lineDto.CustodyReleasedQty,
                        OriginalUnitPriceBsS = lineDto.OriginalUnitPriceBsS,
                        OriginalUnitPriceUsd = lineDto.OriginalUnitPriceUsd,
                        UnitCostAtSale = saleItem.UnitCostUSD,
                        UnitCostLocalAtSale = saleItem.UnitCostLocal,
                        LineTotalBsS = lineDto.LineTotalBsS,
                        LineTotalUsd = lineDto.LineTotalUsd
                    };
                    itemEntities.Add(srItem);
                    salesReturn.Items.Add(srItem);
                }

                // Cerrar estado de custodia si no quedan unidades pendientes por retirar.
                if (hasPendingCustody)
                {
                    bool custodyClosed = sale.Items.All(i => (i.Quantity - i.DeliveredQuantity - i.ReturnedFromCustodyQuantity) <= 0m);
                    if (custodyClosed)
                    {
                        sale.DeliveryStatus = SaleDeliveryStatus.Delivered;
                        sale.PickupDate ??= nowUtc;
                        var claimToRemove = await _context.ManagementClaims
                            .FirstOrDefaultAsync(c => c.ResourceType == ClaimResourceTypes.PendingPickup && c.ResourceId == sale.Id, cancellationToken);
                        if (claimToRemove != null)
                        {
                            _context.ManagementClaims.Remove(claimToRemove);
                        }
                    }
                    notifyPickups = true;
                }

                // Reducir obligación CxC en primer lugar si existe saldo abierto.
                if (receivable != null && impact.DebtReductionUsd > 0m)
                {
                    bool hasNonVoidedPayments = await _context.CreditPaymentAllocations
                        .AsNoTracking()
                        .AnyAsync(a => a.ReceivableId == receivable.Id && !a.ReceivablePayment.IsVoided, cancellationToken);

                    int graceDays = sale.Customer?.CreditGraceDays
                        ?? await _context.Customers
                            .AsNoTracking()
                            .Where(c => c.Id == receivable.CustomerId)
                            .Select(c => c.CreditGraceDays)
                            .FirstOrDefaultAsync(cancellationToken);
                    // Wave2 S3: la gracia CxC se evalúa en la zona de la tienda, no en la de Venezuela.
                    var storeTimeZone = _timeZoneProvider != null
                        ? await _timeZoneProvider.GetTimeZoneInfoAsync(cancellationToken)
                        : Core.Helpers.TimeZoneHelper.GetVenezuelaTimeZone();
                    var storeToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), storeTimeZone));

                    receivable.BalanceUSD = impact.OpenDebtAfterUsd;
                    receivable.Status = impact.OpenDebtAfterUsd <= 0m
                        ? (hasNonVoidedPayments ? ReceivableStatus.Pagada : ReceivableStatus.Anulada)
                        : CreditService.IsOverdueBeyondGrace(receivable.DueDateUtc, graceDays, storeToday, storeTimeZone)
                            ? ReceivableStatus.Vencida
                            : (hasNonVoidedPayments || receivable.BalanceUSD < receivable.OriginalUSD
                                ? ReceivableStatus.Parcial
                                : receivable.Status);

                    if (impact.OpenDebtAfterUsd <= 0m)
                    {
                        var cxcClaim = await _context.ManagementClaims
                            .FirstOrDefaultAsync(c => c.ResourceType == ClaimResourceTypes.CreditCustomer && c.ResourceId == receivable.CustomerId, cancellationToken);
                        if (cxcClaim != null)
                        {
                            // Solo libera el reclamo si ya no quedan otras obligaciones abiertas para el cliente.
                            bool otherOpen = await _context.Receivables
                                .AsNoTracking()
                                .AnyAsync(r => r.CustomerId == receivable.CustomerId && r.Id != receivable.Id && OpenCreditStatuses.Contains(r.Status), cancellationToken);
                            if (!otherOpen)
                            {
                                _context.ManagementClaims.Remove(cxcClaim);
                            }
                        }
                    }
                    notifyReceivables = true;
                }

                _context.SalesReturns.Add(salesReturn);
                await _context.SaveChangesAsync(cancellationToken);

                // Kardex atómico enlazado al ID recién generado de SalesReturn.
                string reasonSummary = $"{GetReasonLabel(request.ReasonCategory)}{(normalizedNotes != null ? " — " + normalizedNotes : string.Empty)}";
                if (reasonSummary.Length > 500)
                {
                    reasonSummary = reasonSummary[..500];
                }

                var kardexRequests = itemEntities
                    .Select(i => new ReturnStockMovementItemRequest(
                        i.OriginalOrderItemId,
                        i.ProductId,
                        i.GoodConditionQty,
                        i.DamagedMermaQty,
                        i.CustodyReleasedQty,
                        sale.Id,
                        salesReturn.Id,
                        salesReturn.ReturnNumber,
                        sale.InvoiceNumber,
                        i.UnitCostAtSale,
                        reasonSummary,
                        (authorizedByUserId ?? actorUserId).ToString()))
                    .ToList();

                var kardexResults = await _inventoryService.ApplyReturnStockMovementsAsync(
                    kardexRequests,
                    userId: actorUserId.ToString(),
                    cancellationToken: cancellationToken);

                var resultMap = kardexResults.ToDictionary(r => r.OriginalOrderItemId);
                foreach (var srItem in itemEntities)
                {
                    if (resultMap.TryGetValue(srItem.OriginalOrderItemId, out var kr))
                    {
                        srItem.KardexReturnMovementId = kr.KardexReturnMovementId;
                        srItem.KardexMermaMovementId = kr.KardexMermaMovementId;
                    }
                }

                CustomerCreditLot? createdLot = null;
                Sale? exchangeOrder = null;
                decimal? newPocketBalance = null;
                CashTransaction? cashRefundTransaction = null;

                if (resolvedResolution == SalesReturnResolutionType.StoreCredit && effectiveAvailableCreditBsS > 0m)
                {
                    var deposit = await _customerCreditService.CreditPocketInTransactionAsync(
                        targetCustomer!.Id,
                        profile.LocalPocketCode,
                        effectiveAvailableCreditBsS,
                        CustomerCreditOriginType.ReturnCreditNote,
                        salesReturn.Id,
                        CustomerCreditMovementType.ReturnCreditDeposit,
                        salesReturn.OriginalExchangeRate,
                        actorUserId,
                        authorizedByAdminId: authorizedByUserId ?? actorUserId,
                        explicitReceiptNumber: $"NC-{salesReturn.ReturnNumber}",
                        reason: $"Nota de crédito {salesReturn.ReturnNumber} por devolución Factura N° {sale.InvoiceNumber ?? sale.Id}",
                        expiresAtUtc: null,
                        cancellationToken: cancellationToken);

                    salesReturn.CreditNoteGeneratedBsS = deposit.CreditedAmount;
                    salesReturn.CreditLotId = deposit.LotId;
                    createdLot = await _context.CustomerCreditLots.FirstOrDefaultAsync(l => l.Id == deposit.LotId, cancellationToken);
                    newPocketBalance = deposit.BalanceAfter;
                    notifyWallet = true;
                }
                else if (resolvedResolution == SalesReturnResolutionType.MerchandiseExchange)
                {
                    var exchangeOutcome = await CreateAndSettleExchangeOrderAsync(
                        salesReturn,
                        sale,
                        targetCustomer,
                        effectiveAvailableCreditBsS,
                        request.ExchangeOrder!,
                        profile,
                        actorUserId,
                        authorizedByUserId ?? actorUserId,
                        isPriceOverrideAuthorized,
                        cancellationToken);

                    exchangeOrder = exchangeOutcome.ExchangeSale;
                    salesReturn.ExchangeOrder = exchangeOrder;
                    salesReturn.ExchangeOrderId = exchangeOrder.Id;
                    salesReturn.ExchangeAppliedBsS = exchangeOutcome.AppliedCreditBsS;
                    salesReturn.CashShiftId = exchangeOutcome.CashShiftId;
                    createdCashShiftId = exchangeOutcome.CashShiftId;

                    if (exchangeOutcome.SurplusCreditBsS > 0m)
                    {
                        var surplusDeposit = await _customerCreditService.CreditPocketInTransactionAsync(
                            targetCustomer!.Id,
                            profile.LocalPocketCode,
                            exchangeOutcome.SurplusCreditBsS,
                            CustomerCreditOriginType.ReturnCreditNote,
                            salesReturn.Id,
                            CustomerCreditMovementType.ReturnCreditDeposit,
                            salesReturn.OriginalExchangeRate,
                            actorUserId,
                            authorizedByAdminId: authorizedByUserId ?? actorUserId,
                            explicitReceiptNumber: $"NC-{salesReturn.ReturnNumber}",
                            reason: $"Sobrante de cambio {salesReturn.ReturnNumber} (Factura N° {sale.InvoiceNumber ?? sale.Id})",
                            expiresAtUtc: null,
                            cancellationToken: cancellationToken);

                        salesReturn.CreditNoteGeneratedBsS = surplusDeposit.CreditedAmount;
                        salesReturn.CreditLotId = surplusDeposit.LotId;
                        createdLot = await _context.CustomerCreditLots.FirstOrDefaultAsync(l => l.Id == surplusDeposit.LotId, cancellationToken);
                        newPocketBalance = surplusDeposit.BalanceAfter;
                        notifyWallet = true;
                    }
                }
                else if (resolvedResolution == SalesReturnResolutionType.CxCDebtReductionWithCashRefund && cashRefundPlan != null)
                {
                    // Debt reduction already applied above; settle the payout in this same
                    // transaction (persisted by the SaveChanges below, rolled back on failure).
                    // Both channels anchor the return to the open shift under the drawer lock.
                    var payoutOutcome = await CreateRefundPayoutAsync(
                        sale, salesReturn, cashRefundPlan, refundPayoutSelection, request.RefundReferenceNumber, cancellationToken: cancellationToken);
                    cashRefundTransaction = payoutOutcome.Transaction;
                    salesReturn.CashShiftId = payoutOutcome.SessionId;
                    salesReturn.RefundPayoutMethodId = payoutOutcome.Selection.MethodId;
                    salesReturn.RefundCashTransaction = payoutOutcome.Transaction;
                    salesReturn.RefundPayoutMethodName = payoutOutcome.Selection.MethodName;
                    salesReturn.RefundCurrencyCode = payoutOutcome.Selection.CurrencyCode;
                    salesReturn.RefundReferenceNumber = payoutOutcome.Selection.ReferenceNumber;
                    salesReturn.RefundedUsd = cashRefundPlan.RefundUsd;
                    salesReturn.RefundedLocal = cashRefundPlan.RefundBsS;
                    salesReturn.RefundRate = cashRefundPlan.Rate;
                    salesReturn.RefundIsPhysicalCash = payoutOutcome.Selection.IsPhysicalCash;
                }

                await _context.SaveChangesAsync(cancellationToken);

                await _context.Entry(salesReturn).Reference(r => r.CreatedByUser).LoadAsync(cancellationToken);
                if (salesReturn.AuthorizedByUserId.HasValue)
                {
                    await _context.Entry(salesReturn).Reference(r => r.AuthorizedByUser).LoadAsync(cancellationToken);
                }

                var cashRefundInfo = cashRefundTransaction == null
                    ? null
                    : new CashRefundInfo(
                        cashRefundTransaction.AmountUsd,
                        cashRefundTransaction.AmountLocal,
                        cashRefundTransaction.ExchangeRate,
                        cashRefundTransaction.Id,
                        cashRefundTransaction.IsPhysicalCash,
                        cashRefundTransaction.PaymentMethodId,
                        cashRefundTransaction.CurrencyCode,
                        cashRefundTransaction.ReferenceNumber);

                var resultDto = BuildResultDto(
                    salesReturn,
                    sale,
                    exchangeOrder,
                    createdLot,
                    receivable,
                    newPocketBalance,
                    isReplay: false,
                    cashRefundInfo,
                    refundableCapLocal,
                    unpaidShortfallLocal);

                // Lote 11 (S1): el registro de idempotencia entra en la misma transaccion que la
                // devolucion/kardex; el rollback de cualquier validacion no deja un exito parcial.
                if (!string.IsNullOrWhiteSpace(idempotencyKey))
                {
                    _context.AddIdempotentRequestRecord(
                        idempotencyKey,
                        idempotencyPayloadHash,
                        requestPath ?? $"/api/sales-returns/sales/{saleId}",
                        System.Text.Json.JsonSerializer.Serialize(resultDto),
                        actorUserId);
                    await _context.SaveChangesAsync(cancellationToken);
                }

                if (transaction != null)
                {
                    await transaction.CommitAsync(cancellationToken);
                    committed = true;
                    await DetachInventorySafelyAsync();
                }

                if (cashRefundTransaction != null && cashRefundTransaction.IsPhysicalCash)
                {
                    Core.Logging.AppLogger.LogSecurityAudit(
                        $"[SALES_RETURN_CASH_REFUND] ReturnId={salesReturn.Id}, ReturnNumber={salesReturn.ReturnNumber}, SaleId={sale.Id}, ActorUserId={actorUserId}, CashTransactionId={cashRefundTransaction.Id}, RefundedUsd={cashRefundTransaction.AmountUsd}, RefundedLocal={cashRefundTransaction.AmountLocal}, Currency={cashRefundTransaction.CurrencyCode}");
                }
                else if (cashRefundTransaction != null)
                {
                    Core.Logging.AppLogger.LogSecurityAudit(
                        $"[SALES_RETURN_ELECTRONIC_REFUND] ReturnId={salesReturn.Id}, ReturnNumber={salesReturn.ReturnNumber}, SaleId={sale.Id}, ActorUserId={actorUserId}, CashTransactionId={cashRefundTransaction.Id}, RefundedUsd={cashRefundTransaction.AmountUsd}, RefundedLocal={cashRefundTransaction.AmountLocal}, Currency={cashRefundTransaction.CurrencyCode}, PaymentMethodId={cashRefundTransaction.PaymentMethodId}, ReferenceNumber={cashRefundTransaction.ReferenceNumber}");
                }

                return resultDto;
            }
            catch
            {
                if (!committed && transaction != null)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    await DetachInventorySafelyAsync();
                }
                throw;
            }
        });

        await NotifyAllRelevantChannelsAsync(notifyPickups, notifyReceivables, notifyWallet, createdCashShiftId, cancellationToken);
        return result;
    }

    // Post-commit detach must never fail a persisted return: CancellationToken.None because the
    // caller's token may already be cancelled, and a detach failure only leaks enrolment state.
    private async Task DetachInventorySafelyAsync()
    {
        try
        {
            await _inventoryService.DetachFromTransactionAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[SalesReturnService] Detach de inventario post-commit falló; la devolución ya quedó persistida.");
        }
    }

    private static void ValidateUnitProductQuantities(SalesReturnLineRequest line, string productName)
    {
        bool hasFraction = (line.GoodConditionQty != 0m && line.GoodConditionQty % 1m != 0m)
            || (line.DamagedMermaQty != 0m && line.DamagedMermaQty % 1m != 0m)
            || (line.CustodyReleasedQty != 0m && line.CustodyReleasedQty % 1m != 0m);
        if (hasFraction)
        {
            throw new ArgumentException($"La cantidad de '{productName}' debe ser un número entero porque se vende por unidad.");
        }
    }

    private async Task<ClaimExecutionContext> ResolveScopedClaimContextAsync(
        string resourceType,
        int resourceId,
        ClaimExecutionContext? incomingContext,
        int actorUserId,
        CancellationToken cancellationToken)
    {
        if (incomingContext == null || !incomingContext.ClaimToken.HasValue)
        {
            return new ClaimExecutionContext { ActingUserId = actorUserId };
        }

        bool matchesTarget = await _context.ManagementClaims
            .AsNoTracking()
            .AnyAsync(c => c.ResourceType == resourceType
                && c.ResourceId == resourceId
                && c.ClaimToken == incomingContext.ClaimToken.Value, cancellationToken);

        return matchesTarget
            ? incomingContext
            : new ClaimExecutionContext { ActingUserId = actorUserId };
    }
}
