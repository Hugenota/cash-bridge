using System.Text.Json.Serialization;
using CashBridge.SharedKernel.Http;

namespace CashBridge.Sessions.Contracts;

/// <summary>What a customer wants to do at a device. Deposits come with their own process.</summary>
[JsonConverter(typeof(StrictEnumConverter<OperationType>))]
public enum OperationType
{
    Withdrawal,
}
