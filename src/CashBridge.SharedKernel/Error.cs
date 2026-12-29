namespace CashBridge.SharedKernel;

/// <summary>An expected refusal. <paramref name="Code"/> is part of the public API contract and never changes.</summary>
public sealed record Error(string Code, string Message);
