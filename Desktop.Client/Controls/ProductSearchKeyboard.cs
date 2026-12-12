using System;
using System.Windows.Input;

namespace Desktop.Client.Controls;

public enum ProductSearchKeyActionType
{
    None,
    Move,
    Select,
    Clear
}

public readonly record struct ProductSearchKeyAction(ProductSearchKeyActionType Type, int Index = -1);

/// <summary>
/// Pure key resolution for the shared product search box. Keeps the WPF event handler thin and
/// lets the keyboard contract (Up/Down/Enter/Escape) be unit-tested without a window.
/// Index -1 means "no item": Enter still runs the bound command so the viewmodel can resolve a
/// typed code, while Up/Down do nothing when the result list is empty.
/// </summary>
public static class ProductSearchKeyboard
{
    public static ProductSearchKeyAction Resolve(
        Key key,
        bool isOpen,
        int itemCount,
        int selectedIndex,
        string? text)
    {
        if (key == Key.Down)
        {
            if (itemCount <= 0) return new ProductSearchKeyAction(ProductSearchKeyActionType.None);

            int next = selectedIndex < 0 ? 0 : Math.Min(selectedIndex + 1, itemCount - 1);
            return new ProductSearchKeyAction(ProductSearchKeyActionType.Move, next);
        }

        if (key == Key.Up)
        {
            if (itemCount <= 0) return new ProductSearchKeyAction(ProductSearchKeyActionType.None);

            int previous = selectedIndex <= 0 ? 0 : selectedIndex - 1;
            return new ProductSearchKeyAction(ProductSearchKeyActionType.Move, previous);
        }

        if (key == Key.Enter || key == Key.Return)
        {
            int index = itemCount > 0
                ? (selectedIndex >= 0 && selectedIndex < itemCount ? selectedIndex : 0)
                : -1;
            return new ProductSearchKeyAction(ProductSearchKeyActionType.Select, index);
        }

        if (key == Key.Escape && (isOpen || !string.IsNullOrWhiteSpace(text)))
        {
            return new ProductSearchKeyAction(ProductSearchKeyActionType.Clear);
        }

        return new ProductSearchKeyAction(ProductSearchKeyActionType.None);
    }
}
