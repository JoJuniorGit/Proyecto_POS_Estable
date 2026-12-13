using Core.DTOs;
using Sales.Module.Entities;
using Sales.Module.DTOs;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Sales.Module.Interfaces;

public record PaymentInfo(int PaymentMethodId, decimal Amount, decimal AmountLocal, string? Reference)
{
    /// <summary>Fase 1 (Anticipos): bolsillo virtual (VES/Bs.S o USD) cuando PaymentMethodId es 0.</summary>
    public string? CustomerCreditCurrency { get; init; }
}

/// <summary>
/// Catalog snapshot of a payment method used to classify a tender (cash vs electronic) at
/// checkout preview. Loaded in a single query by <see cref="ISalesService.GetPaymentMethodTenderInfosAsync"/>.
/// </summary>
public sealed record PaymentMethodTenderInfo(int Id, bool IsCash, bool RequiresReference, string? Currency);

public interface ISalesService
{
    Task<SaleDto> StartSaleAsync(int? cashierId = null, System.Threading.CancellationToken cancellationToken = default);
    Task<SaleDto> GetSaleAsync(int saleId, System.Threading.CancellationToken cancellationToken = default);
    Task<(string Status, int? CashierId)?> GetSaleAuthMetadataAsync(int saleId, System.Threading.CancellationToken cancellationToken = default);
    Task<SaleDto> AddItemAsync(int saleId, int productId, decimal quantity, decimal exchangeRate, decimal? customUnitPriceUsd = null, decimal? customUnitPriceLocal = null, bool isPriceOverrideAuthorized = false, int? actingUserId = null, System.Threading.CancellationToken cancellationToken = default, string? idempotencyKey = null, byte[]? idempotencyPayloadHash = null, string? requestPath = null, System.Func<System.Threading.CancellationToken, System.Threading.Tasks.Task<ConsumeAuthorizationResult>>? consumeAuthorization = null, int? replaceSaleItemId = null);

    /// <summary>
    /// Lote 10 (S6): valida cantidad contra el producto antes de consumir un token de precio
    /// manual (la cantidad aprobada debe ser exactamente la cobrada).
    /// </summary>
    Task ValidateAddItemQuantityAsync(int productId, decimal quantity, System.Threading.CancellationToken cancellationToken = default);
    Task<SaleDto> RemoveItemAsync(int saleId, int itemId, decimal exchangeRate, int? actingUserId = null, System.Threading.CancellationToken cancellationToken = default);
    Task<SaleDto> UpdateItemQuantityAsync(int saleId, int itemId, decimal quantity, decimal exchangeRate, int? actingUserId = null, System.Threading.CancellationToken cancellationToken = default);
    Task<SaleDto> UpdateExchangeRateAsync(int saleId, decimal exchangeRate, int? actingUserId = null, System.Threading.CancellationToken cancellationToken = default);
    Task<SaleDto> UpdatePriceListAsync(int saleId, string priceListType, int? actingUserId = null, System.Threading.CancellationToken cancellationToken = default);
    Task CancelSaleAsync(int saleId, int? actingUserId = null, System.Threading.CancellationToken cancellationToken = default);
    Task<int> CompleteSaleAsync(int saleId, decimal exchangeRate, IEnumerable<PaymentInfo> payments, decimal roundingAdjustment = 0, int? cashierId = null, bool isPendingPickup = false, string? idempotencyKey = null, byte[]? idempotencyPayloadHash = null, System.Threading.CancellationToken cancellationToken = default, int? actingUserId = null);

