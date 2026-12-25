using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Sales.Module.Entities;

namespace Sales.Module.Services;

/// <summary>
/// 8.254: deudas de credito creadas desde Cuentas por Cobrar y linea cobrable de deuda en el
/// carrito. La deuda vive en un documento de venta oculto (<see cref="SaleStatus.CreditDebt"/>)
/// sin factura ni historial; los cobros con linea de carrito se imputan como ReceivablePayment
/// con <see cref="ReceivablePayment.SaleId"/> (sin caja extra) al completar la venta cobradora.
/// </summary>
public partial class SalesService
{
    private static readonly ReceivableStatus[] OpenDebtStatuses =
    {
        ReceivableStatus.Vigente,
        ReceivableStatus.Parcial,
        ReceivableStatus.Vencida
    };

    private const decimal DebtBalanceToleranceUsd = 0.005m;

    /// <inheritdoc />
    public async Task<CreateCreditDebtResultDto> CreateCreditDebtAsync(
        CreateCreditDebtRequest request,
        int? actingUserId = null,
        CancellationToken cancellationToken = default,
        string? idempotencyKey = null,
        byte[]? idempotencyPayloadHash = null,
        string? requestPath = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        string? newCustomerName = string.IsNullOrWhiteSpace(request.NewCustomerName)
            ? null
            : request.NewCustomerName.Trim();
        if (request.CustomerId > 0)
        {
            newCustomerName = null;
        }

        if (newCustomerName is { Length: > 100 })
        {
            throw new ArgumentException("El nombre del deudor no puede exceder 100 caracteres.");
        }

        if (newCustomerName is { Length: < 2 })
        {
            throw new ArgumentException("El nombre del deudor debe tener al menos 2 caracteres.");
        }

        if (request.CustomerId <= 0 && newCustomerName == null)
        {
            throw new ArgumentException("Debe seleccionar un deudor existente o escribir el nombre de uno nuevo.");
        }

        if (request.ExchangeRate <= 0m)
        {
            throw new ArgumentException("La tasa de cambio debe ser mayor a cero.");
        }

        if (_inventoryService == null)
        {
            throw new InvalidOperationException("El servicio de inventario no está configurado; no es posible registrar la deuda.");
        }

        string? concept = string.IsNullOrWhiteSpace(request.Concept) ? null : request.Concept.Trim();
        if (concept is { Length: > 200 })
        {
            throw new ArgumentException("El concepto de la deuda no puede exceder 200 caracteres.");
        }

        var itemRequests = (request.Items ?? new List<CreditDebtItemRequestDto>())
            .Where(item => item != null)
            .ToList();
        bool hasItems = itemRequests.Count > 0;
        bool hasManualUsd = request.AmountUSD.HasValue;
        bool hasManualBsS = request.AmountBsS.HasValue;

        if (hasItems && (hasManualUsd || hasManualBsS))
        {
            throw new ArgumentException("Una deuda se registra con productos del inventario o con un monto manual, no ambos.");
        }

        if (!hasItems && !hasManualUsd && !hasManualBsS)
        {
            throw new ArgumentException("Debe indicar los productos de la deuda o un monto manual.");
        }

        if (!hasItems)
        {
            if (string.IsNullOrWhiteSpace(concept))
            {
                throw new ArgumentException("El concepto es obligatorio para una deuda de monto manual.");
            }

            if (hasManualUsd && hasManualBsS)
            {
                throw new ArgumentException("Indique el monto manual en una sola moneda.");
            }

            decimal manualAmount = hasManualUsd ? request.AmountUSD!.Value : request.AmountBsS!.Value;
            if (manualAmount <= 0m)
            {
                throw new ArgumentException("El monto de la deuda debe ser mayor a cero.");
            }
        }
        else
        {
            foreach (var item in itemRequests)
            {
                if (item.ProductId <= 0)
                {
                    throw new ArgumentException("La deuda contiene un producto inválido.");
                }

                if (item.Quantity <= 0m)
                {
                    throw new ArgumentException("La cantidad de cada producto de la deuda debe ser mayor a cero.");
                }
            }
        }

        // Mismo anclaje de tasa que el checkout: el desvio >100% se rechaza antes de tocar datos.
        decimal exchangeRate = await ResolveAnchoredRateAsync(request.ExchangeRate, "CreateCreditDebt", 0);
        var monetaryProfile = await ResolveMonetaryProfileSnapshotAsync(cancellationToken);
        EnsureSupportedCheckoutMonetaryProfile(monetaryProfile, allowSingle: true);
        decimal roundedAppliedRate = RoundSnapshotRate(exchangeRate, monetaryProfile);

        int retryAttempt = 0;
        var strategy = _context.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (retryAttempt++ > 0 || _context.Database.IsRelational())
            {
                _context.ChangeTracker.Clear();
            }

            await using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
                : null;

            try
            {
                // Seccion critica por cliente (clase 3 = cartera CxC): serializa altas con
                // abonos/anulaciones concurrentes del mismo cliente. Para deudor nuevo por nombre
                // se usa la clave global 0 (resuelve/crea bajo lock antes de tocar cartera).
                if (_context.Database.IsNpgsql())
                {
                    int lockKey = request.CustomerId > 0 ? request.CustomerId : 0;
                    await _context.Database.ExecuteSqlRawAsync(
                        "SELECT pg_advisory_xact_lock({0}, {1})",
                        new object[] { 3, lockKey },
                        cancellationToken);
                }

                // Replay idempotente dentro de la misma transaccion (reintento tras timeout o
                // solicitud concurrente con la misma clave) antes de tocar stock/cartera.
                var replay = await TryReplayIdempotentAsync<CreateCreditDebtResultDto>(
                    idempotencyKey,
                    idempotencyPayloadHash,
                    requestPath ?? "/api/sales/credit-debts",
                    cancellationToken);
                if (replay != null)
                {
                    return replay;
                }

                var customer = await ResolveDebtorForCreditDebtAsync(
                    request.CustomerId,
                    newCustomerName,
                    cancellationToken);
                if (!customer.IsActive)
                {
                    throw new InvalidOperationException("El cliente está inactivo y no puede recibir deudas.");
                }

                var issuedAtUtc = DateTime.UtcNow;
                var sale = new Sale
                {
                    CustomerId = customer.Id,
                    CustomerName = customer.Name,
                    CustomerCedula = customer.CedulaOrRif,
                    Status = SaleStatus.CreditDebt,
                    SaleType = hasItems ? SaleType.Merchandise : SaleType.Service,
                    Date = issuedAtUtc,
                    BusinessDay = TimeZoneHelper.GetVenezuelaDate(),
                    CashierId = actingUserId,
                    DeliveryStatus = SaleDeliveryStatus.Delivered,
                    PriceListType = "Retail",
                    AppliedRate = roundedAppliedRate,
                    PrimaryCurrencyCode = monetaryProfile.PrimaryCurrencyCode,
                    SecondaryCurrencyCode = monetaryProfile.SecondaryCurrencyCode,
                    MonetaryMode = monetaryProfile.MonetaryMode,
                    AppliedRateSource = ResolveAppliedRateSource(monetaryProfile)
                };

                decimal originalUsd;
                decimal originalBsS;

                if (hasItems)
                {
                    var groupedItems = itemRequests
                        .GroupBy(item => item.ProductId)
                        .Select(group => new { ProductId = group.Key, Quantity = group.Sum(item => item.Quantity) })
                        .ToList();
                    var productIds = groupedItems.Select(item => item.ProductId).ToList();
                    var fetched = await _inventoryService!.GetSaleProductsByIdsAsync(productIds, cancellationToken)
                        ?? Array.Empty<SaleProductInfoDto>();
                    var productsDict = fetched.ToDictionary(product => product.Id);

                    foreach (var grouped in groupedItems)
                    {
                        productsDict.TryGetValue(grouped.ProductId, out var product);
                        if (product == null)
                        {
                            throw new KeyNotFoundException($"Producto {grouped.ProductId} no encontrado.");
                        }

                        EnsureProductAvailableForSale(product);
                        if (product.IsCashAdvance)
                        {
                            throw new InvalidOperationException(CashAdvanceSaleItemRejectionMessage);
                        }

                        if (product.IsGroupHeader)
                        {
                            throw new ArgumentException($"El producto '{product.Name}' es un grupo de variantes. Debe seleccionar una variante específica para la deuda.");
                        }

                        decimal quantity = ValidateAndAdjustQuantity(product, grouped.Quantity);
                        var effectiveCashRule = await ResolveEffectiveCashRuleAsync(product);

                        sale.Items.Add(new SaleItem
                        {
                            Kind = SaleItemKind.Product,
                            ProductId = product.Id,
                            ProductName = product.Name,
                            Quantity = quantity,
                            UnitPrice = Math.Round(product.PriceUSD, 4, MidpointRounding.AwayFromZero),
                            UnitPriceBsS = Math.Round(product.PriceBsS, 4, MidpointRounding.AwayFromZero),
                            UnitCostUSD = product.CostPriceUSD,
                            IsCustomPrice = false,
                            RoundingRuleCashBs = effectiveCashRule
                        });
                    }

                    await RecalculateTotalAsync(sale, preloadedProducts: productsDict, cancellationToken: cancellationToken, calculationRate: exchangeRate);

                    // La deuda se denomina en USD 4dp derivada del Bs.S efectivo a la tasa anclada
                    // (mismo contrato del credito bimonetario); el principal no se revalua despues.
                    originalBsS = PricingCalculator.RoundToDigital(sale.TotalBsS);
                    originalUsd = Math.Round(originalBsS / exchangeRate, 4, MidpointRounding.AwayFromZero);
                    if (originalUsd <= 0m || originalBsS <= 0m)
                    {
                        throw new ArgumentException("El monto de la deuda debe ser mayor a cero.");
                    }

                    concept ??= BuildProductDebtConcept(sale.Items);
                }
                else
                {
                    if (hasManualUsd)
                    {
                        originalUsd = Math.Round(request.AmountUSD!.Value, 4, MidpointRounding.AwayFromZero);
                        originalBsS = PricingCalculator.ToBsS(originalUsd, exchangeRate);
                    }
                    else
                    {
                        originalBsS = PricingCalculator.RoundToDigital(request.AmountBsS!.Value);
                        originalUsd = Math.Round(originalBsS / exchangeRate, 4, MidpointRounding.AwayFromZero);
                    }

                    if (originalUsd <= 0m || originalBsS <= 0m)
                    {
                        throw new ArgumentException("El monto de la deuda debe ser mayor a cero.");
                    }

                    sale.Items.Add(new SaleItem
                    {
                        Kind = SaleItemKind.Concept,
                        ProductId = 0,
                        ProductName = concept!,
                        Quantity = 1m,
                        UnitPrice = originalUsd,
                        UnitPriceBsS = originalBsS,
                        IsCustomPrice = true,
                        RoundingRuleCashBs = null
                    });

                    await RecalculateTotalAsync(sale, cancellationToken: cancellationToken, calculationRate: exchangeRate);
                }

                if (originalUsd <= 0m || originalBsS <= 0m)
                {
                    throw new ArgumentException("El monto de la deuda debe ser mayor a cero.");
                }

                if (originalUsd > 999_999_999_999m)
                {
                    throw new ArgumentException("El monto de la deuda excede el límite permitido.");
                }

                sale.PrimaryAmount = sale.TotalUSD;
                sale.SecondaryAmount = string.Equals(monetaryProfile.MonetaryMode, "Dual", StringComparison.Ordinal)
                    ? sale.TotalBsS
                    : null;

                _context.Sales.Add(sale);
                await _context.SaveChangesAsync(cancellationToken);

                var receivable = new Receivable
                {
                    SaleId = sale.Id,
                    CustomerId = customer.Id,
                    OriginalUSD = originalUsd,
                    BalanceUSD = originalUsd,
                    OriginalBsS = originalBsS,
                    HistoricalRate = roundedAppliedRate,
                    IssuedAtUtc = issuedAtUtc,
                    DueDateUtc = issuedAtUtc.AddDays(Math.Max(1, customer.PaymentTermDays)),
                    Status = ReceivableStatus.Vigente,
                    Origin = hasItems ? ReceivableOrigin.ProductDebt : ReceivableOrigin.ManualDebt,
                    Concept = concept
                };
                _context.Receivables.Add(receivable);
                await _context.SaveChangesAsync(cancellationToken);

                if (hasItems)
                {
                    var allowNegativeStock = await IsAllowNegativeStockEnabledAsync();
                    var stockRequests = sale.Items
                        .Where(item => item.Kind == SaleItemKind.Product)
                        .Select(item => new StockDeductionRequest(
                            item.ProductId,
                            -item.Quantity,
                            $"Deuda CxC #{receivable.Id}",
                            sale.Id,
                            StockMovementOriginType.System,
                            StockMovementReason.CreditDebt))
                        .ToList();

                    if (stockRequests.Count > 0)
                    {
                        if (transaction != null)
                        {
                            await _inventoryService!.EnrollInTransactionAsync(
                                transaction.GetDbTransaction(), cancellationToken);
                        }

                        await _inventoryService!.UpdateStockBatchAsync(
                            stockRequests,
                            userId: actingUserId?.ToString(CultureInfo.InvariantCulture),
                            allowNegativeStock: allowNegativeStock,
                            cancellationToken: cancellationToken);
                    }
                }

                // Saldo abierto total acumulado del deudor tras registrar la nueva obligacion:
                // varias deudas del mismo cliente se suman en cartera/perfil/frecuentes.
                decimal totalOpenDebtUsd = await _context.Receivables
                    .AsNoTracking()
                    .Where(receivable => receivable.CustomerId == customer.Id
                        && OpenDebtStatuses.Contains(receivable.Status)
                        && receivable.BalanceUSD > DebtBalanceToleranceUsd)
                    .SumAsync(receivable => (decimal?)receivable.BalanceUSD, cancellationToken) ?? 0m;
                totalOpenDebtUsd = Math.Round(totalOpenDebtUsd, 4, MidpointRounding.AwayFromZero);

                var result = new CreateCreditDebtResultDto
                {
                    ReceivableId = receivable.Id,
                    SaleId = sale.Id,
                    CustomerId = customer.Id,
                    CustomerName = customer.Name,
                    Concept = receivable.Concept,
                    Origin = receivable.Origin.ToString(),
                    OriginalUSD = receivable.OriginalUSD,
                    BalanceUSD = receivable.BalanceUSD,
                    OriginalBsS = receivable.OriginalBsS,
                    HistoricalRate = receivable.HistoricalRate,
                    IssuedAtUtc = receivable.IssuedAtUtc,
                    DueDateUtc = receivable.DueDateUtc,
                    Status = receivable.Status.ToString(),
                    TotalOpenDebtUSD = totalOpenDebtUsd
                };

                if (!string.IsNullOrWhiteSpace(idempotencyKey) && idempotencyPayloadHash != null)
                {
                    _context.IdempotentRequests.Add(new IdempotentRequest
                    {
                        Key = idempotencyKey!,
                        RequestPath = requestPath ?? "/api/sales/credit-debts",
                        PayloadHash = idempotencyPayloadHash,
                        StatusCode = 200,
                        ResponseBody = JsonSerializer.Serialize(result, IdempotencyJsonOptions),
                        UserId = actingUserId,
                        CreatedAtUtc = DateTime.UtcNow,
                        ExpiresAtUtc = DateTime.UtcNow.AddHours(24)
                    });
                    await _context.SaveChangesAsync(cancellationToken);
                }

                if (transaction != null)
                {
                    await transaction.CommitAsync(cancellationToken);
                    if (_inventoryService != null)
                    {
                        await _inventoryService.DetachFromTransactionAsync(cancellationToken);
                    }
                }

                _logger?.LogInformation(
                    "[SalesService] Deuda CxC #{ReceivableId} registrada para cliente #{CustomerId}: ${OriginalUsd} (Bs.S {OriginalBsS}) origen {Origin} a {TermDays} dias.",
                    receivable.Id, customer.Id, originalUsd, originalBsS, receivable.Origin, customer.PaymentTermDays);

                return result;
            }
            catch
            {
                if (transaction != null)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    if (_inventoryService != null)
                    {
                        await _inventoryService.DetachFromTransactionAsync(CancellationToken.None);
                    }
                }

                throw;
            }
        });
    }

    /// <inheritdoc />
    public async Task<SaleDto> AddReceivableCollectionItemAsync(
        int saleId,
        int receivableId,
        decimal amountUSD,
        decimal exchangeRate,
        int? actingUserId = null,
        CancellationToken cancellationToken = default,
        string? idempotencyKey = null,
        byte[]? idempotencyPayloadHash = null,
        string? requestPath = null)
    {
        if (receivableId <= 0)
        {
            throw new ArgumentException("Debe seleccionar una deuda del cliente para agregar al carrito.");
        }

        if (amountUSD <= 0m)
        {
            throw new ArgumentException("El monto a cobrar de la deuda debe ser mayor a cero.");
        }

        if (exchangeRate <= 0m)
        {
            throw new ArgumentException("La tasa de cambio debe ser mayor a cero.");
        }

        int retryAttempt = 0;
        var strategy = _context.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (retryAttempt++ > 0 || _context.Database.IsRelational())
            {
                _context.ChangeTracker.Clear();
            }

            await using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
                : null;

            try
            {
                // Orden canonico de locks: venta (clase 2) antes de cualquier lectura de cartera.
                if (_context.Database.IsNpgsql())
                {
                    await _context.Database.ExecuteSqlRawAsync(
                        "SELECT pg_advisory_xact_lock({0}, {1})",
                        new object[] { 2, saleId },
                        cancellationToken);
                }

                var replay = await TryReplayIdempotentAsync<SaleDto>(
                    idempotencyKey,
                    idempotencyPayloadHash,
                    requestPath ?? $"/api/sales/{saleId}/receivable-lines",
                    cancellationToken);
                if (replay != null)
                {
                    return replay;
                }

                var sale = await GetSaleEntityAsync(saleId);
                EnsureHoldClaimAccess(sale, actingUserId);
                if (sale.Status != SaleStatus.Pending && sale.Status != SaleStatus.OnHold)
                {
                    throw new InvalidOperationException("No se puede modificar una venta ya finalizada.");
                }

                if (!sale.CustomerId.HasValue)
                {
                    throw new InvalidOperationException("Seleccione un cliente registrado en la venta para agregar una deuda.");
                }

                var receivable = await _context.Receivables
                    .AsNoTracking()
                    .FirstOrDefaultAsync(candidate => candidate.Id == receivableId, cancellationToken)
                    ?? throw new KeyNotFoundException($"Deuda CxC {receivableId} no encontrada.");

                if (receivable.CustomerId != sale.CustomerId.Value)
                {
                    throw new InvalidOperationException("La deuda seleccionada no pertenece al cliente de la venta.");
                }

                bool isOpen = OpenDebtStatuses.Contains(receivable.Status)
                    && receivable.BalanceUSD > DebtBalanceToleranceUsd;
                if (!isOpen)
                {
                    throw new InvalidOperationException("La deuda seleccionada no está abierta o ya no posee saldo pendiente.");
                }

                decimal roundedAmount = Math.Round(amountUSD, 4, MidpointRounding.AwayFromZero);
                if (roundedAmount > receivable.BalanceUSD + DebtBalanceToleranceUsd)
                {
                    throw new ArgumentException(
                        $"El monto a cobrar (${roundedAmount:F2}) excede el saldo pendiente de la deuda (${receivable.BalanceUSD:F2}).");
                }

                bool alreadyAdded = sale.Items.Any(item =>
                    item.Kind == SaleItemKind.ReceivableCollection
                    && item.ReceivableId == receivableId);
                if (alreadyAdded)
                {
                    throw new InvalidOperationException("La deuda ya está agregada al carrito; quite la línea o modifique el monto antes de volver a agregarla.");
                }

                sale.AppliedRate = await ResolveAnchoredRateAsync(exchangeRate, "AddReceivableCollection", sale.Id);

                sale.Items.Add(new SaleItem
                {
                    SaleId = sale.Id,
                    Kind = SaleItemKind.ReceivableCollection,
                    ReceivableId = receivable.Id,
                    ProductId = 0,
                    ProductName = BuildReceivableCollectionLineName(receivable),
                    Quantity = 1m,
                    UnitPrice = roundedAmount,
                    UnitPriceBsS = 0m,
                    IsCustomPrice = true,
                    RoundingRuleCashBs = null
                });

                await RecalculateTotalAsync(sale, cancellationToken: cancellationToken);
                ValidateHoldSaleTotal(sale);
                await _context.SaveChangesAsync(cancellationToken);

                var result = MapToDto(sale);
                if (!string.IsNullOrWhiteSpace(idempotencyKey) && idempotencyPayloadHash != null)
                {
                    _context.IdempotentRequests.Add(new IdempotentRequest
                    {
                        Key = idempotencyKey!,
                        RequestPath = requestPath ?? $"/api/sales/{saleId}/receivable-lines",
                        PayloadHash = idempotencyPayloadHash,
                        StatusCode = 200,
                        ResponseBody = JsonSerializer.Serialize(result, IdempotencyJsonOptions),
                        UserId = actingUserId,
                        CreatedAtUtc = DateTime.UtcNow,
                        ExpiresAtUtc = DateTime.UtcNow.AddHours(24)
                    });
                    await _context.SaveChangesAsync(cancellationToken);
                }

                if (transaction != null)
                {
                    await transaction.CommitAsync(cancellationToken);
                }

                return result;
            }
            catch
            {
                if (transaction != null)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }

                throw;
            }
        });
    }

    /// <summary>
    /// Resuelve el deudor de una deuda CxC: cliente existente por id, o por nombre (si ya existe
    /// un cliente activo con ese nombre se reutiliza para acumular; si no, se crea un deudor
    /// nuevo con cedula interna unica valida).
    /// </summary>
    private async Task<Customer> ResolveDebtorForCreditDebtAsync(
        int customerId,
        string? newCustomerName,
        CancellationToken cancellationToken)
    {
        if (customerId > 0)
        {
            return await _context.Customers
                .AsNoTracking()
                .FirstOrDefaultAsync(candidate => candidate.Id == customerId, cancellationToken)
                ?? throw new KeyNotFoundException($"Cliente {customerId} no encontrado.");
        }

        string normalizedName = (newCustomerName ?? string.Empty).Trim();
        string lowerName = normalizedName.ToLowerInvariant();
        var existing = await _context.Customers
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.IsActive
                && candidate.Name != null
                && candidate.Name.ToLower() == lowerName, cancellationToken);
        if (existing != null)
        {
            return existing;
        }

        string placeholderCedula;
        do
        {
            placeholderCedula = $"V-{Random.Shared.Next(10_000_000, 100_000_000)}";
        }
        while (await _context.Customers.AnyAsync(candidate => candidate.CedulaOrRif == placeholderCedula, cancellationToken));

        var created = new Customer
        {
            CedulaOrRif = placeholderCedula,
            Name = normalizedName,
            Phone = string.Empty,
            CreditLimitUSD = 0m,
            IsActive = true
        };
        _context.Customers.Add(created);
        await _context.SaveChangesAsync(cancellationToken);
        return created;
    }

    private static readonly JsonSerializerOptions IdempotencyJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Replay idempotente transaccional: devuelve la respuesta persistida para la misma clave y
    /// payload, o null cuando la clave es nueva. Un payload distinto con la misma clave se rechaza.
    /// </summary>
    private async Task<T?> TryReplayIdempotentAsync<T>(
        string? idempotencyKey,
        byte[]? idempotencyPayloadHash,
        string requestPath,
        CancellationToken cancellationToken) where T : class
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyPayloadHash == null)
        {
            return null;
        }

        string key = idempotencyKey.Trim();
        var existing = await _context.IdempotentRequests
            .AsNoTracking()
            .FirstOrDefaultAsync(record => record.Key == key && record.RequestPath == requestPath, cancellationToken);
        if (existing == null || existing.ExpiresAtUtc <= DateTime.UtcNow)
        {
            return null;
        }

        if (!existing.PayloadHash.SequenceEqual(idempotencyPayloadHash))
        {
            throw new InvalidOperationException("La clave de idempotencia ya fue utilizada para una transacción diferente con otro contenido.");
        }

        return string.IsNullOrWhiteSpace(existing.ResponseBody)
            ? null
            : JsonSerializer.Deserialize<T>(existing.ResponseBody, IdempotencyJsonOptions);
    }

    /// <summary>
    /// Imputa las lineas cobrables de deuda al completar una venta: descuenta el saldo de cada
    /// obligacion, actualiza estado y crea ReceivablePayment con SaleId (sin CashTransaction,
    /// porque el cobro ya esta en los SalePayments de la venta). Corre en la misma transaccion.
    /// </summary>
    private async Task ApplyReceivableCollectionLinesAsync(
        Sale sale,
        decimal exchangeRate,
        int? actingUserId,
        CancellationToken cancellationToken)
    {
        var lines = sale.Items
            .Where(item => item.Kind == SaleItemKind.ReceivableCollection)
            .ToList();
        if (lines.Count == 0)
        {
            return;
        }

        if (!sale.CustomerId.HasValue)
        {
            throw new InvalidOperationException("La venta con cobro de deuda requiere un cliente registrado.");
        }

        if (lines.Any(line => !line.ReceivableId.HasValue || line.ReceivableId.Value <= 0))
        {
            throw new InvalidOperationException("La venta contiene líneas de cobro de deuda inválidas.");
        }

        var receivableIds = lines.Select(line => line.ReceivableId!.Value).ToList();
        if (receivableIds.Distinct().Count() != receivableIds.Count)
        {
            throw new InvalidOperationException("La venta contiene más de una línea para la misma deuda.");
        }

        var receivables = await _context.Receivables
            .Where(receivable => receivableIds.Contains(receivable.Id))
            .ToListAsync(cancellationToken);
        if (receivables.Count != receivableIds.Count)
        {
            throw new KeyNotFoundException("Una de las deudas del carrito ya no existe.");
        }

        int graceDays = sale.Customer?.CreditGraceDays
            ?? await _context.Customers.AsNoTracking()
                .Where(customer => customer.Id == sale.CustomerId.Value)
                .Select(customer => customer.CreditGraceDays)
                .FirstAsync(cancellationToken);
        var venezuelaToday = TimeZoneHelper.GetVenezuelaDate();
        decimal calculationRate = exchangeRate;
        decimal snapshotPaymentRate = PricingCalculator.RoundExchangeRate(exchangeRate, PricingCalculator.RateSnapshotDecimals);
        int? singlePaymentMethodId = sale.Payments
            .Select(payment => payment.PaymentMethodId)
            .Distinct()
            .Count() == 1
            ? sale.Payments.First().PaymentMethodId
            : null;
        var nowUtc = DateTime.UtcNow;
        string? reference = sale.InvoiceNumber.HasValue ? $"Factura N° {sale.InvoiceNumber.Value}" : null;

        foreach (var line in lines)
        {
            var receivable = receivables.Single(candidate => candidate.Id == line.ReceivableId!.Value);
            if (receivable.CustomerId != sale.CustomerId.Value)
            {
                throw new InvalidOperationException("La deuda seleccionada no pertenece al cliente de la venta.");
            }

            bool isOpen = OpenDebtStatuses.Contains(receivable.Status)
                && receivable.BalanceUSD > DebtBalanceToleranceUsd;
            if (!isOpen)
            {
                throw new InvalidOperationException("La deuda seleccionada ya no está abierta o no posee saldo pendiente.");
            }

            decimal requestedUsd = Math.Round(line.UnitPrice * line.Quantity, 4, MidpointRounding.AwayFromZero);
            if (requestedUsd <= 0m)
            {
                throw new InvalidOperationException("La línea de cobro de deuda tiene un monto inválido.");
            }

            if (requestedUsd > receivable.BalanceUSD + DebtBalanceToleranceUsd)
            {
                throw new InvalidOperationException(
                    $"El saldo de la deuda #{receivable.Id} cambió y ya no cubre el monto de la línea (${requestedUsd:F2}). Quite la línea o actualícela.");
            }

            decimal appliedUsd = Math.Round(Math.Min(requestedUsd, receivable.BalanceUSD), 4, MidpointRounding.AwayFromZero);
            decimal amountBsS = Math.Round(appliedUsd * calculationRate, 2, MidpointRounding.AwayFromZero);
            decimal historicalBsS = Math.Round(appliedUsd * receivable.HistoricalRate, 2, MidpointRounding.AwayFromZero);
            decimal fxDifferenceBsS = amountBsS - historicalBsS;

            decimal newBalanceUsd = Math.Round(receivable.BalanceUSD - appliedUsd, 4, MidpointRounding.AwayFromZero);
            if (newBalanceUsd <= DebtBalanceToleranceUsd)
            {
                newBalanceUsd = 0m;
            }

            receivable.BalanceUSD = newBalanceUsd;
            receivable.Status = newBalanceUsd == 0m
                ? ReceivableStatus.Pagada
                : (CreditService.IsOverdueBeyondGrace(receivable.DueDateUtc, graceDays, venezuelaToday)
                    ? ReceivableStatus.Vencida
                    : ReceivableStatus.Parcial);

            var payment = new ReceivablePayment
            {
                CustomerId = receivable.CustomerId,
                SaleId = sale.Id,
                AmountUSD = appliedUsd,
                AmountBsS = amountBsS,
                PaymentRate = snapshotPaymentRate,
                FxDifferenceBsS = fxDifferenceBsS,
                PaymentMethodId = singlePaymentMethodId,
                ReferenceNumber = reference,
                ReceivedAtUtc = nowUtc,
                IdempotencyKey = $"sale:{sale.Id}:debt:{receivable.Id}",
                ReceivedByUserId = actingUserId,
                CashTransactionId = null
            };
            payment.Allocations.Add(new CreditPaymentAllocation
            {
                ReceivableId = receivable.Id,
                Receivable = receivable,
                AmountUSD = appliedUsd,
                AmountBsS = amountBsS,
                FxDifferenceBsS = fxDifferenceBsS
            });
            _context.ReceivablePayments.Add(payment);
        }
    }

    private static string BuildReceivableCollectionLineName(Receivable receivable)
    {
        string label = $"Abono Deuda #{receivable.Id}";
        if (!string.IsNullOrWhiteSpace(receivable.Concept))
        {
            string concept = receivable.Concept.Trim();
            int maxConcept = Math.Max(0, 150 - label.Length - 3);
            if (maxConcept > 0 && concept.Length > maxConcept)
            {
                concept = concept[..maxConcept] + "...";
            }

            if (maxConcept > 0)
            {
                label += $" · {concept}";
            }
        }

        return label;
    }

    private static string BuildProductDebtConcept(IEnumerable<SaleItem> items)
    {
        var parts = items
            .Where(item => item.Kind == SaleItemKind.Product)
            .Select(item => $"{item.Quantity:0.###}× {item.ProductName}")
            .ToList();
        string summary = string.Join(", ", parts);
        return summary.Length <= 200 ? summary : summary[..197] + "...";
    }
}
