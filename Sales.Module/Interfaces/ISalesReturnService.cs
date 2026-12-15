using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Sales.Module.DTOs;

namespace Sales.Module.Interfaces;

/// <summary>
/// Fase 2 (Devoluciones): contrato para consultar elegibilidad, previsualizar valoración histórica,
/// ejecutar devoluciones/cambios/notas de crédito en transacción atómica, emitir comprobantes DEV-XXXXX
/// y configurar el plazo máximo de devolución.
/// </summary>
public interface ISalesReturnService
{
    Task<ReturnableSaleDto> GetReturnableSaleAsync(
        int saleId,
        CancellationToken cancellationToken = default);

    Task<SalesReturnPreviewDto> PreviewReturnAsync(
        int saleId,
        PreviewSalesReturnRequest request,
        CancellationToken cancellationToken = default);

    Task<SalesReturnResultDto> ExecuteReturnAsync(
        int saleId,
        CreateSalesReturnRequest request,
        int actorUserId,
        int? authorizedByUserId = null,
        ClaimExecutionContext? claimContext = null,
        bool isPriceOverrideAuthorized = false,
        CancellationToken cancellationToken = default,
        int? effectiveResolution = null,
        byte[]? idempotencyPayloadHash = null,
        string? requestPath = null,
        Func<CancellationToken, Task<ConsumeAuthorizationResult>>? consumeAuthorization = null);

    Task<IReadOnlyList<SalesReturnSummaryDto>> GetReturnsForSaleAsync(
        int saleId,
        CancellationToken cancellationToken = default);

    Task<SalesReturnResultDto?> GetReturnByIdAsync(
        int returnId,
        CancellationToken cancellationToken = default);

    Task<SalesReturnTicketDto?> GetReturnTicketDataAsync(
        int returnId,
        CancellationToken cancellationToken = default);

    Task<(bool Exists, int? CashierId)> GetSaleOwnershipAsync(
        int saleId,
        CancellationToken cancellationToken = default)
        => Task.FromResult<(bool Exists, int? CashierId)>((false, null));

    Task<(int? CreatedByUserId, int? OriginalSaleCashierId)?> GetReturnOwnershipAsync(
        int returnId,
        CancellationToken cancellationToken = default)
        => Task.FromResult<(int? CreatedByUserId, int? OriginalSaleCashierId)?>(null);

    Task<int> GetReturnWindowDaysAsync(CancellationToken cancellationToken = default);

    Task<int> SetReturnWindowDaysAsync(int days, CancellationToken cancellationToken = default);
}
