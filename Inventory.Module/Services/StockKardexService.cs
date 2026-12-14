using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;

namespace Inventory.Module.Services;

/// <summary>
/// 8.177-T2 (S2/S3): Centro de Auditoría de Inventario (Kardex). Consulta la unión de
/// movimientos activos + archivados (decisión L2), aplica filtros combinables, pagina
/// server-side, calcula KPIs valorizados y expone la exportación con encabezado legal
/// (ver partial <c>StockKardexService.Export.cs</c>).
/// </summary>
public partial class StockKardexService : IStockKardexService
{
    public const int DefaultPageSize = 25;
    public const int MaxPageSize = 200;
    public const int MaxExportDateRangeDays = 366;
    public const int MaxExportRows = Core.Constants.ExportLimits.MaxRows;
    public const int MaxPostClassificationRows = 25_000;

    internal const string CompanyLegalNameKey = "CompanyLegalName";
    internal const string DefaultCompanyLegalName = "COMMANDCENTER POS";

    private const string SourceActive = "Active";
    private const string SourceArchived = "Archived";

    private readonly InventoryDbContext _context;
    private readonly ISystemSettingsService _settingsService;
    private readonly ICurrentUserService? _currentUserService;
    private readonly ITimeZoneProvider _timeZoneProvider;

    public StockKardexService(
        InventoryDbContext context,
        ISystemSettingsService settingsService,
        ICurrentUserService? currentUserService = null,
        ITimeZoneProvider? timeZoneProvider = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(settingsService);

        _context = context;
        _settingsService = settingsService;
        _currentUserService = currentUserService;
        _timeZoneProvider = timeZoneProvider ?? new Core.Services.TimeZoneProvider(settingsService);
    }

    public async Task<PagedResultDto<StockKardexRowDto>> GetMovementsAsync(
        StockKardexFilterDto filter,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        filter ??= new StockKardexFilterDto();
        page = Math.Clamp(page, 1, 100_000);
        pageSize = pageSize <= 0 ? DefaultPageSize : Math.Clamp(pageSize, 1, MaxPageSize);

        var query = ApplySqlFilters(BuildUnionQuery(), filter);

        if (!RequiresPostClassification(filter))
        {
            var totalCount = await query.CountAsync(cancellationToken);
            var pageItems = await OrderQuery(query)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(cancellationToken);

            await PopulateProductInfoAsync(pageItems, cancellationToken);
            foreach (var row in pageItems)
            {
                FinalizeRow(row);
            }

            return new PagedResultDto<StockKardexRowDto>(pageItems, totalCount, page * pageSize < totalCount);
        }

        // Fase 2 (híbrida): los movimientos con campos persistidos se filtran y paginan en SQL;
        // solo las filas sin clasificación persistida para el eje filtrado pasan por la heurística
        // C# (acotada por MaxPostClassificationRows).
        var (classifiedQuery, legacyQuery) = SplitClassificationQueries(query, filter);
        var matchedLegacy = await LoadLegacyClassifiedRowsAsync(legacyQuery, filter, cancellationToken);

        if (matchedLegacy.Count == 0)
        {
            var totalCount = await classifiedQuery.CountAsync(cancellationToken);
            var pageItems = await OrderQuery(classifiedQuery)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(cancellationToken);

            await PopulateProductInfoAsync(pageItems, cancellationToken);
            foreach (var row in pageItems)
            {
                FinalizeRow(row);
            }

            return new PagedResultDto<StockKardexRowDto>(pageItems, totalCount, page * pageSize < totalCount);
        }

        var classifiedCount = await classifiedQuery.CountAsync(cancellationToken);
        var combinedCount = classifiedCount + matchedLegacy.Count;
        int skip = (page - 1) * pageSize;
        if (skip >= combinedCount)
        {
            return new PagedResultDto<StockKardexRowDto>(Array.Empty<StockKardexRowDto>(), combinedCount, false);
        }

        var sqlRows = await OrderQuery(classifiedQuery)
            .Take(page * pageSize)
            .ToListAsync(cancellationToken);
        foreach (var row in sqlRows)
        {
            FinalizeRow(row);
        }

        var combinedPage = OrderRows(sqlRows.Concat(matchedLegacy))
            .Skip(skip)
            .Take(pageSize)
            .ToList();
        await PopulateProductInfoAsync(combinedPage, cancellationToken);

        return new PagedResultDto<StockKardexRowDto>(combinedPage, combinedCount, page * pageSize < combinedCount);
    }

