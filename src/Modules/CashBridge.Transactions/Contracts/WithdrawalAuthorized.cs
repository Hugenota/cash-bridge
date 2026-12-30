using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Events;

namespace CashBridge.Transactions.Contracts;

/// <summary>
/// The provider holds the funds, so the device may be told to dispense. The command has its identifier already.
/// The device may take it over before <paramref name="ClaimDeadline"/>.
/// </summary>
[EventName("transactions.withdrawal_authorized")]
public sealed record WithdrawalAuthorized(
    TransactionId TransactionId, Guid CommandId, DeviceId DeviceId, Money Amount, DateTimeOffset ClaimDeadline) : IIntegrationEvent;