    /// <summary>
    /// 8.187-T2 (F2a, S2/S6): cierra una venta a crédito (total o mixta con abono inicial). Lo
    /// cobrado ingresa a caja como un pago regular; el remanente efectivo en Bs.S por encima del
    /// polvo decimal se financia como Cuenta por Cobrar y no toca la gaveta. La factura se emite al
    /// completar, el stock se descuenta de inmediato y el reintento devuelve la misma factura.
    /// Devuelve el número de factura (mismo contrato del cierre regular).
    /// T3b1 (S4): cuando el ÚNICO bloqueo de solvencia es el sobregiro de cupo, el servicio lanza
    /// <see cref="Core.DTOs.CreditOverLimitRequiresAuthorizationException"/> con el contexto exacto
    /// (solo si <paramref name="creditOverLimitAuthorized"/> es false). Con el flag en true —ruta
    /// exclusiva del token ya consumido por el controlador— el sobregiro deja de bloquear, pero
    /// bloqueo manual, mora, línea deshabilitada, plazo inválido y cliente inexistente/inactivo
    /// jamas se omiten.
    /// </summary>
    Task<int> CompleteCreditSaleAsync(int saleId, CreditSaleRequest request, int? actingUserId = null, bool creditOverLimitAuthorized = false, System.Threading.CancellationToken cancellationToken = default, string? idempotencyKey = null, byte[]? idempotencyPayloadHash = null, string? idempotentRequestPath = null, System.Func<CreditOverLimitAuthorizationInput, System.Threading.CancellationToken, System.Threading.Tasks.Task<ConsumeAuthorizationResult>>? consumeCreditAuthorization = null);

    /// <summary>
    /// T3a (F2b, S3/S6): registra un abono CxC contra la cartera del cliente (FIFO por
    /// vencimiento/emisión/Id o factura explícita en el orden informado). La tasa es server-side
    /// (fuente BCV cacheada) y queda congelada en el abono; el FX se realiza por asignación con
    /// signo. Solo lo cobrado entra a caja (método efectivo) con origen CreditPayment. La clave
    /// de idempotencia replica el cobro existente sin nuevos movimientos.
    /// </summary>
    Task<CreditPaymentResultDto> RegisterCreditPaymentAsync(CreditPaymentRequest request, int? actingUserId = null, System.Threading.CancellationToken cancellationToken = default);
    Task<CreditPaymentResultDto> RegisterCreditPaymentAsync(CreditPaymentRequest request, int? actingUserId, ClaimExecutionContext? claimContext, System.Threading.CancellationToken cancellationToken = default)
        => RegisterCreditPaymentAsync(request, actingUserId, cancellationToken);

    Task<CreditPaymentResultDto> VoidCreditPaymentAsync(int paymentId, string reason, int? actingUserId = null, ClaimExecutionContext? claimContext = null, System.Threading.CancellationToken cancellationToken = default);

    /// <summary>
    /// T3b2 (F2b, S5/S7): anula una venta a crédito SIN abonos (saldo vigente igual al original,
    /// sin asignaciones de cobro). Restituye TODO el stock por el camino de inventario (motivo
    /// Return), marca la obligación Anulada con saldo 0 y la venta Cancelada; no genera
    /// movimientos de caja y el cupo del cliente se restituye implícitamente. Con abonos o
    /// devoluciones previas la anulación simple queda bloqueada.
    /// </summary>
    Task<CreditCancelResultDto> CancelCreditSaleAsync(int saleId, string? reason, int? actingUserId = null, System.Threading.CancellationToken cancellationToken = default);
    Task<CreditCancelResultDto> CancelCreditSaleAsync(int saleId, string? reason, int? actingUserId, ClaimExecutionContext? claimContext, System.Threading.CancellationToken cancellationToken = default)
        => CancelCreditSaleAsync(saleId, reason, actingUserId, cancellationToken);

    /// <summary>
    /// T3b2 (F2b, S5/S7): registra la devolución total o parcial de una venta a crédito. El valor
    /// por línea se calcula server-side sobre la base EFECTIVA (SubtotalBsS / tasa de emisión) y
    /// reduce primero el saldo; el excedente efectivamente pagado (overpago) se reembolsa por caja
    /// (Expense, origen CreditRefund) a la tasa congelada del último abono. La devolución acumulada
    /// por ítem nunca excede la cantidad vendida y la clave de idempotencia replica sin nuevos
    /// movimientos.
    /// </summary>
    Task<CreditReturnResultDto> RegisterCreditReturnAsync(int saleId, CreditReturnRequest request, int? actingUserId = null, System.Threading.CancellationToken cancellationToken = default);
    Task<CreditReturnResultDto> RegisterCreditReturnAsync(int saleId, CreditReturnRequest request, int? actingUserId, ClaimExecutionContext? claimContext, System.Threading.CancellationToken cancellationToken = default)
        => RegisterCreditReturnAsync(saleId, request, actingUserId, cancellationToken);

