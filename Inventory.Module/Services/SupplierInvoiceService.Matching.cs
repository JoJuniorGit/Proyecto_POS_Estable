using System.Globalization;
using System.Linq;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore;

namespace Inventory.Module.Services;

public partial class SupplierInvoiceService
{
    private const string SimilarityThresholdSettingKey = "SupplierInvoice.ProductMatchSimilarityThreshold";
    private const double DefaultSimilarityThreshold = 0.30d;

    private async Task<double> ReadSimilarityThresholdAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var configuredThreshold = await _systemSettingsService.GetSettingAsync(SimilarityThresholdSettingKey);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(configuredThreshold))
        {
            return DefaultSimilarityThreshold;
        }

        if (!double.TryParse(configuredThreshold, NumberStyles.Float, CultureInfo.InvariantCulture, out var threshold)
            || !double.IsFinite(threshold)
            || threshold is < 0d or > 1d)
        {
            throw new InvalidOperationException(
                $"The system setting {SimilarityThresholdSettingKey} must be a number between 0 and 1.");
        }

        return threshold;
    }

    /// <summary>
    /// 8.155/PEF-01 (REQ-SIB-01): precarga única por stage de los caminos exactos del matching.
    /// Las claves son los valores ya normalizados por <c>ValidateAndNormalizeLines</c>
    /// (<c>OptionalColumn</c>: trim o null), exactamente los mismos que se usan como predicado
    /// en cada consulta; una línea por barcode/supplierCode se resuelve luego en memoria.
    /// </summary>
    private async Task<MatchLookups> LoadMatchLookupsAsync(
        int supplierId,
        IReadOnlyList<StageLineDto> lines,
        CancellationToken cancellationToken)
    {
        var barcodes = lines
            .Select(line => line.Barcode)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var supplierCodes = lines
            .SelectMany(line => new[] { line.SupplierCode, line.Name })
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code!.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        // "Primer producto por Id" para duplicados: se ordena por Id y se conserva el primero por
        // clave con TryAdd. Los índices únicos filtrados de producción no se aplican en arneses
        // InMemory, así que el desempate debe ser explícito aquí.
        var productsByBarcode = new Dictionary<string, Product>(StringComparer.Ordinal);
        if (barcodes.Length > 0)
        {
            var barcodeProducts = await _context.Products
                .AsNoTracking()
                .Where(product => !product.IsDeleted && barcodes.Contains(product.SKU))
                .OrderBy(product => product.Id)
                .ToListAsync(cancellationToken);

            foreach (var product in barcodeProducts)
            {
                productsByBarcode.TryAdd(product.SKU, product);
            }
        }

        var productsBySupplierCode = new Dictionary<string, List<Product>>(StringComparer.OrdinalIgnoreCase);
        if (supplierCodes.Length > 0)
        {
            var supplierCodeProducts = await (
                    from supplierCode in _context.SupplierProductCodes.AsNoTracking()
                    join product in _context.Products.AsNoTracking()
                        on supplierCode.ProductId equals product.Id
                    where supplierCode.SupplierId == supplierId
                        && supplierCodes.Contains(supplierCode.Code)
                        && !product.IsDeleted
                    orderby product.Id
                    select new { supplierCode.Code, Product = product })
                .ToListAsync(cancellationToken);

            foreach (var entry in supplierCodeProducts)
            {
                if (entry.Code is null)
                {
                    continue;
                }

                if (!productsBySupplierCode.TryGetValue(entry.Code, out var matchedList))
                {
                    matchedList = new List<Product>();
                    productsBySupplierCode[entry.Code] = matchedList;
                }

                if (matchedList.All(existing => existing.Id != entry.Product.Id))
                {
                    matchedList.Add(entry.Product);
                }
            }
        }

        return new MatchLookups(productsByBarcode, productsBySupplierCode);
    }

    /// <summary>
    /// Prioridad barcode > supplierCode/alias de descripción sobre los diccionarios precargados;
    /// null cuando no hay match exacto y corresponde evaluar el fallback fuzzy.
    /// </summary>
    /// <summary>
    /// 8.241: resuelve las coincidencias de todas las líneas (match explícito, exacto o fuzzy) sin
    /// persistir nada. Reutilizado por staging y por la vista previa de coincidencias.
    /// </summary>
    private async Task<ProductMatch[]> ResolveLineMatchesAsync(
        int supplierId,
        IReadOnlyList<StageLineDto> lines,
        CancellationToken cancellationToken)
    {
        var linkedProductIds = lines
            .Where(line => !line.CreateNewProduct && line.LinkedProductId is > 0)
            .Select(line => line.LinkedProductId!.Value)
            .Distinct()
            .ToArray();
        var linkedProductsById = new Dictionary<int, Product>();
        if (linkedProductIds.Length > 0)
        {
            var linkedProducts = await _context.Products
                .AsNoTracking()
                .Where(product => !product.IsDeleted && linkedProductIds.Contains(product.Id))
                .ToListAsync(cancellationToken);
            linkedProductsById = linkedProducts.ToDictionary(product => product.Id);
            var missingId = linkedProductIds.FirstOrDefault(id => !linkedProductsById.ContainsKey(id));
            if (missingId != 0)
            {
                throw new KeyNotFoundException($"Product {missingId} was not found or has been deleted.");
            }
        }

        var similarityThreshold = await ReadSimilarityThresholdAsync(cancellationToken);
        var matchLookups = await LoadMatchLookupsAsync(supplierId, lines, cancellationToken);
        var resolved = new ProductMatch?[lines.Count];
        var unmatchedNames = new List<string>();
        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            if (line.CreateNewProduct)
            {
                resolved[index] = new ProductMatch(null, MatchMethod.None);
                continue;
            }

            if (line.LinkedProductId is int linkedProductId)
            {
                resolved[index] = new ProductMatch(linkedProductsById[linkedProductId], MatchMethod.Manual);
                continue;
            }

            var exactMatch = TryResolveExactMatch(matchLookups, line);
            resolved[index] = exactMatch;
            if (exactMatch is null && !string.IsNullOrWhiteSpace(line.Name))
            {
                unmatchedNames.Add(line.Name!);
            }
        }

        var fuzzyMatchesByName = await ResolveFuzzyMatchesBatchAsync(
            unmatchedNames,
            similarityThreshold,
            cancellationToken);
        for (var index = 0; index < lines.Count; index++)
        {
            if (resolved[index] is not null)
            {
                continue;
            }

            var line = lines[index];
            resolved[index] = line.Name is not null && fuzzyMatchesByName.TryGetValue(line.Name, out var fuzzyMatch)
                ? fuzzyMatch
                : new ProductMatch(null, MatchMethod.None);
        }

        return resolved!;
    }

    private static ProductMatch? TryResolveExactMatch(MatchLookups lookups, StageLineDto line)
    {
        if (line.Barcode is not null
            && lookups.ProductsByBarcode.TryGetValue(line.Barcode, out var barcodeProduct))
        {
            return new ProductMatch(barcodeProduct, MatchMethod.Barcode);
        }

        if (line.SupplierCode is not null
            && lookups.ProductsBySupplierCode.TryGetValue(line.SupplierCode, out var supplierCodeProducts)
            && supplierCodeProducts.Count > 0)
        {
            return new ProductMatch(
                supplierCodeProducts[0],
                MatchMethod.SupplierCode,
                supplierCodeProducts.Count > 1 ? supplierCodeProducts.Skip(1).ToArray() : null);
        }

        if (line.Name is not null
            && lookups.ProductsBySupplierCode.TryGetValue(line.Name, out var supplierNameProducts)
            && supplierNameProducts.Count > 0)
        {
            return new ProductMatch(
                supplierNameProducts[0],
                MatchMethod.SupplierCode,
                supplierNameProducts.Count > 1 ? supplierNameProducts.Skip(1).ToArray() : null);
        }

        return null;
    }

    /// <summary>
    /// 8.169/PERF-01: deduplica los nombres sin match exacto por stage y materializa los productos
    /// candidatos en una única consulta <c>WHERE Id IN (...)</c>.
    /// </summary>
    private async Task<Dictionary<string, ProductMatch>> ResolveFuzzyMatchesBatchAsync(
        IReadOnlyList<string> unmatchedNames,
        double similarityThreshold,
        CancellationToken cancellationToken)
    {
        var matchesByName = new Dictionary<string, ProductMatch>(StringComparer.Ordinal);
        var distinctNames = unmatchedNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (distinctNames.Length == 0)
        {
            return matchesByName;
        }

        var candidatesByName = new Dictionary<string, List<SupplierProductSimilarityCandidate>>(StringComparer.Ordinal);
        var allCandidateIds = new HashSet<int>();

        void AddCandidates(string productName, IReadOnlyList<SupplierProductSimilarityCandidate> candidates)
        {
            var eligibleCandidates = candidates
                .Where(candidate => candidate.ProductId > 0
                    && double.IsFinite(candidate.Similarity)
                    && candidate.Similarity >= similarityThreshold
                    && candidate.Similarity <= 1d)
                .OrderByDescending(candidate => candidate.Similarity)
                .ThenBy(candidate => candidate.ProductId)
                .ToList();

            if (eligibleCandidates.Count == 0)
            {
                return;
            }

            candidatesByName[productName] = eligibleCandidates;
            foreach (var candidate in eligibleCandidates)
            {
                allCandidateIds.Add(candidate.ProductId);
            }
        }

        if (_similaritySearch is PostgresSupplierProductSimilaritySearch postgresSearch)
        {
            var batch = await postgresSearch.FindCandidatesBatchAsync(
                distinctNames,
                similarityThreshold,
                cancellationToken);
            foreach (var (productName, candidates) in batch)
            {
                AddCandidates(productName, candidates);
            }
        }
        else
        {
            // Fallback para tests y proveedores alternativos: mantiene el contrato existente.
            foreach (var productName in distinctNames)
            {
                var candidates = await _similaritySearch.FindCandidatesAsync(
                    productName,
                    similarityThreshold,
                    cancellationToken);
                AddCandidates(productName, candidates);
            }
        }

        if (allCandidateIds.Count == 0)
        {
            return matchesByName;
        }

        var candidateIds = allCandidateIds.ToArray();
        var productsById = await _context.Products
            .AsNoTracking()
            .Where(product => !product.IsDeleted && candidateIds.Contains(product.Id))
            .ToDictionaryAsync(product => product.Id, cancellationToken);

        foreach (var (productName, eligibleCandidates) in candidatesByName)
        {
            foreach (var candidate in eligibleCandidates)
            {
                if (productsById.TryGetValue(candidate.ProductId, out var product))
                {
                    matchesByName[productName] = new ProductMatch(product, MatchMethod.Fuzzy);
                    break;
                }
            }
        }

        return matchesByName;
    }

    /// <summary>8.243: márgenes efectivos del producto (misma regla para staging y preview).</summary>
    private static (decimal? Retail, decimal? Wholesale) ResolveEffectiveProductMargins(Product? product)
    {
        if (product is null)
        {
            return (null, null);
        }

        decimal? retailMargin = product.ProfitMarginRetail == 0m && product.ProfitPercentage > 0m
            ? product.ProfitPercentage
            : product.ProfitMarginRetail;
        decimal? wholesaleMargin = product.HasWholesale
            ? product.ProfitMarginWholesale
            : retailMargin;
        return (retailMargin, wholesaleMargin);
    }

    private static SupplierInvoiceLine CreateStagedLine(
        StageLineDto line,
        ProductMatch match,
        decimal unitCostUsd,
        bool ocrSourced)
    {
        var product = match.Product;
        var (retailMargin, wholesaleMargin) = ResolveEffectiveProductMargins(product);

        var status = product is null
            ? SupplierInvoiceLineStatus.New
            : unitCostUsd != product.CostPriceUSD
                ? SupplierInvoiceLineStatus.Update
                : SupplierInvoiceLineStatus.Unchanged;

        return new SupplierInvoiceLine
        {
            SupplierCode = line.SupplierCode,
            Barcode = line.Barcode,
            Name = line.Name,
            Quantity = line.Quantity,
            UnitCostDocument = line.UnitCostDocument,
            UnitCostUSD = unitCostUsd,
            Status = status,
            ResolvedProductId = product?.Id,
            OldCostPriceUSD = product?.CostPriceUSD,
            OldProfitMarginRetail = product?.ProfitMarginRetail,
            OldProfitMarginWholesale = product?.ProfitMarginWholesale,
            OldStockQuantity = product?.StockQuantity,
            MarginRetailOverride = retailMargin,
            MarginWholesaleOverride = wholesaleMargin,
            SuggestedRetailPriceUSD = retailMargin is decimal retail
                ? Core.Helpers.PricingCalculator.RoundPriceUp(unitCostUsd * (1m + retail / 100m))
                : null,
            SuggestedWholesalePriceUSD = wholesaleMargin is decimal wholesale
                ? Core.Helpers.PricingCalculator.RoundPriceUp(unitCostUsd * (1m + wholesale / 100m))
                : null,
            MatchMethod = match.Method,
            // 8.147-S6/D10 + T9/D3: solo las líneas OCR persisten confianzas; las tabulares quedan
            // null y las OCR se acotan a 0–100 (las confianzas llegan de clientes no confiables).
            OcrNameConfidence = ocrSourced ? ClampOcrConfidence(line.OcrNameConfidence) : null,
            OcrQuantityConfidence = ocrSourced ? ClampOcrConfidence(line.OcrQuantityConfidence) : null,
            OcrUnitCostConfidence = ocrSourced ? ClampOcrConfidence(line.OcrUnitCostConfidence) : null
        };
    }

    /// <summary>
    /// 8.147-T9/D3: las confianzas OCR llegan de clientes no confiables; se acotan al rango
    /// porcentual 0–100 antes de persistirlas (null se conserva null).
    /// </summary>
    private static decimal? ClampOcrConfidence(decimal? confidence) =>
        confidence is null ? null : Math.Clamp(confidence.Value, 0m, 100m);

    private sealed record MatchLookups(
        Dictionary<string, Product> ProductsByBarcode,
        Dictionary<string, List<Product>> ProductsBySupplierCode);

    private sealed record ProductMatch(Product? Product, MatchMethod Method, IReadOnlyList<Product>? AdditionalProducts = null);
}

