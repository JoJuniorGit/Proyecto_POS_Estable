namespace Desktop.Client.Messages;

/// <summary>
/// Se emite cuando el modal de edición de pedidos se cierra (guardado o cancelado) para que el
/// POS recupere el foco operativo en el buscador y sus atajos respondan de inmediato.
/// </summary>
public sealed class EditSaleDialogClosedMessage
{
}