    /// <summary>
    /// 8.152 (SEC-08): resuelve la tasa efectiva del checkout-preview con el MISMO anclaje del
    /// completar venta: desvío ≤ tolerancia configurada (<c>RateDeviationTolerancePct</c>) → tasa
    /// cliente redondeada al techo; desvío mayor a la tolerancia → tasa BCV del día; desvío
    /// ≥ ±100% → ArgumentException de rechazo (el middleware global responde 400); sin BCV del
    /// día → fail-open con la tasa cliente. Delega en el resolver compartido sin duplicar reglas.
    /// </summary>
    Task<decimal> ResolveCheckoutRateAsync(int saleId, decimal clientRate, System.Threading.CancellationToken cancellationToken = default);

    /// <summary>
    /// Loads tender classification rows for the given payment methods in a single query.
    /// The default implementation returns no rows so legacy compositions without a payment
    /// catalog keep working; the real <c>SalesService</c> overrides it against the database.
    /// </summary>
    Task<IReadOnlyList<PaymentMethodTenderInfo>> GetPaymentMethodTenderInfosAsync(IReadOnlyCollection<int> paymentMethodIds, System.Threading.CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<PaymentMethodTenderInfo>>(new List<PaymentMethodTenderInfo>());

    Task<DeliveryReceiptDto> DeliverPartialAsync(
        int saleId,
        IReadOnlyList<(int SaleItemId, decimal Quantity)> items,
        string? notes,
        int? actingUserId = null,
        System.Threading.CancellationToken cancellationToken = default,
        string? idempotencyKey = null,
        byte[]? idempotencyPayloadHash = null,
        string? requestPath = null);
    Task<DeliveryReceiptDto> DeliverPartialAsync(
        int saleId,
        IReadOnlyList<(int SaleItemId, decimal Quantity)> items,
        string? notes,
        int? actingUserId,
        ClaimExecutionContext? claimContext,
        System.Threading.CancellationToken cancellationToken = default,
        string? idempotencyKey = null,
        byte[]? idempotencyPayloadHash = null,
        string? requestPath = null)
        => DeliverPartialAsync(saleId, items, notes, actingUserId, cancellationToken, idempotencyKey, idempotencyPayloadHash, requestPath);
    Task<byte[]> GetDeliveryNotePdfAsync(int saleId, int deliveryId, System.Threading.CancellationToken cancellationToken = default);
    Task<SaleHistoryDto> ConfirmPickupAsync(int saleId, int? actingUserId = null, System.Threading.CancellationToken cancellationToken = default);
    Task<SaleHistoryDto> ConfirmPickupAsync(int saleId, int? actingUserId, ClaimExecutionContext? claimContext, System.Threading.CancellationToken cancellationToken = default)
        => ConfirmPickupAsync(saleId, actingUserId, cancellationToken);
    Task<IEnumerable<PendingPickupDto>> GetPendingPickupsAsync(int? cashierId = null, int limit = 200, int offset = 0, string? search = null, string? status = null, string? sort = null, System.Threading.CancellationToken cancellationToken = default);
    Task<(IEnumerable<SaleHistoryDto> Items, int TotalCount)> GetSalesHistoryAsync(int page, int pageSize, System.DateTime? startDate, System.DateTime? endDate, string? search = null, string? saleCondition = null, int? cashierId = null, System.Threading.CancellationToken cancellationToken = default);
    Task<SaleHistoryDto> GetSaleHistoryDetailAsync(int saleId, System.Threading.CancellationToken cancellationToken = default);

    // OnHold / Customer Methods
    Task<SaleDto> HoldSaleAsync(int saleId, HoldSaleRequestDto request, string? idempotencyKey = null, byte[]? idempotencyPayloadHash = null, int? actingUserId = null, System.Threading.CancellationToken cancellationToken = default);
    Task<SaleDto> UpdateSaleItemsAsync(int saleId, UpdateSaleItemsRequestDto request, bool isPriceOverrideAuthorized = false, int? actingUserId = null, System.Threading.CancellationToken cancellationToken = default);
    Task<SaleDto> AddPaymentToHoldSaleAsync(int saleId, AddPaymentRequestDto request, string? idempotencyKey = null, byte[]? idempotencyPayloadHash = null, int? actingUserId = null, System.Threading.CancellationToken cancellationToken = default);

    /// <summary>8.29-A05: aplica varios abonos a una venta en espera en UNA sola transacción
    /// (todo o nada): si CUALQUIER abono del lote falla la validación, ninguno se persiste.</summary>
    Task<SaleDto> AddPaymentsBatchToHoldSaleAsync(int saleId, List<AddPaymentRequestDto> payments, string? idempotencyKey = null, byte[]? idempotencyPayloadHash = null, int? actingUserId = null, System.Threading.CancellationToken cancellationToken = default);
    Task<IEnumerable<SaleDto>> GetPendingSalesAsync(int? cashierId = null, int limit = 200, int offset = 0, string? search = null, System.Threading.CancellationToken cancellationToken = default);

    /// <summary>8.14-N1: total de ventas OnHold para paginación de UI. The count honors the same
    /// search filter as <see cref="GetPendingSalesAsync"/> (S1).</summary>
    Task<int> CountPendingSalesAsync(int? cashierId = null, string? search = null, System.Threading.CancellationToken cancellationToken = default);

    /// <summary>8.14-N1: total de retiros pendientes para paginación de UI. Honors search and
    /// status, exactly like the page query.</summary>
    Task<int> CountPendingPickupsAsync(int? cashierId = null, string? search = null, string? status = null, System.Threading.CancellationToken cancellationToken = default);

    /// <summary>S2: pickup chip counts over the dataset filtered by search ONLY (the status
    /// filter is ignored), split by DeliveryStatus.</summary>
    Task<(int Total, int NotPickedUp, int Partial)> GetPendingPickupStatusCountsAsync(int? cashierId = null, string? search = null, System.Threading.CancellationToken cancellationToken = default);
    Task<SaleDto> UpdateSaleCustomerAsync(int saleId, int customerId, int? actingUserId = null, System.Threading.CancellationToken cancellationToken = default);
    Task<(IEnumerable<CustomerDto> Items, int TotalCount)> GetCustomersAsync(string? query = null, int page = 1, int pageSize = 20, bool recentOnly = false, System.Threading.CancellationToken cancellationToken = default, bool? isActive = null);

    Task<CustomerDto> GetDefaultCustomerAsync(System.Threading.CancellationToken cancellationToken = default);
    Task<CustomerDto> CreateCustomerAsync(CreateCustomerDto request, System.Threading.CancellationToken cancellationToken = default);
    Task<CustomerDto> UpdateCustomerAsync(int id, UpdateCustomerDto request, System.Threading.CancellationToken cancellationToken = default);
    Task DeleteCustomerAsync(int id, System.Threading.CancellationToken cancellationToken = default);

    /// <summary>
    /// Recalculates prices and totals for all OnHold sales using the new exchange rate.
    /// Updates both USD prices from the catalog and BsS conversion.
    /// Existing payments (abonos) are NOT modified.
    /// </summary>
    Task<int> RecalculateOnHoldSalesAsync(decimal newExchangeRate, System.Threading.CancellationToken cancellationToken = default);

    Task<SaleDto> ClaimSaleAsync(int saleId, SaleClaimAction action, int? actingUserId, System.Threading.CancellationToken cancellationToken = default);
    Task<SaleDto> ReleaseSaleAsync(int saleId, int? actingUserId, bool force = false, System.Threading.CancellationToken cancellationToken = default);


    Task<SaleDto> CreateCashAdvanceSaleAsync(
        decimal requestedAmountLocal,
        decimal commissionAmountLocal,
        int paymentMethodId,
        string paymentMethodName,
        bool isTransfer,
        decimal exchangeRate,
        int? cashierId = null,
        string? userName = null,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? existingTransaction = null,
        System.Threading.CancellationToken cancellationToken = default,
        decimal? receivedPrincipal = null,
        decimal? receivedCommission = null,
        decimal? receivedTotal = null,
        decimal? receivedTotalUsd = null,
        string? receivedCurrencyCode = null,
        decimal? receivedCommissionUsd = null);
}
