using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sales.Module.Services;

/// <summary>
/// T3b2 (F2b, Paso 11/12, S5/S7): anulación sin pagos de una venta a crédito. La anulación
/// simple solo procede sin pagos de ningún tipo (saldo == original, sin asignaciones de abono y
/// sin pago inicial de venta mixta) y no genera caja; restituye todo el stock y el cupo. Todo
/// corre en UNA transacción bajo advisory lock por cliente (clase 3). Las devoluciones CxC
/// (incluido el reembolso en efectivo del excedente) viven en el motor general de devoluciones
/// (SalesReturnService).
/// </summary>
public partial class SalesService
{
    // Estados que representan deuda viva (S3): solo una obligación abierta admite devoluciones.
    private static readonly ReceivableStatus[] OpenCreditStatuses =
    {
        ReceivableStatus.Vigente,
        ReceivableStatus.Parcial,
        ReceivableStatus.Vencida
    };

    /// <summary>
    /// T3b2 (S7): anula una venta a crédito SIN pagos de ningún tipo (saldo vigente == original,
    /// sin asignaciones de abono y sin pago inicial de venta mixta). Restituye TODO el stock por el
    /// camino de inventario (motivo Return), marca la obligación Anulada con saldo 0 y la venta
    /// Cancelada; no genera movimientos de caja y el cupo se restituye implícitamente al dejar de
    /// computar la deuda. Con pago inicial el camino correcto es la devolución (reembolso por caja).
    /// </summary>
    public Task<CreditCancelResultDto> CancelCreditSaleAsync(
        int saleId,
        string? reason,
        int? actingUserId = null,
        CancellationToken cancellationToken = default)
        => CancelCreditSaleAsync(saleId, reason, actingUserId, claimContext: null, cancellationToken);

