using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.Common;
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sales.Module.Data;
using Sales.Module.Entities;
using Sales.Module.Interfaces;

namespace Sales.Module.Services;

/// <summary>
/// Fase 1 (Anticipos y Saldo a Favor): servicio principal de consulta, perfil monetario,
/// vencimientos y utilidades compartidas de los bolsillos multimonedas por cliente.
/// </summary>
public partial class CustomerCreditService : ICustomerCreditService
{
    internal const string LocalPocketCode = "VES";
    internal const string UsdPocketCode = "USD";
    internal const string LocalLegacyDisplay = "Bs.S";
    private const int CreditLockClass = 3;
    private const int ReceiptSequenceLockKey = 0;
    private const int ExpiringSoonThresholdDays = 7;

    private readonly SalesDbContext _context;
    private readonly ICashDrawerService _cashDrawerService;
    private readonly IInventoryService _inventoryService;
    private readonly ISystemSettingsService? _settingsService;
    private readonly IMonetaryProfileService? _monetaryProfileService;
    private readonly ICurrencyRateService? _currencyRateService;
    private readonly ITimeZoneProvider? _timeZoneProvider;
    private readonly ILogger<CustomerCreditService>? _logger;

    public CustomerCreditService(
        SalesDbContext context,
        ICashDrawerService cashDrawerService,
        IInventoryService inventoryService,
        ISystemSettingsService? settingsService = null,
        IMonetaryProfileService? monetaryProfileService = null,
        ICurrencyRateService? currencyRateService = null,
        ITimeZoneProvider? timeZoneProvider = null,
        ILogger<CustomerCreditService>? logger = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _cashDrawerService = cashDrawerService ?? throw new ArgumentNullException(nameof(cashDrawerService));
        _inventoryService = inventoryService ?? throw new ArgumentNullException(nameof(inventoryService));
        _settingsService = settingsService;
        _monetaryProfileService = monetaryProfileService;
        _currencyRateService = currencyRateService;
        _timeZoneProvider = timeZoneProvider;
        _logger = logger;
    }

    internal sealed record PocketProfileContext(
        bool IsDual,
        string LocalCurrencyCode,
        string LocalCurrencySymbol,
        string PrimaryCurrencyCode,
        string PrimaryCurrencySymbol,
        bool ShowsLocalPocket,
        bool ShowsUsdPocket,
        string? SecondaryCurrencyCode);

    private async Task<PocketProfileContext> ResolveProfileContextAsync(CancellationToken cancellationToken)
    {
        MonetaryProfileDto? profile = null;
        if (_monetaryProfileService != null)
        {
            profile = await _monetaryProfileService.GetAsync(cancellationToken);
        }

        if (profile == null)
        {
            return new PocketProfileContext(
                IsDual: true,
                LocalCurrencyCode: LocalPocketCode,
                LocalCurrencySymbol: LocalLegacyDisplay,
                PrimaryCurrencyCode: UsdPocketCode,
                PrimaryCurrencySymbol: "$",
                ShowsLocalPocket: true,
                ShowsUsdPocket: true,
                SecondaryCurrencyCode: LocalPocketCode);
        }

        bool isDual = profile.Mode == MonetaryMode.Dual;
        string primaryIso = CurrencyCodeNormalizer.NormalizeToIso(profile.PrimaryCurrencyCode) ?? UsdPocketCode;
        string primarySym = string.IsNullOrWhiteSpace(profile.PrimaryCurrencySymbol)
            ? (primaryIso == UsdPocketCode ? "$" : primaryIso)
            : profile.PrimaryCurrencySymbol.Trim();

        if (!isDual)
        {
            bool primaryIsUsd = string.Equals(primaryIso, UsdPocketCode, StringComparison.Ordinal);
            string singleLocalCode = primaryIso;
            string singleLocalSymbol = primaryIsUsd
                ? primarySym
                : (primaryIso == LocalPocketCode ? LocalLegacyDisplay : primarySym);

            return new PocketProfileContext(
                IsDual: false,
                LocalCurrencyCode: singleLocalCode,
                LocalCurrencySymbol: singleLocalSymbol,
                PrimaryCurrencyCode: primaryIso,
                PrimaryCurrencySymbol: primarySym,
                ShowsLocalPocket: !primaryIsUsd,
                ShowsUsdPocket: primaryIsUsd,
                SecondaryCurrencyCode: null);
        }

        string secondaryIso = CurrencyCodeNormalizer.NormalizeToIso(profile.SecondaryCurrencyCode) ?? LocalPocketCode;
        string secondarySym = string.IsNullOrWhiteSpace(profile.SecondaryCurrencySymbol)
            ? (secondaryIso == LocalPocketCode ? LocalLegacyDisplay : secondaryIso)
            : profile.SecondaryCurrencySymbol.Trim();

        return new PocketProfileContext(
            IsDual: true,
            LocalCurrencyCode: secondaryIso,
            LocalCurrencySymbol: secondarySym,
            PrimaryCurrencyCode: primaryIso,
            PrimaryCurrencySymbol: primarySym,
            ShowsLocalPocket: true,
            ShowsUsdPocket: string.Equals(primaryIso, UsdPocketCode, StringComparison.Ordinal),
            SecondaryCurrencyCode: secondaryIso);
    }

