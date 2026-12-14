using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.Common;
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore;

namespace Inventory.Module.Services;

/// <summary>
/// 8.180-T1 (S2-S4): sesiones de conteo físico ciego (Paso 6 del roadmap).
/// Reglas centrales:
/// - CIEGO: detalle/scan/set SOLO exponen producto + cantidad contada; teórico y costo viven
///   exclusivamente en <see cref="ReviewAsync"/> (Admin/Manager).
/// - Alcance: si la sesión tiene <c>ScopeCategoryId</c>, el producto debe pertenecer al subárbol
///   de esa categoría (BFS en memoria, provider-agnóstico).
/// - Guards de conteo (fail-fast en el scan/set): producto borrado, adelanto de efectivo, agrupador
///   individual y variante con stock compartido no se cuentan.
/// - Ciclo de vida: scan/set/remove solo en Open; Close congela teórico + costo; Apply (solo desde
///   Closed) ajusta el stock con Δ = contado − teórico congelado en UNA transacción junto al estado
///   Applied (lock transaccional + guard xmin); Cancel desde Open/Closed.
/// </summary>
public class StockCountService : IStockCountService
{
    private const int MaxNameLength = 80;
    private const int MaxNotesLength = 300;
    private const int MaxScopeProducts = 1000;
    private const int StockCountAdvisoryLockClass = 7;

    private readonly InventoryDbContext _context;
    private readonly IInventoryService _inventoryService;
    private readonly ICurrentUserService? _currentUserService;

    public StockCountService(
        InventoryDbContext context,
        IInventoryService inventoryService,
        ICurrentUserService? currentUserService = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(inventoryService);
        _context = context;
        _inventoryService = inventoryService;
        _currentUserService = currentUserService;
    }

    public async Task<StockCountSessionDto> CreateAsync(CreateStockCountRequestDto request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var name = (request.Name ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            throw new ArgumentException("El nombre de la sesión de conteo no puede estar vacío.", nameof(request));
        }
        if (name.Length > MaxNameLength)
        {
            throw new ArgumentException($"El nombre de la sesión de conteo no puede exceder los {MaxNameLength} caracteres.", nameof(request));
        }

        string? notes = request.Notes?.Trim();
        if (notes is { Length: 0 })
        {
            notes = null;
        }
        if (notes is not null && notes.Length > MaxNotesLength)
        {
            throw new ArgumentException($"Las notas de la sesión de conteo no pueden exceder los {MaxNotesLength} caracteres.", nameof(request));
        }

        var requestedProductIds = request.ScopeProductIds;
        var scopeType = ResolveScopeType(request, requestedProductIds);
        List<Product>? scopeProducts = null;

        switch (scopeType)
        {
            case StockCountScopeType.All:
                if (request.ScopeCategoryId.HasValue || requestedProductIds is { Count: > 0 })
                {
                    throw new ArgumentException(
                        "El alcance 'All' no admite categoría ni productos seleccionados.",
                        nameof(request));
                }
                break;

            case StockCountScopeType.Category:
                if (!request.ScopeCategoryId.HasValue)
                {
                    throw new ArgumentException(
                        "El alcance 'Category' requiere ScopeCategoryId.",
                        nameof(request));
                }
                if (requestedProductIds is { Count: > 0 })
                {
                    throw new ArgumentException(
                        "El alcance 'Category' no admite ScopeProductIds.",
                        nameof(request));
                }
                if (!await _context.Categories.AsNoTracking()
                        .AnyAsync(c => c.Id == request.ScopeCategoryId.Value, cancellationToken))
                {
                    throw new KeyNotFoundException($"Categoría con ID {request.ScopeCategoryId.Value} no encontrada.");
                }
                break;

            case StockCountScopeType.Products:
                if (request.ScopeCategoryId.HasValue)
                {
                    throw new ArgumentException(
                        "El alcance 'Products' no admite ScopeCategoryId.",
                        nameof(request));
                }
                scopeProducts = await ResolveScopeProductsAsync(requestedProductIds, cancellationToken);
                break;

            default:
                throw new ArgumentException("El tipo de alcance de la sesión no es válido.", nameof(request));
        }

        var session = new StockCountSession
        {
            Name = name,
            Status = StockCountStatus.Open,
            ScopeType = scopeType,
            ScopeCategoryId = scopeType == StockCountScopeType.Category ? request.ScopeCategoryId : null,
            CreatedByUserId = _currentUserService?.UserId,
            Notes = notes
        };

        if (scopeProducts is not null)
        {
            foreach (var product in scopeProducts)
            {
                session.ScopeProducts.Add(new StockCountSessionProduct { ProductId = product.Id });
            }
        }

        _context.StockCountSessions.Add(session);
        await _context.SaveChangesAsync(cancellationToken);

        return await BuildSessionDtoAsync(session.Id, cancellationToken);
    }

