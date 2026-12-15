using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Desktop.Client.Services;

public class ExpectedTotalDto
{
    public int PaymentMethodId { get; set; }
    public string PaymentMethodName { get; set; } = string.Empty;
    public decimal ExpectedAmountBsS { get; set; }

    /// <summary>Moneda persistida del método; permite distinguir la actividad USD del cierre.</summary>
    public string? PaymentMethodCurrency { get; set; }
}

public class DailyClosureDto
{
    public int Id { get; set; }
    public DateTime ClosureDate { get; set; }
    public string? UserId { get; set; }
    public decimal TotalExpectedBsS { get; set; }
    public decimal TotalActualBsS { get; set; }
    public decimal TotalDifferenceBsS { get; set; }
    public string? Observation { get; set; }

    /// <summary>
    /// Residual 8.187-8.188: arqueo USD del cierre tal como lo devuelve el servidor. Esperado y
    /// diferencia llegan null para roles no supervisores (blind 8.153).
    /// </summary>
    public decimal? ExpectedClosingBalanceUsd { get; set; }

    public decimal? ActualClosingBalanceUsd { get; set; }

    public decimal? DifferenceUsd { get; set; }

    public string? CashierName { get; set; }

    public string? CashierCedula { get; set; }

    /// <summary>
    /// #2: true si el servidor guardó los comprobantes; false si todos los intentos fallaron;
    /// null = desconocido (replay idempotente de un cierre ya registrado).
    /// </summary>
    public bool? ReceiptSaved { get; set; }

    public List<ClosureDetailDto> Details { get; set; } = new();

    /// <summary>
    /// Wave 2 Money Refund: electronic refunds of the shift (assumed Wave 1 JSON property
    /// "electronicRefunds"). Null/empty on today's backend keeps the audit section hidden.
    /// </summary>
    public List<ElectronicRefundClientDto> ElectronicRefunds { get; set; } = new();
}

public class ClosureDetailDto
{
    public int Id { get; set; }
    public int PaymentMethodId { get; set; }
    public string PaymentMethodName { get; set; } = string.Empty;
    public decimal ExpectedAmountBsS { get; set; }
    public decimal ActualAmountBsS { get; set; }
    public decimal DifferenceBsS { get; set; }
}

public class CreateClosureRequest
{
    public DateTime ClosureDate { get; set; }
    public string? UserId { get; set; } = "Admin";
    public string? Observation { get; set; }

    /// <summary>
    /// Residual 8.187-8.188: conteo fisico USD opcional. Null conserva el contrato previo.
    /// </summary>
    public decimal? ActualClosingBalanceUsd { get; set; }

    public List<CreateClosureDetailRequest> Details { get; set; } = new();
}

public class CreateClosureDetailRequest
{
    public int PaymentMethodId { get; set; }
    public string PaymentMethodName { get; set; } = string.Empty;
    public decimal ExpectedAmountBsS { get; set; }
    public decimal ActualAmountBsS { get; set; }
}

/// <summary>409: the closure date is already registered; the caller hydrates and reloads totals.</summary>
public sealed class DailyClosureConflictException : InvalidOperationException
{
    public DailyClosureConflictException(string message) : base(message) { }
}

public interface IDailyClosureClientService
{
    Task<List<ExpectedTotalDto>> GetExpectedTotalsAsync(DateTime dateUtc);
    Task<DailyClosureDto?> GetClosureByDateAsync(DateTime date, CancellationToken cancellationToken = default);
    Task<DailyClosureDto> CreateClosureAsync(CreateClosureRequest request, string? idempotencyKey = null);
}
