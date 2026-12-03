namespace Core.Entities;

/// <summary>
/// Origen del lote de saldo a favor. Desacoplado para permitir que Fase 2 (Devoluciones) acredite
/// notas de crédito sobre el mismo libro mayor sin duplicar tablas ni billeteras.
/// </summary>
public enum CustomerCreditOriginType
{
    CashAdvance = 0,
    ReturnCreditNote = 1,
    OrderAdjustment = 2
}

/// <summary>
/// Estado operativo de un lote individual de saldo a favor.
/// </summary>
public enum CustomerCreditLotStatus
{
    Active = 0,
    Consumed = 1,
    Expired = 2,
    Voided = 3,
    Refunded = 4
}

/// <summary>
/// Naturaleza del asiento en el libro mayor inmutable de saldo a favor.
/// </summary>
public enum CustomerCreditMovementType
{
    AdvanceDeposit = 0,
    PosConsumption = 1,
    CxcConsumption = 2,
    AdvanceVoid = 3,
    AdminCashRefund = 4,
    ExpirationWriteOff = 5,
    ReturnCreditDeposit = 6,
    ConsumptionReversal = 7
}
