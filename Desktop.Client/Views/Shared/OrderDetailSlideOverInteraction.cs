using System.Windows.Input;

namespace Desktop.Client.Views.Shared;

/// <summary>
/// Pure interaction decisions for <see cref="OrderDetailSlideOverControl"/>. Kept outside the
/// control so the escape/backdrop behaviour can be exercised without constructing WPF controls.
/// </summary>
public static class OrderDetailSlideOverInteraction
{
    public static bool TryCloseOnEscape(Key key, bool isOpen, ICommand? closeCommand)
    {
        if (key != Key.Escape || !isOpen || closeCommand is null)
        {
            return false;
        }

        if (!closeCommand.CanExecute(null))
        {
            return false;
        }

        closeCommand.Execute(null);
        return true;
    }

    public static bool TryCloseFromBackdrop(bool isOpen, ICommand? closeCommand)
    {
        if (!isOpen || closeCommand is null || !closeCommand.CanExecute(null))
        {
            return false;
        }

        closeCommand.Execute(null);
        return true;
    }
}
