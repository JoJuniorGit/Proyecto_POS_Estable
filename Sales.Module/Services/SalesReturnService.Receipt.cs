using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Microsoft.EntityFrameworkCore;

namespace Sales.Module.Services;

public partial class SalesReturnService
{
    public async Task<SalesReturnTicketDto?> GetReturnTicketDataAsync(
        int returnId,
        CancellationToken cancellationToken = default)
    {
        var entity = await _context.SalesReturns
            .AsNoTracking()
            .AsSplitQuery()
            .Include(r => r.Items)
            .Include(r => r.OriginalOrder)
            .Include(r => r.ExchangeOrder)
            .Include(r => r.CreditLot)
            .Include(r => r.CreatedByUser)
            .Include(r => r.AuthorizedByUser)
            .FirstOrDefaultAsync(r => r.Id == returnId, cancellationToken);

        if (entity == null)
        {
            return null;
        }

        var profile = await ResolveProfileContextAsync(cancellationToken);
        var settings = await _settingsService.GetSettingsAsync(
            new[] { "CompanyLegalName", "BusinessName", "BusinessRif", "BusinessAddress" },
            cancellationToken);

        string companyName = settings.GetValueOrDefault("CompanyLegalName") is { Length: > 0 } cln
            ? cln
            : (settings.GetValueOrDefault("BusinessName") is { Length: > 0 } bn ? bn : "COMMANDCENTER POS");

        var cashRefund = entity.ResolutionType == SalesReturnResolutionType.CxCDebtReductionWithCashRefund
            ? await LoadCashRefundInfoAsync(entity.OriginalOrderId, entity.ReturnNumber, cancellationToken)
            : null;

        decimal? pocketBalanceAfter = null;
        if (entity.CustomerId.HasValue && entity.CreditNoteGeneratedBsS > 0m)
        {
            var nowUtc = DateTime.UtcNow;
            pocketBalanceAfter = await _context.CustomerCreditLots
                .AsNoTracking()
                .Where(l => l.CustomerId == entity.CustomerId.Value
                    && l.Currency == profile.LocalPocketCode
                    && l.Status == CustomerCreditLotStatus.Active
                    && l.RemainingAmount > 0m
                    && (!l.ExpiresAtUtc.HasValue || l.ExpiresAtUtc.Value >= nowUtc))
                .SumAsync(l => l.RemainingAmount, cancellationToken);
        }

        return new SalesReturnTicketDto
        {
            ReturnId = entity.Id,
            ReturnNumber = entity.ReturnNumber,
            OriginalOrderId = entity.OriginalOrderId,
            OriginalInvoiceNumber = entity.OriginalOrder?.InvoiceNumber,
            CreatedAtUtc = entity.CreatedAtUtc,
            CashierName = entity.CreatedByUser?.Name ?? (entity.CreatedByUserId.HasValue ? $"Usuario #{entity.CreatedByUserId.Value}" : "Sistema"),
            AuthorizerName = entity.AuthorizedByUser?.Name ?? (entity.AuthorizedByUserId.HasValue ? $"Usuario #{entity.AuthorizedByUserId.Value}" : null),
            CustomerName = entity.CustomerName ?? entity.OriginalOrder?.CustomerName ?? "CLIENTE GENERAL",
            CustomerCedula = entity.CustomerCedula ?? entity.OriginalOrder?.CustomerCedula ?? "V-00000000",
            ReasonLabel = GetReasonLabel(entity.ReasonCategory),
            Notes = entity.Notes,
            ResolutionLabel = GetResolutionLabel(entity.ResolutionType),
            ExchangeInvoiceNumber = entity.ExchangeOrder?.InvoiceNumber,
            ExchangeTotalBsS = entity.ExchangeOrder?.TotalBsS,
            ExchangeAppliedBsS = entity.ExchangeAppliedBsS > 0m ? entity.ExchangeAppliedBsS : null,
            TotalReturnedBsS = entity.TotalReturnedBsS,
            TotalReturnedUsd = entity.TotalReturnedUsd,
            CxcDebtReducedUsd = entity.CxcDebtReducedUsd,
            CreditNoteGeneratedBsS = entity.CreditNoteGeneratedBsS,
            CashRefundedUsd = entity.RefundedUsd != 0m ? entity.RefundedUsd : cashRefund?.RefundedUsd ?? 0m,
            CashRefundedBsS = entity.RefundedLocal != 0m ? entity.RefundedLocal : cashRefund?.RefundedBsS ?? 0m,
            RefundPayoutMethodId = entity.RefundPayoutMethodId ?? cashRefund?.PaymentMethodId,
            RefundPayoutMethodName = entity.RefundPayoutMethodName,
            RefundCurrencyCode = entity.RefundCurrencyCode ?? cashRefund?.CurrencyCode,
            RefundReferenceNumber = entity.RefundReferenceNumber ?? cashRefund?.ReferenceNumber,
            RefundedUsd = entity.RefundedUsd != 0m ? entity.RefundedUsd : cashRefund?.RefundedUsd ?? 0m,
            RefundedLocal = entity.RefundedLocal != 0m ? entity.RefundedLocal : cashRefund?.RefundedBsS ?? 0m,
            RefundIsPhysicalCash = entity.RefundIsPhysicalCash ?? (cashRefund is null ? null : cashRefund.IsPhysicalCash),
            CreditLotReceiptNumber = entity.CreditLot?.ReceiptNumber,
            PocketVesBalanceAfter = pocketBalanceAfter,
            LocalCurrencyCode = profile.LocalPocketCode,
            LocalCurrencySymbol = profile.LocalCurrencySymbol,
            IsDual = profile.IsDual,
            CompanyName = companyName,
            CompanyRif = settings.GetValueOrDefault("BusinessRif"),
            CompanyAddress = settings.GetValueOrDefault("BusinessAddress"),
            Items = entity.Items.Select(i => new SalesReturnTicketItemDto
            {
                ProductName = i.ProductName,
                GoodConditionQty = i.GoodConditionQty,
                DamagedMermaQty = i.DamagedMermaQty,
                CustodyReleasedQty = i.CustodyReleasedQty,
                LineTotalBsS = i.LineTotalBsS,
                LineTotalUsd = i.LineTotalUsd
            }).ToList()
        };
    }
}
