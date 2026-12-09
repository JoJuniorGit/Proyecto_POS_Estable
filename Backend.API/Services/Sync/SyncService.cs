using System.Globalization;
using System.Text.Json;
using Core.Common;
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Backend.API.Services.Sync;

/// <summary>
/// Protocolo del hub (handoff 01): push idempotente, pull por cursor, snapshot de settings y
/// revocación de dispositivos. Cada ítem se aplica y se journaliza en un único SaveChanges
/// (transacción implícita por ítem), lo que permite rechazar ítems sin abortar el resto del
/// batch y recuperar la violación de unicidad de un replay concurrente.
/// </summary>
public sealed class SyncService
{
    public const int MaxPushBatchSize = 500;
    public const int DefaultPullLimit = 200;
    public const int MaxPullLimit = 500;
    public const int DefaultSnapshotPageSize = 100;
    public const int MaxSnapshotPageSize = 500;

    private readonly InventoryDbContext _context;
    private readonly IReadOnlyDictionary<string, ISyncEntityHandler> _handlers;
    private readonly ICurrentUserService _currentUserService;

    public SyncService(
        InventoryDbContext context,
        IEnumerable<ISyncEntityHandler> handlers,
        ICurrentUserService currentUserService)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(handlers);
        ArgumentNullException.ThrowIfNull(currentUserService);

