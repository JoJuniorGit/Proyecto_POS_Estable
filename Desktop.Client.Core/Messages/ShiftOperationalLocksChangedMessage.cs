namespace Desktop.Client.Messages;

/// <summary>
/// S9/S10: SignalR bridge for the hub event "ShiftOperationalLocksChanged"
/// (sessionId, isCashOperationsLocked, isSalesLocked). Every open view updates its lock
/// state immediately without polling.
/// </summary>
public sealed class ShiftOperationalLocksChangedMessage
{
    public ShiftOperationalLocksChangedMessage(int sessionId, bool isCashOperationsLocked, bool isSalesLocked)
    {
        SessionId = sessionId;
        IsCashOperationsLocked = isCashOperationsLocked;
        IsSalesLocked = isSalesLocked;
    }

    public int SessionId { get; }
    public bool IsCashOperationsLocked { get; }
    public bool IsSalesLocked { get; }
}
