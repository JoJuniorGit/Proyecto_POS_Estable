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
