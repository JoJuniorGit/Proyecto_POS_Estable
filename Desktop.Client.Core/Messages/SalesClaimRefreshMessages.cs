using CommunityToolkit.Mvvm.Messaging.Messages;

namespace Desktop.Client.Messages;

public sealed class PendingPickupsRefreshMessage : ValueChangedMessage<bool>
{
    public PendingPickupsRefreshMessage() : base(true)
    {
    }
}

public sealed class CreditReceivablesRefreshMessage : ValueChangedMessage<bool>
{
    public CreditReceivablesRefreshMessage() : base(true)
    {
    }
}
