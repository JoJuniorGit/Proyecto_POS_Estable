namespace Desktop.Client.Messages;

/// <summary>
/// Se emite cuando el modal de cobro se cierra (cancelado, descartado o completado) para que el
/// POS devuelva el foco de teclado al buscador y los atajos respondan de inmediato.
/// </summary>
public sealed class CheckoutDialogClosedMessage
{
}