    public async Task<StockKardexSummaryDto> GetSummaryAsync(
        StockKardexFilterDto filter,
        CancellationToken cancellationToken = default)
    {
        filter ??= new StockKardexFilterDto();

        var query = ApplySqlFilters(BuildUnionQuery(), filter);
        if (!RequiresPostClassification(filter))
        {
            return await ComputeSqlSummaryAsync(query, cancellationToken);
        }

        var (classifiedQuery, legacyQuery) = SplitClassificationQueries(query, filter);
        var matchedLegacy = await LoadLegacyClassifiedRowsAsync(legacyQuery, filter, cancellationToken);
        var sqlSummary = await ComputeSqlSummaryAsync(classifiedQuery, cancellationToken);

        if (matchedLegacy.Count == 0)
        {
            return sqlSummary;
        }

        long legacyUnvalued = 0;
        decimal legacyNetVolume = 0m;
        decimal legacyEntries = 0m;
        decimal legacyLosses = 0m;

        foreach (var row in matchedLegacy)
        {
            legacyNetVolume += row.QuantityChange;

            if (!row.UnitCostUSD.HasValue)
            {
                legacyUnvalued++;
                continue;
            }

            // TotalValueUSD ya viene redondeado por fila (2 decimales AwayFromZero): el KPI es
            // consistente con la suma de los valores que la UI muestra por movimiento.
            var value = row.TotalValueUSD ?? 0m;
            if (row.QuantityChange > 0m)
            {
                legacyEntries += value;
            }
            else if (row.QuantityChange < 0m)
            {
                legacyLosses += Math.Abs(value);
            }
        }

        var entries = Math.Round(sqlSummary.EntriesValueUsd + legacyEntries, 2, MidpointRounding.AwayFromZero);
        var losses = Math.Round(sqlSummary.LossesValueUsd + legacyLosses, 2, MidpointRounding.AwayFromZero);

        return new StockKardexSummaryDto
        {
            TotalMovements = sqlSummary.TotalMovements + matchedLegacy.Count,
            NetVolume = sqlSummary.NetVolume + legacyNetVolume,
            EntriesValueUsd = entries,
            LossesValueUsd = losses,
            NetValueUsd = entries - losses,
            UnvaluedMovements = sqlSummary.UnvaluedMovements + legacyUnvalued
        };
    }

    internal static void ValidateDateWindow(StockKardexFilterDto filter)
    {
        if (filter.DateFromUtc.HasValue && filter.DateToUtc.HasValue)
        {
            if (filter.DateToUtc.Value < filter.DateFromUtc.Value)
            {
                throw new ArgumentException("La fecha final no puede ser anterior a la fecha inicial.", nameof(filter));
            }

            if ((filter.DateToUtc.Value - filter.DateFromUtc.Value).TotalDays > MaxExportDateRangeDays)
            {
                throw new ArgumentException($"El rango de fechas no puede exceder {MaxExportDateRangeDays} días.", nameof(filter));
            }
        }
    }

