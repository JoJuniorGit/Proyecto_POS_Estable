using System.Security.Cryptography;
using System.Text.Json;
using Core.DTOs;
using Core.Entities;
using Core.Extensions;
using Core.Interfaces;
using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Inventory.Module.Services;

public partial class SupplierInvoiceService : ISupplierInvoiceService
{
    private const decimal MaxInvoiceNumericValue = 1_000_000_000m;
    private const decimal MaxMarginOverrideValue = 100_000m;
    public const int MaxBatchCatalogProductIds = 200;

    // 8.203: el confirm no puede aceptar una tasa arbitraria del cliente. Se tolera una
    // corrección menor (redondeos/diferencia del día) y se rechaza cualquier desvío material.
    private const decimal MaxConfirmRateDeviation = 0.10m;

    private readonly InventoryDbContext _context;
    private readonly ISystemSettingsService _systemSettingsService;
    private readonly ISupplierProductSimilaritySearch _similaritySearch;
    private readonly ICurrentUserService? _currentUserService;
    private readonly IMemoryCache? _memoryCache;
    private readonly ILogger<SupplierInvoiceService> _logger;
    private readonly ITodayExchangeRateProvider? _rateProvider;
    // 8.211-T3d (F3d): active monetary profile and manual pair quotes. Null keeps the historical
    // USD/Bs.S behavior for direct legacy compositions and unit tests.
    private readonly IMonetaryProfileService? _monetaryProfileService;
    private readonly ICurrencyRateService? _currencyRateService;

    public SupplierInvoiceService(
        InventoryDbContext context,
        ISystemSettingsService systemSettingsService,
        ISupplierProductSimilaritySearch similaritySearch,
        ICurrentUserService currentUserService,
        IProductManagementService productManagementService,
        IMemoryCache? memoryCache = null,
        ILogger<SupplierInvoiceService>? logger = null,
        ITodayExchangeRateProvider? rateProvider = null,
        IMonetaryProfileService? monetaryProfileService = null,
        ICurrencyRateService? currencyRateService = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(systemSettingsService);
        ArgumentNullException.ThrowIfNull(similaritySearch);
        ArgumentNullException.ThrowIfNull(currentUserService);
        ArgumentNullException.ThrowIfNull(productManagementService);

        _context = context;
        _systemSettingsService = systemSettingsService;
        _similaritySearch = similaritySearch;
        _currentUserService = currentUserService;
        _productManagementService = productManagementService;
        _memoryCache = memoryCache;
        _logger = logger ?? NullLogger<SupplierInvoiceService>.Instance;
        _rateProvider = rateProvider;
        _monetaryProfileService = monetaryProfileService;
        _currencyRateService = currencyRateService;
    }

    private static readonly JsonSerializerOptions IdempotencyJsonOptions = new(JsonSerializerDefaults.Web);

    private async Task<SupplierInvoiceDetailDto> StageInvoiceIdempotentlyAsync(
        StageSupplierInvoiceRequestDto request,
        SupplierInvoiceStageIdempotency idempotency,
        CancellationToken cancellationToken)
    {
        SupplierInvoiceDetailDto? result = null;
        int attempt = 0;

        await _context.Database.CreateExecutionStrategy().ExecuteAsync(async _ =>
        {
            if (attempt++ > 0)
            {
                _context.ChangeTracker.Clear();
            }

            idempotency.IsMismatch = false;
            idempotency.WasReplay = false;
            idempotency.PersistedInTransaction = false;

            await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
            try
            {
                var (handled, replay) = await TryBeginIdempotentTransactionAsync(
                    idempotency,
                    transaction,
                    statusCode: 201,
                    cancellationToken);
                if (handled)
                {
                    result = replay;
                    return;
                }

                var invoice = await StageInvoiceCoreAsync(request, cancellationToken);
                await CompleteSupplierInvoiceIdempotencyAsync(
                    idempotency,
                    invoice,
                    statusCode: 201,
                    cancellationToken);

                await transaction.CommitAsync(cancellationToken);
                idempotency.PersistedInTransaction = true;
                result = invoice;
            }
            catch (Exception ex) when (IsSupplierInvoiceIdempotencyUniqueViolation(ex))
            {
                var (handled, replay) = await TryResolveIdempotencyCollisionAsync(idempotency, transaction);
                if (handled)
                {
                    result = replay;
                    return;
                }

                throw;
            }
            catch (Exception)
            {
                await RollbackQuietlyAsync(transaction, cancellationToken);
                throw;
            }
        }, cancellationToken);

        if (idempotency.IsMismatch)
        {
            throw new InvalidOperationException(SupplierInvoiceStageIdempotency.PayloadMismatchMessage);
        }

        return result!;
    }

