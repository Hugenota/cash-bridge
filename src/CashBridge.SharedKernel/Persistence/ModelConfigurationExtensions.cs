using Microsoft.EntityFrameworkCore;

namespace CashBridge.SharedKernel.Persistence;

public static class ModelConfigurationExtensions
{
    /// <summary>
    /// Maps the shared value types. Every module calls it from <c>DbContext.ConfigureConventions</c>.
    /// </summary>
    public static void AddSharedKernelTypes(this ModelConfigurationBuilder configuration)
    {
        configuration.AddEntityId<ParticipantId>();
        configuration.AddEntityId<DeviceId>();
        configuration.AddEntityId<SessionId>();
        configuration.AddEntityId<TransactionId>();

        configuration.Properties<Currency>().HaveConversion<CurrencyConverter>().HaveMaxLength(3);
        configuration.ComplexProperties<Money>();
    }

    /// <summary>Maps an identifier that belongs to a single module.</summary>
    public static void AddEntityId<TId>(this ModelConfigurationBuilder configuration)
        where TId : struct, IEntityId<TId> =>
        configuration.Properties<TId>().HaveConversion<EntityIdConverter<TId>>();
}
