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
using Microsoft.EntityFrameworkCore;

namespace Sales.Module.Services;

public partial class CustomerCreditService
{
    public async Task<int> GetAdvanceExpirationDaysAsync(CancellationToken cancellationToken = default)
    {
        if (_settingsService == null)
        {
            return 0;
        }

        var raw = await _settingsService.GetSettingAsync(SettingKeys.CustomerCredit.AdvanceExpirationDays);
        if (!string.IsNullOrWhiteSpace(raw)
            && int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int days)
            && days >= 0)
        {
            return days;
        }

        return 0;
    }

    public async Task<int> SetAdvanceExpirationDaysAsync(int days, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (days < 0 || days > 3650)
        {
            throw new ArgumentException("La vigencia de anticipos debe estar entre 0 y 3650 días.", nameof(days));
        }

        if (_settingsService == null)
        {
            throw new InvalidOperationException("El servicio de configuración no está disponible.");
        }

        await _settingsService.SetSettingAsync(
            SettingKeys.CustomerCredit.AdvanceExpirationDays,
            days.ToString(CultureInfo.InvariantCulture));
        return days;
    }

    public async Task<CustomerAdvanceTicketDto?> GetAdvanceTicketDataAsync(
        int lotId,
        CancellationToken cancellationToken = default)
    {
        var lot = await _context.CustomerCreditLots
            .AsNoTracking()
            .Include(l => l.Customer)
            .Include(l => l.PaymentMethod)
            .Include(l => l.CreatedByUser)
            .FirstOrDefaultAsync(l => l.Id == lotId, cancellationToken);

        if (lot == null)
        {
            return null;
        }

        var depositMovement = await _context.CustomerCreditMovements
            .AsNoTracking()
            .Where(m => m.LotId == lot.Id
                        && (m.MovementType == CustomerCreditMovementType.AdvanceDeposit
                            || m.MovementType == CustomerCreditMovementType.ReturnCreditDeposit))
            .OrderBy(m => m.Id)
            .FirstOrDefaultAsync(cancellationToken);

        var ctx = await ResolveProfileContextAsync(cancellationToken);
        string currencySymbol = ResolveDisplayCurrencySymbol(lot.Currency, ctx);

        TimeZoneInfo tz = TimeZoneHelper.GetVenezuelaTimeZone();
        if (_timeZoneProvider != null)
        {
            tz = TimeZoneHelper.GetTimeZone(await _timeZoneProvider.GetTimeZoneIdAsync(cancellationToken));
        }

        var createdLocal = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(lot.CreatedAtUtc, DateTimeKind.Utc), tz);
        string createdFormatted = createdLocal.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);

        string expirationLabel = "Sin vencimiento";
        if (lot.ExpiresAtUtc.HasValue)
        {
            var expLocal = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(lot.ExpiresAtUtc.Value, DateTimeKind.Utc), tz);
            expirationLabel = expLocal.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        }

        IReadOnlyDictionary<string, string?> settings = (_settingsService != null
            ? await _settingsService.GetSettingsAsync(new[]
            {
                "CompanyLegalName",
                "BusinessName",
                "BusinessRif",
                "BusinessAddress",
                "BusinessPhone"
            }, cancellationToken)
            : null) ?? new Dictionary<string, string?>();

        string businessName = settings.GetValueOrDefault("CompanyLegalName") is { Length: > 0 } cln
            ? cln
            : (settings.GetValueOrDefault("BusinessName") is { Length: > 0 } bn ? bn : "CommandCenter POS");
        string businessRif = settings.GetValueOrDefault("BusinessRif") ?? string.Empty;
        string businessAddress = settings.GetValueOrDefault("BusinessAddress") ?? string.Empty;
        string businessPhone = settings.GetValueOrDefault("BusinessPhone") ?? string.Empty;

        decimal before = depositMovement?.BalanceBefore ?? 0m;
        decimal after = depositMovement?.BalanceAfter ?? lot.OriginalAmount;
        string cashierName = lot.CreatedByUser?.Name ?? $"Usuario #{lot.CreatedByUserId}";
        string customerName = lot.Customer?.Name ?? $"Cliente #{lot.CustomerId}";
        string customerCedula = lot.Customer?.CedulaOrRif ?? string.Empty;
        string methodName = lot.PaymentMethod?.Name
            ?? (lot.OriginType == CustomerCreditOriginType.ReturnCreditNote ? "Nota de crédito por devolución" : "Anticipo");
        string statusLabel = lot.Status switch
        {
            CustomerCreditLotStatus.Voided => "ANULADO",
            CustomerCreditLotStatus.Expired => "VENCIDO",
            CustomerCreditLotStatus.Consumed => "CONSUMIDO",
            CustomerCreditLotStatus.Refunded => "RETIRADO",
            _ => "ACTIVO"
        };

        var lines = new List<string>
        {
            businessName.ToUpperInvariant(),
        };
        if (!string.IsNullOrWhiteSpace(businessRif)) lines.Add($"RIF: {businessRif}");
        if (!string.IsNullOrWhiteSpace(businessAddress)) lines.Add(businessAddress);
        if (!string.IsNullOrWhiteSpace(businessPhone)) lines.Add($"Tel: {businessPhone}");
        lines.Add("----------------------------------------");
        lines.Add("COMPROBANTE DE ANTICIPO DE CLIENTE");
        lines.Add($"Nro: {lot.ReceiptNumber}   Estado: {statusLabel}");
        lines.Add($"Fecha: {createdFormatted}");
        lines.Add($"Cajero: {cashierName}");
        lines.Add("----------------------------------------");
        lines.Add($"Cliente: {customerName}");
        if (!string.IsNullOrWhiteSpace(customerCedula)) lines.Add($"Cédula/RIF: {customerCedula}");
        lines.Add($"Método: {methodName}");
        if (!string.IsNullOrWhiteSpace(lot.PaymentReference)) lines.Add($"Ref: {lot.PaymentReference}");
        lines.Add("----------------------------------------");
        lines.Add($"Saldo anterior ({currencySymbol}): {before:N2}");
        lines.Add($"Anticipo recibido ({currencySymbol}): {lot.OriginalAmount:N2}");
        lines.Add($"Nuevo saldo disp. ({currencySymbol}): {after:N2}");
        lines.Add($"Vencimiento: {expirationLabel}");
        lines.Add("----------------------------------------");
        lines.Add("Este documento acredita saldo a favor");
        lines.Add("para consumos futuros; no constituye");
        lines.Add("factura fiscal.");

        return new CustomerAdvanceTicketDto
        {
            LotId = lot.Id,
            ReceiptNumber = lot.ReceiptNumber,
            BusinessName = businessName,
            BusinessRif = businessRif,
            BusinessAddress = businessAddress,
            BusinessPhone = businessPhone,
            CreatedAtUtc = lot.CreatedAtUtc,
            CreatedAtLocalFormatted = createdFormatted,
            CashierName = cashierName,
            CustomerName = customerName,
            CustomerCedulaOrRif = customerCedula,
            PaymentMethodName = methodName,
            PaymentReference = lot.PaymentReference,
            Currency = lot.Currency,
            CurrencySymbol = currencySymbol,
            AmountReceived = lot.OriginalAmount,
            BalanceBefore = before,
            BalanceAfter = after,
            ExpiresAtUtc = lot.ExpiresAtUtc,
            ExpirationLabel = expirationLabel,
            StatusLabel = statusLabel,
            ThermalLines = lines
        };
    }
}