    private async Task<(bool Handled, SupplierInvoiceDetailDto? Replay)> TryBeginIdempotentTransactionAsync(
        SupplierInvoiceStageIdempotency idempotency,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction,
        int statusCode,
        CancellationToken cancellationToken)
    {
        await DeleteExpiredSupplierInvoiceIdempotencyAsync(idempotency, cancellationToken);
        var existing = await TryReadSupplierInvoiceIdempotencyRowAsync(idempotency, cancellationToken);
        if (existing is not null)
        {
            if (!MatchesIdempotencyOwnerAndPayload(existing, idempotency))
            {
                idempotency.IsMismatch = true;
                idempotency.PersistedInTransaction = true;
                await RollbackQuietlyAsync(transaction, cancellationToken);
                return (true, null);
            }

            var replay = TryDeserializeSupplierInvoiceReplay(existing.ResponseBody);
            if (replay is null)
            {
                throw new InvalidOperationException(SupplierInvoiceStageIdempotency.InProgressMessage);
            }

            idempotency.WasReplay = true;
            idempotency.PersistedInTransaction = true;
            await RollbackQuietlyAsync(transaction, cancellationToken);
            return (true, replay);
        }

        await ReserveSupplierInvoiceIdempotencyAsync(idempotency, statusCode, cancellationToken);
        return (false, null);
    }

    private async Task CompleteSupplierInvoiceIdempotencyAsync(
        SupplierInvoiceStageIdempotency idempotency,
        SupplierInvoiceDetailDto invoice,
        int statusCode,
        CancellationToken cancellationToken)
    {
        var responseBody = JsonSerializer.Serialize(invoice, IdempotencyJsonOptions);
        await _context.Database.ExecuteSqlRawAsync(
            "UPDATE \"IdempotentRequests\" SET \"ResponseBody\" = {0}, \"StatusCode\" = {1} WHERE \"Key\" = {2} AND \"RequestPath\" = {3}",
            new object[] { responseBody, statusCode, idempotency.Key, idempotency.RequestPath },
            cancellationToken);
    }

    private async Task<(bool Handled, SupplierInvoiceDetailDto? Replay)> TryResolveIdempotencyCollisionAsync(
        SupplierInvoiceStageIdempotency idempotency,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction)
    {
        await RollbackQuietlyAsync(transaction, CancellationToken.None);
        _context.ChangeTracker.Clear();
        var collision = await TryReadSupplierInvoiceIdempotencyRowAsync(idempotency, CancellationToken.None);
        if (collision is not null)
        {
            if (!MatchesIdempotencyOwnerAndPayload(collision, idempotency))
            {
                idempotency.IsMismatch = true;
                idempotency.PersistedInTransaction = true;
                return (true, null);
            }

            var replay = TryDeserializeSupplierInvoiceReplay(collision.ResponseBody);
            if (replay is not null)
            {
                idempotency.WasReplay = true;
                idempotency.PersistedInTransaction = true;
                return (true, replay);
            }
        }

        return (false, null);
    }

    private async Task DeleteExpiredSupplierInvoiceIdempotencyAsync(
        SupplierInvoiceStageIdempotency idempotency,
        CancellationToken cancellationToken)
    {
        await _context.Database.ExecuteSqlRawAsync(
            "DELETE FROM \"IdempotentRequests\" WHERE \"Key\" = {0} AND \"RequestPath\" = {1} AND \"ExpiresAtUtc\" <= {2}",
            new object[] { idempotency.Key, idempotency.RequestPath, DateTime.UtcNow },
            cancellationToken);
    }

