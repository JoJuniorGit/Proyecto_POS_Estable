using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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
/// Fase 2 (Devoluciones, Cambios por Mercancía y Notas de Crédito): servicio principal,
/// configuración de plazo máximo (`ReturnWindowDays`), motor compartido de valoración histórica
/// y mappers de trazabilidad.
/// </summary>
public partial class SalesReturnService : ISalesReturnService
{
    private const int ReturnSequenceLockClass = 4;
    private const int SaleLockClass = 2;
    private const int CustomerLockClass = 3;
    private const string LocalPocketCode = "VES";
    private const string LocalLegacyDisplay = "Bs.S";
    private const decimal BalanceToleranceUsd = CreditService.BalanceToleranceUsd;

    private static readonly ReceivableStatus[] OpenCreditStatuses =
    {
        ReceivableStatus.Vigente,
        ReceivableStatus.Parcial,
        ReceivableStatus.Vencida
    };

    private readonly SalesDbContext _context;
    private readonly IInventoryService _inventoryService;
    private readonly ICashDrawerService _cashDrawerService;
    private readonly ICustomerCreditService _customerCreditService;
    private readonly ISystemSettingsService _settingsService;
    private readonly IMonetaryProfileService? _monetaryProfileService;
    private readonly ICurrencyRateService? _currencyRateService;
    private readonly ITodayExchangeRateProvider? _todayRateProvider;
    private readonly ITimeZoneProvider? _timeZoneProvider;
    private readonly ISalesClaimNotifier? _salesClaimNotifier;
    private readonly IHoldOrderNotifier? _holdOrderNotifier;
    private readonly ILogger<SalesReturnService>? _logger;
    private readonly IShiftOperationalLockGuard _shiftOperationalLockGuard;

    public SalesReturnService(
        SalesDbContext context,
        IInventoryService inventoryService,
        ICashDrawerService cashDrawerService,
        ICustomerCreditService customerCreditService,
        ISystemSettingsService settingsService,
        IMonetaryProfileService? monetaryProfileService = null,
        ICurrencyRateService? currencyRateService = null,
        ITodayExchangeRateProvider? todayRateProvider = null,
        ITimeZoneProvider? timeZoneProvider = null,
        ISalesClaimNotifier? salesClaimNotifier = null,
        IHoldOrderNotifier? holdOrderNotifier = null,
        ILogger<SalesReturnService>? logger = null,
        IShiftOperationalLockGuard? shiftOperationalLockGuard = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _inventoryService = inventoryService ?? throw new ArgumentNullException(nameof(inventoryService));
        _cashDrawerService = cashDrawerService ?? throw new ArgumentNullException(nameof(cashDrawerService));
        _customerCreditService = customerCreditService ?? throw new ArgumentNullException(nameof(customerCreditService));
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _monetaryProfileService = monetaryProfileService;
        _currencyRateService = currencyRateService;
        _todayRateProvider = todayRateProvider;
        _timeZoneProvider = timeZoneProvider;
        _salesClaimNotifier = salesClaimNotifier;
        _holdOrderNotifier = holdOrderNotifier;
        _logger = logger;
        _shiftOperationalLockGuard = shiftOperationalLockGuard ?? new ShiftOperationalLockGuard(_context);
    }

    public async Task<int> GetReturnWindowDaysAsync(CancellationToken cancellationToken = default)
    {
        var raw = await _settingsService.GetSettingAsync(SettingKeys.Returns.ReturnWindowDays);
        if (!string.IsNullOrWhiteSpace(raw)
            && int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int days)
            && days >= 0)
        {
            return days;
        }

