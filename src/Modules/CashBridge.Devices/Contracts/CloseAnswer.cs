namespace CashBridge.Devices.Contracts;

public enum CloseAnswer
{
    /// <summary>There is no result, and the device cannot get the command any more.</summary>
    Closed,

    /// <summary>A binding result is already there, so nobody has to decide. Its event is on the way or has been handled.</summary>
    AlreadyReported,
}