    private async Task<StockKardexSummaryDto> ComputeSqlSummaryAsync(
        IQueryable<StockKardexRowDto> query,
        CancellationToken cancellationToken)
    {
        long totalMovements = 0;
        long unvalued = 0;
        decimal netVolume = 0m;
        decimal entries = 0m;
        decimal losses = 0m;

        if (_context.Database.IsNpgsql())
        {
            var agg = await query
                .GroupBy(_ => 1)
                .Select(g => new
                {
                    TotalMovements = g.LongCount(),
                    NetVolume = g.Sum(r => r.QuantityChange),
                    Unvalued = g.LongCount(r => r.UnitCostUSD == null),
                    Entries = g.Sum(r => r.UnitCostUSD != null && r.QuantityChange > 0m
                        ? Math.Round(r.QuantityChange * r.UnitCostUSD.Value, 2)
                        : 0m),
                    Losses = g.Sum(r => r.UnitCostUSD != null && r.QuantityChange < 0m
                        ? Math.Round(-r.QuantityChange * r.UnitCostUSD.Value, 2)
                        : 0m)
                })
                .FirstOrDefaultAsync(cancellationToken);

            if (agg is not null)
            {
                totalMovements = agg.TotalMovements;
                netVolume = agg.NetVolume;
                unvalued = agg.Unvalued;
                entries = Math.Round(agg.Entries, 2, MidpointRounding.AwayFromZero);
                losses = Math.Round(agg.Losses, 2, MidpointRounding.AwayFromZero);
            }
        }
        else
        {
            await foreach (var item in query
                .Select(r => new { r.QuantityChange, r.UnitCostUSD })
                .AsAsyncEnumerable()
                .WithCancellation(cancellationToken))
            {
                totalMovements++;
                netVolume += item.QuantityChange;

                if (!item.UnitCostUSD.HasValue)
                {
                    unvalued++;
                    continue;
                }

                var value = Math.Round(item.QuantityChange * item.UnitCostUSD.Value, 2, MidpointRounding.AwayFromZero);
                if (item.QuantityChange > 0m)
                {
                    entries += value;
                }
                else if (item.QuantityChange < 0m)
                {
                    losses += Math.Abs(value);
                }
            }

            entries = Math.Round(entries, 2, MidpointRounding.AwayFromZero);
            losses = Math.Round(losses, 2, MidpointRounding.AwayFromZero);
        }

        return new StockKardexSummaryDto
        {
            TotalMovements = totalMovements,
            NetVolume = netVolume,
            EntriesValueUsd = entries,
            LossesValueUsd = losses,
            NetValueUsd = entries - losses,
            UnvaluedMovements = unvalued
        };
    }

    /// <summary>
    /// 8.177-T2: proyección unificada activa + archivo. EF traduce <c>Concat</c> a UNION ALL en
    /// Npgsql y a una concatenación LINQ en InMemory. El archivo no tiene navegación a Product:
    /// SKU/nombre se resuelven después con una única consulta de lookup por página/lote.
    /// </summary>
    private IQueryable<StockKardexRowDto> BuildUnionQuery()
    {
        var active = _context.StockMovements
            .AsNoTracking()
            .Select(m => new StockKardexRowDto
            {
                Source = SourceActive,
                MovementId = m.Id,
                ArchivedId = null,
                OriginalMovementId = null,
                ProductId = m.ProductId,
                MovementDateUtc = m.MovementDate,
                QuantityChange = m.QuantityChange,
                StockBefore = m.NewStockLevel - m.QuantityChange,
                NewStockLevel = m.NewStockLevel,
                UnitCostUSD = m.UnitCostUSD,
                OriginType = m.OriginType,
                ReasonCode = m.ReasonCode,
                Reason = m.Reason,
                ExecutedByUserId = m.UserId,
                AuthorizedByUserId = m.AuthorizedByUserId,
                SaleId = m.SaleId,
                SupplierInvoiceId = m.SupplierInvoiceId,
                SalesReturnId = m.SalesReturnId,
                Observation = m.Observation
            });

        var archived = _context.StockMovements_Archive
            .AsNoTracking()
            .Select(m => new StockKardexRowDto
            {
                Source = SourceArchived,
                MovementId = m.OriginalMovementId,
                ArchivedId = m.Id,
                OriginalMovementId = m.OriginalMovementId,
                ProductId = m.ProductId,
                MovementDateUtc = m.MovementDate,
                QuantityChange = m.QuantityChange,
                StockBefore = m.NewStockLevel - m.QuantityChange,
                NewStockLevel = m.NewStockLevel,
                UnitCostUSD = m.UnitCostUSD,
                OriginType = m.OriginType,
                ReasonCode = m.ReasonCode,
                Reason = m.Reason,
                ExecutedByUserId = m.UserId,
                AuthorizedByUserId = m.AuthorizedByUserId,
                SaleId = m.SaleId,
                SupplierInvoiceId = m.SupplierInvoiceId,
                SalesReturnId = m.SalesReturnId,
                Observation = m.Observation
            });

        return active.Concat(archived);
    }

