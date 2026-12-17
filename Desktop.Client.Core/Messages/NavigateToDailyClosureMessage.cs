using CommunityToolkit.Mvvm.Messaging.Messages;

namespace Desktop.Client.Messages;

/// <summary>
/// S1: Cashier's "Cerrar turno" action requests the shell to open the unified blind Daily
/// Closure view instead of the manual cash-drawer close dialog.
/// </summary>
public class NavigateToDailyClosureMessage : ValueChangedMessage<bool>
{
    public NavigateToDailyClosureMessage() : base(true)
    {
    }
}
