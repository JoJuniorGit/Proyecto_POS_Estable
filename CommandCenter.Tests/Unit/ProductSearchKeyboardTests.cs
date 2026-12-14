using System.Windows.Input;
using Desktop.Client.Controls;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Shared product search keyboard contract: Up/Down move the popup selection, Enter selects the
/// active (or first) item, and Escape clears an open popup or a non-empty query. The WPF control
/// only translates these actions into ListBox/command calls.
/// </summary>
public class ProductSearchKeyboardTests
{
    [Fact]
    public void Down_MovesToFirstItemThenClampsAtTheLast()
    {
        Assert.Equal(new ProductSearchKeyAction(ProductSearchKeyActionType.Move, 0),
            ProductSearchKeyboard.Resolve(Key.Down, isOpen: true, itemCount: 3, selectedIndex: -1, text: "har"));
        Assert.Equal(new ProductSearchKeyAction(ProductSearchKeyActionType.Move, 2),
            ProductSearchKeyboard.Resolve(Key.Down, isOpen: true, itemCount: 3, selectedIndex: 2, text: "har"));
    }

    [Fact]
    public void Up_MovesToPreviousItemThenClampsAtTheFirst()
    {
        Assert.Equal(new ProductSearchKeyAction(ProductSearchKeyActionType.Move, 1),
            ProductSearchKeyboard.Resolve(Key.Up, isOpen: true, itemCount: 3, selectedIndex: 2, text: "har"));
        Assert.Equal(new ProductSearchKeyAction(ProductSearchKeyActionType.Move, 0),
            ProductSearchKeyboard.Resolve(Key.Up, isOpen: true, itemCount: 3, selectedIndex: 0, text: "har"));
    }

    [Fact]
    public void Enter_SelectsTheActiveItemOrFallsBackToTheFirst()
    {
        Assert.Equal(new ProductSearchKeyAction(ProductSearchKeyActionType.Select, 1),
            ProductSearchKeyboard.Resolve(Key.Enter, isOpen: true, itemCount: 3, selectedIndex: 1, text: "har"));
        Assert.Equal(new ProductSearchKeyAction(ProductSearchKeyActionType.Select, 0),
            ProductSearchKeyboard.Resolve(Key.Enter, isOpen: true, itemCount: 3, selectedIndex: -1, text: "har"));
    }

    [Fact]
    public void Enter_WithoutResults_StillSelectsSoTheCommandCanResolveATypedCode()
    {
        Assert.Equal(new ProductSearchKeyAction(ProductSearchKeyActionType.Select, -1),
            ProductSearchKeyboard.Resolve(Key.Enter, isOpen: false, itemCount: 0, selectedIndex: -1, text: "7591001002009"));
    }

    [Fact]
    public void Escape_ClearsAnOpenPopupOrANonEmptyQuery()
    {
        Assert.Equal(new ProductSearchKeyAction(ProductSearchKeyActionType.Clear),
            ProductSearchKeyboard.Resolve(Key.Escape, isOpen: true, itemCount: 0, selectedIndex: -1, text: string.Empty));
        Assert.Equal(new ProductSearchKeyAction(ProductSearchKeyActionType.Clear),
            ProductSearchKeyboard.Resolve(Key.Escape, isOpen: false, itemCount: 0, selectedIndex: -1, text: "harina"));
    }

    [Fact]
    public void Escape_WithClosedPopupAndEmptyQuery_LetsTheParentHandleIt()
    {
        Assert.Equal(new ProductSearchKeyAction(ProductSearchKeyActionType.None),
            ProductSearchKeyboard.Resolve(Key.Escape, isOpen: false, itemCount: 0, selectedIndex: -1, text: "  "));
    }

    [Fact]
    public void UpAndDown_WithoutResults_DoNothing()
    {
        Assert.Equal(new ProductSearchKeyAction(ProductSearchKeyActionType.None),
            ProductSearchKeyboard.Resolve(Key.Down, isOpen: false, itemCount: 0, selectedIndex: -1, text: "har"));
        Assert.Equal(new ProductSearchKeyAction(ProductSearchKeyActionType.None),
            ProductSearchKeyboard.Resolve(Key.Up, isOpen: false, itemCount: 0, selectedIndex: -1, text: "har"));
    }
}
