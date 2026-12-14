using System.Windows.Input;

namespace Desktop.Client.Views;

public enum EditSaleDialogKeyAction
{
    None,
    FocusSearch,
    Save,
    Cancel,
    MoveSelection,
    IncreaseQuantity,
    DecreaseQuantity,
    RemoveItem
}

/// <summary>
/// Acción resuelta para una tecla del modal de edición de pedidos. <see cref="Handled"/> indica
/// que el modal consume la tecla (aunque no ejecute acción) para que no llegue al POS.
/// </summary>
public readonly record struct EditSaleDialogShortcut(
    EditSaleDialogKeyAction Action,
    bool Handled = true,
    int SelectionDelta = 0);

/// <summary>
/// Resolución pura del contrato de teclado del modal de edición: F2/F4/F8 responden siempre;
/// +/−/Supr respetan el foco editable y el bloqueo por Precio Manual; ↑/↓ solo navegan la tabla
/// cuando el desplegable de búsqueda está cerrado. Sin WPF de por medio para poder probarlo.
/// </summary>
public static class EditSaleDialogKeyboard
{
    public static EditSaleDialogShortcut Resolve(
        Key key,
        bool isEditableTextFocus,
        bool isSearchSuggestionsOpen,
        bool hasSelectedItem,
        bool isSelectedLineQuantityLocked,
        bool canSave,
        int itemCount)
    {
        if (key == Key.F2)
        {
            return new EditSaleDialogShortcut(EditSaleDialogKeyAction.FocusSearch);
        }

        if (key == Key.F4)
        {
            return new EditSaleDialogShortcut(
                canSave ? EditSaleDialogKeyAction.Save : EditSaleDialogKeyAction.None);
        }

        if (key == Key.F8)
        {
            return new EditSaleDialogShortcut(EditSaleDialogKeyAction.Cancel);
        }

        if (key is Key.Up or Key.Down)
        {
            if (isSearchSuggestionsOpen || itemCount <= 0)
            {
                return new EditSaleDialogShortcut(EditSaleDialogKeyAction.None, Handled: false);
            }

            return new EditSaleDialogShortcut(
                EditSaleDialogKeyAction.MoveSelection,
                SelectionDelta: key == Key.Up ? -1 : 1);
        }

        // Supr/+/- pertenecen al texto cuando el foco está en un campo editable.
        if (isEditableTextFocus)
        {
            return new EditSaleDialogShortcut(EditSaleDialogKeyAction.None, Handled: false);
        }

        if (key == Key.Delete)
        {
            return new EditSaleDialogShortcut(
                hasSelectedItem ? EditSaleDialogKeyAction.RemoveItem : EditSaleDialogKeyAction.None);
        }

        if (key is Key.Add or Key.OemPlus)
        {
            return new EditSaleDialogShortcut(
                hasSelectedItem && !isSelectedLineQuantityLocked
                    ? EditSaleDialogKeyAction.IncreaseQuantity
                    : EditSaleDialogKeyAction.None);
        }

        if (key is Key.Subtract or Key.OemMinus)
        {
            return new EditSaleDialogShortcut(
                hasSelectedItem && !isSelectedLineQuantityLocked
                    ? EditSaleDialogKeyAction.DecreaseQuantity
                    : EditSaleDialogKeyAction.None);
        }

        return new EditSaleDialogShortcut(EditSaleDialogKeyAction.None, Handled: false);
    }
}
