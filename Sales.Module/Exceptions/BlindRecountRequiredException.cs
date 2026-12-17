namespace Sales.Module.Exceptions;

/// <summary>
/// Blind cashier closure detected a physical-count variance outside the per-currency tolerance
/// and the operator has not confirmed the recount yet. Carries no expected amounts or variance
/// signs so HTTP responses remain blind.
/// </summary>
public sealed class BlindRecountRequiredException : System.Exception
{
    public const string ErrorCode = "BLIND_RECOUNT_REQUIRED";
    public const string DefaultMessage =
        "Se detectó una diferencia en el conteo de efectivo. Verifica tus billetes y vuelve a confirmar.";

    public BlindRecountRequiredException()
        : base(DefaultMessage)
    {
    }
}