    private static IQueryable<StockKardexRowDto> ApplySqlFilters(IQueryable<StockKardexRowDto> query, StockKardexFilterDto filter)
    {
        if (filter.DateFromUtc.HasValue)
        {
            query = query.Where(r => r.MovementDateUtc >= filter.DateFromUtc.Value);
        }

        if (filter.DateToUtc.HasValue)
        {
            query = query.Where(r => r.MovementDateUtc <= filter.DateToUtc.Value);
        }

        if (!string.IsNullOrWhiteSpace(filter.UserId))
        {
            var userId = filter.UserId.Trim();
            query = query.Where(r => r.ExecutedByUserId == userId || r.AuthorizedByUserId == userId);
        }

        if (filter.ProductId.HasValue)
        {
            query = query.Where(r => r.ProductId == filter.ProductId.Value);
        }

        if (filter.Direction == StockKardexDirection.In)
        {
            query = query.Where(r => r.QuantityChange > 0);
        }
        else if (filter.Direction == StockKardexDirection.Out)
        {
            query = query.Where(r => r.QuantityChange < 0);
        }

        // Mantener filas null del eje filtrado para el fallback heurístico C#; las no nulas se
        // filtran directo en SQL para evitar materializar movimientos ya clasificados.
        if (filter.OriginTypes is { Count: > 0 })
        {
            var origins = filter.OriginTypes.Distinct().ToList();
            query = query.Where(BuildNullableEnumPredicate(r => r.OriginType, origins));
        }

        if (filter.ReasonCodes is { Count: > 0 })
        {
            var reasons = filter.ReasonCodes.Distinct().ToList();
            query = query.Where(BuildNullableEnumPredicate(r => r.ReasonCode, reasons));
        }

        return query;
    }

    private static Expression<Func<StockKardexRowDto, bool>> BuildNullableEnumPredicate<TEnum>(
        Expression<Func<StockKardexRowDto, TEnum?>> selector,
        IReadOnlyList<TEnum> allowedValues)
        where TEnum : struct, Enum
    {
        var parameter = selector.Parameters[0];
        Expression body = Expression.Equal(
            selector.Body,
            Expression.Constant(null, typeof(TEnum?)));

        foreach (var value in allowedValues)
        {
            body = Expression.OrElse(
                body,
                Expression.Equal(selector.Body, Expression.Constant((TEnum?)value, typeof(TEnum?))));
        }

        return Expression.Lambda<Func<StockKardexRowDto, bool>>(body, parameter);
    }

    private static (IQueryable<StockKardexRowDto> SqlClassified, IQueryable<StockKardexRowDto> LegacyFallback) SplitClassificationQueries(
        IQueryable<StockKardexRowDto> query,
        StockKardexFilterDto filter)
    {
        bool filterOrigin = filter.OriginTypes is { Count: > 0 };
        bool filterReason = filter.ReasonCodes is { Count: > 0 };

        if (filterOrigin && filterReason)
        {
            return (
                query.Where(r => r.OriginType != null && r.ReasonCode != null),
                query.Where(r => r.OriginType == null || r.ReasonCode == null)
            );
        }

        if (filterOrigin)
        {
            return (
                query.Where(r => r.OriginType != null),
                query.Where(r => r.OriginType == null)
            );
        }

        return (
            query.Where(r => r.ReasonCode != null),
            query.Where(r => r.ReasonCode == null)
        );
    }

    private static bool RequiresPostClassification(StockKardexFilterDto filter) =>
        (filter.ReasonCodes?.Count ?? 0) > 0 || (filter.OriginTypes?.Count ?? 0) > 0;

    private static IOrderedQueryable<StockKardexRowDto> OrderQuery(IQueryable<StockKardexRowDto> query) =>
        query.OrderByDescending(r => r.MovementDateUtc)
            .ThenBy(r => r.Source)
            .ThenByDescending(r => r.MovementId);

    private static List<StockKardexRowDto> OrderRows(IEnumerable<StockKardexRowDto> rows) =>
        rows.OrderByDescending(r => r.MovementDateUtc)
            .ThenBy(r => r.Source, StringComparer.Ordinal)
            .ThenByDescending(r => r.MovementId)
            .ToList();

    private async Task<List<StockKardexRowDto>> LoadAllFinalizedAsync(IQueryable<StockKardexRowDto> query, CancellationToken cancellationToken)
    {
        var rows = await OrderQuery(query).ToListAsync(cancellationToken);
        await PopulateProductInfoAsync(rows, cancellationToken);
        foreach (var row in rows)
        {
            FinalizeRow(row);
        }

        return rows;
    }

