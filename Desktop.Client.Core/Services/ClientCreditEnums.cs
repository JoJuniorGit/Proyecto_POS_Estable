namespace Desktop.Client.Services.Contracts;

// 15B/S8: espejos wire de los enums persistidos del servidor. La API serializa los enums como
// numeros y solo fluyen server->client, asi que nombres y valores deben permanecer identicos a
// los de Sales.Module.Entities para no cambiar el contrato JSON.
// Namespace propio: los tests que importan Desktop.Client.Services y Sales.Module.Entities a la
// vez quedarian con un SaleStatus ambiguo (CS0104) si estos espejos vivieran en Services.
public enum ReceivableStatus
{
    Vigente = 0,
    Parcial = 1,
    Vencida = 2,
    Pagada = 3,
    Anulada = 4
}

public enum SaleStatus
{
    Pending = 0,
    Completed = 1,
    Cancelled = 2,
    OnHold = 3
}
