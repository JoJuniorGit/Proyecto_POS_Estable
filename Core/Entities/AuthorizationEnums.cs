namespace Core.Entities;

public enum AuthorizationActionType
{
    ManualPriceOverride = 1,
    SaleCancellation = 2,

    // Paso 11/12 (S4): excepcion de sobregiro de cupo en venta a credito.
    CreditOverLimit = 3,

    // Paso 13 / 8.188-T1 (S4/S6): egreso de caja chica que exige autorizacion jerarquica.
    PettyCashExpense = 4,

    // Fase 1 (Anticipos): retiro/devolucion de efectivo de saldo a favor exclusivo de Admin.
    CustomerAdvanceRefund = 5,

    // Fase 2 (Devoluciones): aprobacion de Admin/Supervisor requerida para que un Cajero confirme devoluciones.
    SalesReturn = 6
}

public enum AuthorizationStatus
{
    Pending = 0,
    Approved = 1,
    Rejected = 2,
    Expired = 3,
    Cancelled = 4
}

public enum AuthorizationResolutionMode
{
    Remote = 1,
    Local = 2
}
