using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;

namespace Desktop.Client.Services;

/// <summary>
/// Fase 2 (Devoluciones): excepción tipada cuando el backend exige autorización
/// de un Administrador o Supervisor (<c>SalesReturn</c>) para completar una devolución.
/// </summary>
public sealed class SalesReturnAuthorizationException : Exception
{
    public SalesReturnAuthorizationException(
        string message,
        int saleId,
        int resolutionType,
        decimal totalReturnedBsS,
        int? customerId,
        IReadOnlyList<SalesReturnLineClientContext>? returnLines = null,
        string? exchangePriceListType = null,
        IReadOnlyList<SalesReturnExchangeCustomPriceClientContext>? exchangeCustomPrices = null)
        : base(string.IsNullOrWhiteSpace(message)
            ? "La devolución requiere autorización de un Administrador o Supervisor."
            : message)
    {
        SaleId = saleId;
        ResolutionType = resolutionType;
        TotalReturnedBsS = totalReturnedBsS;
        CustomerId = customerId;
        ReturnLines = returnLines;
        ExchangePriceListType = exchangePriceListType;
        ExchangeCustomPrices = exchangeCustomPrices;
    }

    public int SaleId { get; }
    public int ResolutionType { get; }
    public decimal TotalReturnedBsS { get; }
    public int? CustomerId { get; }
    public IReadOnlyList<SalesReturnLineClientContext>? ReturnLines { get; }
    public string? ExchangePriceListType { get; }
    public IReadOnlyList<SalesReturnExchangeCustomPriceClientContext>? ExchangeCustomPrices { get; }
    public string AuthorizationAction => "SalesReturn";
}

/// <summary>422: the server rejected the return after an uncertain attempt; callers reconcile first.</summary>
public sealed class SalesReturnUnprocessableException : InvalidOperationException
{
    public SalesReturnUnprocessableException(string message) : base(message) { }
}

public sealed record SalesReturnClaimClientContext(
    Guid? ClaimToken = null,
    string? SessionId = null,
    bool RequireActiveClaim = false);

public interface ISalesReturnClientService
{
    Task<ReturnableSaleDto> GetReturnableSaleAsync(int saleId, CancellationToken cancellationToken = default);

    Task<SalesReturnPreviewDto> PreviewReturnAsync(
        int saleId,
        PreviewSalesReturnRequest request,
        CancellationToken cancellationToken = default);

    Task<SalesReturnResultDto> ExecuteReturnAsync(
        int saleId,
        CreateSalesReturnRequest request,
        string? authorizationToken = null,
        SalesReturnClaimClientContext? claimContext = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SalesReturnSummaryDto>> GetReturnsForSaleAsync(
        int saleId,
        CancellationToken cancellationToken = default);

    Task<SalesReturnResultDto?> GetReturnByIdAsync(
        int returnId,
        CancellationToken cancellationToken = default);

    Task<SalesReturnTicketDto?> GetReturnTicketAsync(
        int returnId,
        CancellationToken cancellationToken = default);

    Task<byte[]?> DownloadReturnReceiptPdfAsync(
        int returnId,
        CancellationToken cancellationToken = default);

    Task<int> GetReturnWindowDaysAsync(CancellationToken cancellationToken = default);

    Task<int> SetReturnWindowDaysAsync(int days, CancellationToken cancellationToken = default);
}