    public async Task<IReadOnlyList<StockCountSessionDto>> ListAsync(StockCountStatus? status = null, CancellationToken cancellationToken = default)
    {
        IQueryable<StockCountSession> query = _context.StockCountSessions.AsNoTracking();
        if (status.HasValue)
        {
            query = query.Where(s => s.Status == status.Value);
        }

        var sessions = await query
            .OrderByDescending(s => s.CreatedAt)
            .ThenByDescending(s => s.Id)
            .ToListAsync(cancellationToken);

        var itemCounts = await _context.StockCountItems.AsNoTracking()
            .GroupBy(i => i.StockCountSessionId)
            .Select(g => new { SessionId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.SessionId, x => x.Count, cancellationToken);

        var scopeProductCounts = await _context.StockCountSessionProducts.AsNoTracking()
            .GroupBy(sp => sp.StockCountSessionId)
            .Select(g => new { SessionId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.SessionId, x => x.Count, cancellationToken);

        var categories = await _context.Categories.AsNoTracking().ToListAsync(cancellationToken);
        var byId = categories.ToDictionary(c => c.Id);

        return sessions
            .Select(s => ToDto(
                s,
                itemCounts.TryGetValue(s.Id, out var count) ? count : 0,
                ResolveScopePath(s.ScopeCategoryId, byId),
                scopeProductCounts.TryGetValue(s.Id, out var scopeCount) ? scopeCount : 0))
            .ToList();
    }

    public async Task<StockCountDetailDto> GetDetailAsync(int id, CancellationToken cancellationToken = default)
    {
        var session = await _context.StockCountSessions.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException($"Sesión de conteo {id} no encontrada.");

        // 8.180-T1 (S3): detalle CIEGO — el ítem no incluye teórico ni costo.
        var items = await _context.StockCountItems.AsNoTracking()
            .Where(i => i.StockCountSessionId == id)
            .OrderBy(i => i.Product.Name)
            .ThenBy(i => i.ProductId)
            .Select(i => new StockCountItemDto(
                i.ProductId,
                i.Product.SKU,
                i.Product.Name,
                i.CountedQuantity,
                i.UpdatedAt ?? i.CreatedAt))
            .ToListAsync(cancellationToken);

        var path = await ResolveScopePathAsync(session.ScopeCategoryId, cancellationToken);
        var scopeProductCount = await _context.StockCountSessionProducts.AsNoTracking()
            .CountAsync(sp => sp.StockCountSessionId == id, cancellationToken);
        return new StockCountDetailDto(
            ToDto(session, items.Count, path, scopeProductCount),
            items);
    }

    public async Task<StockCountItemDto> ScanAsync(int id, ScanStockCountRequestDto request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var code = (request.Code ?? string.Empty).Trim();
        if (code.Length == 0)
        {
            throw new ArgumentException("El código escaneado no puede estar vacío.", nameof(request));
        }

        return await ExecuteUnderSessionLockAsync(
            id,
            async ct =>
            {
                var session = await GetOpenTrackedSessionAsync(id, ct);

                var product = await FindProductBySkuAsync(code, ct)
                    ?? throw new KeyNotFoundException($"Código no encontrado: '{code}'. Verifique el SKU o código de barras.");

                ValidateCountableProduct(product);
                if (!product.IsFractional && request.QuantityDelta % 1m != 0m)
                {
                    throw new ArgumentException($"El producto '{product.Name}' (SKU {product.SKU}) no admite cantidades decimales.", nameof(request));
                }
                await EnsureProductInScopeAsync(session, product, ct);

                DateTime now = DateTime.UtcNow;
                if (_context.Database.IsRelational())
                {
                    return await ApplyScanDeltaRelationalAsync(id, product, request.QuantityDelta, now, ct);
                }

                var item = await _context.StockCountItems
                    .FirstOrDefaultAsync(i => i.StockCountSessionId == id && i.ProductId == product.Id, ct);
                if (item is null)
                {
                    item = new StockCountItem { StockCountSessionId = id, ProductId = product.Id };
                    _context.StockCountItems.Add(item);
                }

                // El conteo nunca queda negativo: un decremento por debajo de 0 se ancla en 0.
                item.CountedQuantity = Math.Max(0m, item.CountedQuantity + request.QuantityDelta);
                item.UpdatedAt = now;
                await _context.SaveChangesAsync(ct);

                return new StockCountItemDto(product.Id, product.SKU, product.Name, item.CountedQuantity, now);
            },
            cancellationToken);
    }

    /// <summary>
    /// Lote 21 (S7): a relational scan is one atomic UPDATE (no read-modify-write), so two tablets
    /// scanning the same SKU never lose units. A missing row is inserted; if the insert races with
    /// another device the unique-index violation is retried a bounded number of times against the
    /// already-existing row. A decrement below zero is rejected instead of clamped.
    /// </summary>
    private async Task<StockCountItemDto> ApplyScanDeltaRelationalAsync(
        int sessionId,
        Product product,
        decimal quantityDelta,
        DateTime now,
        CancellationToken cancellationToken)
    {
        const int maxAttempts = 3;

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            int updated = await _context.StockCountItems
                .Where(i => i.StockCountSessionId == sessionId
                    && i.ProductId == product.Id
                    && i.CountedQuantity + quantityDelta >= 0m
                    && _context.StockCountSessions.Any(s => s.Id == sessionId && s.Status == StockCountStatus.Open))
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(i => i.CountedQuantity, i => i.CountedQuantity + quantityDelta)
                        .SetProperty(i => i.UpdatedAt, now),
                    cancellationToken);

            if (updated > 0)
            {
                decimal newQuantity = await _context.StockCountItems
                    .AsNoTracking()
                    .Where(i => i.StockCountSessionId == sessionId && i.ProductId == product.Id)
                    .Select(i => i.CountedQuantity)
                    .FirstAsync(cancellationToken);
                return new StockCountItemDto(product.Id, product.SKU, product.Name, newQuantity, now);
            }

            decimal? existingQuantity = await _context.StockCountItems
                .AsNoTracking()
                .Where(i => i.StockCountSessionId == sessionId && i.ProductId == product.Id)
                .Select(i => (decimal?)i.CountedQuantity)
                .FirstOrDefaultAsync(cancellationToken);

            if (existingQuantity.HasValue)
            {
                if (existingQuantity.Value + quantityDelta < 0m)
                {
                    throw new InvalidOperationException(
                        $"El conteo del producto '{product.Name}' (SKU {product.SKU}) no puede quedar negativo: " +
                        $"cantidad actual {existingQuantity.Value:G29}, ajuste {quantityDelta:G29}.");
                }

                var currentStatus = await _context.StockCountSessions
                    .AsNoTracking()
                    .Where(s => s.Id == sessionId)
                    .Select(s => (StockCountStatus?)s.Status)
                    .FirstOrDefaultAsync(cancellationToken);

                throw new InvalidOperationException(currentStatus.HasValue
                    ? $"La sesión de conteo #{sessionId} no está abierta (estado actual: {currentStatus.Value})."
                    : $"Sesión de conteo {sessionId} no encontrada.");
            }

            var item = new StockCountItem
            {
                StockCountSessionId = sessionId,
                ProductId = product.Id,
                CountedQuantity = Math.Max(0m, quantityDelta),
                UpdatedAt = now
            };
            _context.StockCountItems.Add(item);

            try
            {
                await _context.SaveChangesAsync(cancellationToken);
                return new StockCountItemDto(product.Id, product.SKU, product.Name, item.CountedQuantity, now);
            }
            catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
            {
                // Another tablet created the same (session, product) row first: drop our insert and
                // retry the atomic update against the row that now exists.
                _context.Entry(item).State = EntityState.Detached;
                if (attempt == maxAttempts)
                {
                    break;
                }
            }
        }

        throw new InvalidOperationException(
            $"No se pudo registrar el conteo del producto '{product.Name}' (SKU {product.SKU}) tras {maxAttempts} intentos por concurrencia.");
    }

