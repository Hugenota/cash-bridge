namespace CashBridge.Participants.Contracts;

/// <summary>
/// Names of the authorization policies. Every endpoint picks one with <c>RequireAuthorization</c>. An endpoint without
/// a policy is closed to everyone.
/// </summary>
public static class AccessPolicies
{
    /// <summary>A provider or an operator, scope <c>partner.transactions</c>.</summary>
    public const string Partner = "partner";

    /// <summary>A provider only, scope <c>partner.transactions</c>.</summary>
    public const string Provider = "provider";

    /// <summary>
    /// A device, scope <c>device.operate</c>, also when it is suspended. Meant for the result of an operation that has
    /// already started. Everything else needs the policy of an active device from the module Devices.
    /// </summary>
    public const string Device = "device";

    /// <summary>Any employee signed in to the BackOffice, scope <c>admin</c>.</summary>
    public const string AdminRead = "admin.read";

    /// <summary>An employee with the role Admin, scope <c>admin</c>.</summary>
    public const string AdminManage = "admin.manage";

    /// <summary>
    /// An employee with the role Operations, scope <c>admin</c>. The role Admin is not enough: whoever gives the access
    /// does not decide about funds.
    /// </summary>
    public const string AdminDecide = "admin.decide";
}
