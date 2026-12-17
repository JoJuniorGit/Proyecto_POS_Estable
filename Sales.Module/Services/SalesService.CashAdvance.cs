using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Sales.Module.Entities;

namespace Sales.Module.Services;

public partial class SalesService
{
    public Task<SaleDto> CreateCashAdvanceSaleAsync(
        decimal requestedAmountLocal,
        decimal commissionAmountLocal,
        int paymentMethodId,
        string paymentMethodName,
        bool isTransfer,
        decimal exchangeRate,
        int? cashierId = null,
        string? userName = null,
        IDbContextTransaction? existingTransaction = null,
        System.Threading.CancellationToken cancellationToken = default,
        decimal? receivedPrincipal = null,
        decimal? receivedCommission = null,
        decimal? receivedTotal = null,
        decimal? receivedTotalUsd = null,
        string? receivedCurrencyCode = null,
        decimal? receivedCommissionUsd = null)
        => CreateCashAdvanceSaleCoreAsync(
            requestedAmountLocal: requestedAmountLocal,
            commissionAmountLocal: commissionAmountLocal,
            paymentMethodId: paymentMethodId,
            paymentMethodName: paymentMethodName,
            isTransfer: isTransfer,
            exchangeRate: exchangeRate,
            referenceNumber: null,
            cashierId: cashierId,
            userName: userName,
            existingTransaction: existingTransaction,
            cancellationToken: cancellationToken,
            receivedPrincipal: receivedPrincipal,
            receivedCommission: receivedCommission,
            receivedTotal: receivedTotal,
            receivedTotalUsd: receivedTotalUsd,
            receivedCurrencyCode: receivedCurrencyCode,
            receivedCommissionUsd: receivedCommissionUsd);

    /// <summary>
    /// Variante con referencia del cobro electrónico: valida/rescribe con
    /// PaymentMethod.RequiresReference y persiste la referencia recortada en el SalePayment.
    /// </summary>
    public Task<SaleDto> CreateCashAdvanceSaleAsync(
        decimal requestedAmountLocal,
        decimal commissionAmountLocal,
        int paymentMethodId,
        string paymentMethodName,
        bool isTransfer,
        decimal exchangeRate,
        string? referenceNumber,
        int? cashierId = null,
        string? userName = null,
        IDbContextTransaction? existingTransaction = null,
        System.Threading.CancellationToken cancellationToken = default,
        decimal? receivedPrincipal = null,
        decimal? receivedCommission = null,
        decimal? receivedTotal = null,
        decimal? receivedTotalUsd = null,
        string? receivedCurrencyCode = null,
        decimal? receivedCommissionUsd = null)
        => CreateCashAdvanceSaleCoreAsync(
            requestedAmountLocal: requestedAmountLocal,
            commissionAmountLocal: commissionAmountLocal,
            paymentMethodId: paymentMethodId,
            paymentMethodName: paymentMethodName,
            isTransfer: isTransfer,
            exchangeRate: exchangeRate,
            referenceNumber: referenceNumber,
            cashierId: cashierId,
            userName: userName,
            existingTransaction: existingTransaction,
            cancellationToken: cancellationToken,
            receivedPrincipal: receivedPrincipal,
            receivedCommission: receivedCommission,
            receivedTotal: receivedTotal,
            receivedTotalUsd: receivedTotalUsd,
            receivedCurrencyCode: receivedCurrencyCode,
            receivedCommissionUsd: receivedCommissionUsd);