    private async Task<List<StockKardexRowDto>> LoadLegacyClassifiedRowsAsync(
        IQueryable<StockKardexRowDto> legacyQuery,
        StockKardexFilterDto filter,
        CancellationToken cancellationToken)
    {
        ValidateDateWindow(filter);
        var legacyCount = await legacyQuery.CountAsync(cancellationToken);
        if (legacyCount > MaxPostClassificationRows)
        {
            throw new ArgumentException(
                $"La consulta filtrada por motivo/origen excede el máximo permitido ({MaxPostClassificationRows:N0} movimientos). Acote el rango de fechas.",
                nameof(filter));
        }

        if (legacyCount == 0)
        {
            return new List<StockKardexRowDto>();
        }

        var rows = await legacyQuery.ToListAsync(cancellationToken);
        var matches = new List<StockKardexRowDto>(rows.Count);
        foreach (var row in rows)
        {
            FinalizeRow(row);
            if (MatchesEffectiveClassification(row, filter))
            {
                matches.Add(row);
            }
        }

        return matches;
    }

    private async Task<List<StockKardexRowDto>> LoadClassifiedRowsAsync(
        IQueryable<StockKardexRowDto> query,
        StockKardexFilterDto filter,
        CancellationToken cancellationToken)
    {
        ValidateDateWindow(filter);
        var (classifiedQuery, legacyQuery) = SplitClassificationQueries(query, filter);
        var matchedLegacy = await LoadLegacyClassifiedRowsAsync(legacyQuery, filter, cancellationToken);

        var classifiedCount = await classifiedQuery.CountAsync(cancellationToken);
        if (classifiedCount + matchedLegacy.Count > MaxExportRows)
        {
            throw new ArgumentException(
                $"La exportación excede el máximo permitido ({MaxExportRows:N0} filas). Acote el rango de fechas.",
                nameof(filter));
        }

        var classifiedRows = await OrderQuery(classifiedQuery).ToListAsync(cancellationToken);
        foreach (var row in classifiedRows)
        {
            FinalizeRow(row);
        }

        var allRows = OrderRows(classifiedRows.Concat(matchedLegacy));
        await PopulateProductInfoAsync(allRows, cancellationToken);
        return allRows;
    }

    private static bool MatchesEffectiveClassification(StockKardexRowDto row, StockKardexFilterDto filter)
    {
        if (filter.ReasonCodes is { Count: > 0 } reasons
            && (row.ReasonCode is null || !reasons.Contains(row.ReasonCode.Value)))
        {
            return false;
        }

        if (filter.OriginTypes is { Count: > 0 } origins
            && (row.OriginType is null || !origins.Contains(row.OriginType.Value)))
        {
            return false;
        }

        return true;
    }

    private async Task PopulateProductInfoAsync(List<StockKardexRowDto> rows, CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return;
        }

        var productIds = rows.Select(r => r.ProductId).Distinct().ToList();
        var products = await _context.Products
            .AsNoTracking()
            .Where(p => productIds.Contains(p.Id))
            .Select(p => new { p.Id, p.SKU, p.Name })
            .ToDictionaryAsync(p => p.Id, cancellationToken);

        foreach (var row in rows)
        {
            if (products.TryGetValue(row.ProductId, out var product))
            {
                row.SKU = product.SKU;
                row.ProductName = product.Name;
            }
        }
    }

    internal static void FinalizeRow(StockKardexRowDto row)
    {
        var (origin, reason) = StockMovementKardexClassifier.Resolve(
            row.Reason, row.SaleId, row.OriginType, row.ReasonCode);

        row.OriginType = origin;
        row.ReasonCode = reason;
        row.TotalValueUSD = row.UnitCostUSD.HasValue
            ? Math.Round(row.QuantityChange * row.UnitCostUSD.Value, 2, MidpointRounding.AwayFromZero)
            : null;
    }
}

/// <summary>
/// 8.177-T2: derivación histórica best-effort del origen/motivo para movimientos previos a
/// 8.177-T1 (campos nullable). Los valores PERSISTIDOS siempre mandan; esto solo completa nulls
/// a partir de los formatos de texto conocidos de los productores (checkout, ajuste manual,
/// importación, carga inicial y consolidación de variantes). Un texto desconocido queda sin
/// clasificar (null): la heurística no inventa clasificaciones.
/// </summary>
public static class StockMovementKardexClassifier
{
    private const string ManualPrefix = "Ajuste Manual:";
    private const string VariantPrefix = "Variante:";

