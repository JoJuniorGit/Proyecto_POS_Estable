using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;

namespace Desktop.Client.Services;

/// <summary>
/// Fase 1 (Anticipos y Saldo a Favor): excepción tipada cuando el backend exige autorización de un
/// Administrador (<c>CustomerAdvanceRefund</c>) para retirar efectivo de un anticipo.
/// </summary>
public sealed class CustomerAdvanceRefundAuthorizationException : Exception
{
    public CustomerAdvanceRefundAuthorizationException(
        string message,
        int customerId,
        string currency,
        decimal amount)
        : base(string.IsNullOrWhiteSpace(message)
            ? "La devolución en efectivo de un anticipo requiere autorización de Administrador."
            : message)
    {
        CustomerId = customerId;
        Currency = currency;
        Amount = amount;
    }

    public int CustomerId { get; }
    public string Currency { get; }
    public decimal Amount { get; }
    public string AuthorizationAction => "CustomerAdvanceRefund";
}

/// <summary>
/// Cliente HTTP de la API /api/customer-credit (Fase 1 Anticipos y Saldo a Favor).
/// </summary>
public interface ICustomerCreditClientService
{
    Task<CustomerCreditSummaryListDto> GetCustomerCreditsAsync(
        CustomerCreditFilterDto filter,
        CancellationToken cancellationToken = default);

    Task<CustomerCreditDetailDto> GetCustomerCreditDetailAsync(
        int customerId,
        CancellationToken cancellationToken = default);

    Task<CustomerCreditBalancesDto> GetCustomerBalancesAsync(
        int customerId,
        CancellationToken cancellationToken = default);

    Task<RegisterCustomerAdvanceResultDto> RegisterAdvanceAsync(
        RegisterCustomerAdvanceRequest request,
        CancellationToken cancellationToken = default);

    Task<VoidCustomerAdvanceResultDto> VoidAdvanceAsync(
        int lotId,
        VoidCustomerAdvanceRequest request,
        CancellationToken cancellationToken = default);

    Task<RefundCustomerAdvanceResultDto> RefundAdvanceCashAsync(
        int customerId,
        RefundCustomerAdvanceRequest request,
        string? authorizationToken = null,
        CancellationToken cancellationToken = default);

    Task<byte[]?> DownloadAdvanceReceiptPdfAsync(
        int lotId,
        CancellationToken cancellationToken = default);

    Task<CustomerAdvanceTicketDto?> GetAdvanceTicketAsync(
        int lotId,
        CancellationToken cancellationToken = default);

    Task<int> GetAdvanceExpirationDaysAsync(CancellationToken cancellationToken = default);
}
