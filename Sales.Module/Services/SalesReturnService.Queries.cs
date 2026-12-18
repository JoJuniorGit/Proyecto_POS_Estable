using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Helpers;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Entities;

namespace Sales.Module.Services;

public partial class SalesReturnService
{
    public async Task<ReturnableSaleDto> GetReturnableSaleAsync(
        int saleId,
        CancellationToken cancellationToken = default)
    {
        var sale = await _context.Sales
            .AsNoTracking()
            .AsSplitQuery()
            .Include(s => s.Items)
            .Include(s => s.Customer)
            .FirstOrDefaultAsync(s => s.Id == saleId, cancellationToken)
            ?? throw new KeyNotFoundException($"Factura / Venta #{saleId} no encontrada.");

        var profile = await ResolveProfileContextAsync(cancellationToken);
        int windowDays = await GetReturnWindowDaysAsync(cancellationToken);
        var deadlineUtc = await ComputeReturnWindowDeadlineUtcAsync(sale.Date, windowDays, cancellationToken);
        bool withinWindow = !deadlineUtc.HasValue || DateTime.UtcNow <= deadlineUtc.Value;

        decimal effectiveRate = sale.AppliedRate > 0m ? sale.AppliedRate : 1m;
        var cumulativeReturns = await LoadCumulativeReturnedQuantitiesAsync(saleId, effectiveRate, cancellationToken);
        var receivable = await _context.Receivables
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.SaleId == saleId, cancellationToken);

        var productIds = sale.Items.Select(i => i.ProductId).Distinct().ToList();
        var products = productIds.Count > 0
            ? (await _inventoryService.GetSaleProductsByIdsAsync(productIds, cancellationToken)).ToDictionary(p => p.Id)
            : new Dictionary<int, SaleProductInfoDto>();

        var itemDtos = new List<ReturnableSaleItemDto>(sale.Items.Count);
        foreach (var item in sale.Items.OrderBy(i => i.Id))
        {
            bool isCashAdvance = products.TryGetValue(item.ProductId, out var prod) && prod.IsCashAdvance;
            bool isFractional = prod?.IsFractional ?? false;

            decimal alreadyReturnedDelivered = cumulativeReturns.DeliveredReturned.GetValueOrDefault(item.Id);
            var (effectiveDelivered, availableCustody) = GetEffectiveDeliveredAndCustodyQuantities(sale, item);
            decimal availableDelivered = Math.Max(0m, effectiveDelivered - alreadyReturnedDelivered);
            decimal totalAvailable = isCashAdvance ? 0m : Math.Round(availableCustody + availableDelivered, 3, MidpointRounding.AwayFromZero);

            var (_, _, unitBsS, unitUsd) = CalculateHistoricalLineValue(sale, item, 1m);

            itemDtos.Add(new ReturnableSaleItemDto
            {
                OriginalOrderItemId = item.Id,
                ProductId = item.ProductId,
                ProductName = item.ProductName,
                IsCashAdvance = isCashAdvance,
                IsFractional = isFractional,
                OriginalQuantity = item.Quantity,
                DeliveredQuantity = effectiveDelivered,
                ReturnedFromCustodyQuantity = item.ReturnedFromCustodyQuantity,
                AlreadyReturnedGoodOrMermaQuantity = alreadyReturnedDelivered,
                AvailableDeliveredQuantity = isCashAdvance ? 0m : availableDelivered,
                AvailableCustodyQuantity = isCashAdvance ? 0m : availableCustody,
                TotalAvailableToReturnQuantity = totalAvailable,
                OriginalUnitPriceBsS = unitBsS,
                OriginalUnitPriceUsd = unitUsd,
                OriginalSubtotalBsS = item.SubtotalBsS,
                OriginalSubtotalUsd = item.Subtotal,
                UnitCostAtSaleUsd = item.UnitCostUSD
            });
        }

        var previousReturns = await GetReturnsForSaleAsync(saleId, cancellationToken);
        bool isGeneral = sale.Customer == null || !CustomerCreditService.IsCustomerEligibleForAdvance(sale.Customer);
        decimal openDebtUsd = receivable != null && OpenCreditStatuses.Contains(receivable.Status)
            ? Math.Max(0m, receivable.BalanceUSD)
            : 0m;