    public static (StockMovementOriginType? Origin, StockMovementReason? Reason) Resolve(
        string? reason,
        int? saleId,
        StockMovementOriginType? persistedOrigin,
        StockMovementReason? persistedReason)
    {
        if (persistedOrigin.HasValue && persistedReason.HasValue)
        {
            return (persistedOrigin, persistedReason);
        }

        var derived = Derive(reason, saleId);
        return (persistedOrigin ?? derived.Origin, persistedReason ?? derived.Reason);
    }

    public static (StockMovementOriginType? Origin, StockMovementReason? Reason) Derive(string? reason, int? saleId)
    {
        var text = (reason ?? string.Empty).Trim();

        // "Variante: {nombre} (SKU..., Factor...) | {motivo original}": la clasificación mira el
        // motivo posterior al separador, que describe la operación real del consolidado.
        if (text.StartsWith(VariantPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var separatorIndex = text.IndexOf(" | ", StringComparison.Ordinal);
            if (separatorIndex >= 0)
            {
                text = text[(separatorIndex + 3)..].Trim();
            }
        }

        if (saleId.HasValue)
        {
            return ContainsAny(text, "devol", "anul")
                ? (StockMovementOriginType.System, StockMovementReason.Return)
                : (StockMovementOriginType.System, StockMovementReason.Sale);
        }

        // 8.177-T2 (fix verificación): el prefijo "Ajuste Manual:" es la señal más específica y se
        // evalúa ANTES de los keywords genéricos; si no, textos como "Ajuste Manual: merma
        // importante" clasificarían como Import por el substring "importa".
        if (text.StartsWith(ManualPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return (StockMovementOriginType.Manual, ClassifyManualSuffix(text[ManualPrefix.Length..]));
        }

        if (ContainsAny(text, "carga inicial"))
        {
            return (StockMovementOriginType.System, StockMovementReason.InitialLoad);
        }

        // "importaci" (no "importa") para no matchear palabras como "importante".
        if (ContainsAny(text, "importaci"))
        {
            return (StockMovementOriginType.Import, StockMovementReason.ImportAdjustment);
        }

        if (ContainsAny(text, "devol", "anul"))
        {
            return (StockMovementOriginType.System, StockMovementReason.Return);
        }

        if (text.StartsWith("sale #", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("venta", StringComparison.OrdinalIgnoreCase))
        {
            return (StockMovementOriginType.System, StockMovementReason.Sale);
        }

        return (null, null);
    }

    private static StockMovementReason? ClassifyManualSuffix(string suffix)
    {
        if (ContainsAny(suffix, "merma", "dañ", "deterior"))
        {
            return StockMovementReason.Damage;
        }

        if (ContainsAny(suffix, "venc"))
        {
            return StockMovementReason.Expiry;
        }

        if (ContainsAny(suffix, "conteo", "inventario"))
        {
            return StockMovementReason.PhysicalCountCorrection;
        }

        if (ContainsAny(suffix, "devol"))
        {
            return StockMovementReason.Return;
        }

        if (ContainsWholeWord(suffix, "compra"))
        {
            return StockMovementReason.PurchaseEntry;
        }

        return null;
    }

    /// <summary>
    /// 8.177-T2 (fix verificación): match por palabra completa (evita que "compra" clasifique
    /// "comprador"). Comparación ordinal sin distinguir mayúsculas.
    /// </summary>
    private static bool ContainsWholeWord(string text, string word)
    {
        var index = text.IndexOf(word, StringComparison.OrdinalIgnoreCase);
        while (index >= 0)
        {
            var beforeIsLetter = index > 0 && char.IsLetter(text[index - 1]);
            var afterIndex = index + word.Length;
            var afterIsLetter = afterIndex < text.Length && char.IsLetter(text[afterIndex]);
            if (!beforeIsLetter && !afterIsLetter)
            {
                return true;
            }

            index = text.IndexOf(word, index + 1, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool ContainsAny(string text, params string[] keywords)
    {
        foreach (var keyword in keywords)
        {
            if (text.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
