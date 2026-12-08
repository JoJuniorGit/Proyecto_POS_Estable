using Core.DTOs;
using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Data;
using Sales.Module.Entities;

namespace Backend.API.Services.Sync;

/// <summary>
/// Handoff 03: reporte de reconciliación read-only. Compara el stock vivo del hub contra la suma
/// de sus movimientos (el stock se aplica por movimientos, nunca por cantidades absolutas) y
/// lista las ventas en cuarentena por conflicto de stock negativo.
/// </summary>
public sealed class SyncReconciliationService
{
    private const decimal DifferenceTolerance = 0.0001m;
    private const int MaxRows = 200;

    private readonly SalesDbContext _sales;
    private readonly InventoryDbContext _inventory;

    public SyncReconciliationService(SalesDbContext sales, InventoryDbContext inventory)
    {
        _sales = sales ?? throw new ArgumentNullException(nameof(sales));
        _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
    }

    public async Task<SyncReconciliationDto> GetAsync(CancellationToken cancellationToken = default)
    {
        var report = new SyncReconciliationDto
        {
            AppliedSales = await _sales.Sales
                .AsNoTracking()
                .CountAsync(sale => sale.SyncStatus == SaleSyncStatus.Applied, cancellationToken),
            ConflictSales = await _sales.Sales
                .AsNoTracking()
                .CountAsync(sale => sale.SyncStatus == SaleSyncStatus.Conflict, cancellationToken),
            AppliedStockMovements = await _inventory.StockMovements
                .AsNoTracking()
                .CountAsync(movement => movement.SaleSyncId != null, cancellationToken)
        };

        report.QuarantinedSales = await _sales.Sales
            .AsNoTracking()
            .Where(sale => sale.SyncStatus == SaleSyncStatus.Conflict)
            .OrderByDescending(sale => sale.Date)
            .Take(MaxRows)
            .Select(sale => new SyncReconciliationConflictDto
            {
                SaleSyncId = sale.SyncId,
                SaleId = sale.Id,
                Date = sale.Date,
                BusinessDay = sale.BusinessDay,
                Reason = sale.SyncConflictReason
            })
            .ToListAsync(cancellationToken);

        report.NegativeStockProducts = await _inventory.Products
            .AsNoTracking()
            .Where(product => !product.IsDeleted && product.StockQuantity < 0m)
            .OrderBy(product => product.StockQuantity)
            .Take(MaxRows)
            .Select(product => new SyncReconciliationProductDto
            {
                ProductSyncId = product.SyncId,
                SKU = product.SKU,
                Name = product.Name,
                StockQuantity = product.StockQuantity
            })
            .ToListAsync(cancellationToken);

        var syncedProductIds = await _inventory.StockMovements
            .AsNoTracking()
            .Where(movement => movement.SaleSyncId != null)
            .Select(movement => movement.ProductId)
            .Distinct()
            .ToListAsync(cancellationToken);

        if (syncedProductIds.Count > 0)
        {
            var movementSums = await _inventory.StockMovements
                .AsNoTracking()
                .Where(movement => syncedProductIds.Contains(movement.ProductId))
                .GroupBy(movement => movement.ProductId)
                .Select(group => new
                {
                    ProductId = group.Key,
                    Total = group.Sum(movement => movement.QuantityChange)
                })
                .ToDictionaryAsync(row => row.ProductId, row => row.Total, cancellationToken);

            // El archiver mueve movimientos antiguos fuera de la tabla activa; el ledger completo
            // del producto suma ambos para no reportar diferencias artificiales.
            var archivedSums = await _inventory.StockMovements_Archive
                .AsNoTracking()
                .Where(movement => syncedProductIds.Contains(movement.ProductId))
                .GroupBy(movement => movement.ProductId)
                .Select(group => new
                {
                    ProductId = group.Key,
                    Total = group.Sum(movement => movement.QuantityChange)
                })
                .ToDictionaryAsync(row => row.ProductId, row => row.Total, cancellationToken);

            foreach (var (productId, total) in archivedSums)
            {
                movementSums[productId] = movementSums.TryGetValue(productId, out var current)
                    ? current + total
                    : total;
            }

            var products = await _inventory.Products
                .AsNoTracking()
                .Where(product => syncedProductIds.Contains(product.Id) && !product.IsDeleted)
                .Select(product => new
                {
                    product.Id,
                    product.SyncId,
                    product.SKU,
                    product.Name,
                    product.StockQuantity
                })
                .ToListAsync(cancellationToken);

            report.LedgerDifferences = products
                .Select(product =>
                {
                    var movementSum = movementSums.TryGetValue(product.Id, out var total) ? total : (decimal?)null;
                    var difference = movementSum.HasValue ? product.StockQuantity - movementSum.Value : (decimal?)null;
                    return new
                    {
                        Product = product,
                        MovementSum = movementSum,
                        Difference = difference
                    };
                })
                .Where(row => row.Difference is null || Math.Abs(row.Difference.Value) > DifferenceTolerance)
                .OrderByDescending(row => Math.Abs(row.Difference ?? row.Product.StockQuantity))
                .Take(MaxRows)
                .Select(row => new SyncReconciliationProductDto
                {
                    ProductSyncId = row.Product.SyncId,
                    SKU = row.Product.SKU,
                    Name = row.Product.Name,
                    StockQuantity = row.Product.StockQuantity,
                    MovementSum = row.MovementSum,
                    Difference = row.Difference
                })
                .ToList();
        }

        return report;
    }
}
