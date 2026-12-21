using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Sales.Module.DTOs;

namespace Sales.Module.Interfaces;

/// <summary>
/// Resultado de débito FEFO/FIFO sobre un bolsillo de Saldo a Favor dentro de la transacción activa.
/// </summary>
public sealed record CustomerCreditDebitResult(
    int PrimaryMovementId,
    IReadOnlyList<int> MovementIds,
    string CanonicalCurrency,
    decimal DebitedAmount,
    decimal BalanceBefore,
    decimal BalanceAfter);

/// <summary>
/// Resultado de acreditación a un bolsillo de Saldo a Favor dentro de la transacción activa.
/// </summary>
public sealed record CustomerCreditDepositResult(
    int LotId,
    string ReceiptNumber,
    int MovementId,
    string CanonicalCurrency,
    decimal CreditedAmount,
    decimal BalanceBefore,
    decimal BalanceAfter);

/// <summary>
/// Motor transaccional y de consulta de Anticipos y Saldo a Favor del Cliente (Fase 1).
/// </summary>
public interface ICustomerCreditService
{
    Task<CustomerCreditSummaryListDto> GetCustomerCreditsAsync(
        CustomerCreditFilterDto filter,
        CancellationToken cancellationToken = default);

    Task<CustomerCreditDetailDto> GetCustomerCreditDetailAsync(
        int customerId,
        CancellationToken cancellationToken = default,
        int lotsPage = 1,
        int lotsPageSize = 100,
        int movementsPage = 1,
        int movementsPageSize = 100);

    Task<CustomerCreditBalancesDto> GetCustomerBalancesAsync(
        int customerId,
        CancellationToken cancellationToken = default);

    Task<RegisterCustomerAdvanceResultDto> RegisterAdvanceAsync(
        RegisterCustomerAdvanceRequest request,
        int actorUserId,
        CancellationToken cancellationToken = default);

    Task<VoidCustomerAdvanceResultDto> VoidAdvanceAsync(
        int lotId,
        VoidCustomerAdvanceRequest request,
        int actorUserId,
        CancellationToken cancellationToken = default);

    Task<RefundCustomerAdvanceResultDto> RefundAdvanceCashAsync(
        int customerId,
        RefundCustomerAdvanceRequest request,
        int actorUserId,
        int authorizedByAdminId,
        CancellationToken cancellationToken = default,
        byte[]? idempotencyPayloadHash = null,
        string? requestPath = null,
        Func<CancellationToken, Task<ConsumeAuthorizationResult>>? consumeAuthorization = null);

    /// <summary>
    /// Debita saldo activo de un bolsillo dentro de una transacción ya abierta (POS o CxC),
    /// aplicando orden FEFO/FIFO con bloqueo exclusivo de fila en PostgreSQL.
    /// </summary>
    Task<CustomerCreditDebitResult> DebitPocketInTransactionAsync(
        int customerId,
        string requestedCurrency,
        decimal amountInPocketCurrency,
        CustomerCreditMovementType movementType,
        decimal exchangeRateApplied,
        int actorUserId,
        int? relatedSaleId = null,
        int? relatedReceivablePaymentId = null,
        string? reason = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Revierte atómicamente débitos de Saldo a Favor asociados a una venta o movimiento cuando
    /// la operación se anula, devolviendo el saldo a los lotes originales.
    /// </summary>
    Task ReverseConsumptionInTransactionAsync(
        IEnumerable<int> debitMovementIds,
        int actorUserId,
        string reason,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Acredita saldo a favor en un bolsillo habilitado dentro de una transacción ya abierta
    /// (por ejemplo, Nota de Crédito por devolución en bolsillo local VES).
    /// </summary>
    Task<CustomerCreditDepositResult> CreditPocketInTransactionAsync(
        int customerId,
        string requestedCurrency,
        decimal amountInPocketCurrency,
        CustomerCreditOriginType originType,
        int? originReferenceId,
        CustomerCreditMovementType movementType,
        decimal exchangeRateApplied,
        int actorUserId,
        int? authorizedByAdminId = null,
        string? explicitReceiptNumber = null,
        string? reason = null,
        DateTime? expiresAtUtc = null,
        int? cashShiftId = null,
        int? cashTransactionId = null,
        CancellationToken cancellationToken = default);

    Task<CustomerAdvanceTicketDto?> GetAdvanceTicketDataAsync(
        int lotId,
        CancellationToken cancellationToken = default);

    Task<int> GetAdvanceExpirationDaysAsync(CancellationToken cancellationToken = default);

    Task<int> SetAdvanceExpirationDaysAsync(int days, CancellationToken cancellationToken = default);
}
