namespace Core.Constants;

public static class PaymentLimits
{
    public const int MaxPaymentsPerOrder = 20;

    public const string MaxPaymentsReachedMessage =
        "Este pedido alcanzó el límite máximo de 20 pagos registrados.";

    public const string LastPaymentMustSettleHoldMessage =
        "El último cupo disponible (20/20) debe liquidar la totalidad del saldo restante del pedido.";

    public const string LastPaymentMustSettleReceivableMessage =
        "El último cupo disponible (20/20) debe liquidar la totalidad del saldo restante de la cuenta por cobrar.";
}
