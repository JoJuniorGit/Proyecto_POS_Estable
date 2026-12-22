using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Core.Logging;
using Inventory.Module.Data;
using Inventory.Module.Services.PriceList;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;

namespace Inventory.Module.Services;

/// <summary>
/// 06-E: preview y aplicación de listas de precio. El preview es de solo lectura y compara el
/// archivo contra el catálogo; el apply revalida el piso actual y crea versiones append-only.
/// </summary>
public sealed class PriceListService : IPriceListService
{
    private const decimal MaxPriceUsd = 1_000_000m;
    private const int MaxApplyItems = PriceListFileParser.MaxDataRows;
    private const int MaxProductSkuLength = 50;
    private const int MaxProductNameLength = 100;

    private readonly InventoryDbContext _context;
    private readonly ICurrentUserService _currentUserService;
    private readonly ITodayExchangeRateProvider? _rateProvider;

    public PriceListService(
        InventoryDbContext context,
        ICurrentUserService currentUserService,
        ITodayExchangeRateProvider? rateProvider = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(currentUserService);
        _context = context;
        _currentUserService = currentUserService;
        _rateProvider = rateProvider;
    }

    public async Task<PriceListPreviewDto> PreviewAsync(
        byte[] content,
        string fileName,
        int? supplierId,
        bool autoCreateMissing = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        EnsureCatalogMutationPermission();

        var parsed = PriceListFileParser.Parse(content, fileName);
        var rate = parsed.Currency == "VES"
            ? await ResolveRateAsync(cancellationToken)
            : 1m;
        var products = await LoadProductLookupsAsync(supplierId, cancellationToken);
        var warnings = new List<string>(parsed.Warnings);

        var grouped = GroupRows(parsed.Rows, warnings);
        var rows = new List<PriceListRowDto>(grouped.Count);
        var matched = 0;
        var unmatched = 0;
        var valid = 0;
        var willCreate = 0;

        foreach (var row in grouped)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var match = ResolveProduct(products, row);
            var product = match?.Product;
            var priceUsd = 0m;
            string? skipReason = row.Error;

            if (skipReason is null)
            {
                priceUsd = parsed.Currency == "VES"
                    ? Math.Round(row.Price / rate, 2, MidpointRounding.AwayFromZero)
                    : Math.Round(row.Price, 2, MidpointRounding.AwayFromZero);
                if (priceUsd <= 0m || priceUsd > MaxPriceUsd)
                {
                    skipReason = $"Precio fuera de rango: {priceUsd:0.##} USD.";
                }
                else
                {
                    valid++;
                }
            }

            decimal? currentPrice = null;
            decimal? selectedPrice = null;
            decimal? margin = null;
            var matchMethod = "None";
            var willCreateProduct = false;

            if (product is null)
            {
                unmatched++;
                if (autoCreateMissing && skipReason is null)
                {
                    var identity = ResolvePreviewIdentity(row);
                    if (identity is null)
                    {
                        skipReason = "Sin producto para el código o código de barras.";
                    }
                    else if (string.IsNullOrWhiteSpace(row.Name))
                    {
                        skipReason = "Sin nombre en la lista para crear el producto.";
                    }
                    else
                    {
                        willCreateProduct = true;
                        willCreate++;
                        matchMethod = "Create";
                        selectedPrice = priceUsd;
                    }
                }
                else
                {
                    skipReason ??= "Sin producto para el código o código de barras.";
                }
            }
            else
            {
                matched++;
                matchMethod = match?.Method ?? "None";
                currentPrice = EffectiveRetail(product);
                selectedPrice = Math.Max(currentPrice.Value, priceUsd);
                if (product.CostPriceUsd > 0m)
                {
                    margin = Math.Round((selectedPrice.Value - product.CostPriceUsd) / product.CostPriceUsd * 100m, 2,
                        MidpointRounding.AwayFromZero);
                }

                if (skipReason is null && priceUsd <= currentPrice.Value)
                {
                    skipReason = priceUsd == currentPrice.Value
                        ? "El precio actual ya es el máximo."
                        : "El precio actual es mayor; no se baja.";
                }
            }

            rows.Add(new PriceListRowDto(
                row.RowNumber,
                row.Code,
                row.Barcode,
                row.Name,
                row.Price,
                parsed.Currency,
                priceUsd,
                product?.Id,
                product?.Sku,
                product?.Name,
                matchMethod,
                currentPrice,
                selectedPrice,
                margin,
                skipReason,
                willCreateProduct));
        }

