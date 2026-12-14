namespace Desktop.Client.Messages;

/// <summary>
/// Se emite cuando el selector de cliente se cierra (selección, cancelación o fallo) para que el
/// POS devuelva el foco de teclado al buscador y sus atajos sigan respondiendo.
/// </summary>
public sealed class CustomerPickerDialogClosedMessage
{
}
