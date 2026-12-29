using System.Text.Json.Serialization;

namespace CashBridge.Sessions.Contracts;

/// <summary>What a customer wants to do at a device. Deposits come with their own process.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<OperationType>))]
public enum OperationType
{
    Withdrawal,
}