    private async Task ReserveSupplierInvoiceIdempotencyAsync(
        SupplierInvoiceStageIdempotency idempotency,
        int statusCode = 201,
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        await _context.Database.ExecuteSqlRawAsync(
            "INSERT INTO \"IdempotentRequests\" (\"Key\", \"RequestPath\", \"PayloadHash\", \"StatusCode\", \"ResponseBody\", \"UserId\", \"CreatedAtUtc\", \"ExpiresAtUtc\") " +
            "VALUES ({0}, {1}, {2}, {3}, '', {4}, {5}, {6})",
            new object[]
            {
                idempotency.Key,
                idempotency.RequestPath,
                idempotency.PayloadHash,
                statusCode,
                idempotency.UserId.HasValue ? (object)idempotency.UserId.Value : DBNull.Value,
                now,
                now.Add(idempotency.Ttl)
            },
            cancellationToken);
    }

    private Task<SupplierInvoiceIdempotencyRow?> TryReadSupplierInvoiceIdempotencyRowAsync(
        SupplierInvoiceStageIdempotency idempotency,
        CancellationToken cancellationToken) =>
        _context.Database
            .SqlQueryRaw<SupplierInvoiceIdempotencyRow>(
                "SELECT \"PayloadHash\", \"ResponseBody\", \"UserId\" FROM \"IdempotentRequests\" WHERE \"Key\" = {0} AND \"RequestPath\" = {1} AND \"ExpiresAtUtc\" > {2}",
                idempotency.Key,
                idempotency.RequestPath,
                DateTime.UtcNow)
            .FirstOrDefaultAsync(cancellationToken);

    private static bool MatchesIdempotencyOwnerAndPayload(
        SupplierInvoiceIdempotencyRow row,
        SupplierInvoiceStageIdempotency idempotency)
    {
        if (row.UserId != idempotency.UserId || row.PayloadHash is not { } storedHash)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(storedHash, idempotency.PayloadHash);
    }