    private static bool IsUniqueConstraintViolation(DbUpdateException exception)
    {
        if (exception.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        {
            return true;
        }

        string message = exception.InnerException?.Message ?? exception.Message;
        return message.Contains("23505", StringComparison.Ordinal)
            || message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase)
            || message.Contains("duplicate key", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<StockCountItemDto> SetCountedQuantityAsync(int id, int productId, SetCountedQuantityRequestDto request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.CountedQuantity < 0)
        {
            throw new ArgumentException("La cantidad contada no puede ser negativa.", nameof(request));
        }

        return await ExecuteUnderSessionLockAsync(
            id,
            async ct =>
            {
                var session = await GetOpenTrackedSessionAsync(id, ct);

                var product = await _context.Products.AsNoTracking()
                    .Include(p => p.ParentProduct)
                    .FirstOrDefaultAsync(p => p.Id == productId, ct)
                    ?? throw new KeyNotFoundException($"Producto {productId} no encontrado.");

                ValidateCountableProduct(product);
                if (!product.IsFractional && request.CountedQuantity % 1m != 0m)
                {
                    throw new ArgumentException($"El producto '{product.Name}' (SKU {product.SKU}) no admite cantidades decimales.", nameof(request));
                }
                await EnsureProductInScopeAsync(session, product, ct);

                DateTime now = DateTime.UtcNow;
                var item = await _context.StockCountItems
                    .FirstOrDefaultAsync(i => i.StockCountSessionId == id && i.ProductId == productId, ct);
                if (item is null)
                {
                    item = new StockCountItem
                    {
                        StockCountSessionId = id,
                        ProductId = productId,
                        CountedQuantity = request.CountedQuantity,
                        UpdatedAt = now
                    };
                    _context.StockCountItems.Add(item);
                }
                else
                {
                    item.CountedQuantity = request.CountedQuantity;
                    item.UpdatedAt = now;
                }

                await _context.SaveChangesAsync(ct);
                return new StockCountItemDto(product.Id, product.SKU, product.Name, item.CountedQuantity, now);
            },
            cancellationToken);
    }

    public async Task RemoveItemAsync(int id, int productId, CancellationToken cancellationToken = default)
    {
        await ExecuteUnderSessionLockAsync(
            id,
            async ct =>
            {
                // Solo una sesión Open admite edición (misma regla que scan/set).
                await GetOpenTrackedSessionAsync(id, ct);

                var item = await _context.StockCountItems
                    .FirstOrDefaultAsync(i => i.StockCountSessionId == id && i.ProductId == productId, ct)
                    ?? throw new KeyNotFoundException($"El producto {productId} no está en la sesión de conteo #{id}.");

                _context.StockCountItems.Remove(item);
                await _context.SaveChangesAsync(ct);
                return true;
            },
            cancellationToken);
    }

    public async Task<StockCountReviewDto> ReviewAsync(int id, CancellationToken cancellationToken = default)
    {
        var session = await _context.StockCountSessions.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException($"Sesión de conteo {id} no encontrada.");

        // Open = teórico LIVE (preview); Closed/Applied/Cancelled = congelado al cierre.
        var isPreview = session.Status == StockCountStatus.Open;

        var rows = await _context.StockCountItems.AsNoTracking()
            .Where(i => i.StockCountSessionId == id)
            .OrderBy(i => i.Product.Name)
            .ThenBy(i => i.ProductId)
            .Select(i => new
            {
                i.ProductId,
                i.Product.SKU,
                i.Product.Name,
                i.CountedQuantity,
                i.TheoreticalStock,
                i.UnitCostUSD,
                LiveStock = i.Product.StockQuantity,
                LiveCost = i.Product.CostPriceUSD
            })
            .ToListAsync(cancellationToken);

        var reviewItems = rows.Select(row =>
        {
            var theoretical = isPreview ? row.LiveStock : row.TheoreticalStock ?? 0m;
            var cost = isPreview ? row.LiveCost : row.UnitCostUSD ?? 0m;
            var difference = row.CountedQuantity - theoretical;
            // Redondeo fiscal: 2 decimales, AwayFromZero (regla de integridad financiera).
            var differenceValue = Math.Round(difference * cost, 2, MidpointRounding.AwayFromZero);
            return new StockCountReviewItemDto(
                row.ProductId, row.SKU, row.Name, row.CountedQuantity, theoretical, difference, cost, differenceValue, isPreview);
        }).ToList();

        decimal surplusQuantity = 0m, shortageQuantity = 0m, surplusValue = 0m, shortageValue = 0m;
        foreach (var item in reviewItems)
        {
            if (item.Difference > 0)
            {
                surplusQuantity += item.Difference;
                surplusValue += item.DifferenceValueUsd;
            }
            else if (item.Difference < 0)
            {
                shortageQuantity += -item.Difference;
                shortageValue += -item.DifferenceValueUsd;
            }
        }

        var unscanned = await CountUnscannedInScopeAsync(session, reviewItems.Count, cancellationToken);

        return new StockCountReviewDto(
            session.Id,
            session.Status,
            isPreview,
            reviewItems,
            surplusQuantity,
            shortageQuantity,
            surplusValue,
            shortageValue,
            surplusValue - shortageValue,
            unscanned);
    }

    public async Task<StockCountSessionDto> CloseAsync(int id, CancellationToken cancellationToken = default)
    {
        await ExecuteUnderSessionLockAsync(
            id,
            async ct =>
            {
                var session = await _context.StockCountSessions
                    .Include(s => s.Items)
                    .FirstOrDefaultAsync(s => s.Id == id, ct)
                    ?? throw new KeyNotFoundException($"Sesión de conteo {id} no encontrada.");

                if (session.Status != StockCountStatus.Open)
                {
                    throw new InvalidOperationException($"La sesión de conteo #{id} no está abierta (estado actual: {session.Status}).");
                }

                await FreezeSessionItemsAsync(session, ct);
                DateTime now = DateTime.UtcNow;
                session.Status = StockCountStatus.Closed;
                session.ClosedAt = now;
                session.UpdatedAt = now;
                await _context.SaveChangesAsync(ct);
                return true;
            },
            cancellationToken);

        return await BuildSessionDtoAsync(id, cancellationToken);
    }

    public async Task<StockCountSessionDto> ApplyAsync(int id, CancellationToken cancellationToken = default)
    {
        var appliedByUserId = _currentUserService?.UserId;

        // 8.180-T1 (S4) + Lote 8: transacción + advisory lock + recarga del estado ANTES de calcular
        // Δ = contado − teórico congelado (preservando ventas posteriores al cierre).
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

            if (_context.Database.IsNpgsql())
            {
                await _context.Database.ExecuteSqlRawAsync(
                    "SELECT pg_advisory_xact_lock({0}, {1})",
                    new object[] { StockCountAdvisoryLockClass, id },
                    cancellationToken);
            }

            // a) Carga TRACKEADA dentro de la transacción locked: serializa dos ApplyAsync concurrentes.
            var session = await _context.StockCountSessions
                .Include(s => s.Items)
                .FirstOrDefaultAsync(s => s.Id == id, cancellationToken)
                ?? throw new KeyNotFoundException($"Sesión de conteo {id} no encontrada.");

            if (session.Status != StockCountStatus.Closed)
            {
                throw new InvalidOperationException(session.Status == StockCountStatus.Applied
                    ? $"La sesión de conteo #{id} ya fue aplicada."
                    : $"La sesión de conteo #{id} debe estar cerrada para aplicarse (estado actual: {session.Status}).");
            }

            // b) Pre-validación estricta de TODOS los productos escaneados: si algo no es contable,
            // se aborta sin tocar stock ni estado (la transacción revierte todo).
            var productIds = session.Items.Select(i => i.ProductId).Distinct().OrderBy(pid => pid).ToList();
            if (_context.Database.IsNpgsql() && productIds.Count > 0)
            {
                var idArray = productIds.ToArray();
                await _context.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT 1 FROM \"Products\" WHERE \"Id\" = ANY({idArray}) ORDER BY \"Id\" FOR UPDATE",
                    cancellationToken);
            }

            var products = await _context.Products
                .Include(p => p.ParentProduct)
                .Where(p => productIds.Contains(p.Id))
                .ToListAsync(cancellationToken);
            var productById = products.ToDictionary(p => p.Id);

            var validationErrors = new List<string>();
            foreach (var item in session.Items)
            {
                if (!productById.TryGetValue(item.ProductId, out var product))
                {
                    validationErrors.Add($"Producto {item.ProductId} no encontrado.");
                    continue;
                }

                if (product.IsDeleted)
                {
                    validationErrors.Add($"'{product.Name}' (SKU {product.SKU}): {InventoryMessages.DeletedProductStockAdjustmentBlocked}");
                }
                else if (product.IsCashAdvance)
                {
                    validationErrors.Add($"'{product.Name}': {InventoryMessages.CashAdvanceStockAdjustmentBlocked}");
                }
                else if (product.IsGroupHeader && !product.IsStockShared)
                {
                    validationErrors.Add($"'{product.Name}': {InventoryMessages.GroupIndividualStockAdjustmentBlocked}");
                }
                else if (product.ParentProductId.HasValue && product.ParentProduct is not null && product.ParentProduct.IsStockShared)
                {
                    validationErrors.Add($"'{product.Name}': {InventoryMessages.VariantSharedStockAdjustmentBlocked}");
                }
            }

            if (validationErrors.Count > 0)
            {
                throw new InvalidOperationException(
                    $"No se puede aplicar la sesión de conteo #{id}: {string.Join(" | ", validationErrors)}");
            }

            var allowNegativeRaw = await _context.SystemSettings.AsNoTracking()
                .Where(s => s.Key == SettingKeys.AllowNegativeStock)
                .Select(s => s.Value)
                .FirstOrDefaultAsync(cancellationToken);
            bool allowNegativeStock = bool.TryParse(allowNegativeRaw, out var parsed) && parsed;

            // c) Δ = contado − teórico congelado; el stock resultante suma ese delta al stock LIVE
            // para no borrar ventas ocurridas entre CloseAsync y ApplyAsync.
            var stockGuardErrors = new List<string>();
            var requests = new List<StockDeductionRequest>();
            foreach (var item in session.Items)
            {
                var product = productById[item.ProductId];
                var currentStock = product.StockQuantity;
                var difference = item.CountedQuantity - (item.TheoreticalStock ?? currentStock);
                if (difference == 0m)
                {
                    continue;
                }

                // Fail-closed: con stock negativo deshabilitado el ajuste no puede dejar el stock
                // por debajo de cero.
                var resultingStock = currentStock + difference;
                if (!allowNegativeStock && resultingStock < 0m)
                {
                    stockGuardErrors.Add($"{product.Name} (SKU {product.SKU}): stock actual {currentStock:G29}, ajuste {difference:G29}, resultante {resultingStock:G29}");
                    continue;
                }

                requests.Add(new StockDeductionRequest(
                    item.ProductId,
                    difference,
                    $"Toma física #{session.Id}: {session.Name}",
                    SaleId: null,
                    OriginType: StockMovementOriginType.Manual,
                    ReasonCode: StockMovementReason.PhysicalCountCorrection,
                    AuthorizedByUserId: appliedByUserId,
                    SupplierInvoiceId: null,
                    Observation: $"Toma física #C-{session.Id} {session.Name}",
                    StockCountSessionId: session.Id));
            }

            if (stockGuardErrors.Count > 0)
            {
                throw new InvalidOperationException(
                    $"No se puede aplicar la sesión de conteo #{id} porque dejaría stock negativo en: {string.Join(" | ", stockGuardErrors)}");
            }

            // d) Claim del estado con guard xmin: si otro apply ganó la carrera → 409.
            session.Status = StockCountStatus.Applied;
            session.AppliedAt = DateTime.UtcNow;
            session.AppliedByUserId = appliedByUserId;
            session.UpdatedAt = DateTime.UtcNow;
            try
            {
                await _context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                throw new InvalidOperationException($"Otra operación está aplicando la sesión de conteo #{id}.");
            }
            catch (DbUpdateException)
            {
                // 8.180-T1 (fix verificación): un fallo de persistencia genérico no es necesariamente
                // una carrera de apply; el mensaje no debe inducir a reintentar a ciegas.
                throw new InvalidOperationException($"No se pudo aplicar la sesión de conteo #{id}. Verifique el estado de la sesión e intente nuevamente.");
            }

            // e) El batch comparte la transacción AMBIENTE (mismo DbContext scoped; hasExistingTx).
            if (requests.Count > 0)
            {
                await _inventoryService.UpdateStockBatchAsync(requests, allowNegativeStock: allowNegativeStock, cancellationToken: cancellationToken);
            }

            // f) Commit único: estado + movimientos.
            if (tx is not null)
            {
                await tx.CommitAsync(cancellationToken);
            }
        }, cancellationToken);

        return await BuildSessionDtoAsync(id, cancellationToken);
    }

    public async Task<StockCountSessionDto> CancelAsync(int id, CancellationToken cancellationToken = default)
    {
        var session = await _context.StockCountSessions
            .FirstOrDefaultAsync(s => s.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException($"Sesión de conteo {id} no encontrada.");

        if (session.Status is StockCountStatus.Applied or StockCountStatus.Cancelled)
        {
            throw new InvalidOperationException($"La sesión de conteo #{id} no puede cancelarse en su estado actual ({session.Status}).");
        }

        session.Status = StockCountStatus.Cancelled;
        session.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync(cancellationToken);

        return await BuildSessionDtoAsync(id, cancellationToken);
    }

    /// <summary>
    /// Congela existencia teórica y costo unitario por ítem con los valores VIGENTES al cerrar.
    /// Esos snapshots son la referencia absoluta del descuadre y del apply (inmutables después).
    /// </summary>
    private async Task FreezeSessionItemsAsync(StockCountSession session, CancellationToken cancellationToken)
    {
        var productIds = session.Items.Select(i => i.ProductId).Distinct().ToList();
        var products = await _context.Products.AsNoTracking()
            .Where(p => productIds.Contains(p.Id))
            .Select(p => new { p.Id, p.StockQuantity, p.CostPriceUSD })
            .ToDictionaryAsync(p => p.Id, cancellationToken);

        foreach (var item in session.Items)
        {
            if (!products.TryGetValue(item.ProductId, out var product))
            {
                throw new KeyNotFoundException($"Producto {item.ProductId} no encontrado al cerrar la sesión de conteo.");
            }

            item.TheoreticalStock = product.StockQuantity;
            item.UnitCostUSD = product.CostPriceUSD;
            item.UpdatedAt = DateTime.UtcNow;
        }
    }

    private async Task<T> ExecuteUnderSessionLockAsync<T>(
        int sessionId,
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        return await _context.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            bool hasExistingTx = _context.Database.CurrentTransaction != null;
            if (!hasExistingTx)
            {
                if (_context.Database.IsRelational())
                {
                    _context.ChangeTracker.Clear();
                }
                else
                {
                    DetachTrackedStockCountEntities();
                }
            }

            await using var tx = (!hasExistingTx && _context.Database.IsRelational())
                ? await _context.Database.BeginTransactionAsync(ct)
                : null;

            if (_context.Database.IsNpgsql())
            {
                await _context.Database.ExecuteSqlRawAsync(
                    "SELECT pg_advisory_xact_lock({0}, {1})",
                    new object[] { StockCountAdvisoryLockClass, sessionId },
                    ct);
            }

            var result = await operation(ct);

            if (tx is not null)
            {
                await tx.CommitAsync(ct);
            }

            return result;
        }, cancellationToken);
    }

    private void DetachTrackedStockCountEntities()
    {
        foreach (var entry in _context.ChangeTracker.Entries<StockCountSession>().ToList())
        {
            entry.State = EntityState.Detached;
        }

        foreach (var entry in _context.ChangeTracker.Entries<StockCountItem>().ToList())
        {
            entry.State = EntityState.Detached;
        }
    }

    private async Task<StockCountSession> GetOpenTrackedSessionAsync(int id, CancellationToken cancellationToken)
    {
        var session = await _context.StockCountSessions
            .FirstOrDefaultAsync(s => s.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException($"Sesión de conteo {id} no encontrada.");

        if (session.Status != StockCountStatus.Open)
        {
            throw new InvalidOperationException($"La sesión de conteo #{id} no está abierta (estado actual: {session.Status}).");
        }

        return session;
    }

    /// <summary>
    /// Busca por SKU exacto (case-sensitive, ya trimmeado; el SKU es el código de barras del repo).
    /// Se prioriza el producto vigente: si el único match está borrado, se devuelve para que el
    /// guard de conteo lo rechace con un 409 claro (en vez de un 404 confuso).
    /// </summary>
    private async Task<Product?> FindProductBySkuAsync(string code, CancellationToken cancellationToken)
    {
        string normalized = SkuNormalizer.Normalize(code);
        var active = await _context.Products.AsNoTracking()
            .Include(p => p.ParentProduct)
            .FirstOrDefaultAsync(p => p.SKU == normalized && !p.IsDeleted, cancellationToken);
        if (active is not null)
        {
            return active;
        }

        return await _context.Products.AsNoTracking()
            .Include(p => p.ParentProduct)
            .FirstOrDefaultAsync(p => p.SKU == normalized, cancellationToken);
    }

    private static void ValidateCountableProduct(Product product)
    {
        if (product.IsDeleted)
        {
            throw new InvalidOperationException(InventoryMessages.DeletedProductStockAdjustmentBlocked);
        }
        if (product.IsCashAdvance)
        {
            throw new InvalidOperationException(InventoryMessages.CashAdvanceStockAdjustmentBlocked);
        }
        if (product.IsGroupHeader && !product.IsStockShared)
        {
            throw new InvalidOperationException(InventoryMessages.GroupIndividualStockAdjustmentBlocked);
        }
        if (product.ParentProductId.HasValue && product.ParentProduct is not null && product.ParentProduct.IsStockShared)
        {
            throw new InvalidOperationException(InventoryMessages.VariantSharedStockAdjustmentBlocked);
        }
    }

    private async Task EnsureProductInScopeAsync(
        StockCountSession session,
        Product product,
        CancellationToken cancellationToken)
    {
        switch (session.ScopeType)
        {
            case StockCountScopeType.All:
                return;

            case StockCountScopeType.Category:
                if (session.ScopeCategoryId is not int scopeCategoryId)
                {
                    throw new InvalidOperationException(
                        $"La sesión de conteo #{session.Id} no tiene una categoría de alcance válida.");
                }

                var subtreeIds = await _context.ResolveCategorySubtreeIdsAsync(scopeCategoryId, cancellationToken);
                var inScope = await _context.ProductCategories.AsNoTracking()
                    .AnyAsync(pc => pc.ProductId == product.Id && subtreeIds.Contains(pc.CategoryId), cancellationToken);

                if (!inScope)
                {
                    throw new InvalidOperationException(
                        $"El producto '{product.Name}' (SKU {product.SKU}) no pertenece al alcance de la sesión de conteo #{session.Id}.");
                }
                return;

            case StockCountScopeType.Products:
                var inSelectedScope = await _context.StockCountSessionProducts.AsNoTracking()
                    .AnyAsync(
                        sp => sp.StockCountSessionId == session.Id && sp.ProductId == product.Id,
                        cancellationToken);

                if (!inSelectedScope)
                {
                    throw new InvalidOperationException(
                        $"El producto '{product.Name}' (SKU {product.SKU}) no pertenece a los productos seleccionados de la sesión de conteo #{session.Id}. " +
                        "Solo se pueden escanear o editar los productos del alcance.");
                }
                return;

            default:
                throw new InvalidOperationException(
                    $"La sesión de conteo #{session.Id} tiene un alcance no válido.");
        }
    }

    /// <summary>
    /// Valida el alcance Products al crear la sesión. A diferencia de <see cref="ValidateCountableProduct"/>
    /// (409 en scan/apply), una selección inválida en el alta es un error de payload (400).
    /// </summary>
    private static void ValidateScopeProduct(Product product)
    {
        if (!product.IsActive)
        {
            throw new ArgumentException(
                $"El producto '{product.Name}' (SKU {product.SKU}) está inactivo y no puede incluirse en el alcance.");
        }
        if (product.IsDeleted)
        {
            throw new ArgumentException(
                $"El producto '{product.Name}' (SKU {product.SKU}) está eliminado y no puede incluirse en el alcance.");
        }
        if (product.IsCashAdvance)
        {
            throw new ArgumentException(
                $"El producto '{product.Name}' (SKU {product.SKU}) es un adelanto de efectivo y no es inventariable.");
        }
        if (product.IsGroupHeader && !product.IsStockShared)
        {
            throw new ArgumentException(
                $"El producto '{product.Name}' (SKU {product.SKU}) es un agrupador sin stock propio y no es inventariable.");
        }
        if (product.ParentProductId.HasValue
            && product.ParentProduct is not null
            && product.ParentProduct.IsStockShared)
        {
            throw new ArgumentException(
                $"El producto '{product.Name}' (SKU {product.SKU}) es una variante de stock compartido y no es inventariable.");
        }
    }

    private static StockCountScopeType ResolveScopeType(
        CreateStockCountRequestDto request,
        IReadOnlyCollection<int>? productIds)
    {
        if (request.ScopeType.HasValue)
        {
            return request.ScopeType.Value;
        }

        var hasCategory = request.ScopeCategoryId.HasValue;
        var hasProducts = productIds is { Count: > 0 };

        if (hasCategory && hasProducts)
        {
            throw new ArgumentException(
                "Especifique ScopeType cuando envía categoría y productos seleccionados.",
                nameof(request));
        }

        if (hasCategory)
        {
            return StockCountScopeType.Category;
        }

        return hasProducts ? StockCountScopeType.Products : StockCountScopeType.All;
    }

    private async Task<List<Product>> ResolveScopeProductsAsync(
        List<int>? requestedIds,
        CancellationToken cancellationToken)
    {
        if (requestedIds is null || requestedIds.Count == 0)
        {
            throw new ArgumentException(
                "El alcance 'Products' requiere al menos un producto seleccionado.",
                nameof(requestedIds));
        }

        if (requestedIds.Count > MaxScopeProducts)
        {
            throw new ArgumentException(
                $"La selección no puede exceder {MaxScopeProducts} productos.",
                nameof(requestedIds));
        }

        if (requestedIds.Any(id => id <= 0))
        {
            throw new ArgumentException(
                "La selección de productos contiene IDs inválidos.",
                nameof(requestedIds));
        }

        var distinctIds = requestedIds.Distinct().ToList();
        if (distinctIds.Count != requestedIds.Count)
        {
            throw new ArgumentException(
                "La selección de productos contiene IDs duplicados.",
                nameof(requestedIds));
        }

        var products = await _context.Products.AsNoTracking()
            .Include(p => p.ParentProduct)
            .Where(p => distinctIds.Contains(p.Id))
            .ToListAsync(cancellationToken);

        var missingIds = distinctIds.Except(products.Select(p => p.Id)).ToList();
        if (missingIds.Count > 0)
        {
            throw new ArgumentException(
                $"Producto(s) no encontrado(s): {string.Join(", ", missingIds)}.",
                nameof(requestedIds));
        }

        foreach (var product in products)
        {
            ValidateScopeProduct(product);
        }

        var byId = products.ToDictionary(p => p.Id);
        return distinctIds.Select(id => byId[id]).ToList();
    }

    /// <summary>
    /// Productos del alcance que no fueron escaneados. En Products se cuenta exactamente la
    /// selección persistida menos los escaneos; en All/Category se conserva el filtro contable
    /// histórico.
    /// </summary>
    private async Task<int> CountUnscannedInScopeAsync(
        StockCountSession session,
        int scannedCount,
        CancellationToken cancellationToken)
    {
        if (session.ScopeType == StockCountScopeType.Products)
        {
            var selectedCount = await _context.StockCountSessionProducts.AsNoTracking()
                .CountAsync(sp => sp.StockCountSessionId == session.Id, cancellationToken);
            return Math.Max(0, selectedCount - scannedCount);
        }

        IQueryable<Product> query = _context.Products.AsNoTracking()
            .Where(p => p.IsActive && !p.IsDeleted && !p.IsCashAdvance)
            .Where(p => !(p.IsGroupHeader && !p.IsStockShared))
            .Where(p => p.ParentProduct == null || !p.ParentProduct.IsStockShared);

        if (session.ScopeType == StockCountScopeType.Category && session.ScopeCategoryId is int scopeId)
        {
            var subtreeIds = await _context.ResolveCategorySubtreeIdsAsync(scopeId, cancellationToken);
            var inScopeProductIds = _context.ProductCategories.AsNoTracking()
                .Where(pc => subtreeIds.Contains(pc.CategoryId))
                .Select(pc => pc.ProductId);
            query = query.Where(p => inScopeProductIds.Contains(p.Id));
        }

        var total = await query.CountAsync(cancellationToken);
        return Math.Max(0, total - scannedCount);
    }

    private async Task<string?> ResolveScopePathAsync(int? categoryId, CancellationToken cancellationToken)
    {
        if (categoryId is not int id)
        {
            return null;
        }

        var categories = await _context.Categories.AsNoTracking().ToListAsync(cancellationToken);
        return ResolveScopePath(categoryId, categories.ToDictionary(c => c.Id));
    }

    private static string? ResolveScopePath(int? categoryId, IReadOnlyDictionary<int, Category> byId)
    {
        if (categoryId is not int id || !byId.TryGetValue(id, out var category))
        {
            return null;
        }

        return CategoryHierarchy.Describe(category, byId).Path;
    }

    private async Task<StockCountSessionDto> BuildSessionDtoAsync(int id, CancellationToken cancellationToken)
    {
        var session = await _context.StockCountSessions.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == id, cancellationToken)
            ?? throw new KeyNotFoundException($"Sesión de conteo {id} no encontrada.");

        var itemsCount = await _context.StockCountItems.AsNoTracking()
            .CountAsync(i => i.StockCountSessionId == id, cancellationToken);
        var scopeProductCount = await _context.StockCountSessionProducts.AsNoTracking()
            .CountAsync(sp => sp.StockCountSessionId == id, cancellationToken);
        var path = await ResolveScopePathAsync(session.ScopeCategoryId, cancellationToken);

        return ToDto(session, itemsCount, path, scopeProductCount);
    }

    private static StockCountSessionDto ToDto(
        StockCountSession session,
        int itemsCount,
        string? scopeCategoryPath,
        int scopeProductCount) => new(
            session.Id,
            session.Name,
            session.Status,
            session.ScopeCategoryId,
            scopeCategoryPath,
            itemsCount,
            session.CreatedByUserId,
            session.CreatedAt,
            session.ClosedAt,
            session.AppliedAt)
    {
        ScopeType = session.ScopeType,
        ScopeProductCount = scopeProductCount
    };
}