    private async Task<SaleDto> CreateCashAdvanceSaleCoreAsync(
        decimal requestedAmountLocal,
        decimal commissionAmountLocal,
        int paymentMethodId,
        string paymentMethodName,
        bool isTransfer,
        decimal exchangeRate,
        string? referenceNumber,
        int? cashierId,
        string? userName,
        IDbContextTransaction? existingTransaction,
        System.Threading.CancellationToken cancellationToken,
        decimal? receivedPrincipal,
        decimal? receivedCommission,
        decimal? receivedTotal,
        decimal? receivedTotalUsd,
        string? receivedCurrencyCode,
        decimal? receivedCommissionUsd)
    {
        if (existingTransaction != null && _context.Database.ProviderName != null && !_context.Database.ProviderName.Contains("InMemory"))
        {
            var dbTx = existingTransaction.GetDbTransaction();
            if (dbTx != null)
            {
                _context.Database.UseTransaction(dbTx);
            }
        }

        // 8.211-T3a/T3c3b2 (S6/S7/S8): resolver perfil y método ANTES de cualquier efecto
        // (producto de sistema, nextval de factura, usuario o cliente). Un rechazo de perfil o
        // moneda no debe consumir un consecutivo ni dejar trabajo parcial.
        var monetaryProfile = await ResolveMonetaryProfileSnapshotAsync(cancellationToken);
        EnsureSupportedCheckoutMonetaryProfile(monetaryProfile, allowSingle: false);
        string localCurrencyCode = ResolveLocalCurrencyCode(monetaryProfile);

        var paymentMethod = await _context.PaymentMethods
            .AsNoTracking()
            .FirstOrDefaultAsync(pm => pm.Id == paymentMethodId, cancellationToken);
        if (paymentMethod is not null)
        {
            EnsurePaymentMethodCurrencyMatchesProfile(monetaryProfile, paymentMethod);
        }

        string? normalizedReference = PaymentValidationHelper.NormalizeAndValidateReference(paymentMethod, referenceNumber);

        // 1. Obtener o auto-garantizar el ID del producto especial IsCashAdvance
        int productId = 1;
        if (_inventoryService != null)
        {
            try
            {
                var p = await _inventoryService.GetCashAdvanceProductAsync(cancellationToken);

                if (p != null)
                {
                    productId = p.Id;
                }
                else
                {
                    productId = await _inventoryService.CreateSystemProductAsync(new CreateSystemProductRequest
                    {
                        Name = "Adelanto de Efectivo",
                        SKU = "ADV-001",
                        PriceRetailUSD = 0m,
                        StockQuantity = 999999,
                        IsCashAdvance = true,
                        IsActive = true
                    }, cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // DB or concurrency failure: propagate instead of silently imputting to product id=1.
                throw new InvalidOperationException($"No se pudo obtener el producto de adelanto de efectivo. Detalle: {ex.Message}", ex);
            }
        }

        // 2. Resolver usuario / cajero
        int? resolvedCashierId = cashierId;
        if (!resolvedCashierId.HasValue && !string.IsNullOrWhiteSpace(userName))
        {
            var matchedUser = await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Name == userName || u.FullName == userName || u.Cedula == userName, cancellationToken);
            resolvedCashierId = matchedUser?.Id;
        }

        if (!resolvedCashierId.HasValue)
        {
            var defaultUser = await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.IsActive, cancellationToken);
            resolvedCashierId = defaultUser?.Id;
        }

        // 3. Obtener cliente por defecto (cacheado; PERF-09)
        CustomerDto? defaultCustomer = null;
        try
        {
            defaultCustomer = await _customers.GetDefaultCustomerAsync(cancellationToken);
        }
        catch (KeyNotFoundException)
        {
            // Se conserva el fallback histórico para instalaciones sin cliente sembrado.
        }

        int customerId = defaultCustomer?.Id ?? 1;
        string customerName = defaultCustomer?.Name ?? "CLIENTE CONTADO";
        string customerCedula = defaultCustomer?.CedulaOrRif ?? "V-00000000";

        // 8.5-A5 (residual): el adelanto de efectivo ancla su tasa a la BCV del día con la misma
        // política que CompleteSale/HoldSale (desvío > tolerancia => ancla; >= ±100% => rechazo).
        decimal anchoredRate = await ResolveAnchoredRateAsync(exchangeRate, contextLabel: "CashAdvance", referenceId: paymentMethodId);

        // 8.211-T3c3d (S4/S5): the advance amounts use the anchored calculation rate (8dp for a
        // manual pair); AppliedRate freezes the schema snapshot (4dp manual / 2dp BCV).
        decimal snapshotRate = RoundSnapshotRate(anchoredRate, monetaryProfile);
        // Lote 14A (S6): when the amount is collected in USD, the Bs.S columns must store its
        // local equivalent at the applicable rate (e.g. $105 @ 40 => 4200, never 105). All values
        // persisted into decimal(18,2) columns are rounded 2dp AwayFromZero.
        bool receivedIsUsd = string.Equals(
            CurrencyCodeNormalizer.NormalizeToIso(receivedCurrencyCode),
            PaymentMethodCurrencyResolver.Usd,
            StringComparison.Ordinal);
        commissionAmountLocal = receivedIsUsd
            ? PricingCalculator.ToBsS(commissionAmountLocal, anchoredRate)
            : Math.Round(commissionAmountLocal, 2, MidpointRounding.AwayFromZero);
        decimal totalChargedLocal = receivedTotal.HasValue
            ? (receivedIsUsd
                ? PricingCalculator.ToBsS(receivedTotal.Value, anchoredRate)
                : Math.Round(receivedTotal.Value, 2, MidpointRounding.AwayFromZero))
            : Math.Round(requestedAmountLocal + commissionAmountLocal, 2, MidpointRounding.AwayFromZero);
        decimal totalChargedUSD = Math.Round(
            receivedTotalUsd
                ?? (anchoredRate > 0 ? Math.Round(totalChargedLocal / anchoredRate, 2, MidpointRounding.AwayFromZero) : 0m),
            2,
            MidpointRounding.AwayFromZero);

        // Consecutivo de Facturación atómico emitido justo antes de persistir venta/ítems/pagos.
        int nextInvoice = await InvoiceNumberGenerator.GenerateNextAsync(_context, cancellationToken);

        // 5. Crear Sale completado con el CashierId resuelto
        var sale = new Sale
        {
            Date = DateTime.UtcNow,
            Status = SaleStatus.Completed,
            DeliveryStatus = SaleDeliveryStatus.Delivered,
            InvoiceNumber = nextInvoice,
            // Paso 14 (S2): el capital del avance es movimiento de tesoreria, no venta de
            // mercancia. La comision de servicio se congela junto al discriminador para que el
            // Estado de Resultados la sume como ServiceCommissions sin reinterpretar montos.
            SaleType = SaleType.CashAdvance,
            CommissionAmountLocal = commissionAmountLocal,
            // Paso 14 (S2): en el camino method-aware la comision puede venir ya denominada en
            // USD (receptor USD); solo el fallback legacy convierte desde la moneda local.
            CommissionAmountUSD = receivedCommissionUsd ?? (anchoredRate > 0m
                ? Math.Round(commissionAmountLocal / anchoredRate, 4, MidpointRounding.AwayFromZero)
                : 0m),
            CashierId = resolvedCashierId,
            CustomerId = customerId,
            CustomerName = customerName,
            CustomerCedula = customerCedula,
            AppliedRate = snapshotRate,
            Subtotal = totalChargedUSD,
            TotalUSD = totalChargedUSD,
            SubtotalBsS = totalChargedLocal,
            TotalBsS = totalChargedLocal,
            FinalPaidAmountBsS = totalChargedLocal,
            // 8.211-T3c2 (S6): snapshots aditivos de importes del adelanto completado directo.
            // 8.211-T3c3c1 (S4): la fuente de tasa sigue el régimen (Bcv/Manual; Identity en Single).
            PrimaryAmount = totalChargedUSD,
            SecondaryAmount = totalChargedLocal,
            AppliedRateSource = ResolveAppliedRateSource(monetaryProfile),
            PrimaryCurrencyCode = monetaryProfile.PrimaryCurrencyCode,
            SecondaryCurrencyCode = monetaryProfile.SecondaryCurrencyCode,
            MonetaryMode = monetaryProfile.MonetaryMode
        };

        _context.Sales.Add(sale);
        await _context.SaveChangesAsync(cancellationToken);

        // 6. Crear SaleItem asignando explícitamente el precio unitario y subtotal (sobreescribiendo precio base 0)
        var saleItem = new SaleItem
        {
            SaleId = sale.Id,
            ProductId = productId,
            ProductName = $"Adelanto de Efectivo ({paymentMethodName})",
            Quantity = 1m,
            UnitCostUSD = 0m,
            // Paso 14 (S4): la linea sintetica no representa mercancia; su costo local es 0
            // explicito para que el CMV nunca lo interprete como costo desconocido.
            UnitCostLocal = 0m,
            UnitPrice = totalChargedUSD,
            Subtotal = totalChargedUSD,
            UnitPriceBsS = totalChargedLocal,
            SubtotalBsS = totalChargedLocal
        };

        _context.SaleItems.Add(saleItem);

        // 7. Crear SalePayment a nombre del método electrónico
        // 8.211-T3b1 (S6/S8): la moneda snapshot sale del método persistido; el nombre recibido
        // solo resuelve el fallback legacy cuando la fila no está disponible.
        string currencyCode = !string.IsNullOrWhiteSpace(receivedCurrencyCode)
            ? CurrencyCodeNormalizer.NormalizeToIso(receivedCurrencyCode) ?? receivedCurrencyCode
            : paymentMethod is null
                ? PaymentMethodCurrencyResolver.Resolve(paymentMethodName)
                : ResolvePaymentMethodCurrency(paymentMethod);

        var payment = new SalePayment
        {
            SaleId = sale.Id,
            PaymentMethodId = paymentMethodId,
            Amount = totalChargedUSD,
            AmountBsS = totalChargedLocal,
            ExchangeRate = anchoredRate,
            CreatedAt = DateTime.UtcNow,
            ReferenceNumber = normalizedReference,
            CurrencyCode = currencyCode,
            OriginalAmount = ResolveOriginalAmount(totalChargedUSD, totalChargedLocal, currencyCode)
        };

        // Paso 14 (S7): la comision del medio se calcula sobre el total cobrado (capital +
        // comision de servicio). El capital sigue siendo movimiento de tesoreria, no ingreso.
        var feeSnapshot = await ResolvePaymentMethodFeeAsync(
            paymentMethod,
            paymentMethodId,
            payment.CreatedAt,
            totalChargedUSD,
            totalChargedLocal,
            anchoredRate,
            localCurrencyCode,
            cancellationToken);
        payment.ApplyFeeSnapshot(feeSnapshot);

        _context.SalePayments.Add(payment);
        await _context.SaveChangesAsync(cancellationToken);

        return MapToDto(sale);
    }
}