    internal static string NormalizeRequestedPocketCurrency(string? rawCurrency, PocketProfileContext ctx)
    {
        if (string.IsNullOrWhiteSpace(rawCurrency))
        {
            throw new ArgumentException("La moneda del bolsillo de saldo a favor es obligatoria.");
        }

        var iso = CurrencyCodeNormalizer.NormalizeToIso(rawCurrency);
        if (iso == null)
        {
            throw new ArgumentException($"La moneda '{rawCurrency}' no es válida para el bolsillo de saldo a favor.");
        }

        if (!ctx.IsDual)
        {
            if (!string.Equals(iso, ctx.PrimaryCurrencyCode, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"En modo moneda única ({ctx.PrimaryCurrencyCode}), solo está habilitado el bolsillo {ctx.PrimaryCurrencyCode}.");
            }

            return iso;
        }

        if (string.Equals(iso, ctx.PrimaryCurrencyCode, StringComparison.Ordinal) && ctx.ShowsUsdPocket)
        {
            return UsdPocketCode;
        }

        if (string.Equals(iso, ctx.LocalCurrencyCode, StringComparison.Ordinal))
        {
            return ctx.LocalCurrencyCode;
        }

        throw new ArgumentException(
            $"La moneda '{rawCurrency}' no corresponde a un bolsillo habilitado del perfil actual ({ctx.PrimaryCurrencyCode}/{ctx.LocalCurrencyCode}).");
    }

