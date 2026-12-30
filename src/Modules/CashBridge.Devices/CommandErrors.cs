using CashBridge.SharedKernel;

namespace CashBridge.Devices;

internal static class CommandErrors
{
    public static readonly Error NotFound = new("command_not_found", "There is no such command for this device.");
    public static readonly Error Expired = new("command_expired", "The command can no longer be taken over. Do not pay out.");
    public static readonly Error AlreadyClaimed =
        new("command_already_claimed", "Another request has taken the command over. Do not pay out because of this answer.");

    public static readonly Error AlreadyReported =
        new("command_already_reported", "The result of the command is already known. Do not pay out again.");

    public static readonly Error NotClaimed = new("command_not_claimed", "The device has not taken the command over. The result was kept as a proof.");
    public static readonly Error ResultConflict = new("result_conflict", "Another result is already binding. This one was kept as a proof.");
    public static readonly Error SignatureInvalid = new("signature_invalid", "The signature does not match the entry and the current key of the device.");
    public static readonly Error ResultInvalid = new("result_invalid", "The signed entry is not a result of this command.");
}
