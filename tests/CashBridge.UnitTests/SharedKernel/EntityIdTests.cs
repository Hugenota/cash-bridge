using CashBridge.SharedKernel;

namespace CashBridge.UnitTests.SharedKernel;

public sealed class EntityIdTests
{
    [Fact]
    public void NewIds_created_areUniqueVersion7()
    {
        Guid[] ids = [ParticipantId.New().Value, DeviceId.New().Value, SessionId.New().Value, TransactionId.New().Value];

        ids.ShouldAllBe(id => id.Version == 7);
        ids.ShouldBeUnique();
    }

    [Fact]
    public void SameValue_wrapped_givesEqualIds()
    {
        var value = Guid.CreateVersion7();

        TransactionId.From(value).ShouldBe(new TransactionId(value));
    }
}