        return 0;
    }

    public async Task<int> SetReturnWindowDaysAsync(int days, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (days < 0 || days > 3650)
        {
            throw new ArgumentException("El plazo máximo de devoluciones debe estar entre 0 y 3650 días.", nameof(days));
        }

        await _settingsService.SetSettingAsync(
            SettingKeys.Returns.ReturnWindowDays,
            days.ToString(CultureInfo.InvariantCulture));
        return days;
    }

    internal static string GetReasonLabel(SalesReturnReasonCategory category) => category switch
    {
        SalesReturnReasonCategory.DefectiveOrDamaged => "Producto defectuoso/dañado",
        SalesReturnReasonCategory.ProductExchange => "Cambio por otro producto",
        SalesReturnReasonCategory.CustomerPurchaseError => "Error de compra del cliente",
        SalesReturnReasonCategory.BillingError => "Error de facturación",
        SalesReturnReasonCategory.ExpiredProduct => "Producto vencido",
        SalesReturnReasonCategory.Other => "Otro",
        _ => category.ToString()
    };

    internal static string GetResolutionLabel(SalesReturnResolutionType resolution) => resolution switch
    {
        SalesReturnResolutionType.StoreCredit => "Acreditar a Saldo a Favor (Bs.S)",
        SalesReturnResolutionType.MerchandiseExchange => "Cambio por Mercancía",
        SalesReturnResolutionType.CxCDebtReductionOnly => "Descuento directo en CxC",
        SalesReturnResolutionType.CxCDebtReductionWithCashRefund => "Reembolso de dinero",
        _ => resolution.ToString()
    };

    internal static SalesReturnSummaryDto MapSummaryDto(SalesReturn entity)
    {
        return new SalesReturnSummaryDto
        {
            Id = entity.Id,
            ReturnNumber = entity.ReturnNumber,
            ResolutionType = entity.ResolutionType,
            ResolutionLabel = GetResolutionLabel(entity.ResolutionType),
            ReasonCategory = entity.ReasonCategory,
            ReasonLabel = GetReasonLabel(entity.ReasonCategory),
            Notes = entity.Notes,
            TotalReturnedBsS = entity.TotalReturnedBsS,
            TotalReturnedUsd = entity.TotalReturnedUsd,
            CxcDebtReducedUsd = entity.CxcDebtReducedUsd,
            CreditNoteGeneratedBsS = entity.CreditNoteGeneratedBsS,
            RefundPayoutMethodId = entity.RefundPayoutMethodId,
            RefundPayoutMethodName = entity.RefundPayoutMethodName,
            RefundCurrencyCode = entity.RefundCurrencyCode,
            RefundReferenceNumber = entity.RefundReferenceNumber,
            RefundedUsd = entity.RefundedUsd,
            RefundedLocal = entity.RefundedLocal,
            RefundIsPhysicalCash = entity.RefundIsPhysicalCash,
            ExchangeOrderId = entity.ExchangeOrderId,
            ExchangeInvoiceNumber = entity.ExchangeOrder?.InvoiceNumber,
            CreatedByUserName = entity.CreatedByUser?.Name ?? (entity.CreatedByUserId.HasValue ? $"Usuario #{entity.CreatedByUserId.Value}" : "Sistema"),
            AuthorizedByUserName = entity.AuthorizedByUser?.Name ?? (entity.AuthorizedByUserId.HasValue ? $"Usuario #{entity.AuthorizedByUserId.Value}" : null),
            CreatedAtUtc = entity.CreatedAtUtc,
            Items = entity.Items.Select(MapItemDto).ToList()
        };
    }

    internal static SalesReturnItemDto MapItemDto(SalesReturnItem item)
    {
        return new SalesReturnItemDto
        {
            Id = item.Id,
            OriginalOrderItemId = item.OriginalOrderItemId,
            ProductId = item.ProductId,
            ProductName = item.ProductName,
            GoodConditionQty = item.GoodConditionQty,
            DamagedMermaQty = item.DamagedMermaQty,
            CustodyReleasedQty = item.CustodyReleasedQty,
            TotalReturnedQty = item.GoodConditionQty + item.DamagedMermaQty + item.CustodyReleasedQty,
            OriginalUnitPriceBsS = item.OriginalUnitPriceBsS,
            OriginalUnitPriceUsd = item.OriginalUnitPriceUsd,
            UnitCostAtSale = item.UnitCostAtSale,
            LineTotalBsS = item.LineTotalBsS,
            LineTotalUsd = item.LineTotalUsd,
            KardexReturnMovementId = item.KardexReturnMovementId,
            KardexMermaMovementId = item.KardexMermaMovementId
        };
    }

    private sealed record ReturnProfileContext(
        bool IsDual,
        string PrimaryCurrencyCode,
        string SecondaryCurrencyCode,
        string LocalCurrencySymbol,
        string LocalPocketCode);

    private async Task<ReturnProfileContext> ResolveProfileContextAsync(CancellationToken cancellationToken)
    {
        MonetaryProfileDto? profile = _monetaryProfileService != null
            ? await _monetaryProfileService.GetAsync(cancellationToken)
            : null;

        if (profile == null)
        {
            return new ReturnProfileContext(true, "USD", LocalPocketCode, LocalLegacyDisplay, LocalPocketCode);
        }

        bool isDual = profile.Mode == MonetaryMode.Dual;
        string primary = Core.Common.CurrencyCodeNormalizer.NormalizeToIso(profile.PrimaryCurrencyCode) ?? "USD";
        string secondary = isDual
            ? (Core.Common.CurrencyCodeNormalizer.NormalizeToIso(profile.SecondaryCurrencyCode) ?? LocalPocketCode)
            : primary;

        string symbol = secondary == LocalPocketCode
            ? LocalLegacyDisplay
            : (!isDual
                ? (string.IsNullOrWhiteSpace(profile.PrimaryCurrencySymbol) ? primary : profile.PrimaryCurrencySymbol.Trim())
                : (string.IsNullOrWhiteSpace(profile.SecondaryCurrencySymbol) ? secondary : profile.SecondaryCurrencySymbol.Trim()));

        string localCode = isDual ? secondary : primary;
        return new ReturnProfileContext(isDual, primary, secondary, symbol, localCode);
    }

    private async Task<DateTime?> ComputeReturnWindowDeadlineUtcAsync(
        DateTime issuedAtUtc,
        int windowDays,
        CancellationToken cancellationToken)
    {
        if (windowDays <= 0)
        {
            return null;
        }

        TimeZoneInfo tz = TimeZoneHelper.GetVenezuelaTimeZone();
        if (_timeZoneProvider != null)
        {
            var tzId = await _timeZoneProvider.GetTimeZoneIdAsync(cancellationToken);
            tz = TimeZoneHelper.GetTimeZone(tzId);
        }

        var localIssue = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(issuedAtUtc, DateTimeKind.Utc), tz);
        var deadlineLocal = new DateTime(localIssue.Year, localIssue.Month, localIssue.Day, 23, 59, 59, 999, DateTimeKind.Unspecified)
            .AddDays(windowDays);
        return TimeZoneInfo.ConvertTimeToUtc(deadlineLocal, tz);
    }

    private async Task<string> GenerateNextReturnNumberAsync(CancellationToken cancellationToken)
    {
        var existingCodes = await _context.SalesReturns
            .AsNoTracking()
            .Where(r => r.ReturnNumber.StartsWith("DEV-"))
            .Select(r => r.ReturnNumber)
            .ToListAsync(cancellationToken);

        long maxNum = 0;
        foreach (var code in existingCodes)
        {
            if (code.Length > 4 && long.TryParse(code.AsSpan(4), NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) && n > maxNum)
            {
                maxNum = n;
            }
        }

        return $"DEV-{(maxNum + 1):D5}";
    }

    private sealed record CumulativeReturnSummary(
        Dictionary<int, decimal> DeliveredReturned,
        Dictionary<int, decimal> CustodyReturned,
        Dictionary<int, decimal> TotalReturnedQty,
        Dictionary<int, decimal> CreditedBsS,
        Dictionary<int, decimal> CreditedUsd);

    private static (decimal LineBsS, decimal LineUsd, decimal UnitBsS, decimal UnitUsd) CalculateHistoricalLineValue(
        Sale sale,
        SaleItem item,
        decimal requestedTotalQty,
        decimal alreadyReturnedQty = 0m,
        decimal alreadyCreditedBsS = 0m,
        decimal alreadyCreditedUsd = 0m)
    {
        decimal effectiveRate = sale.AppliedRate > 0m ? sale.AppliedRate : 1m;
        decimal baseSubtotalBsS = item.SubtotalBsS > 0m
            ? item.SubtotalBsS
            : PricingCalculator.RoundToDigital(item.Quantity * item.UnitPriceBsS);
        decimal effectiveBaseBsS = PricingCalculator.RoundToDigital(baseSubtotalBsS);
        decimal fullEffectiveUsd = PricingCalculator.ToUSD(baseSubtotalBsS, effectiveRate, 4);

        decimal ratio = item.Quantity > 0m ? requestedTotalQty / item.Quantity : 0m;
        // Cierra cualquier residuo de redondeo en el último paso restante de devolución para que
        // la suma acumulada (multipaso y/o mixta legado + Fase 2) coincida con la devolución total.
        bool isFinalRemainingStep = item.Quantity > 0m
            && Math.Abs((alreadyReturnedQty + requestedTotalQty) - item.Quantity) < 0.0001m;

        decimal lineBsS = isFinalRemainingStep
            ? Math.Max(0m, PricingCalculator.RoundToDigital(effectiveBaseBsS - alreadyCreditedBsS))
            : PricingCalculator.RoundToDigital(baseSubtotalBsS * ratio);

        decimal lineUsd = isFinalRemainingStep
            ? Math.Max(0m, Math.Round(fullEffectiveUsd - alreadyCreditedUsd, 4, MidpointRounding.AwayFromZero))
            : Math.Round(fullEffectiveUsd * ratio, 4, MidpointRounding.AwayFromZero);

        decimal unitBsS = item.Quantity > 0m
            ? Math.Round(baseSubtotalBsS / item.Quantity, 4, MidpointRounding.AwayFromZero)
            : item.UnitPriceBsS;
        decimal unitUsd = item.Quantity > 0m
            ? Math.Round(fullEffectiveUsd / item.Quantity, 4, MidpointRounding.AwayFromZero)
            : item.UnitPrice;

        return (lineBsS, lineUsd, unitBsS, unitUsd);
    }

    private async Task<CumulativeReturnSummary> LoadCumulativeReturnedQuantitiesAsync(
        int saleId,
        decimal effectiveRate,
        CancellationToken cancellationToken)
    {
        decimal rate = effectiveRate > 0m ? effectiveRate : 1m;

        var salesReturnRows = await _context.SalesReturnItems
            .AsNoTracking()
            .Where(i => i.SalesReturn.OriginalOrderId == saleId)
            .Select(i => new
            {
                i.OriginalOrderItemId,
                Delivered = i.GoodConditionQty + i.DamagedMermaQty,
                Custody = i.CustodyReleasedQty,
                i.LineTotalBsS,
                i.LineTotalUsd
            })
            .ToListAsync(cancellationToken);

        var legacyCreditRows = await _context.CreditReturnItems
            .AsNoTracking()
            .Where(i => i.CreditReturn.SaleId == saleId)
            .Select(i => new { i.SaleItemId, i.Quantity, i.AmountUSD })
            .ToListAsync(cancellationToken);

        var delivered = new Dictionary<int, decimal>();
        var custody = new Dictionary<int, decimal>();
        var totalReturned = new Dictionary<int, decimal>();
        var creditedBsS = new Dictionary<int, decimal>();
        var creditedUsd = new Dictionary<int, decimal>();

        foreach (var row in salesReturnRows)
        {
            delivered[row.OriginalOrderItemId] = delivered.GetValueOrDefault(row.OriginalOrderItemId) + row.Delivered;
            custody[row.OriginalOrderItemId] = custody.GetValueOrDefault(row.OriginalOrderItemId) + row.Custody;
            totalReturned[row.OriginalOrderItemId] = totalReturned.GetValueOrDefault(row.OriginalOrderItemId) + row.Delivered + row.Custody;
            creditedBsS[row.OriginalOrderItemId] = PricingCalculator.RoundToDigital(
                creditedBsS.GetValueOrDefault(row.OriginalOrderItemId) + row.LineTotalBsS);
            creditedUsd[row.OriginalOrderItemId] = Math.Round(
                creditedUsd.GetValueOrDefault(row.OriginalOrderItemId) + row.LineTotalUsd,
                4,
                MidpointRounding.AwayFromZero);
        }

        foreach (var legacy in legacyCreditRows)
        {
            delivered[legacy.SaleItemId] = delivered.GetValueOrDefault(legacy.SaleItemId) + legacy.Quantity;
            totalReturned[legacy.SaleItemId] = totalReturned.GetValueOrDefault(legacy.SaleItemId) + legacy.Quantity;
            creditedBsS[legacy.SaleItemId] = PricingCalculator.RoundToDigital(
                creditedBsS.GetValueOrDefault(legacy.SaleItemId) + PricingCalculator.RoundToDigital(legacy.AmountUSD * rate));
            creditedUsd[legacy.SaleItemId] = Math.Round(
                creditedUsd.GetValueOrDefault(legacy.SaleItemId) + legacy.AmountUSD,
                4,
                MidpointRounding.AwayFromZero);
        }

        return new CumulativeReturnSummary(delivered, custody, totalReturned, creditedBsS, creditedUsd);
    }

    private async Task NotifyAllRelevantChannelsAsync(
        bool notifyPendingPickups,
        bool notifyReceivables,
        bool notifyCreditWallet,
        int? cashShiftId,
        CancellationToken cancellationToken)
    {
        try
        {
            if (notifyPendingPickups && _salesClaimNotifier != null)
            {
                await _salesClaimNotifier.NotifyPendingPickupsChangedAsync(cancellationToken);
            }

            if ((notifyReceivables || notifyCreditWallet) && _salesClaimNotifier != null)
            {
                await _salesClaimNotifier.NotifyCreditReceivablesChangedAsync(cancellationToken);
            }

            if (cashShiftId.HasValue && _holdOrderNotifier != null)
            {
                await _holdOrderNotifier.NotifyHoldOrdersChangedAsync(cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[SalesReturnService] Notificación SignalR post-commit falló sin afectar la devolución persistida.");
        }
    }
}