public sealed class PostgresSupplierProductSimilaritySearch : ISupplierProductSimilaritySearch
{
    // 8.155/PEF-01 (REQ-SIB-02): cota del scan trigram. El orden (similitud desc, Id asc) se
    // aplica antes del Take, por lo que el ganador de la selección no cambia.
    private const int MaxSimilarityCandidates = 100;

    private readonly InventoryDbContext _context;

    public PostgresSupplierProductSimilaritySearch(InventoryDbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    public async Task<IReadOnlyList<SupplierProductSimilarityCandidate>> FindCandidatesAsync(
        string productName,
        double minimumSimilarity,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(productName);
        if (!double.IsFinite(minimumSimilarity) || minimumSimilarity is < 0d or > 1d)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumSimilarity));
        }

        if (_context.Database.ProviderName != "Npgsql.EntityFrameworkCore.PostgreSQL")
        {
            throw new InvalidOperationException("Product name similarity search requires PostgreSQL pg_trgm.");
        }

        return await _context.Products
            .AsNoTracking()
            .Where(product => !product.IsDeleted
                && product.IsActive
                && !product.IsGroupHeader
                && EF.Functions.TrigramsAreSimilar(product.Name, productName))
            .Select(product => new
            {
                product.Id,
                Similarity = EF.Functions.TrigramsSimilarity(product.Name, productName)
            })
            .Where(candidate => candidate.Similarity >= minimumSimilarity)
            .OrderByDescending(candidate => candidate.Similarity)
            .ThenBy(candidate => candidate.Id)
            .Take(MaxSimilarityCandidates)
            .Select(candidate => new SupplierProductSimilarityCandidate(candidate.Id, candidate.Similarity))
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// PERF-R01: resuelve todos los nombres en UNA consulta con <c>unnest</c> y el índice GIN,
    /// en lugar de abrir una consulta por cada nombre distinto.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<SupplierProductSimilarityCandidate>>> FindCandidatesBatchAsync(
        IReadOnlyList<string> productNames,
        double minimumSimilarity,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(productNames);
        if (!double.IsFinite(minimumSimilarity) || minimumSimilarity is < 0d or > 1d)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumSimilarity));
        }

        if (_context.Database.ProviderName != "Npgsql.EntityFrameworkCore.PostgreSQL")
        {
            throw new InvalidOperationException("Product name similarity search requires PostgreSQL pg_trgm.");
        }

        var names = productNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (names.Length == 0)
        {
            return new Dictionary<string, IReadOnlyList<SupplierProductSimilarityCandidate>>(StringComparer.Ordinal);
        }

        const string sql = """
            WITH ranked AS (
                SELECT n.name AS "SearchName",
                       p."Id" AS "ProductId",
                       similarity(p."Name", n.name) AS "Similarity",
                       ROW_NUMBER() OVER (
                           PARTITION BY n.name
                           ORDER BY similarity(p."Name", n.name) DESC, p."Id") AS rn
                FROM unnest({0}::text[]) AS n(name)
                JOIN "Products" p ON p."Name" % n.name
                WHERE p."IsDeleted" = FALSE
                  AND p."IsActive" = TRUE
                  AND p."IsGroupHeader" = FALSE
                  AND similarity(p."Name", n.name) >= {1}
            )
            SELECT "SearchName", "ProductId", "Similarity"
            FROM ranked
            WHERE rn <= {2}
            ORDER BY "SearchName", "Similarity" DESC, "ProductId"
            """;

        var rows = await _context.Database
            .SqlQueryRaw<SimilarityBatchRow>(sql, names, minimumSimilarity, MaxSimilarityCandidates)
            .ToListAsync(cancellationToken);

        var grouped = new Dictionary<string, List<SupplierProductSimilarityCandidate>>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (!grouped.TryGetValue(row.SearchName, out var candidates))
            {
                candidates = new List<SupplierProductSimilarityCandidate>();
                grouped[row.SearchName] = candidates;
            }
            candidates.Add(new SupplierProductSimilarityCandidate(row.ProductId, row.Similarity));
        }

        return grouped.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<SupplierProductSimilarityCandidate>)pair.Value,
            StringComparer.Ordinal);
    }

    private sealed record SimilarityBatchRow(string SearchName, int ProductId, double Similarity);
}
