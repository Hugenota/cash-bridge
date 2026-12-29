namespace CashBridge.Participants.Identity;

/// <summary>OAuth scopes. A client gets only the scopes that its registration allows.</summary>
internal static class AccessScopes
{
    public const string PartnerTransactions = "partner.transactions";
    public const string DeviceOperate = "device.operate";
    public const string Admin = "admin";
}