    private static SupplierInvoiceDetailDto? TryDeserializeSupplierInvoiceReplay(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<SupplierInvoiceDetailDto>(responseBody, IdempotencyJsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task RollbackQuietlyAsync(
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction,
        CancellationToken cancellationToken)
    {
        try
        {
            await transaction.RollbackAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[SupplierInvoice] Falló el rollback de la transacción idempotente.");
        }
    }

    private static bool IsSupplierInvoiceIdempotencyUniqueViolation(Exception exception)
    {
        var visited = new HashSet<Exception>();
        for (Exception? current = exception; current is not null && visited.Add(current); current = current.InnerException)
        {
            if (current is Npgsql.PostgresException postgres
                && postgres.SqlState == "23505"
                && (string.IsNullOrEmpty(postgres.ConstraintName)
                    || postgres.ConstraintName.Contains("IdempotentRequests", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (current.Message.Contains("IdempotentRequests", StringComparison.OrdinalIgnoreCase)
                && (current.Message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase)
                    || current.Message.Contains("duplicate key", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class SupplierInvoiceIdempotencyRow
    {
        public byte[]? PayloadHash { get; set; }
        public string? ResponseBody { get; set; }
        public int? UserId { get; set; }
    }

    public static List<int> NormalizeBatchCatalogProductIds(IReadOnlyList<int> productIds)
    {
        ArgumentNullException.ThrowIfNull(productIds);

        var orderedIds = new List<int>(Math.Min(productIds.Count, MaxBatchCatalogProductIds));
        var seenIds = new HashSet<int>();
        foreach (var productId in productIds)
        {
            if (productId <= 0 || !seenIds.Add(productId))
            {
                continue;
            }

            if (orderedIds.Count >= MaxBatchCatalogProductIds)
            {
                throw new ArgumentException(
                    $"Cannot query more than {MaxBatchCatalogProductIds} catalog products in a single batch.",
                    nameof(productIds));
            }

            orderedIds.Add(productId);
        }

        return orderedIds;
    }

    public async Task<IReadOnlyList<ProductDto>> GetCatalogProductsByIdsAsync(
        IReadOnlyList<int> productIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(productIds);

        var orderedIds = NormalizeBatchCatalogProductIds(productIds);
        if (orderedIds.Count == 0)
        {
            return Array.Empty<ProductDto>();
        }

        // Paridad exacta con GET /api/products/{id} (GetProductDtoByIdAsync): incluye ParentProduct,
        // Variants y CategoryRefs en lote sin filtrar IsDeleted/IsActive ni recalcular tasa BCV.
        var products = await _context.Products
            .AsNoTracking()
            .AsSplitQuery()
            .Include(p => p.ParentProduct)
            .Include(p => p.Variants)
            .Where(p => orderedIds.Contains(p.Id))
            .ToListAsync(cancellationToken);

        if (products.Count == 0)
        {
            return Array.Empty<ProductDto>();
        }

        var foundIds = products.Select(p => p.Id).ToList();
        var categoryLinks = await _context.ProductCategories
            .AsNoTracking()
            .Where(pc => foundIds.Contains(pc.ProductId))
            .OrderBy(pc => pc.Category.Name)
            .Select(pc => new { pc.ProductId, Category = new CategoryRefDto(pc.CategoryId, pc.Category.Name) })
            .ToListAsync(cancellationToken);

        var categoriesByProductId = categoryLinks
            .GroupBy(link => link.ProductId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<CategoryRefDto>)group.Select(link => link.Category).ToList());

        var productsById = products.ToDictionary(p => p.Id);
        var result = new List<ProductDto>(products.Count);
        foreach (var productId in orderedIds)
        {
            if (!productsById.TryGetValue(productId, out var product))
            {
                continue;
            }

            categoriesByProductId.TryGetValue(productId, out var categories);
            result.Add(product.ToDto(canViewCost: true, categories));
        }

        return result;
    }

    private void InvalidateProductCache(IEnumerable<Product> products)
    {
        if (_memoryCache is null)
        {
            return;
        }

        foreach (var product in products)
        {
            if (string.IsNullOrWhiteSpace(product.SKU))
            {
                continue;
            }

            var sku = product.SKU.Trim();
            var upperSku = sku.ToUpperInvariant();
            _memoryCache.Remove($"product_quick_{sku}");
            _memoryCache.Remove($"product_quick_{upperSku}");
        }
    }

    private static SupplierInvoiceDetailDto ToDetailDto(SupplierInvoice invoice) => new(
        invoice.Id,
        invoice.SupplierId,
        invoice.Status.ToString(),
        invoice.Currency,
        invoice.AppliedRate,
        invoice.Lines.Select(ToLineDto).ToArray());

    private static SupplierInvoiceLineDto ToLineDto(SupplierInvoiceLine line) => new(
        line.Id,
        line.SupplierCode,
        line.Barcode,
        line.Name,
        line.Quantity,
        line.UnitCostDocument,
        line.UnitCostUSD,
        line.Status.ToString(),
        line.ResolvedProductId,
        line.OldCostPriceUSD,
        line.OldProfitMarginRetail,
        line.OldProfitMarginWholesale,
        line.OldStockQuantity,
        line.MarginRetailOverride,
        line.MarginWholesaleOverride,
        line.SuggestedRetailPriceUSD,
        line.SuggestedWholesalePriceUSD,
        line.IsApproved,
        line.MatchMethod.ToString(),
        line.OcrNameConfidence,
        line.OcrQuantityConfidence,
        line.OcrUnitCostConfidence,
        line.ConversionFactor,
        // 8.184-T2 (S5): regla per-línea persistida (null = hereda la regla de la factura); la UI
        // repobla el selector con este valor al recargar el borrador.
        line.RoundingRule);
}