        _context = context;
        _handlers = handlers.ToDictionary(handler => handler.EntityType, StringComparer.OrdinalIgnoreCase);
        _currentUserService = currentUserService;
    }

    public async Task<SyncPushResponse> PushAsync(SyncPushRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var userId = RequireUserId();
        var device = await LoadDeviceAsync(request.DeviceId, userId, cancellationToken);

        if (request.Changes is null || request.Changes.Count == 0)
        {
            return new SyncPushResponse();
        }

        if (request.Changes.Count > MaxPushBatchSize)
        {
            throw new ArgumentException($"El batch no puede exceder {MaxPushBatchSize} cambios.");
        }

        var clientChangeIds = request.Changes
            .Where(item => item.ClientChangeId != Guid.Empty)
            .Select(item => item.ClientChangeId)
            .Distinct()
            .ToList();

        var existingChanges = clientChangeIds.Count == 0
            ? new Dictionary<Guid, SyncChange>()
            : await _context.SyncChanges
                .AsNoTracking()
                .Where(change => change.DeviceId == device.Id && clientChangeIds.Contains(change.ClientChangeId))
                .ToDictionaryAsync(change => change.ClientChangeId, cancellationToken);

        var userRole = _currentUserService.UserRole;
        var requestNow = DateTime.UtcNow;
        var response = new SyncPushResponse();

        foreach (var item in request.Changes)
        {
            response.Items.Add(await ApplyItemAsync(
                device.Id,
                userId,
                userRole,
                requestNow,
                item,
                existingChanges,
                cancellationToken));
        }

        await TouchDeviceAsync(device.Id, cancellationToken);
        return response;
    }

    public async Task<SyncPullResponse> PullAsync(
        Guid deviceId,
        long? afterSequence,
        int? limit,
        CancellationToken cancellationToken = default)
    {
        var userId = RequireUserId();
        await LoadDeviceAsync(deviceId, userId, cancellationToken);

        var effectiveLimit = limit ?? DefaultPullLimit;
        if (effectiveLimit <= 0 || effectiveLimit > MaxPullLimit)
        {
            throw new ArgumentException($"limit debe estar entre 1 y {MaxPullLimit}.");
        }

        var cursor = await _context.SyncCursors
            .FirstOrDefaultAsync(existing => existing.DeviceId == deviceId, cancellationToken);

        // El cursor es un piso: pedir una secuencia anterior nunca re-entrega cambios ya vistos.
        // Un cliente que perdió estado local re-sincroniza por snapshot, no rebobinando el pull.
        var after = Math.Max(afterSequence ?? 0, cursor?.LastPulledSequence ?? 0);

        var rows = await _context.SyncChanges
            .AsNoTracking()
            .Where(change => change.Sequence > after)
            .OrderBy(change => change.Sequence)
            .Take(effectiveLimit + 1)
            .ToListAsync(cancellationToken);

        var hasMore = rows.Count > effectiveLimit;
        if (hasMore)
        {
            rows.RemoveRange(effectiveLimit, rows.Count - effectiveLimit);
        }

        var changes = rows.Select(ToDto).ToList();
        var nextSequence = changes.Count > 0 ? changes[^1].Sequence : after;
        var now = DateTime.UtcNow;

        if (cursor is null)
        {
            _context.SyncCursors.Add(new SyncCursor
            {
                DeviceId = deviceId,
                LastPulledSequence = nextSequence,
                UpdatedAtUtc = now
            });
        }
        else if (nextSequence > cursor.LastPulledSequence)
        {
            cursor.LastPulledSequence = nextSequence;
            cursor.UpdatedAtUtc = now;
        }

        await TouchDeviceAsync(deviceId, cancellationToken);

        return new SyncPullResponse
        {
            Changes = changes,
            NextSequence = nextSequence,
            HasMore = hasMore
        };
    }

    public Task<SyncSnapshotDto> SnapshotAsync(Guid deviceId, CancellationToken cancellationToken = default)
        => SnapshotAsync(deviceId, page: 1, pageSize: DefaultSnapshotPageSize, cancellationToken);

    public async Task<SyncSnapshotDto> SnapshotAsync(
        Guid deviceId,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var userId = RequireUserId();
        await LoadDeviceAsync(deviceId, userId, cancellationToken);

        if (page < 1)
        {
            throw new ArgumentException("page debe ser mayor o igual a 1.");
        }

        if (pageSize < 1 || pageSize > MaxSnapshotPageSize)
        {
            throw new ArgumentException($"pageSize debe estar entre 1 y {MaxSnapshotPageSize}.");
        }

        // La secuencia se lee ANTES que el contenido: cualquier cambio posterior queda con una
        // secuencia mayor y llegará por pull (el snapshot y el evento son idempotentes).
        var serverSequence = await _context.SyncChanges
            .AsNoTracking()
            .MaxAsync(change => (long?)change.Sequence, cancellationToken) ?? 0;

        var totalProducts = await _context.Products
            .AsNoTracking()
            .CountAsync(product => !product.IsDeleted, cancellationToken);

        var products = await _context.Products
            .AsNoTracking()
            .Where(product => !product.IsDeleted)
            .OrderBy(product => product.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(product => new SyncSnapshotProductDto
            {
                SyncId = product.SyncId,
                SKU = product.SKU,
                Name = product.Name,
                Description = product.Description,
                IsActive = product.IsActive,
                IsFractional = product.IsFractional,
                HasWholesale = product.HasWholesale,
                IsCashAdvance = product.IsCashAdvance,
                IsGroupHeader = product.IsGroupHeader,
                IsStockShared = product.IsStockShared,
                HasIndependentPricing = product.HasIndependentPricing,
                UnitOfMeasure = product.UnitOfMeasure.ToString(),
                MinWholesaleQuantity = product.MinWholesaleQuantity,
                ConversionFactor = product.ConversionFactor,
                GroupKey = product.GroupKey,
                ParentProductSyncId = product.ParentProduct != null ? product.ParentProduct.SyncId : null,
                StockQuantity = product.StockQuantity,
                ReservedQuantity = product.ReservedQuantity,
                LowStockThreshold = product.LowStockThreshold,
                PriceUsd = product.PriceUSD,
                PriceRetailUsd = product.PriceRetailUSD,
                PriceWholesaleUsd = product.PriceWholesaleUSD,
                PriceBsS = product.PriceBsS,
                LastConversionRate = product.LastConversionRate,
                RoundingRuleUsd = product.RoundingRuleUsd,
                RoundingRuleCashBs = product.RoundingRuleCashBs,
                CreatedAtUtc = product.CreatedAt,
                UpdatedAtUtc = product.UpdatedAt,
                ActivePriceVersion = product.ActivePriceVersion == null
                    ? null
                    : new SyncSnapshotPriceVersionDto
                    {
                        SyncId = product.ActivePriceVersion.SyncId,
                        VersionNumber = product.ActivePriceVersion.VersionNumber,
                        PriceUsd = product.ActivePriceVersion.PriceUsd,
                        PriceRetailUsd = product.ActivePriceVersion.PriceRetailUsd,
                        PriceWholesaleUsd = product.ActivePriceVersion.PriceWholesaleUsd,
                        ProfitMarginRetail = product.ActivePriceVersion.ProfitMarginRetail,
                        ProfitMarginWholesale = product.ActivePriceVersion.ProfitMarginWholesale,
                        RoundingRuleUsd = product.ActivePriceVersion.RoundingRuleUsd,
                        RoundingRuleCashBs = product.ActivePriceVersion.RoundingRuleCashBs,
                        Source = product.ActivePriceVersion.Source.ToString(),
                        SourceRefSyncId = product.ActivePriceVersion.SourceRefSyncId,
                        BatchSyncId = product.ActivePriceVersion.BatchSyncId,
                        EffectiveAtUtc = product.ActivePriceVersion.EffectiveAtUtc,
                        CreatedAtUtc = product.ActivePriceVersion.CreatedAtUtc,
                        CreatedBy = product.ActivePriceVersion.CreatedBy
                    }
            })
            .ToListAsync(cancellationToken);

        if (products.Count > 0)
        {
            // Load category links for the page in one query (junction has no inverse navigation).
            var productSyncIds = products.Select(product => product.SyncId).ToList();
            var categoryLinks = await _context.ProductCategories
                .AsNoTracking()
                .Where(link => productSyncIds.Contains(link.Product.SyncId))
                .Select(link => new { link.Product.SyncId, CategorySyncId = link.Category.SyncId })
                .ToListAsync(cancellationToken);

            var linksByProduct = categoryLinks
                .GroupBy(link => link.SyncId)
                .ToDictionary(group => group.Key, group => group.Select(link => link.CategorySyncId).OrderBy(id => id).ToList());

            foreach (var product in products)
            {
                if (linksByProduct.TryGetValue(product.SyncId, out var categoryIds))
                {
                    product.CategorySyncIds = categoryIds;
                }
            }
        }

        // Las categorías son pocas y se entregan completas en la primera página.
        var categories = page == 1
            ? await _context.Categories
                .AsNoTracking()
                .OrderBy(category => category.Id)
                .Select(category => new SyncSnapshotCategoryDto
                {
                    SyncId = category.SyncId,
                    Name = category.Name,
                    NormalizedName = category.NormalizedName,
                    ParentCategorySyncId = category.ParentCategory != null ? category.ParentCategory.SyncId : null
                })
                .ToListAsync(cancellationToken)
            : new List<SyncSnapshotCategoryDto>();

        var totalCategories = await _context.Categories
            .AsNoTracking()
            .CountAsync(cancellationToken);

        var settings = page == 1
            ? await _context.SystemSettings
                .AsNoTracking()
                .Where(setting => setting.Key != SettingKeys.ExchangeRate)
                .ToDictionaryAsync(setting => setting.Key, setting => setting.Value, cancellationToken)
            : new Dictionary<string, string>(StringComparer.Ordinal);

        SyncSnapshotExchangeRateDto? exchangeRate = null;
        if (page == 1)
        {
            var today = Core.Helpers.TimeZoneHelper.GetVenezuelaDate();
            var rate = await ExchangeRateQueries.ReadEffectiveAsync(
                _context,
                today,
                requirePositive: true,
                cancellationToken);
            if (rate is not null)
            {
                exchangeRate = new SyncSnapshotExchangeRateDto
                {
                    SyncId = rate.SyncId,
                    Rate = rate.Rate,
                    Date = rate.Date,
                    EffectiveAtUtc = rate.EffectiveAtUtc,
                    CreatedAtUtc = rate.CreatedAtUtc,
                    Source = rate.Source
                };
            }
        }

        var checksum = await ComputeCatalogChecksumAsync(cancellationToken);

        await TouchDeviceAsync(deviceId, cancellationToken);

        return new SyncSnapshotDto
        {
            SnapshotVersion = serverSequence.ToString(CultureInfo.InvariantCulture),
            ServerSequence = serverSequence,
            Page = page,
            PageSize = pageSize,
            TotalProducts = totalProducts,
            TotalCategories = totalCategories,
            HasMore = (long)page * pageSize < totalProducts,
            Checksum = checksum,
            Settings = settings,
            ExchangeRate = exchangeRate,
            Products = products,
            Categories = categories
        };
    }

    private async Task<string> ComputeCatalogChecksumAsync(CancellationToken cancellationToken)
    {
        var products = await _context.Products
            .AsNoTracking()
            .Where(product => !product.IsDeleted)
            .Select(product => new
            {
                product.SyncId,
                product.SKU,
                product.PriceRetailUSD,
                product.PriceWholesaleUSD,
                ActiveVersionSyncId = product.ActivePriceVersion != null
                    ? (Guid?)product.ActivePriceVersion.SyncId
                    : null,
                VersionNumber = product.ActivePriceVersion != null
                    ? (int?)product.ActivePriceVersion.VersionNumber
                    : null
            })
            .ToListAsync(cancellationToken);

        var categories = await _context.Categories
            .AsNoTracking()
            .Select(category => new
            {
                category.SyncId,
                category.NormalizedName,
                ParentSyncId = category.ParentCategory != null
                    ? (Guid?)category.ParentCategory.SyncId
                    : null
            })
            .ToListAsync(cancellationToken);

        var lines = products
            .OrderBy(product => product.SyncId)
            .Select(product => SyncSnapshotChecksum.ProductLine(
                product.SyncId,
                product.SKU,
                product.PriceRetailUSD,
                product.PriceWholesaleUSD,
                product.ActiveVersionSyncId,
                product.VersionNumber))
            .Concat(categories
                .OrderBy(category => category.SyncId)
                .Select(category => SyncSnapshotChecksum.CategoryLine(
                    category.SyncId,
                    category.NormalizedName,
                    category.ParentSyncId)));

        return SyncSnapshotChecksum.Hash(string.Join('\n', lines));
    }

    /// <summary>Handoff 05: listado de dispositivos (activos y revocados) para el panel Admin.</summary>
    public async Task<IReadOnlyList<SyncDeviceDto>> ListDevicesAsync(CancellationToken cancellationToken = default)
        => await _context.SyncDevices
            .AsNoTracking()
            .OrderByDescending(device => device.CreatedAtUtc)
            .Select(device => new SyncDeviceDto
            {
                Id = device.Id,
                Name = device.Name,
                Platform = device.Platform,
                Fingerprint = device.Fingerprint,
                Status = device.Status == SyncDeviceStatus.Revoked ? "Revoked" : "Active",
                UserId = device.UserId,
                CreatedAtUtc = device.CreatedAtUtc,
                LastSeenAtUtc = device.LastSeenAtUtc,
                RevokedAtUtc = device.RevokedAtUtc,
                RevokedByUserId = device.RevokedByUserId
            })
            .ToListAsync(cancellationToken);

    public async Task<SyncDeviceDto> RevokeAsync(Guid deviceId, CancellationToken cancellationToken = default)
    {
        if (deviceId == Guid.Empty)
        {
            throw new ArgumentException("deviceId es obligatorio.");
        }

        var device = await _context.SyncDevices
            .FirstOrDefaultAsync(candidate => candidate.Id == deviceId, cancellationToken)
            ?? throw new KeyNotFoundException("El dispositivo no existe.");

        if (device.Status != SyncDeviceStatus.Revoked)
        {
            device.Status = SyncDeviceStatus.Revoked;
            device.RevokedAtUtc = DateTime.UtcNow;
            device.RevokedByUserId = TryGetUserId();
            await _context.SaveChangesAsync(cancellationToken);
        }

        return ToDeviceDto(device);
    }

    private async Task<SyncPushItemResult> ApplyItemAsync(
        Guid deviceId,
        int userId,
        UserRole? userRole,
        DateTime requestNow,
        SyncPushItem item,
        Dictionary<Guid, SyncChange> existingChanges,
        CancellationToken cancellationToken)
    {
        if (existingChanges.TryGetValue(item.ClientChangeId, out var storedChange))
        {
            return DuplicateResult(storedChange);
        }

        if (item.ClientChangeId == Guid.Empty)
        {
            return RejectedResult(item, "clientChangeId es obligatorio.");
        }

        if (string.IsNullOrWhiteSpace(item.EntityType) || item.EntityType.Length > 64)
        {
            return RejectedResult(item, "entityType es obligatorio y no puede exceder 64 caracteres.");
        }

        if (item.EntitySyncId == Guid.Empty)
        {
            return RejectedResult(item, "entitySyncId es obligatorio.");
        }

        if (!Enum.TryParse<SyncOperation>(item.Operation, ignoreCase: true, out var operation)
            || !Enum.IsDefined(operation))
        {
            return RejectedResult(item, "operation debe ser Upsert, Append o Delete.");
        }

        if (!_handlers.TryGetValue(item.EntityType, out var handler))
        {
            return RejectedResult(item, $"entityType '{item.EntityType}' no está soportado por este hub.");
        }

        SyncEntityApplyResult outcome;
        try
        {
            outcome = await handler.ApplyAsync(
                new SyncApplyContext(_context, deviceId, userRole, userId, requestNow),
                item,
                operation,
                cancellationToken);
        }
        catch (ArgumentException exception)
        {
            return RejectedResult(item, exception.Message);
        }

        if (outcome.Status == SyncEntityApplyStatus.Rejected)
        {
            return RejectedResult(item, outcome.Error ?? "El cambio fue rechazado.");
        }

        if (outcome.Status == SyncEntityApplyStatus.Conflict)
        {
            return new SyncPushItemResult
            {
                ClientChangeId = item.ClientChangeId,
                Status = SyncPushStatuses.Conflict,
                Error = outcome.Error ?? "El cambio entra en conflicto con el estado actual."
            };
        }

        if (outcome.Status == SyncEntityApplyStatus.Duplicate)
        {
            return new SyncPushItemResult
            {
                ClientChangeId = item.ClientChangeId,
                Status = SyncPushStatuses.Duplicate,
                Sequence = outcome.Sequence,
                Result = outcome.Result
            };
        }

        var change = new SyncChange
        {
            DeviceId = deviceId,
            ClientChangeId = item.ClientChangeId,
            EntityType = handler.EntityType,
            EntitySyncId = outcome.EntitySyncId ?? item.EntitySyncId,
            Operation = operation,
            PayloadJson = outcome.Payload?.GetRawText() ?? item.Payload?.GetRawText() ?? "{}",
            AppliedAtUtc = DateTime.UtcNow,
            AppliedByUserId = userId,
            ResultJson = outcome.Result?.GetRawText()
        };

        _context.SyncChanges.Add(change);

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            // Replay concurrente del mismo ClientChangeId: la transacción implícita del ítem ya
            // revirtió y la fila ganadora está comprometida. Se responde con su resultado.
            _context.ChangeTracker.Clear();

            var stored = await _context.SyncChanges
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    existing => existing.DeviceId == deviceId && existing.ClientChangeId == item.ClientChangeId,
                    cancellationToken);

            if (stored is not null)
            {
                return DuplicateResult(stored);
            }

            throw;
        }

        // Un mismo ClientChangeId repetido dentro del batch se resuelve como duplicate sin
        // depender de que el provider en uso imponga el índice único.
        existingChanges[item.ClientChangeId] = change;

        return new SyncPushItemResult
        {
            ClientChangeId = item.ClientChangeId,
            Status = SyncPushStatuses.Applied,
            Sequence = change.Sequence,
            Result = outcome.Result
        };
    }

    private async Task<SyncDevice> LoadDeviceAsync(Guid deviceId, int userId, CancellationToken cancellationToken)
    {
        if (deviceId == Guid.Empty)
        {
            throw new ArgumentException("deviceId es obligatorio.");
        }

        var device = await _context.SyncDevices
            .FirstOrDefaultAsync(candidate => candidate.Id == deviceId, cancellationToken)
            ?? throw new KeyNotFoundException("El dispositivo no existe.");

        if (device.UserId != userId)
        {
            throw new UnauthorizedAccessException("El dispositivo no pertenece al usuario autenticado.");
        }

        if (device.Status == SyncDeviceStatus.Revoked)
        {
            throw new UnauthorizedAccessException(Core.Common.SyncDeviceMessages.Revoked);
        }

        return device;
    }

    private async Task TouchDeviceAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var device = await _context.SyncDevices
            .FirstOrDefaultAsync(candidate => candidate.Id == deviceId, cancellationToken);

        if (device is null)
        {
            return;
        }

        device.LastSeenAtUtc = DateTime.UtcNow;
        await _context.SaveChangesAsync(cancellationToken);
    }

    private int RequireUserId()
    {
        if (int.TryParse(_currentUserService.UserId, out var userId) && userId > 0)
        {
            return userId;
        }

        throw new UnauthorizedAccessException("No se pudo identificar al usuario autenticado.");
    }

    private int? TryGetUserId()
        => int.TryParse(_currentUserService.UserId, out var userId) && userId > 0 ? userId : null;

    private static SyncPushItemResult DuplicateResult(SyncChange stored)
        => new()
        {
            ClientChangeId = stored.ClientChangeId,
            Status = SyncPushStatuses.Duplicate,
            Sequence = stored.Sequence,
            Result = ParseJson(stored.ResultJson)
        };

    private static SyncPushItemResult RejectedResult(SyncPushItem item, string error)
        => new()
        {
            ClientChangeId = item.ClientChangeId,
            Status = SyncPushStatuses.Rejected,
            Error = error
        };

    private static SyncChangeDto ToDto(SyncChange change)
        => new()
        {
            Sequence = change.Sequence,
            DeviceId = change.DeviceId,
            ClientChangeId = change.ClientChangeId,
            EntityType = change.EntityType,
            EntitySyncId = change.EntitySyncId,
            Operation = change.Operation.ToString(),
            Payload = ParseJson(change.PayloadJson),
            AppliedAtUtc = change.AppliedAtUtc
        };

    private static SyncDeviceDto ToDeviceDto(SyncDevice device)
        => new()
        {
            Id = device.Id,
            Name = device.Name,
            Platform = device.Platform,
            Fingerprint = device.Fingerprint,
            Status = device.Status.ToString(),
            UserId = device.UserId,
            CreatedAtUtc = device.CreatedAtUtc,
            LastSeenAtUtc = device.LastSeenAtUtc,
            RevokedAtUtc = device.RevokedAtUtc,
            RevokedByUserId = device.RevokedByUserId
        };

    private static JsonElement? ParseJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<JsonElement>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsUniqueViolation(DbUpdateException exception)
    {
        for (var current = exception.InnerException; current is not null; current = current.InnerException)
        {
            if (current is PostgresException { SqlState: "23505" })
            {
                return true;
            }

            if (current.GetType().Name == "SqliteException"
                && current.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