        string? ineligibilityReason = null;
        if (sale.Status == SaleStatus.Cancelled)
        {
            ineligibilityReason = "La factura está anulada y no admite devoluciones.";
        }
        else if (sale.Status != SaleStatus.Completed)
        {
            ineligibilityReason = "Solo las facturas completadas admiten devoluciones.";
        }
        else if (sale.SaleType != SaleType.Merchandise)
        {
            ineligibilityReason = "Este tipo de operación (adelanto de efectivo o servicio) no admite devolución de mercancía.";
        }
        else if (!withinWindow && deadlineUtc.HasValue)
        {
            ineligibilityReason = $"El plazo máximo de devolución ({windowDays} días) venció.";
        }
        else if (itemDtos.All(i => i.TotalAvailableToReturnQuantity <= 0m))
        {
            ineligibilityReason = "Todos los artículos elegibles de esta factura ya fueron devueltos en su totalidad.";
        }

        return new ReturnableSaleDto
        {
            SaleId = sale.Id,
            InvoiceNumber = sale.InvoiceNumber,
            IssuedAtUtc = sale.Date,
            CustomerId = sale.CustomerId,
            CustomerName = sale.Customer?.Name ?? sale.CustomerName ?? "CLIENTE GENERAL",
            CustomerCedula = sale.Customer?.CedulaOrRif ?? sale.CustomerCedula ?? "V-00000000",
            IsGeneralCustomer = isGeneral,
            HasOpenReceivable = openDebtUsd > BalanceToleranceUsd,
            HadCreditReceivable = receivable != null && receivable.Status != ReceivableStatus.Anulada,
            ReceivableId = receivable?.Id,
            OpenDebtUsd = openDebtUsd,
            OriginalExchangeRate = sale.AppliedRate > 0m ? sale.AppliedRate : 1m,
            IsDual = profile.IsDual,
            PrimaryCurrencyCode = profile.PrimaryCurrencyCode,
            SecondaryCurrencyCode = profile.SecondaryCurrencyCode,
            LocalCurrencySymbol = profile.LocalCurrencySymbol,
            ReturnWindowDays = windowDays,
            ReturnWindowExpiresAtUtc = deadlineUtc,
            IsWithinReturnWindow = withinWindow,
            IsEligible = ineligibilityReason == null,
            IneligibilityReason = ineligibilityReason,
            CanRefundMoney = ineligibilityReason == null && openDebtUsd <= BalanceToleranceUsd,
            Items = itemDtos,
            PreviousReturns = previousReturns.ToList()
        };
    }

    public async Task<SalesReturnPreviewDto> PreviewReturnAsync(
        int saleId,
        PreviewSalesReturnRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var sale = await _context.Sales
            .AsNoTracking()
            .AsSplitQuery()
            .Include(s => s.Items)
            .Include(s => s.Customer)
            .FirstOrDefaultAsync(s => s.Id == saleId, cancellationToken)
            ?? throw new KeyNotFoundException($"Factura / Venta #{saleId} no encontrada.");

        if (sale.Status == SaleStatus.Cancelled)
        {
            throw new InvalidOperationException("No se puede devolver una factura anulada.");
        }

        decimal effectiveRate = sale.AppliedRate > 0m ? sale.AppliedRate : 1m;
        var cumulativeReturns = await LoadCumulativeReturnedQuantitiesAsync(saleId, effectiveRate, cancellationToken);
        var receivable = await _context.Receivables
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.SaleId == saleId, cancellationToken);

        var customerForValidation = request.ReassignCustomerId.HasValue
            ? await _context.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == request.ReassignCustomerId.Value, cancellationToken)
            : sale.Customer;

        var computed = ComputeReturnImpact(sale, receivable, cumulativeReturns, request.Items);
        bool isGeneral = customerForValidation == null || !CustomerCreditService.IsCustomerEligibleForAdvance(customerForValidation);
        var paidCap = await ComputeNetPaidBySaleAsync(sale, receivable, cancellationToken);
        decimal nominalReturnLocal = PricingCalculator.RoundToDigital(computed.TotalReturnedBsS);
        decimal refundableCapLocal = PricingCalculator.RoundToDigital(
            Math.Min(nominalReturnLocal, paidCap.RemainingLocal));
        decimal unpaidShortfallLocal = PricingCalculator.RoundToDigital(
            Math.Max(0m, nominalReturnLocal - refundableCapLocal));
        decimal availableCreditBsS = PricingCalculator.RoundToDigital(
            Math.Min(computed.AvailableCreditBsS, paidCap.RemainingLocal));
        decimal previewRate = sale.AppliedRate > 0m ? sale.AppliedRate : 1m;
        decimal availableCreditUsd = availableCreditBsS == computed.AvailableCreditBsS
            ? computed.ExcessUsd
            : PricingCalculator.ToUSD(availableCreditBsS, previewRate, 4);

        // Money Refund Wave 1: money refund is eligible only on a 100%-paid sale (no open
        // debt BEFORE the return) with collected money still inside the net-paid cap.
        bool canRefundMoney = computed.OpenDebtBeforeUsd <= BalanceToleranceUsd && paidCap.RemainingLocal > 0m;

        RefundPayoutSelection? payoutSelection = request.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund
            && request.RefundPayoutMethodId.HasValue
            ? await ResolveRefundPayoutSelectionAsync(
                request.RefundPayoutMethodId.Value,
                request.RefundReferenceNumber,
                cancellationToken,
                requireReferenceWhenMethodRequires: false)
            : null;

        var cashPlan = canRefundMoney && request.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund
            ? await ResolveCashRefundPlanAsync(
                sale,
                receivable,
                computed.ExcessUsd,
                computed.AvailableCreditBsS,
                paidCap.RemainingLocal,
                cancellationToken)
            : null;

        return new SalesReturnPreviewDto
        {
            OriginalSaleId = sale.Id,
            OriginalInvoiceNumber = sale.InvoiceNumber,
            EffectiveCustomerId = customerForValidation?.Id,
            OriginalExchangeRate = sale.AppliedRate > 0m ? sale.AppliedRate : 1m,
            TotalReturnedBsS = computed.TotalReturnedBsS,
            TotalReturnedUsd = computed.TotalReturnedUsd,
            RefundableCapBsS = refundableCapLocal,
            UnpaidSettlementShortfallBsS = unpaidShortfallLocal,
            OpenDebtBeforeUsd = computed.OpenDebtBeforeUsd,
            CxcDebtReducedUsd = computed.DebtReductionUsd,
            OpenDebtAfterUsd = computed.OpenDebtAfterUsd,
            ReceivableSettled = computed.OpenDebtBeforeUsd > BalanceToleranceUsd && computed.OpenDebtAfterUsd == 0m,
            AvailableCreditBsS = availableCreditBsS,
            AvailableCreditUsd = availableCreditUsd,
            EligibleCashRefundUsd = cashPlan?.RefundUsd ?? 0m,
            EligibleCashRefundBsS = cashPlan?.RefundBsS ?? 0m,
            CanRefundMoney = canRefundMoney,
            RefundPayoutMethodId = payoutSelection?.MethodId ?? request.RefundPayoutMethodId,
            RefundPayoutMethodName = payoutSelection?.MethodName,
            RefundCurrencyCode = payoutSelection?.CurrencyCode,
            RefundReferenceNumber = payoutSelection?.ReferenceNumber,
            RefundedUsd = cashPlan?.RefundUsd ?? 0m,
            RefundedLocal = cashPlan?.RefundBsS ?? 0m,
            RefundIsPhysicalCash = payoutSelection?.IsPhysicalCash,
            TotalGoodConditionUnits = computed.TotalGoodUnits,
            TotalDamagedMermaUnits = computed.TotalDamagedUnits,
            TotalCustodyReleasedUnits = computed.TotalCustodyUnits,
            RequiresRegisteredCustomerForCredit = isGeneral && computed.AvailableCreditBsS > 0m,
            Lines = computed.Lines
        };
    }

    public async Task<IReadOnlyList<SalesReturnSummaryDto>> GetReturnsForSaleAsync(
        int saleId,
        CancellationToken cancellationToken = default)
    {
        var returns = await _context.SalesReturns
            .AsNoTracking()
            .AsSplitQuery()
            .Include(r => r.Items)
            .Include(r => r.ExchangeOrder)
            .Include(r => r.CreatedByUser)
            .Include(r => r.AuthorizedByUser)
            .Where(r => r.OriginalOrderId == saleId)
            .OrderByDescending(r => r.CreatedAtUtc)
            .ThenByDescending(r => r.Id)
            .ToListAsync(cancellationToken);

        return returns.Select(MapSummaryDto).ToList();
    }

    public async Task<SalesReturnResultDto?> GetReturnByIdAsync(
        int returnId,
        CancellationToken cancellationToken = default)
    {
        var entity = await _context.SalesReturns
            .AsNoTracking()
            .AsSplitQuery()
            .Include(r => r.Items)
            .Include(r => r.OriginalOrder)
            .Include(r => r.ExchangeOrder)
            .Include(r => r.CreditLot)
            .Include(r => r.Receivable)
            .Include(r => r.CreatedByUser)
            .Include(r => r.AuthorizedByUser)
            .FirstOrDefaultAsync(r => r.Id == returnId, cancellationToken);

        if (entity == null)
        {
            return null;
        }

        var cashRefund = entity.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund
            ? await LoadCashRefundInfoAsync(entity.OriginalOrderId, entity.ReturnNumber, cancellationToken)
            : null;

        return BuildResultDto(entity, entity.OriginalOrder, entity.ExchangeOrder, entity.CreditLot, entity.Receivable, newPocketBalance: null, isReplay: false, cashRefund);
    }

    public async Task<(bool Exists, int? CashierId)> GetSaleOwnershipAsync(
        int saleId,
        CancellationToken cancellationToken = default)
    {
        var row = await _context.Sales
            .AsNoTracking()
            .Where(s => s.Id == saleId)
            .Select(s => new { s.CashierId })
            .FirstOrDefaultAsync(cancellationToken);

        return row is null ? (false, null) : (true, row.CashierId);
    }

    public async Task<(int? CreatedByUserId, int? OriginalSaleCashierId)?> GetReturnOwnershipAsync(
        int returnId,
        CancellationToken cancellationToken = default)
    {
        var row = await _context.SalesReturns
            .AsNoTracking()
            .Where(r => r.Id == returnId)
            .Select(r => new
            {
                r.CreatedByUserId,
                OriginalSaleCashierId = r.OriginalOrder != null ? r.OriginalOrder.CashierId : null
            })
            .FirstOrDefaultAsync(cancellationToken);

        return row is null ? null : (row.CreatedByUserId, row.OriginalSaleCashierId);
    }

    private sealed record ComputedReturnImpact(
        decimal TotalReturnedBsS,
        decimal TotalReturnedUsd,
        decimal OpenDebtBeforeUsd,
        decimal DebtReductionUsd,
        decimal OpenDebtAfterUsd,
        decimal ExcessUsd,
        decimal AvailableCreditBsS,
        decimal TotalGoodUnits,
        decimal TotalDamagedUnits,
        decimal TotalCustodyUnits,
        List<SalesReturnItemDto> Lines);

    private static ComputedReturnImpact ComputeReturnImpact(
        Sale sale,
        Receivable? receivable,
        CumulativeReturnSummary cumulativeReturns,
        IReadOnlyList<SalesReturnLineRequest> requestedLines)
    {
        if (requestedLines == null || requestedLines.Count == 0)
        {
            throw new ArgumentException("Debe seleccionar al menos un producto para devolver.");
        }

        var duplicateIds = requestedLines
            .GroupBy(l => l.OriginalOrderItemId)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();
        if (duplicateIds.Count > 0)
        {
            throw new ArgumentException("La solicitud contiene líneas repetidas de la misma factura.");
        }

        var saleItemsById = sale.Items.ToDictionary(i => i.Id);
        var lineDtos = new List<SalesReturnItemDto>();
        decimal totalReturnedBsS = 0m;
        decimal totalReturnedUsd = 0m;
        decimal totalGood = 0m;
        decimal totalDamaged = 0m;
        decimal totalCustody = 0m;

        foreach (var lineReq in requestedLines)
        {
            if (lineReq.GoodConditionQty < 0m || lineReq.DamagedMermaQty < 0m || lineReq.CustodyReleasedQty < 0m)
            {
                throw new ArgumentException("Las cantidades devueltas no pueden ser negativas.");
            }

            decimal good = Math.Round(lineReq.GoodConditionQty, 4, MidpointRounding.AwayFromZero);
            decimal damaged = Math.Round(lineReq.DamagedMermaQty, 4, MidpointRounding.AwayFromZero);
            decimal custody = Math.Round(lineReq.CustodyReleasedQty, 4, MidpointRounding.AwayFromZero);
            decimal totalQty = good + damaged + custody;

            if (totalQty <= 0m)
            {
                continue;
            }

            if (!saleItemsById.TryGetValue(lineReq.OriginalOrderItemId, out var saleItem))
            {
                throw new ArgumentException($"La línea {lineReq.OriginalOrderItemId} no pertenece a la factura #{sale.InvoiceNumber ?? sale.Id}.");
            }

            var (effectiveDelivered, availCustody) = GetEffectiveDeliveredAndCustodyQuantities(sale, saleItem);
            decimal alreadyDeliveredReturned = cumulativeReturns.DeliveredReturned.GetValueOrDefault(saleItem.Id);
            decimal availDelivered = Math.Max(0m, effectiveDelivered - alreadyDeliveredReturned);

            if (custody > availCustody)
            {
                throw new ArgumentException($"La cantidad devuelta en custodia para '{saleItem.ProductName}' ({custody:G29}) supera lo pendiente en custodia ({availCustody:G29}).");
            }

            if (availDelivered <= 0m && damaged > 0m)
            {
                throw new ArgumentException($"No aplica merma a mercancía en custodia ('{saleItem.ProductName}').");
            }

            if (good + damaged > availDelivered)
            {
                throw new ArgumentException($"La cantidad devuelta entregada para '{saleItem.ProductName}' ({good + damaged:G29}) supera lo disponible ({availDelivered:G29}).");
            }

            decimal alreadyReturnedTotal = cumulativeReturns.TotalReturnedQty.GetValueOrDefault(saleItem.Id);
            decimal alreadyCreditedBsS = cumulativeReturns.CreditedBsS.GetValueOrDefault(saleItem.Id);
            decimal alreadyCreditedUsd = cumulativeReturns.CreditedUsd.GetValueOrDefault(saleItem.Id);
            var (lineBsS, lineUsd, unitBsS, unitUsd) = CalculateHistoricalLineValue(
                sale,
                saleItem,
                totalQty,
                alreadyReturnedTotal,
                alreadyCreditedBsS,
                alreadyCreditedUsd);
            totalReturnedBsS = PricingCalculator.RoundToDigital(totalReturnedBsS + lineBsS);
            totalReturnedUsd = Math.Round(totalReturnedUsd + lineUsd, 4, MidpointRounding.AwayFromZero);
            totalGood += good;
            totalDamaged += damaged;
            totalCustody += custody;

            lineDtos.Add(new SalesReturnItemDto
            {
                OriginalOrderItemId = saleItem.Id,
                ProductId = saleItem.ProductId,
                ProductName = saleItem.ProductName,
                GoodConditionQty = good,
                DamagedMermaQty = damaged,
                CustodyReleasedQty = custody,
                TotalReturnedQty = totalQty,
                OriginalUnitPriceBsS = unitBsS,
                OriginalUnitPriceUsd = unitUsd,
                UnitCostAtSale = saleItem.UnitCostUSD,
                LineTotalBsS = lineBsS,
                LineTotalUsd = lineUsd
            });
        }

        if (lineDtos.Count == 0)
        {
            throw new ArgumentException("Debe indicar al menos una cantidad mayor a cero para devolver.");
        }

        decimal openDebtBefore = receivable != null && OpenCreditStatuses.Contains(receivable.Status)
            ? Math.Max(0m, receivable.BalanceUSD)
            : 0m;

        decimal debtReductionUsd = 0m;
        decimal openDebtAfter = openDebtBefore;
        decimal excessUsd = totalReturnedUsd;
        decimal availableCreditBsS = totalReturnedBsS;

        if (openDebtBefore > BalanceToleranceUsd)
        {
            debtReductionUsd = Math.Min(totalReturnedUsd, openDebtBefore);
            decimal rawAfter = Math.Round(openDebtBefore - totalReturnedUsd, 4, MidpointRounding.AwayFromZero);
            openDebtAfter = rawAfter <= BalanceToleranceUsd ? 0m : rawAfter;

            decimal rawExcessUsd = Math.Round(totalReturnedUsd - openDebtBefore, 4, MidpointRounding.AwayFromZero);
            if (rawExcessUsd <= BalanceToleranceUsd)
            {
                excessUsd = 0m;
                availableCreditBsS = 0m;
            }
            else
            {
                excessUsd = rawExcessUsd;
                decimal rate = sale.AppliedRate > 0m ? sale.AppliedRate : 1m;
                availableCreditBsS = PricingCalculator.RoundToDigital(excessUsd * rate);
            }
        }

        return new ComputedReturnImpact(
            totalReturnedBsS,
            totalReturnedUsd,
            openDebtBefore,
            debtReductionUsd,
            openDebtAfter,
            excessUsd,
            availableCreditBsS,
            totalGood,
            totalDamaged,
            totalCustody,
            lineDtos);
    }

    private static (decimal EffectiveDeliveredQty, decimal AvailableCustodyQty) GetEffectiveDeliveredAndCustodyQuantities(
        Sale sale,
        SaleItem item)
    {
        if (sale.DeliveryStatus == SaleDeliveryStatus.Delivered)
        {
            decimal nonCustodyReturned = Math.Max(0m, item.Quantity - item.ReturnedFromCustodyQuantity);
            return (Math.Max(item.DeliveredQuantity, nonCustodyReturned), 0m);
        }

        decimal custody = Math.Max(0m, item.Quantity - item.DeliveredQuantity - item.ReturnedFromCustodyQuantity);
        return (item.DeliveredQuantity, custody);
    }

    private SalesReturnResultDto BuildResultDto(
        SalesReturn entity,
        Sale? originalOrder,
        Sale? exchangeOrder,
        CustomerCreditLot? lot,
        Receivable? receivable,
        decimal? newPocketBalance,
        bool isReplay,
        CashRefundInfo? cashRefund = null,
        decimal refundableCapBsS = 0m,
        decimal unpaidSettlementShortfallBsS = 0m)
    {
        return new SalesReturnResultDto
        {
            Id = entity.Id,
            ReturnNumber = entity.ReturnNumber,
            OriginalOrderId = entity.OriginalOrderId,
            OriginalInvoiceNumber = originalOrder?.InvoiceNumber,
            CustomerId = entity.CustomerId,
            CustomerName = entity.CustomerName ?? originalOrder?.CustomerName ?? "CLIENTE GENERAL",
            ResolutionType = entity.ResolutionType,
            ResolutionLabel = GetResolutionLabel(entity.ResolutionType),
            ExchangeOrderId = entity.ExchangeOrderId,
            ExchangeInvoiceNumber = exchangeOrder?.InvoiceNumber,
            ExchangeTotalBsS = exchangeOrder?.TotalBsS,
            TotalReturnedBsS = entity.TotalReturnedBsS,
            TotalReturnedUsd = entity.TotalReturnedUsd,
            RefundableCapBsS = refundableCapBsS,
            UnpaidSettlementShortfallBsS = unpaidSettlementShortfallBsS,
            OriginalExchangeRate = entity.OriginalExchangeRate,
            CxcDebtReducedUsd = entity.CxcDebtReducedUsd,
            OpenDebtAfterUsd = receivable?.BalanceUSD ?? 0m,
            CreditNoteGeneratedBsS = entity.CreditNoteGeneratedBsS,
            CashRefundedUsd = entity.RefundedUsd != 0m ? entity.RefundedUsd : cashRefund?.RefundedUsd ?? 0m,
            CashRefundedBsS = entity.RefundedLocal != 0m ? entity.RefundedLocal : cashRefund?.RefundedBsS ?? 0m,
            CashRefundRate = entity.RefundRate ?? cashRefund?.Rate,
            CashTransactionId = entity.RefundCashTransactionId ?? cashRefund?.TransactionId,
            RefundPayoutMethodId = entity.RefundPayoutMethodId ?? cashRefund?.PaymentMethodId,
            RefundPayoutMethodName = entity.RefundPayoutMethodName,
            RefundCurrencyCode = entity.RefundCurrencyCode ?? cashRefund?.CurrencyCode,
            RefundReferenceNumber = entity.RefundReferenceNumber ?? cashRefund?.ReferenceNumber,
            RefundedUsd = entity.RefundedUsd != 0m ? entity.RefundedUsd : cashRefund?.RefundedUsd ?? 0m,
            RefundedLocal = entity.RefundedLocal != 0m ? entity.RefundedLocal : cashRefund?.RefundedBsS ?? 0m,
            RefundIsPhysicalCash = entity.RefundIsPhysicalCash ?? (cashRefund is null ? null : cashRefund.IsPhysicalCash),
            CreditLotId = entity.CreditLotId,
            CreditLotReceiptNumber = lot?.ReceiptNumber,
            NewCustomerLocalPocketBalance = newPocketBalance,
            ReasonCategory = entity.ReasonCategory,
            ReasonLabel = GetReasonLabel(entity.ReasonCategory),
            Notes = entity.Notes,
            CreatedByUserId = entity.CreatedByUserId,
            CreatedByUserName = entity.CreatedByUser?.Name ?? (entity.CreatedByUserId.HasValue ? $"Usuario #{entity.CreatedByUserId.Value}" : "Sistema"),
            AuthorizedByUserId = entity.AuthorizedByUserId,
            AuthorizedByUserName = entity.AuthorizedByUser?.Name ?? (entity.AuthorizedByUserId.HasValue ? $"Usuario #{entity.AuthorizedByUserId.Value}" : null),
            CreatedAtUtc = entity.CreatedAtUtc,
            IsReplay = isReplay,
            Items = entity.Items.Select(MapItemDto).ToList()
        };
    }
}
