namespace Desktop.Client.Views;

/// <summary>
/// Decide a quién pertenece Esc en el POS: un modal abierto, el buscador (desplegable/texto) o la
/// vista. Evita que la vista consuma el Esc que cierra el popup de búsqueda y que un modal pierda
/// su propio cierre. Puro y testeable sin WPF.
/// </summary>
public static class PosKeyboardRouting
{
    public static bool ShouldViewHandleEscape(bool hasOpenModal, bool searchWillHandleEscape, bool cartCellIsEditing)
        => !hasOpenModal && !searchWillHandleEscape && !cartCellIsEditing;

    public static bool SearchWillHandleEscape(bool searchHasFocus, bool isPopupOpen, string? text)
        => searchHasFocus && (isPopupOpen || !string.IsNullOrWhiteSpace(text));
}
