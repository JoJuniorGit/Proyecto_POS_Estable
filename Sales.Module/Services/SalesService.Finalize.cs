using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Core.Events;
using Core.Helpers;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sales.Module.Entities;

namespace Sales.Module.Services;

public partial class SalesService
{
    // Post-commit detach must never fail a persisted sale: CancellationToken.None because the
    // caller's token may already be cancelled, and a detach failure only leaks enrolment state.
    private async Task DetachInventorySafelyAsync()
    {
        if (_inventoryService == null)
        {
            return;
        }

        try
        {
            await _inventoryService.DetachFromTransactionAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[SalesService] Detach de inventario post-commit falló; la venta ya quedó persistida.");
        }
    }

    /// <summary>
    /// Audit Round 3 Wave 2 (S2/#18): single 100%-paid completion shared by checkout and
    /// hold. Caller keeps its own cash-change recording, credit receivable creation (via
    /// <paramref name="beforeStockDeduction"/>), idempotency record and SaveChanges/commit;
    /// this helper only freezes the completed sale, deducts stock and queues the outbox.
    /// </summary>
    private async Task<IReadOnlyList<SaleItemSnapshot>> FinalizeCompletedSaleAsync(
        Sale sale,
        MonetaryProfileSnapshot monetaryProfile,
        decimal anchoredRate,
        decimal? calculationRate,
        decimal totalPaidUsd,
        decimal totalPaidBsS,
        string? stockUserId,
        IReadOnlyList<CashTransaction> addedCashIncomeTransactions,
        string changeMarker,
        decimal changeGivenBsS = 0m,
        SaleDeliveryStatus? deliveryStatus = null,
        Func<Task>? beforeStockDeduction = null,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default,
        decimal financedBsS = 0m)
    {
        if (_inventoryService == null)
        {
            throw new InvalidOperationException("El servicio de inventario no está configurado para finalizar ventas.");
        }

        sale.Status = SaleStatus.Completed;
        ClearHoldClaim(sale);
        if (deliveryStatus.HasValue)
        {
            sale.DeliveryStatus = deliveryStatus.Value;
        }
        sale.Date = DateTime.UtcNow;
        sale.AppliedRate = RoundSnapshotRate(anchoredRate, monetaryProfile);
        await RecalculateTotalAsync(sale, cancellationToken: cancellationToken, calculationRate: calculationRate);

        sale.PrimaryAmount = sale.TotalUSD;
        sale.SecondaryAmount = string.Equals(monetaryProfile.MonetaryMode, "Dual", StringComparison.Ordinal) ? sale.TotalBsS : null;
        sale.AppliedRateSource = ResolveAppliedRateSource(monetaryProfile);
        sale.PrimaryCurrencyCode = monetaryProfile.PrimaryCurrencyCode;
        sale.SecondaryCurrencyCode = monetaryProfile.SecondaryCurrencyCode;
        sale.MonetaryMode = monetaryProfile.MonetaryMode;
        sale.FinalPaidAmountBsS = PricingCalculator.RoundToDigital(totalPaidBsS);
        ApplyLocalCostSnapshots(sale);

        _ = totalPaidUsd;
        // El ajuste persistido es el residuo real tras descontar el vuelto entregado y el monto
        // financiado a crédito: negativo cuando se perdonó efectivo físico Bs.S (<= tolerancia),
        // positivo cuando se retuvieron centavos de vuelto físico; nunca incluye vuelto, crédito ni IGTF.
        sale.RoundingAdjustment = CheckoutCalculationService.ComputeRoundingAdjustment(
            totalPaidBsS + financedBsS,
            sale.TotalBsS,
            changeGivenBsS);

        var paymentsToRemove = sale.Payments.Where(p => p.Amount == 0m && p.AmountBsS == 0m).ToList();
        foreach (var payment in paymentsToRemove)
        {
            sale.Payments.Remove(payment);
        }

        if (beforeStockDeduction != null)
        {
            await beforeStockDeduction();
        }

        var productsDict = new Dictionary<int, SaleProductInfoDto>();
        if (sale.Items != null)
        {
            var productIds = sale.Items.Select(i => i.ProductId).Distinct().ToList();
            var fetched = await _inventoryService.GetSaleProductsByIdsAsync(productIds, cancellationToken);
            if (fetched != null)
            {
                productsDict = fetched.ToDictionary(p => p.Id);
            }

            var stockDeductions = new List<StockDeductionRequest>();
            foreach (var item in sale.Items)
            {
                if (productsDict.TryGetValue(item.ProductId, out var product) && product.IsCashAdvance)
                {
                    continue;
                }

                stockDeductions.Add(new StockDeductionRequest(
                    item.ProductId,
                    -item.Quantity,
                    $"Sale #{sale.Id}",
                    sale.Id));
            }

            if (stockDeductions.Count > 0)
            {
                var allowNegativeStock = await IsAllowNegativeStockEnabledAsync();
                await _inventoryService.UpdateStockBatchAsync(
                    stockDeductions,
                    userId: stockUserId,
                    allowNegativeStock: allowNegativeStock,
                    cancellationToken: cancellationToken);
            }
        }

        if (!sale.InvoiceNumber.HasValue)
        {
            sale.InvoiceNumber = await InvoiceNumberGenerator.GenerateNextAsync(_context, cancellationToken);
        }

        foreach (var cashTx in addedCashIncomeTransactions)
        {
            cashTx.Description = $"Factura N° {sale.InvoiceNumber.Value}";
        }

        foreach (var changeTx in _context.CashTransactions.Local
            .Where(t => t.SaleId == sale.Id && t.Description == changeMarker))
        {
            changeTx.Description = $"Vuelto — Venta POS — Factura N° {sale.InvoiceNumber.Value}";
        }

        foreach (var creditMove in _context.CustomerCreditMovements.Local
            .Where(m => m.RelatedSaleId == sale.Id && m.MovementType == CustomerCreditMovementType.PosConsumption))
        {
            creditMove.Reason = $"Cobro en POS - Factura N° {sale.InvoiceNumber.Value}";
        }

        var outboxPayload = JsonSerializer.Serialize(new
        {
            SaleId = sale.Id,
            InvoiceNumber = sale.InvoiceNumber.Value,
            Date = sale.Date,
            TotalUSD = sale.TotalUSD,
            TotalBsS = sale.TotalBsS,
            CashierId = sale.CashierId,
            IdempotencyKey = idempotencyKey,
            Items = sale.Items?.Select(i => new { i.ProductId, i.Quantity, i.UnitPrice, i.Subtotal }).ToList()
        });

        _context.OutboxMessages.Add(new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = "SaleCompleted",
            Payload = outboxPayload,
            CreatedAtUtc = DateTime.UtcNow,
            NextRetryUtc = DateTime.UtcNow,
            Status = "Pending",
            RetryCount = 0
        });

        // Cash advances never deduct stock, so they stay out of the SaleMadeEvent snapshot too.
        return (sale.Items ?? Enumerable.Empty<SaleItem>())
            .Where(i => !productsDict.TryGetValue(i.ProductId, out var prod) || !prod.IsCashAdvance)
            .Select(i => new SaleItemSnapshot(i.ProductId, i.Quantity))
            .ToList();
    }
}
