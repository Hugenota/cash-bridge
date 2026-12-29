using System.Text.Json;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Events;

namespace CashBridge.UnitTests.SharedKernel;

public sealed class EventSerializerTests
{
    [Fact]
    public void Event_serializedAndRead_isUnchanged()
    {
        var sent = new SampleEvent(TransactionId.New(), new Money(500, Currency.PLN), null);

        EventSerializer.Deserialize<SampleEvent>(EventSerializer.Serialize(sent)).ShouldBe(sent);
    }

    [Theory]
    [InlineData("""{"amount":{"minorUnits":1,"currency":"PLN"},"note":null}""")]
    [InlineData("""{"transactionId":"0199a0b2-6c1d-7f00-8000-000000000001","note":null}""")]
    [InlineData("null")]
    public void EventWithMissingData_read_isRejected(string json) =>
        Should.Throw<JsonException>(() => EventSerializer.Deserialize<SampleEvent>(json));

    [Fact]
    public void EventName_declared_isUsed() => EventName.Of(typeof(SampleEvent)).ShouldBe("test.sample");

    [Fact]
    public void EventName_missing_throws() =>
        Should.Throw<InvalidOperationException>(() => EventName.Of(typeof(UnnamedEvent)));

    [EventName("test.sample")]
    private sealed record SampleEvent(TransactionId TransactionId, Money Amount, string? Note) : IIntegrationEvent;

    private sealed record UnnamedEvent : IIntegrationEvent;
}