        return new PriceListPreviewDto(
            fileName,
            Convert.ToHexString(SHA256.HashData(content)),
            parsed.SheetName,
            parsed.HeaderRowNumber,
            parsed.Headers,
            parsed.CodeColumn,
            parsed.NameColumn,
            parsed.BarcodeColumn,
            parsed.PriceColumn,
            parsed.Currency,
            rate,
            grouped.Count,
            valid,
            matched,
            unmatched,
            rows,
            warnings,
            willCreate);
    }

    public async Task<PriceListApplyResultDto> ApplyAsync(
        PriceListApplyRequestDto request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureCatalogMutationPermission();
        ValidateApplyRequest(request);

        var existing = await BuildReplayResultAsync(request.BatchId, cancellationToken);
        if (existing is not null)
        {
            return existing with { Replayed = true };
        }

        var desired = request.Items
            .Where(item => item.ProductId > 0)
            .GroupBy(item => item.ProductId)
            .ToDictionary(group => group.Key, group => group.Max(item => item.PriceUsd));
        var createDesired = BuildCreateDesired(request.Items);
        var productIds = desired.Keys.ToArray();
        PriceListApplyResultDto? result = null;

        await _context.Database.CreateExecutionStrategy().ExecuteAsync(async _ =>
        {
            await using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync(cancellationToken)
                : null;

            // Idempotencia concurrente: el mismo BatchId no puede crear dos juegos de versiones.
            // El lock es por lote y la relectura ocurre dentro de la transacción.
            if (_context.Database.IsNpgsql())
            {
                var lockKey = BitConverter.ToInt64(SHA256.HashData(request.BatchId.ToByteArray()), 0);
                await _context.Database.ExecuteSqlRawAsync(
                    "SELECT pg_advisory_xact_lock({0})",
                    new object[] { lockKey },
                    cancellationToken);
                var concurrentReplay = await BuildReplayResultAsync(request.BatchId, cancellationToken);
                if (concurrentReplay is not null)
                {
                    result = concurrentReplay with { Replayed = true };
                    if (transaction is not null)
                    {
                        await transaction.RollbackAsync(cancellationToken);
                    }

                    return;
                }
            }

            var products = await _context.Products
                .Where(product => productIds.Contains(product.Id))
                .ToDictionaryAsync(product => product.Id, cancellationToken);
            var lookups = createDesired.Count > 0
                ? await LoadProductLookupsAsync(null, cancellationToken)
                : null;
            var createdBy = ProductPriceVersionWriter.ParseUserId(_currentUserService.UserId);
            var batchSyncId = request.BatchId == Guid.Empty ? Guid.CreateVersion7() : request.BatchId;
            var exchangeRate = request.SourceCurrency == "VES" && request.AppliedRate is > 0m
                ? request.AppliedRate.Value
                : _rateProvider is null
                    ? 0m
                    : await _rateProvider.GetEffectiveTodayRateAsync(cancellationToken);
            var rows = new List<PriceListAppliedRowDto>(productIds.Length + createDesired.Count);
            var createdCount = 0;

            foreach (var productId in productIds)
            {
                var price = desired[productId];
                if (!products.TryGetValue(productId, out var product) || product.IsDeleted)
                {
                    rows.Add(new PriceListAppliedRowDto(
                        productId,
                        string.Empty,
                        string.Empty,
                        0m,
                        price,
                        null,
                        null,
                        "Producto no encontrado."));
                    continue;
                }

                rows.Add(await ApplyToExistingProductAsync(
                    product,
                    price,
                    batchSyncId,
                    exchangeRate,
                    createdBy,
                    cancellationToken));
            }

            if (lookups is not null)
            {
                var newProducts = new List<(CreateDesiredItem Item, Product Product)>();
                foreach (var newItem in createDesired.Values)
                {
                    var existingProduct = await FindExistingProductAsync(
                        lookups,
                        products,
                        newItem.Identity,
                        cancellationToken);
                    if (existingProduct is not null)
                    {
                        rows.Add(await ApplyToExistingProductAsync(
                            existingProduct,
                            newItem.PriceUsd,
                            batchSyncId,
                            exchangeRate,
                            createdBy,
                            cancellationToken));
                        continue;
                    }

                    var product = CreateProductForPriceList(
                        newItem.Identity,
                        newItem.Name,
                        newItem.PriceUsd,
                        exchangeRate);
                    _context.Products.Add(product);
                    newProducts.Add((newItem, product));
                }

                if (newProducts.Count > 0)
                {
                    // Un solo SaveChanges para asignar los Ids de todo el lote; el import hace lo
                    // mismo antes de versionar. Con un SaveChanges por fila, 4.275 altas superaban
                    // el timeout de 100 s del cliente.
                    await _context.SaveChangesAsync(cancellationToken);

                    // Mismo orden que InventoryService.Import: el producto ya tiene Id antes de
                    // versionar; el evento de catálogo lleva el snapshot de la versión PriceList.
                    foreach (var (newItem, product) in newProducts)
                    {
                        var version = await ProductPriceVersionWriter.AppendAsync(
                            _context,
                            product,
                            ProductPriceVersionSource.PriceList,
                            batchSyncId: batchSyncId,
                            createdBy: createdBy,
                            journal: false,
                            resolveVersionNumberFromDatabase: false,
                            cancellationToken: cancellationToken);
                        CatalogSyncJournal.EnqueueProduct(
                            _context,
                            product,
                            SyncOperation.Upsert,
                            createdBy,
                            categorySyncIds: null,
                            priceVersion: version);

                        createdCount++;
                        rows.Add(new PriceListAppliedRowDto(
                            product.Id,
                            product.SKU,
                            product.Name,
                            0m,
                            newItem.PriceUsd,
                            version.SyncId,
                            version.VersionNumber,
                            null,
                            Created: true));
                    }
                }
            }

            await _context.SaveChangesAsync(cancellationToken);
            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            var applied = rows.Count(row => row.SkipReason is null);
            var skipped = rows.Count - applied;
            AppLogger.LogStructuredSecurity(
                "PriceList.Apply",
                createdBy,
                "/api/price-lists/apply",
                null,
                "Lista de precios aplicada.",
                new
                {
                    request.BatchId,
                    request.FileName,
                    request.FileHash,
                    request.SupplierId,
                    request.SourceCurrency,
                    request.AppliedRate,
                    Applied = applied,
                    Skipped = skipped,
                    Created = createdCount,
                    Prices = rows
                        .Where(row => row.SkipReason is null)
                        .Select(row => new
                        {
                            row.ProductId,
                            row.Sku,
                            row.PreviousPriceUsd,
                            row.AppliedPriceUsd,
                            row.VersionSyncId,
                            row.VersionNumber
                        })
                        .ToArray()
                });

            result = new PriceListApplyResultDto(batchSyncId, false, applied, skipped, rows, createdCount);
        }, cancellationToken);

        return result ?? throw new InvalidOperationException(
            "La aplicación de la lista de precios terminó sin resultado.");
    }

    private static void ValidateApplyRequest(PriceListApplyRequestDto request)
    {
        if (request.BatchId == Guid.Empty)
        {
            throw new ArgumentException("El lote de la lista de precios es obligatorio.");
        }

        if (request.Items is null || request.Items.Count == 0)
        {
            throw new ArgumentException("La lista de precios no contiene filas aplicables.");
        }

        if (request.Items.Count > MaxApplyItems)
        {
            throw new ArgumentException($"La lista supera el máximo de {MaxApplyItems} filas aplicables.");
        }

        if (request.Items.Any(item => !IsValidApplyItem(item)))
        {
            throw new ArgumentException("La lista contiene productos o precios inválidos.");
        }
    }

    private static bool IsValidApplyItem(PriceListApplyItemDto item)
    {
        if (item.PriceUsd <= 0m || item.PriceUsd > MaxPriceUsd)
        {
            return false;
        }

        if (item.ProductId > 0)
        {
            return true;
        }

        return item.CreateIfMissing
            && ResolveIdentity(item) is not null
            && !string.IsNullOrWhiteSpace(item.Name);
    }

    private static string? ResolvePreviewIdentity(GroupedRow row)
    {
        if (!string.IsNullOrWhiteSpace(row.Barcode))
        {
            return row.Barcode.Trim();
        }

        return string.IsNullOrWhiteSpace(row.Code) ? null : row.Code.Trim();
    }

    private static string? ResolveIdentity(PriceListApplyItemDto item)
    {
        if (!string.IsNullOrWhiteSpace(item.Barcode))
        {
            return item.Barcode.Trim();
        }

        return string.IsNullOrWhiteSpace(item.Code) ? null : item.Code.Trim();
    }

    private static Dictionary<string, CreateDesiredItem> BuildCreateDesired(
        IReadOnlyList<PriceListApplyItemDto> items)
    {
        var desired = new Dictionary<string, CreateDesiredItem>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (!item.CreateIfMissing || item.ProductId > 0)
            {
                continue;
            }

            var rawIdentity = ResolveIdentity(item);
            if (rawIdentity is null)
            {
                continue;
            }

            var identity = Truncate(rawIdentity, MaxProductSkuLength);
            var name = Truncate(item.Name?.Trim() ?? string.Empty, MaxProductNameLength);
            if (desired.TryGetValue(identity, out var current))
            {
                desired[identity] = current with
                {
                    PriceUsd = Math.Max(current.PriceUsd, item.PriceUsd),
                    Name = current.Name.Length > 0 ? current.Name : name
                };
                continue;
            }

            desired[identity] = new CreateDesiredItem(identity, item.PriceUsd, name);
        }

        return desired;
    }

    private async Task<PriceListAppliedRowDto> ApplyToExistingProductAsync(
        Product product,
        decimal price,
        Guid batchSyncId,
        decimal exchangeRate,
        int? createdBy,
        CancellationToken cancellationToken)
    {
        var current = EffectiveRetail(product);
        if (price <= current)
        {
            return new PriceListAppliedRowDto(
                product.Id,
                product.SKU,
                product.Name,
                current,
                price,
                null,
                null,
                price == current
                    ? "El precio actual ya es el máximo."
                    : "El precio actual es mayor; no se baja.");
        }

        product.PriceRetailUSD = price;
        product.PriceUSD = price;
        if (exchangeRate > 0m)
        {
            product.PriceBsS = PricingCalculator.ToBsSCeiling(price, exchangeRate);
        }

        product.UpdatedAt = DateTime.UtcNow;
        var version = await ProductPriceVersionWriter.AppendAsync(
            _context,
            product,
            ProductPriceVersionSource.PriceList,
            batchSyncId: batchSyncId,
            createdBy: createdBy,
            journal: true,
            cancellationToken: cancellationToken);

        return new PriceListAppliedRowDto(
            product.Id,
            product.SKU,
            product.Name,
            current,
            price,
            version.SyncId,
            version.VersionNumber,
            null);
    }

    private async Task<Product?> FindExistingProductAsync(
        ProductLookups lookups,
        Dictionary<int, Product> trackedProducts,
        string identity,
        CancellationToken cancellationToken)
    {
        if (!lookups.ByBarcode.TryGetValue(identity, out var lookup)
            && !lookups.BySku.TryGetValue(SkuNormalizer.Normalize(identity), out lookup))
        {
            return null;
        }

        if (trackedProducts.TryGetValue(lookup.Id, out var tracked))
        {
            return tracked.IsDeleted ? null : tracked;
        }

        var product = await _context.Products.FirstOrDefaultAsync(
            candidate => candidate.Id == lookup.Id && !candidate.IsDeleted,
            cancellationToken);
        if (product is not null)
        {
            trackedProducts[product.Id] = product;
        }

        return product;
    }

    private static Product CreateProductForPriceList(
        string identity,
        string name,
        decimal price,
        decimal exchangeRate)
    {
        var now = DateTime.UtcNow;
        return new Product
        {
            SKU = identity,
            Name = name,
            PriceUSD = price,
            PriceRetailUSD = price,
            PriceWholesaleUSD = 0m,
            CostPriceUSD = 0m,
            Cost = 0m,
            ProfitMarginRetail = 0m,
            ProfitMarginWholesale = 0m,
            ProfitPercentage = 0m,
            PriceBsS = exchangeRate > 0m ? PricingCalculator.ToBsSCeiling(price, exchangeRate) : 0m,
            StockQuantity = 0m,
            LowStockThreshold = 0m,
            ConversionFactor = 1m,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private async Task<PriceListApplyResultDto?> BuildReplayResultAsync(
        Guid batchId,
        CancellationToken cancellationToken)
    {
        if (batchId == Guid.Empty)
        {
            return null;
        }

        var versions = await _context.ProductPriceVersions
            .AsNoTracking()
            .Where(version => version.BatchSyncId == batchId)
            .OrderBy(version => version.Id)
            .ToListAsync(cancellationToken);
        if (versions.Count == 0)
        {
            return null;
        }

        var productIds = versions.Select(version => version.ProductId).Distinct().ToArray();
        var products = await _context.Products
            .AsNoTracking()
            .Where(product => productIds.Contains(product.Id))
            .ToDictionaryAsync(product => product.Id, cancellationToken);
        var rows = versions
            .Where(version => products.ContainsKey(version.ProductId))
            .Select(version =>
            {
                var product = products[version.ProductId];
                // Las versiones no guardan si el producto nació en el lote; la v1 con origen
                // PriceList es la señal persistida del alta para el replay.
                var created = version.VersionNumber == 1
                    && version.Source == ProductPriceVersionSource.PriceList;
                return new PriceListAppliedRowDto(
                    product.Id,
                    product.SKU,
                    product.Name,
                    EffectiveRetail(product),
                    version.PriceRetailUsd,
                    version.SyncId,
                    version.VersionNumber,
                    null,
                    created);
            })
            .ToArray();

        return new PriceListApplyResultDto(
            batchId,
            true,
            rows.Length,
            0,
            rows,
            rows.Count(row => row.Created));
    }

    private async Task<decimal> ResolveRateAsync(CancellationToken cancellationToken)
    {
        if (_rateProvider is null)
        {
            throw new ArgumentException(
                "No hay una tasa de cambio disponible para convertir la lista en Bs.S.");
        }

        var rate = await _rateProvider.GetEffectiveTodayRateAsync(cancellationToken);
        if (rate <= 0m)
        {
            throw new ArgumentException(
                "No hay una tasa de cambio vigente para convertir la lista en Bs.S. Configure la tasa e intente de nuevo.");
        }

        return rate;
    }

    private void EnsureCatalogMutationPermission()
    {
        if (!_currentUserService.CanMutateCatalog)
        {
            throw new UnauthorizedAccessException(
                "El rol Cajero no tiene permisos para importar listas de precios.");
        }
    }

    private async Task<ProductLookups> LoadProductLookupsAsync(
        int? supplierId,
        CancellationToken cancellationToken)
    {
        var products = await _context.Products
            .AsNoTracking()
            .Where(product => !product.IsDeleted)
            .Select(product => new LookupProduct(
                product.Id,
                product.SKU,
                product.Name,
                product.PriceUSD,
                product.PriceRetailUSD,
                product.CostPriceUSD))
            .ToListAsync(cancellationToken);

        var bySku = new Dictionary<string, LookupProduct>(StringComparer.Ordinal);
        var byBarcode = new Dictionary<string, LookupProduct>(StringComparer.Ordinal);
        foreach (var product in products.OrderBy(product => product.Id))
        {
            var normalized = SkuNormalizer.Normalize(product.Sku);
            if (normalized.Length > 0)
            {
                bySku.TryAdd(normalized, product);
            }

            var barcode = product.Sku.Trim();
            if (barcode.Length > 0)
            {
                byBarcode.TryAdd(barcode, product);
            }
        }

        var bySupplierCode = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (supplierId.HasValue)
        {
            var links = await _context.SupplierProductCodes
                .AsNoTracking()
                .Where(link => link.SupplierId == supplierId.Value && link.Code != null)
                .Select(link => new { link.Code, link.ProductId })
                .ToListAsync(cancellationToken);
            foreach (var link in links)
            {
                var code = link.Code!.Trim();
                if (code.Length > 0)
                {
                    bySupplierCode.TryAdd(code, link.ProductId);
                }
            }
        }

        var byId = products.ToDictionary(product => product.Id);
        return new ProductLookups(bySku, byBarcode, bySupplierCode, byId);
    }

    private static LookupMatch? ResolveProduct(ProductLookups lookups, GroupedRow row)
    {
        if (!string.IsNullOrWhiteSpace(row.Code))
        {
            var normalized = SkuNormalizer.Normalize(row.Code);
            if (lookups.BySku.TryGetValue(normalized, out var bySku))
            {
                return new LookupMatch(bySku, "Sku");
            }

            if (lookups.BySupplierCode.TryGetValue(row.Code.Trim(), out var productId)
                && lookups.ById.TryGetValue(productId, out var bySupplier))
            {
                return new LookupMatch(bySupplier, "SupplierCode");
            }
        }

        if (!string.IsNullOrWhiteSpace(row.Barcode)
            && lookups.ByBarcode.TryGetValue(row.Barcode.Trim(), out var byBarcode))
        {
            return new LookupMatch(byBarcode, "Barcode");
        }

        return null;
    }

    private static List<GroupedRow> GroupRows(
        IReadOnlyList<PriceListParsedRow> rows,
        List<string> warnings)
    {
        var grouped = new List<GroupedRow>(rows.Count);
        var indexByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        var duplicateCount = 0;

        foreach (var row in rows)
        {
            var key = BuildKey(row);
            if (key is null)
            {
                grouped.Add(new GroupedRow(
                    row.RowNumber,
                    row.Code,
                    row.Barcode,
                    row.Name,
                    row.Price,
                    row.Error,
                    "None"));
                continue;
            }

            if (!indexByKey.TryGetValue(key, out var index))
            {
                indexByKey[key] = grouped.Count;
                grouped.Add(new GroupedRow(
                    row.RowNumber,
                    row.Code,
                    row.Barcode,
                    row.Name,
                    row.Price,
                    row.Error,
                    "None"));
                continue;
            }

            duplicateCount++;
            var existing = grouped[index];
            var existingValid = existing.Error is null && existing.Price > 0m;
            var newValid = row.Error is null && row.Price > 0m;
            if ((!existingValid && newValid)
                || (existingValid && newValid && row.Price > existing.Price))
            {
                grouped[index] = new GroupedRow(
                    existing.RowNumber,
                    row.Code ?? existing.Code,
                    row.Barcode ?? existing.Barcode,
                    row.Name ?? existing.Name,
                    row.Price,
                    row.Error,
                    "None");
            }
        }

        if (duplicateCount > 0)
        {
            warnings.Add(
                $"Se agruparon {duplicateCount} fila(s) duplicadas por SKU/código de barras; " +
                "se conservó el mayor precio de cada producto.");
        }

        return grouped;
    }

    private static string? BuildKey(PriceListParsedRow row)
    {
        var normalizedCode = SkuNormalizer.Normalize(row.Code);
        if (normalizedCode.Length > 0)
        {
            return $"C:{normalizedCode}";
        }

        if (!string.IsNullOrWhiteSpace(row.Barcode))
        {
            return $"B:{row.Barcode.Trim()}";
        }

        return null;
    }

    private static decimal EffectiveRetail(LookupProduct product) =>
        product.PriceRetailUsd != 0m ? product.PriceRetailUsd : product.PriceUsd;

    private static decimal EffectiveRetail(Product product) =>
        product.PriceRetailUSD != 0m ? product.PriceRetailUSD : product.PriceUSD;

    private sealed record LookupProduct(
        int Id,
        string Sku,
        string Name,
        decimal PriceUsd,
        decimal PriceRetailUsd,
        decimal CostPriceUsd);

    private sealed record ProductLookups(
        Dictionary<string, LookupProduct> BySku,
        Dictionary<string, LookupProduct> ByBarcode,
        Dictionary<string, int> BySupplierCode,
        Dictionary<int, LookupProduct> ById);

    private sealed record LookupMatch(LookupProduct Product, string Method);

    private sealed record CreateDesiredItem(string Identity, decimal PriceUsd, string Name);

    private sealed record GroupedRow(
        int RowNumber,
        string? Code,
        string? Barcode,
        string? Name,
        decimal Price,
        string? Error,
        string MatchMethod);
}
