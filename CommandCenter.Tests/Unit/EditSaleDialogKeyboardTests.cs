using System.Windows.Input;
using Desktop.Client.Views;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Contrato de teclado del modal "Editar Productos del Pedido": F2/F4/F8 se consumen siempre;
/// +/−/Supr respetan el foco editable y el bloqueo por Precio Manual; ↑/↓ navegan solo con el
/// desplegable de búsqueda cerrado.
/// </summary>
public class EditSaleDialogKeyboardTests
{
    private static EditSaleDialogShortcut Resolve(
        Key key,
        bool isEditableTextFocus = false,
        bool isSearchSuggestionsOpen = false,
        bool hasSelectedItem = true,
        bool isSelectedLineQuantityLocked = false,
        bool canSave = true,
        int itemCount = 2)
        => EditSaleDialogKeyboard.Resolve(
            key,
            isEditableTextFocus,
            isSearchSuggestionsOpen,
            hasSelectedItem,
            isSelectedLineQuantityLocked,
            canSave,
            itemCount);

    [Fact]
    public void F2_FocusesSearchEvenInsideEditableText()
    {
        var shortcut = Resolve(Key.F2, isEditableTextFocus: true);

        Assert.Equal(EditSaleDialogKeyAction.FocusSearch, shortcut.Action);
        Assert.True(shortcut.Handled);
    }

    [Fact]
    public void F4_SavesOnlyWhenCanSaveAndConsumesTheKeyEitherWay()
    {
        Assert.Equal(EditSaleDialogKeyAction.Save, Resolve(Key.F4, canSave: true).Action);

        var disabled = Resolve(Key.F4, canSave: false);
        Assert.Equal(EditSaleDialogKeyAction.None, disabled.Action);
        Assert.True(disabled.Handled);
    }

    [Fact]
    public void F8_CancelsEvenInsideEditableText()
    {
        var shortcut = Resolve(Key.F8, isEditableTextFocus: true);

        Assert.Equal(EditSaleDialogKeyAction.Cancel, shortcut.Action);
        Assert.True(shortcut.Handled);
    }

    [Fact]
    public void Delete_RemovesSelectionAndCanRemoveManualPriceLines()
    {
        Assert.Equal(EditSaleDialogKeyAction.RemoveItem, Resolve(Key.Delete).Action);
        Assert.Equal(
            EditSaleDialogKeyAction.RemoveItem,
            Resolve(Key.Delete, isSelectedLineQuantityLocked: true).Action);
    }

    [Fact]
    public void Delete_PlusAndMinus_DoNotTouchRowsWhenWritingInSearchOrInput()
    {
        foreach (var key in new[] { Key.Delete, Key.Add, Key.OemPlus, Key.Subtract, Key.OemMinus })
        {
            var shortcut = Resolve(key, isEditableTextFocus: true);

            Assert.Equal(EditSaleDialogKeyAction.None, shortcut.Action);
            Assert.False(shortcut.Handled);
        }
    }

    [Fact]
    public void PlusAndMinus_AdjustQuantityButNeverManualPriceLines()
    {
        Assert.Equal(EditSaleDialogKeyAction.IncreaseQuantity, Resolve(Key.OemPlus).Action);
        Assert.Equal(EditSaleDialogKeyAction.IncreaseQuantity, Resolve(Key.Add).Action);
        Assert.Equal(EditSaleDialogKeyAction.DecreaseQuantity, Resolve(Key.OemMinus).Action);
        Assert.Equal(EditSaleDialogKeyAction.DecreaseQuantity, Resolve(Key.Subtract).Action);

        var manualPlus = Resolve(Key.OemPlus, isSelectedLineQuantityLocked: true);
        var manualMinus = Resolve(Key.OemMinus, isSelectedLineQuantityLocked: true);
        Assert.Equal(EditSaleDialogKeyAction.None, manualPlus.Action);
        Assert.Equal(EditSaleDialogKeyAction.None, manualMinus.Action);
        Assert.True(manualPlus.Handled);
        Assert.True(manualMinus.Handled);
    }

    [Fact]
    public void Arrows_MoveSelectionOnlyWhenSuggestionsAreClosed()
    {
        var down = Resolve(Key.Down);
        var up = Resolve(Key.Up);

        Assert.Equal(EditSaleDialogKeyAction.MoveSelection, down.Action);
        Assert.Equal(1, down.SelectionDelta);
        Assert.Equal(EditSaleDialogKeyAction.MoveSelection, up.Action);
        Assert.Equal(-1, up.SelectionDelta);

        var withPopup = Resolve(Key.Down, isSearchSuggestionsOpen: true);
        Assert.Equal(EditSaleDialogKeyAction.None, withPopup.Action);
        Assert.False(withPopup.Handled);

        var empty = Resolve(Key.Up, itemCount: 0);
        Assert.Equal(EditSaleDialogKeyAction.None, empty.Action);
        Assert.False(empty.Handled);
    }

    [Fact]
    public void UnmappedKey_IsLeftForTheFocusedControl()
    {
        var shortcut = Resolve(Key.A);

        Assert.Equal(EditSaleDialogKeyAction.None, shortcut.Action);
        Assert.False(shortcut.Handled);
    }
}
