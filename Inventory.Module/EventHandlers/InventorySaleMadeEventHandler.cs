using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using Core.Events;
using Core.Interfaces;
using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Inventory.Module.EventHandlers;

public class InventorySaleMadeEventHandler : INotificationHandler<SaleMadeEvent>
{
    private readonly IInventoryService _inventoryService;
    private readonly InventoryDbContext _context;
    private readonly ILogger<InventorySaleMadeEventHandler>? _logger;

    public InventorySaleMadeEventHandler(
        IInventoryService inventoryService,
        InventoryDbContext context,
        ILogger<InventorySaleMadeEventHandler>? logger = null)
    {
        _inventoryService = inventoryService;
        _context = context;
        _logger = logger;
    }

    public async Task Handle(SaleMadeEvent notification, CancellationToken cancellationToken)
    {
        var reason = $"Sale #{notification.SaleId}";
        string? invoiceReason = notification.InvoiceNumber.HasValue ? $"Sale #{notification.InvoiceNumber.Value}" : null;

        try
        {
            await TryDeductSaleStockOnceAsync(notification, reason, invoiceReason, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[InventoryHandler] Fallo temporal al deducir stock en Venta #{SaleId}. Reintentando...", notification.SaleId);

            bool success = false;
            Exception lastException = ex;
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    await Task.Delay(500 * (int)Math.Pow(2, i), cancellationToken);
                    await TryDeductSaleStockOnceAsync(notification, reason, invoiceReason, cancellationToken);
                    success = true;
                    break;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception retryEx)
                {
                    lastException = retryEx;
                    _logger?.LogDebug(retryEx, "[InventoryHandler] Reintento {Attempt} falló al deducir stock para Venta #{SaleId}", i + 1, notification.SaleId);
                }
            }

            if (!success)
            {
                _logger?.LogCritical(lastException, "[InventoryHandler] CRÍTICO: Fallaron todos los reintentos para deducir stock en Venta #{SaleId}.", notification.SaleId);
                ExceptionDispatchInfo.Capture(lastException).Throw();
            }
        }
    }

    private async Task TryDeductSaleStockOnceAsync(
        SaleMadeEvent notification,
        string reason,
        string? invoiceReason,
        CancellationToken cancellationToken)
    {
        await _context.Database.CreateExecutionStrategy().ExecuteAsync(async _ =>
        {
            bool hasExistingTx = _context.Database.CurrentTransaction != null;
            if (!hasExistingTx)
            {
                _context.ChangeTracker.Clear();
            }

            await using var tx = (!hasExistingTx && _context.Database.IsRelational())
                ? await _context.Database.BeginTransactionAsync(cancellationToken)
                : null;

            try
            {
                if (_context.Database.IsNpgsql())
                {
                    // Lote 8: serializa entregas/reintentos concurrentes por SaleId junto al lock de checkout (clase 2).
                    await _context.Database.ExecuteSqlRawAsync(
                        "SELECT pg_advisory_xact_lock({0}, {1})",
                        new object[] { 2, notification.SaleId },
                        cancellationToken);
                }

                // 8.7-B4: una única carga de productos para todos los ítems (sin N+1).
                var requestedIds = notification.Items.Select(i => i.ProductId).Distinct().ToList();
                var products = await _context.Products
                    .AsNoTracking()
                    .Include(p => p.ParentProduct)
                    .Where(p => requestedIds.Contains(p.Id))
                    .ToDictionaryAsync(p => p.Id, cancellationToken);

                // Idempotencia en lote (H-INV-1 / DST-1): se re-consulta dentro de la transacción locked
                // en cada intento para que un retry nunca duplique una deducción ya persistida.
                var effectiveIds = new HashSet<int>(requestedIds);
                foreach (var item in notification.Items)
                {
                    if (products.TryGetValue(item.ProductId, out var product)
                        && product.ParentProductId.HasValue
                        && product.ParentProduct != null
                        && product.ParentProduct.IsStockShared)
                    {
                        effectiveIds.Add(product.ParentProductId.Value);
                    }
                }

                var existingMovements = await _context.StockMovements
                    .AsNoTracking()
                    .Where(sm =>
                        effectiveIds.Contains(sm.ProductId)
                        && (sm.SaleId == notification.SaleId
                            || sm.Reason == reason
                            || sm.Reason.EndsWith($"| {reason}")
                            || (invoiceReason != null && (sm.Reason == invoiceReason || sm.Reason.EndsWith($"| {invoiceReason}")))))
                    .Select(sm => new { sm.ProductId, sm.Reason, sm.SaleId })
                    .ToListAsync(cancellationToken);

                var pending = new List<Core.Interfaces.StockDeductionRequest>();
                foreach (var item in notification.Items)
                {
                    var product = products.TryGetValue(item.ProductId, out var prod) ? prod : null;

                    int effectiveProductId = item.ProductId;
                    if (product?.ParentProductId.HasValue == true && product.ParentProduct != null && product.ParentProduct.IsStockShared)
                    {
                        effectiveProductId = product.ParentProductId.Value;
                    }

                    if (product != null && product.IsCashAdvance)
                    {
                        continue;
                    }

                    var already = existingMovements.Any(m =>
                        (m.ProductId == item.ProductId || m.ProductId == effectiveProductId)
                        && (m.SaleId == notification.SaleId
                            || m.Reason == reason
                            || m.Reason.EndsWith($"| {reason}")
                            || (invoiceReason != null && (m.Reason == invoiceReason || m.Reason.EndsWith($"| {invoiceReason}")))));

                    if (already)
                    {
                        _logger?.LogInformation("[InventoryHandler] Deducción ya procesada previamente para producto {ProductId} en Venta #{SaleId} (Factura #{InvoiceNumber}). Omitiendo.", item.ProductId, notification.SaleId, notification.InvoiceNumber);
                        continue;
                    }

                    pending.Add(new Core.Interfaces.StockDeductionRequest(item.ProductId, -item.Quantity, invoiceReason ?? reason, notification.SaleId));
                }

                if (pending.Count > 0)
                {
                    await _inventoryService.UpdateStockBatchAsync(pending, allowNegativeStock: true, cancellationToken: cancellationToken);
                }

                if (tx is not null)
                {
                    await tx.CommitAsync(cancellationToken);
                }
            }
            catch
            {
                if (tx is not null)
                {
                    await tx.RollbackAsync(CancellationToken.None);
                }

                throw;
            }
        }, cancellationToken);
    }
}