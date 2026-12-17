namespace Sales.Module.DTOs;

public class OpenSessionRequest
{
    public decimal OpeningBalanceLocal { get; set; }

    /// <summary>
    /// Fondo físico inicial de la gaveta USD. Opcional para conservar el contrato previo;
    /// ausente equivale a 0. El rollover automático lo transfiere desde el cierre anterior.
    /// </summary>
    public decimal OpeningBalanceUsd { get; set; }

    public decimal CurrentExchangeRate { get; set; }

    /// <summary>
    /// 8.212-WU1: optional per-method opening breakdown. When omitted, a legacy open auto-assigns
    /// the local/USD opening only if exactly one physical method exists for that currency.
    /// </summary>
    public List<OpenSessionMethodBalanceRequest>? MethodBalances { get; set; }
}

public sealed class OpenSessionMethodBalanceRequest
{
    public int PaymentMethodId { get; set; }
    public decimal OpeningAmount { get; set; }
}

public class CloseSessionRequest
{
    public decimal ActualClosingBalanceLocal { get; set; }
    public decimal CurrentExchangeRate { get; set; }

    /// <summary>
    /// T4 (Paso 13 / 8.188, S2): conteo físico USD opcional del cierre. Ausente/null conserva el
    /// comportamiento previo (la sesión no persiste <c>ClosingBalanceUsd</c>).
    /// </summary>
    public decimal? ActualClosingBalanceUsd { get; set; }

    /// <summary>
    /// Guarda opcional de sesión esperada: si la sesión abierta actual no coincide, el cierre
    /// responde 409 Conflict sin mutar la sesión en curso.
    /// </summary>
    public int? ExpectedSessionId { get; set; }

    // Model A (S2): optional next-shift opening fund. Either value present closes the drawer
    // and immediately opens the next session with these funds; both null keeps the legacy
    // closed behavior. Values must be >= 0 when provided (0 opens with zero fund).
    public decimal? NextOpeningFundLocal { get; set; }
    public decimal? NextOpeningFundUsd { get; set; }
}

public class AddTransactionRequest
{
    public int SessionId { get; set; }
    public decimal AmountLocal { get; set; }
    public Sales.Module.Entities.CashTransactionType Type { get; set; }
    public Sales.Module.Entities.CashTransactionSource Source { get; set; }
    public decimal ExchangeRate { get; set; }
    public string Description { get; set; } = string.Empty;

    /// <summary>Opcional: método de pago de la gaveta; si se omite en movimientos físicos se usa el efectivo por defecto.</summary>
    public int? PaymentMethodId { get; set; }

    /// <summary>Opcional: referencia de pago; obligatoria cuando el método seleccionado tiene RequiresReference=true.</summary>
    public string? ReferenceNumber { get; set; }
}

public class CashAdvanceRequest
{
    public int SessionId { get; set; }

    // 8.212-WU3: physical method that hands the bills. Optional for legacy callers; the
    // coordinator auto-selects it when the session has exactly one valid physical method.
    public int? DispensedCashPaymentMethodId { get; set; }

    // Amount delivered in the dispensed method currency. Legacy callers use RequestedAmountLocal.
    public decimal? DispensedAmount { get; set; }

    // Electronic method that receives the charge. Legacy callers use PaymentMethodId.
    public int? ReceivedPaymentMethodId { get; set; }

    // Legacy contract (kept for compatibility).
    public decimal RequestedAmountLocal { get; set; }
    public int PaymentMethodId { get; set; }
    public string PaymentMethodName { get; set; } = string.Empty;
    public bool IsTransfer { get; set; }
    public decimal ExchangeRate { get; set; }

    /// <summary>Referencia del cobro electrónico o del método físico cuando RequiresReference=true.</summary>
    public string? ReferenceNumber { get; set; }
}

/// <summary>
/// T4 (Paso 13 / 8.188, S2): saldos físicos teóricos del turno, segregados por la moneda canónica
/// del método de pago. Solo los consume la UI de supervisión (arqueo ciego).
/// </summary>
public sealed record PettyCashPhysicalBalancesResponseDto(decimal BsS, decimal Usd);
