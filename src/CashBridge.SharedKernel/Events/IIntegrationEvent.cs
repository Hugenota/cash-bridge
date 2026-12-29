namespace CashBridge.SharedKernel.Events;

/// <summary>
/// A fact that other modules may react to. It is stored as JSON, so it must never contain QR tokens, secrets,
/// or a customer reference. Every event also needs an <see cref="EventNameAttribute"/>.
/// </summary>
public interface IIntegrationEvent;