    internal static bool IsCustomerEligibleForAdvance(Customer customer)
    {
        if (!customer.IsActive || customer.IsDefault)
        {
            return false;
        }

        if (string.Equals(customer.CedulaOrRif?.Trim(), "V-00000000", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string upperName = (customer.Name ?? string.Empty).Trim().ToUpperInvariant();
        if (upperName.Contains("CLIENTE GENERAL", StringComparison.Ordinal)
            || upperName.Contains("CONSUMIDOR FINAL", StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    internal static void EnsureCustomerEligibleOrThrow(Customer customer)
    {
        if (!customer.IsActive)
        {
            throw new ArgumentException($"El cliente '{customer.Name}' está inactivo y no puede registrar o consumir anticipos.");
        }

        if (!IsCustomerEligibleForAdvance(customer))
        {
            throw new ArgumentException("No se permite registrar anticipos ni mantener saldo a favor para CLIENTE GENERAL. Seleccione o cree un cliente registrado.");
        }
    }

    public async Task<CustomerCreditSummaryListDto> GetCustomerCreditsAsync(
        CustomerCreditFilterDto filter,
        CancellationToken cancellationToken = default)
    {
        filter ??= new CustomerCreditFilterDto();
        var ctx = await ResolveProfileContextAsync(cancellationToken);
        int expirationDays = await GetAdvanceExpirationDaysAsync(cancellationToken);
        var nowUtc = DateTime.UtcNow;
        var soonCutoffUtc = nowUtc.AddDays(ExpiringSoonThresholdDays);

        var baseLots = await _context.CustomerCreditLots
            .AsNoTracking()
            .Include(l => l.Customer)
            .ToListAsync(cancellationToken);

        var lastMovementsByCustomer = await _context.CustomerCreditMovements
            .AsNoTracking()
            .GroupBy(m => m.CustomerId)
            .Select(g => new { CustomerId = g.Key, LastAtUtc = g.Max(m => m.CreatedAtUtc) })
            .ToDictionaryAsync(x => x.CustomerId, x => x.LastAtUtc, cancellationToken);

        bool IsActiveNonExpired(CustomerCreditLot lot)
            => lot.Status == CustomerCreditLotStatus.Active
               && lot.RemainingAmount > 0m
               && (!lot.ExpiresAtUtc.HasValue || lot.ExpiresAtUtc.Value >= nowUtc);

        bool IsEffectivelyExpired(CustomerCreditLot lot)
            => lot.Status == CustomerCreditLotStatus.Expired
               || (lot.Status == CustomerCreditLotStatus.Active
                   && lot.RemainingAmount > 0m
                   && lot.ExpiresAtUtc.HasValue
                   && lot.ExpiresAtUtc.Value < nowUtc);

        bool IsLocalCurrency(string code)
            => string.Equals(code, ctx.LocalCurrencyCode, StringComparison.OrdinalIgnoreCase)
               || (ctx.LocalCurrencyCode == LocalPocketCode && string.Equals(code, LocalLegacyDisplay, StringComparison.OrdinalIgnoreCase));

        bool IsUsdCurrency(string code)
            => string.Equals(code, UsdPocketCode, StringComparison.OrdinalIgnoreCase);

        // KPIs globales sobre lotes activos no vencidos del perfil vigente
        var activeLots = baseLots.Where(IsActiveNonExpired).ToList();
        decimal totalLocalActive = ctx.ShowsLocalPocket
            ? activeLots.Where(l => IsLocalCurrency(l.Currency)).Sum(l => l.RemainingAmount)
            : 0m;
        decimal totalUsdActive = ctx.ShowsUsdPocket
            ? activeLots.Where(l => IsUsdCurrency(l.Currency)).Sum(l => l.RemainingAmount)
            : 0m;

        var expiringSoonLots = activeLots
            .Where(l => l.ExpiresAtUtc.HasValue && l.ExpiresAtUtc.Value <= soonCutoffUtc)
            .ToList();

        var groupedByCustomer = baseLots
            .Where(l => l.Customer != null)
            .GroupBy(l => l.CustomerId)
            .Select(group =>
            {
                var customer = group.First().Customer!;
                var custActive = group.Where(IsActiveNonExpired).ToList();
                decimal balLocal = ctx.ShowsLocalPocket
                    ? custActive.Where(l => IsLocalCurrency(l.Currency)).Sum(l => l.RemainingAmount)
                    : 0m;
                decimal balUsd = ctx.ShowsUsdPocket
                    ? custActive.Where(l => IsUsdCurrency(l.Currency)).Sum(l => l.RemainingAmount)
                    : 0m;

                DateTime? nextExp = custActive
                    .Where(l => l.ExpiresAtUtc.HasValue && ((ctx.ShowsLocalPocket && IsLocalCurrency(l.Currency)) || (ctx.ShowsUsdPocket && IsUsdCurrency(l.Currency))))
                    .Select(l => l.ExpiresAtUtc)
                    .OrderBy(d => d)
                    .FirstOrDefault();

                bool hasExpiringSoon = nextExp.HasValue && nextExp.Value <= soonCutoffUtc;
                bool hasExpired = group.Any(IsEffectivelyExpired);
                bool hasVoided = group.Any(l => l.Status == CustomerCreditLotStatus.Voided);
                DateTime? lastMove = lastMovementsByCustomer.TryGetValue(customer.Id, out var lm)
                    ? lm
                    : group.Max(l => (DateTime?)l.CreatedAtUtc);

                string statusLabel = (balLocal > 0m || balUsd > 0m)
                    ? (hasExpiringSoon ? "Por vencer" : "Con saldo")
                    : (hasExpired ? "Vencido" : (hasVoided ? "Anulado" : "Consumido"));

                return new
                {
                    Summary = new CustomerCreditSummaryItemDto
                    {
                        CustomerId = customer.Id,
                        CustomerName = customer.Name,
                        CedulaOrRif = customer.CedulaOrRif,
                        Phone = customer.Phone,
                        BalanceLocal = Math.Round(balLocal, 2, MidpointRounding.AwayFromZero),
                        BalanceUsd = Math.Round(balUsd, 2, MidpointRounding.AwayFromZero),
                        LastMovementAtUtc = lastMove,
                        NextExpirationAtUtc = nextExp,
                        HasExpiringSoon = hasExpiringSoon,
                        HasExpiredLots = hasExpired,
                        HasVoidedLots = hasVoided,
                        ActiveLotCount = custActive.Count,
                        StatusLabel = statusLabel
                    },
                    Lots = group.ToList()
                };
            })
            .ToList();

        int customersWithBalanceCount = groupedByCustomer.Count(x => x.Summary.BalanceLocal > 0m || x.Summary.BalanceUsd > 0m);

        IEnumerable<CustomerCreditSummaryItemDto> query = groupedByCustomer
            .Where(x =>
            {
                if (!string.IsNullOrWhiteSpace(filter.Search))
                {
                    var term = filter.Search.Trim();
                    bool matchCustomer = x.Summary.CustomerName.Contains(term, StringComparison.OrdinalIgnoreCase)
                                         || x.Summary.CedulaOrRif.Contains(term, StringComparison.OrdinalIgnoreCase);
                    bool matchReceipt = x.Lots.Any(l => l.ReceiptNumber.Contains(term, StringComparison.OrdinalIgnoreCase));
                    if (!matchCustomer && !matchReceipt)
                    {
                        return false;
                    }
                }

                string status = (filter.Status ?? "WithActiveBalance").Trim();
                bool matchesStatus = status.ToUpperInvariant() switch
                {
                    "ALL" => true,
                    "EXPIRINGSOON" => x.Summary.HasExpiringSoon,
                    "EXPIRED" => x.Summary.HasExpiredLots,
                    "VOIDED" => x.Summary.HasVoidedLots,
                    _ => x.Summary.BalanceLocal > 0m || x.Summary.BalanceUsd > 0m
                };
                if (!matchesStatus)
                {
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(filter.Currency)
                    && !string.Equals(filter.Currency, "All", StringComparison.OrdinalIgnoreCase))
                {
                    string requestedCur = CurrencyCodeNormalizer.NormalizeToIso(filter.Currency) ?? filter.Currency.Trim().ToUpperInvariant();
                    if (string.Equals(requestedCur, UsdPocketCode, StringComparison.Ordinal))
                    {
                        if (!ctx.ShowsUsdPocket) return false;
                        return x.Summary.BalanceUsd > 0m || x.Lots.Any(l => IsUsdCurrency(l.Currency));
                    }

                    if (string.Equals(requestedCur, ctx.LocalCurrencyCode, StringComparison.Ordinal))
                    {
                        if (!ctx.ShowsLocalPocket) return false;
                        return x.Summary.BalanceLocal > 0m || x.Lots.Any(l => IsLocalCurrency(l.Currency));
                    }
                }

                return true;
            })
            .Select(x => x.Summary)
            .OrderByDescending(x => x.LastMovementAtUtc ?? DateTime.MinValue)
            .ThenBy(x => x.CustomerName);

        var allFiltered = query.ToList();
        int page = Math.Max(1, filter.Page);
        int pageSize = Math.Clamp(filter.PageSize <= 0 ? 25 : filter.PageSize, 1, 100);
        var paged = allFiltered.Skip((page - 1) * pageSize).Take(pageSize).ToList();

        return new CustomerCreditSummaryListDto
        {
            Items = paged,
            TotalCount = allFiltered.Count,
            Page = page,
            PageSize = pageSize,
            Kpis = new CustomerCreditKpiDto
            {
                TotalLocalActive = Math.Round(totalLocalActive, 2, MidpointRounding.AwayFromZero),
                TotalUsdActive = Math.Round(totalUsdActive, 2, MidpointRounding.AwayFromZero),
                CustomersWithBalanceCount = customersWithBalanceCount,
                ExpiringSoonCount = expiringSoonLots.Count,
                ExpiringSoonLocal = ctx.ShowsLocalPocket
                    ? Math.Round(expiringSoonLots.Where(l => IsLocalCurrency(l.Currency)).Sum(l => l.RemainingAmount), 2, MidpointRounding.AwayFromZero)
                    : 0m,
                ExpiringSoonUsd = ctx.ShowsUsdPocket
                    ? Math.Round(expiringSoonLots.Where(l => IsUsdCurrency(l.Currency)).Sum(l => l.RemainingAmount), 2, MidpointRounding.AwayFromZero)
                    : 0m,
                AdvanceExpirationDays = expirationDays,
                IsDual = ctx.IsDual,
                LocalCurrencyCode = ctx.LocalCurrencyCode,
                LocalCurrencySymbol = ctx.LocalCurrencySymbol,
                PrimaryCurrencyCode = ctx.PrimaryCurrencyCode,
                PrimaryCurrencySymbol = ctx.PrimaryCurrencySymbol
            }
        };
    }

    public async Task<CustomerCreditDetailDto> GetCustomerCreditDetailAsync(
        int customerId,
        CancellationToken cancellationToken = default)
    {
        var customer = await _context.Customers
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == customerId, cancellationToken)
            ?? throw new KeyNotFoundException($"Cliente con ID {customerId} no encontrado.");

        var ctx = await ResolveProfileContextAsync(cancellationToken);
        int expirationDays = await GetAdvanceExpirationDaysAsync(cancellationToken);
        var nowUtc = DateTime.UtcNow;
        var soonCutoffUtc = nowUtc.AddDays(ExpiringSoonThresholdDays);

        var lots = await _context.CustomerCreditLots
            .AsNoTracking()
            .Include(l => l.PaymentMethod)
            .Include(l => l.CreatedByUser)
            .Include(l => l.VoidedByUser)
            .Where(l => l.CustomerId == customerId)
            .OrderByDescending(l => l.CreatedAtUtc)
            .ThenByDescending(l => l.Id)
            .ToListAsync(cancellationToken);

        var movements = await _context.CustomerCreditMovements
            .AsNoTracking()
            .Include(m => m.Lot)
            .Include(m => m.RelatedSale)
            .Include(m => m.User)
            .Include(m => m.AuthorizedByAdmin)
            .Where(m => m.CustomerId == customerId)
            .OrderByDescending(m => m.CreatedAtUtc)
            .ThenByDescending(m => m.Id)
            .ToListAsync(cancellationToken);

        var lotDtos = lots
            .Where(l => ctx.IsDual || string.Equals(l.Currency, ctx.PrimaryCurrencyCode, StringComparison.OrdinalIgnoreCase))
            .Select(l => MapLotDto(l, ctx, nowUtc, soonCutoffUtc))
            .ToList();

        var movementDtos = movements
            .Where(m => ctx.IsDual || string.Equals(m.Currency, ctx.PrimaryCurrencyCode, StringComparison.OrdinalIgnoreCase))
            .Select(m => MapMovementDto(m, ctx))
            .ToList();

        decimal balLocal = ctx.ShowsLocalPocket
            ? lots.Where(l => l.Status == CustomerCreditLotStatus.Active
                              && l.RemainingAmount > 0m
                              && (!l.ExpiresAtUtc.HasValue || l.ExpiresAtUtc.Value >= nowUtc)
                              && string.Equals(l.Currency, ctx.LocalCurrencyCode, StringComparison.OrdinalIgnoreCase))
                  .Sum(l => l.RemainingAmount)
            : 0m;

        decimal balUsd = ctx.ShowsUsdPocket
            ? lots.Where(l => l.Status == CustomerCreditLotStatus.Active
                              && l.RemainingAmount > 0m
                              && (!l.ExpiresAtUtc.HasValue || l.ExpiresAtUtc.Value >= nowUtc)
                              && string.Equals(l.Currency, UsdPocketCode, StringComparison.OrdinalIgnoreCase))
                  .Sum(l => l.RemainingAmount)
            : 0m;

        return new CustomerCreditDetailDto
        {
            CustomerId = customer.Id,
            CustomerName = customer.Name,
            CedulaOrRif = customer.CedulaOrRif,
            Phone = customer.Phone,
            IsDual = ctx.IsDual,
            LocalCurrencyCode = ctx.LocalCurrencyCode,
            LocalCurrencySymbol = ctx.LocalCurrencySymbol,
            PrimaryCurrencyCode = ctx.PrimaryCurrencyCode,
            PrimaryCurrencySymbol = ctx.PrimaryCurrencySymbol,
            BalanceLocal = Math.Round(balLocal, 2, MidpointRounding.AwayFromZero),
            BalanceUsd = Math.Round(balUsd, 2, MidpointRounding.AwayFromZero),
            AdvanceExpirationDays = expirationDays,
            Lots = lotDtos,
            Movements = movementDtos
        };
    }

    public async Task<CustomerCreditBalancesDto> GetCustomerBalancesAsync(
        int customerId,
        CancellationToken cancellationToken = default)
    {
        var customer = await _context.Customers
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == customerId, cancellationToken)
            ?? throw new KeyNotFoundException($"Cliente con ID {customerId} no encontrado.");

        var ctx = await ResolveProfileContextAsync(cancellationToken);
        int expirationDays = await GetAdvanceExpirationDaysAsync(cancellationToken);
        bool eligible = IsCustomerEligibleForAdvance(customer);

        if (!eligible)
        {
            return new CustomerCreditBalancesDto
            {
                CustomerId = customer.Id,
                CustomerName = customer.Name,
                CedulaOrRif = customer.CedulaOrRif,
                IsEligible = false,
                IsDual = ctx.IsDual,
                LocalCurrencyCode = ctx.LocalCurrencyCode,
                LocalCurrencySymbol = ctx.LocalCurrencySymbol,
                PrimaryCurrencyCode = ctx.PrimaryCurrencyCode,
                PrimaryCurrencySymbol = ctx.PrimaryCurrencySymbol,
                AdvanceExpirationDays = expirationDays
            };
        }

        var nowUtc = DateTime.UtcNow;
        var activeLots = await _context.CustomerCreditLots
            .AsNoTracking()
            .Where(l => l.CustomerId == customerId
                        && l.Status == CustomerCreditLotStatus.Active
                        && l.RemainingAmount > 0m
                        && (l.ExpiresAtUtc == null || l.ExpiresAtUtc >= nowUtc))
            .ToListAsync(cancellationToken);

        var localLots = ctx.ShowsLocalPocket
            ? activeLots.Where(l => string.Equals(l.Currency, ctx.LocalCurrencyCode, StringComparison.OrdinalIgnoreCase)).ToList()
            : new List<CustomerCreditLot>();
        var usdLots = ctx.ShowsUsdPocket
            ? activeLots.Where(l => string.Equals(l.Currency, UsdPocketCode, StringComparison.OrdinalIgnoreCase)).ToList()
            : new List<CustomerCreditLot>();

        return new CustomerCreditBalancesDto
        {
            CustomerId = customer.Id,
            CustomerName = customer.Name,
            CedulaOrRif = customer.CedulaOrRif,
            IsEligible = true,
            IsDual = ctx.IsDual,
            LocalCurrencyCode = ctx.LocalCurrencyCode,
            LocalCurrencySymbol = ctx.LocalCurrencySymbol,
            PrimaryCurrencyCode = ctx.PrimaryCurrencyCode,
            PrimaryCurrencySymbol = ctx.PrimaryCurrencySymbol,
            BalanceLocal = Math.Round(localLots.Sum(l => l.RemainingAmount), 2, MidpointRounding.AwayFromZero),
            BalanceUsd = Math.Round(usdLots.Sum(l => l.RemainingAmount), 2, MidpointRounding.AwayFromZero),
            NextExpirationLocalUtc = localLots.Where(l => l.ExpiresAtUtc.HasValue).Select(l => l.ExpiresAtUtc).OrderBy(d => d).FirstOrDefault(),
            NextExpirationUsdUtc = usdLots.Where(l => l.ExpiresAtUtc.HasValue).Select(l => l.ExpiresAtUtc).OrderBy(d => d).FirstOrDefault(),
            AdvanceExpirationDays = expirationDays
        };
    }

    internal static string ResolveDisplayCurrencySymbol(string currency, PocketProfileContext ctx)
    {
        if (string.Equals(currency, UsdPocketCode, StringComparison.OrdinalIgnoreCase))
        {
            return ctx.PrimaryCurrencyCode == UsdPocketCode ? ctx.PrimaryCurrencySymbol : "$";
        }

        if (string.Equals(currency, ctx.LocalCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            return ctx.LocalCurrencySymbol;
        }

        return string.Equals(currency, LocalPocketCode, StringComparison.OrdinalIgnoreCase)
            ? LocalLegacyDisplay
            : currency;
    }

    internal static CustomerCreditLotDto MapLotDto(
        CustomerCreditLot lot,
        PocketProfileContext ctx,
        DateTime nowUtc,
        DateTime soonCutoffUtc)
    {
        bool isExpiredByTime = lot.Status == CustomerCreditLotStatus.Active
                               && lot.RemainingAmount > 0m
                               && lot.ExpiresAtUtc.HasValue
                               && lot.ExpiresAtUtc.Value < nowUtc;
        var effectiveStatus = isExpiredByTime ? CustomerCreditLotStatus.Expired : lot.Status;
        bool isExpiringSoon = effectiveStatus == CustomerCreditLotStatus.Active
                              && lot.RemainingAmount > 0m
                              && lot.ExpiresAtUtc.HasValue
                              && lot.ExpiresAtUtc.Value <= soonCutoffUtc;

        string statusLabel = effectiveStatus switch
        {
            CustomerCreditLotStatus.Active => isExpiringSoon ? "Por vencer" : "Activo",
            CustomerCreditLotStatus.Consumed => "Consumido",
            CustomerCreditLotStatus.Expired => "Vencido",
            CustomerCreditLotStatus.Voided => "Anulado",
            CustomerCreditLotStatus.Refunded => "Retirado",
            _ => effectiveStatus.ToString()
        };

        string originLabel = lot.OriginType switch
        {
            CustomerCreditOriginType.CashAdvance => "Anticipo",
            CustomerCreditOriginType.ReturnCreditNote => "Nota de crédito",
            CustomerCreditOriginType.OrderAdjustment => "Ajuste de pedido",
            _ => lot.OriginType.ToString()
        };

        return new CustomerCreditLotDto
        {
            Id = lot.Id,
            ReceiptNumber = lot.ReceiptNumber,
            CustomerId = lot.CustomerId,
            Currency = lot.Currency,
            CurrencyDisplay = ResolveDisplayCurrencySymbol(lot.Currency, ctx),
            OriginType = lot.OriginType,
            OriginLabel = originLabel,
            OriginReferenceId = lot.OriginReferenceId,
            PaymentMethodId = lot.PaymentMethodId,
            PaymentMethodName = lot.PaymentMethod?.Name,
            PaymentReference = lot.PaymentReference,
            ExchangeRateAtCreation = lot.ExchangeRateAtCreation,
            OriginalAmount = lot.OriginalAmount,
            RemainingAmount = lot.RemainingAmount,
            Status = effectiveStatus,
            StatusLabel = statusLabel,
            CreatedAtUtc = lot.CreatedAtUtc,
            ExpiresAtUtc = lot.ExpiresAtUtc,
            IsExpiringSoon = isExpiringSoon,
            CreatedByUserId = lot.CreatedByUserId,
            CreatedByUserName = lot.CreatedByUser?.Name ?? $"Usuario #{lot.CreatedByUserId}",
            CashShiftId = lot.CashShiftId,
            Notes = lot.Notes,
            CanVoid = effectiveStatus == CustomerCreditLotStatus.Active && lot.RemainingAmount == lot.OriginalAmount,
            VoidedAtUtc = lot.VoidedAtUtc,
            VoidedByUserName = lot.VoidedByUser?.Name,
            VoidReason = lot.VoidReason
        };
    }

    internal static CustomerCreditMovementDto MapMovementDto(CustomerCreditMovement movement, PocketProfileContext ctx)
    {
        string label = movement.MovementType switch
        {
            CustomerCreditMovementType.AdvanceDeposit => "Depósito de anticipo",
            CustomerCreditMovementType.PosConsumption => "Consumo en POS",
            CustomerCreditMovementType.CxcConsumption => "Abono CxC",
            CustomerCreditMovementType.AdvanceVoid => "Anulación de anticipo",
            CustomerCreditMovementType.AdminCashRefund => "Retiro efectivo (Admin)",
            CustomerCreditMovementType.ExpirationWriteOff => "Vencimiento de lote",
            CustomerCreditMovementType.ReturnCreditDeposit => "Nota de crédito por devolución",
            CustomerCreditMovementType.ConsumptionReversal => "Reversión de consumo",
            _ => movement.MovementType.ToString()
        };

        return new CustomerCreditMovementDto
        {
            Id = movement.Id,
            CustomerId = movement.CustomerId,
            LotId = movement.LotId,
            ReceiptNumber = movement.Lot?.ReceiptNumber ?? $"Lote #{movement.LotId}",
            Currency = movement.Currency,
            CurrencyDisplay = ResolveDisplayCurrencySymbol(movement.Currency, ctx),
            MovementType = movement.MovementType,
            MovementLabel = label,
            AmountSigned = movement.AmountSigned,
            BalanceBefore = movement.BalanceBefore,
            BalanceAfter = movement.BalanceAfter,
            ExchangeRateApplied = movement.ExchangeRateApplied,
            RelatedSaleId = movement.RelatedSaleId,
            RelatedInvoiceNumber = movement.RelatedSale?.InvoiceNumber,
            RelatedReceivablePaymentId = movement.RelatedReceivablePaymentId,
            CashShiftId = movement.CashShiftId,
            UserId = movement.UserId,
            UserName = movement.User?.Name ?? $"Usuario #{movement.UserId}",
            AuthorizedByAdminId = movement.AuthorizedByAdminId,
            AuthorizedByAdminName = movement.AuthorizedByAdmin?.Name,
            Reason = movement.Reason,
            CreatedAtUtc = movement.CreatedAtUtc
        };
    }
}