    public async Task<CreditCancelResultDto> CancelCreditSaleAsync(
        int saleId,
        string? reason,
        int? actingUserId,
        ClaimExecutionContext? claimContext,
        CancellationToken cancellationToken = default)
    {
        await _shiftOperationalLockGuard.EnsureSalesOperationsAllowedAsync(cancellationToken);

        if (!string.IsNullOrWhiteSpace(reason) && reason.Trim().Length > 500)
        {
            throw new ArgumentException("El motivo de la anulación excede la longitud máxima permitida (500 caracteres).");
        }

        var effectiveClaimContext = claimContext ?? new ClaimExecutionContext { ActingUserId = actingUserId };
        int retryAttempt = 0;
        var strategy = _context.Database.CreateExecutionStrategy();
        var result = await strategy.ExecuteAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Reintento transitorio: el tracker se limpia para re-leer el estado fresco (mismo
            // contrato del núcleo de cierre y del cobro CxC).
            if (retryAttempt++ > 0 || _context.Database.IsRelational())
            {
                _context.ChangeTracker.Clear();
            }

            await using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
                : null;

            if (transaction != null && _inventoryService != null)
            {
                await _inventoryService.EnrollInTransactionAsync(transaction.GetDbTransaction(), cancellationToken);
            }

            try
            {
                var sale = await GetSaleEntityAsync(saleId);

                var receivableRef = await _context.Receivables
                    .AsNoTracking()
                    .Where(receivable => receivable.SaleId == saleId)
                    .Select(receivable => new { receivable.Id, receivable.CustomerId })
                    .FirstOrDefaultAsync(cancellationToken);
                if (receivableRef == null)
                {
                    throw new InvalidOperationException($"La venta #{saleId} no posee una cuenta por cobrar asociada; la anulación a crédito solo procede sobre ventas financiadas.");
                }

                // Sección crítica POR CLIENTE (clase 3 = cartera CxC): serializa la anulación con
                // abonos, devoluciones y otras anulaciones concurrentes del mismo cliente.
                if (_context.Database.IsNpgsql())
                {
                    await _context.Database.ExecuteSqlRawAsync(
                        "SELECT pg_advisory_xact_lock({0}, {1})",
                        new object[] { 3, receivableRef.CustomerId },
                        cancellationToken);
                    await _context.Database.ExecuteSqlRawAsync(
                        "SELECT 1 FROM \"Receivables\" WHERE \"Id\" = {0} FOR UPDATE",
                        new object[] { receivableRef.Id },
                        cancellationToken);
                }

                await ManagementClaimService.ValidateAndConsumeInContextAsync(
                    _context,
                    ClaimResourceTypes.CreditCustomer,
                    receivableRef.CustomerId,
                    effectiveClaimContext,
                    consumeOnCommit: true,
                    cancellationToken: cancellationToken);

                var receivable = await _context.Receivables.FirstAsync(
                    candidate => candidate.Id == receivableRef.Id,
                    cancellationToken);

                if (!OpenCreditStatuses.Contains(receivable.Status))
                {
                    throw new InvalidOperationException($"La cuenta por cobrar de la venta #{saleId} está cerrada ({receivable.Status}); la venta a crédito ya fue anulada o liquidada.");
                }

                // Anulación sin pagos (S7): solo procede cuando NADA se pagó. Cualquier asignación
                // de abono, un pago inicial de venta mixta (SalePayment) o un saldo distinto del
                // original bloquean la anulación simple: el pago inicial es dinero real y su
                // restitución exige el flujo de devolución (con salida de caja), no una anulación
                // que promete cero movimiento de caja.
                bool hasAllocations = await _context.CreditPaymentAllocations
                    .AsNoTracking()
                    .AnyAsync(allocation => allocation.ReceivableId == receivable.Id
                        && !allocation.ReceivablePayment.IsVoided, cancellationToken);
                bool hasSalePayments = sale.Payments.Count > 0;
                if (hasAllocations || hasSalePayments || receivable.BalanceUSD != receivable.OriginalUSD)
                {
                    throw new InvalidOperationException($"No se puede anular la venta a crédito #{saleId}: la venta posee pagos registrados (pago inicial o abonos) o devoluciones previas (saldo ${receivable.BalanceUSD:F2} de ${receivable.OriginalUSD:F2}). Use el flujo de devolución para restituir el cupo.");
                }

                receivable.Status = ReceivableStatus.Anulada;
                receivable.BalanceUSD = 0m;
                sale.Status = SaleStatus.Cancelled;
                // Paso 14 (S3): fecha real de anulacion para las reversas de comision del periodo.
                sale.CancelledAtUtc = DateTime.UtcNow;

                await RestockCreditSaleItemsAsync(sale, actingUserId, cancellationToken);

                await _context.SaveChangesAsync(cancellationToken);
                if (transaction != null)
                {
                    await transaction.CommitAsync(cancellationToken);
                    if (_inventoryService != null)
                    {
                        await _inventoryService.DetachFromTransactionAsync(cancellationToken);
                    }
                }

                _logger?.LogInformation(
                    "[SalesService] Venta a crédito #{SaleId} anulada sin abonos: stock restituido, obligación #{ReceivableId} anulada y cupo del cliente #{CustomerId} restaurado.",
                    sale.Id, receivable.Id, receivable.CustomerId);

                return new CreditCancelResultDto
                {
                    SaleId = sale.Id,
                    ReceivableId = receivable.Id,
                    CustomerId = receivable.CustomerId,
                    CancelledOriginalUSD = receivable.OriginalUSD,
                    Status = receivable.Status,
                    SaleStatus = sale.Status,
                    CancelledAtUtc = DateTime.UtcNow,
                    Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim()
                };
            }
            catch
            {
                if (transaction != null)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    if (_inventoryService != null)
                    {
                        await _inventoryService.DetachFromTransactionAsync(CancellationToken.None);
                    }
                }
                throw;
            }
        });

        await NotifyCreditReceivablesChangedAsync(cancellationToken);
        return result;
    }

    /// <summary>
    /// Restituye TODO el stock de la venta anulada (motivo Return) por el mismo camino de
    /// inventario del cierre. Los servicios de adelanto de efectivo no manejan inventario físico
    /// y se excluyen, igual que en la deducción del checkout.
    /// </summary>
    private async Task RestockCreditSaleItemsAsync(Sale sale, int? actingUserId, CancellationToken cancellationToken)
    {
        if (_inventoryService == null || sale.Items == null || sale.Items.Count == 0)
        {
            return;
        }

        var productsDict = await LoadSaleProductsDictionaryAsync(
            sale.Items.Select(item => item.ProductId),
            cancellationToken);

        string reasonLabel = $"Anulación venta a crédito N° {sale.InvoiceNumber}";
        var requests = new List<StockDeductionRequest>();
        foreach (var saleItem in sale.Items)
        {
            if (productsDict.TryGetValue(saleItem.ProductId, out var product) && product.IsCashAdvance)
            {
                continue;
            }

            if (saleItem.Quantity <= 0m)
            {
                continue;
            }

            requests.Add(new StockDeductionRequest(
                saleItem.ProductId,
                saleItem.Quantity,
                reasonLabel,
                sale.Id,
                StockMovementOriginType.System,
                StockMovementReason.Return));
        }

        if (requests.Count > 0)
        {
            await _inventoryService.UpdateStockBatchAsync(
                requests,
                userId: actingUserId?.ToString(),
                allowNegativeStock: false,
                cancellationToken: cancellationToken);
        }
    }

    private async Task<Dictionary<int, SaleProductInfoDto>> LoadSaleProductsDictionaryAsync(
        IEnumerable<int> productIds,
        CancellationToken cancellationToken)
    {
        var ids = productIds.Distinct().ToList();
        if (_inventoryService == null || ids.Count == 0)
        {
            return new Dictionary<int, SaleProductInfoDto>();
        }

        var products = await _inventoryService.GetSaleProductsByIdsAsync(ids, cancellationToken);
        return products == null
            ? new Dictionary<int, SaleProductInfoDto>()
            : products.ToDictionary(product => product.Id);
    }
}
