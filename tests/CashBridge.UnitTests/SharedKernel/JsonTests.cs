using System.Text.Json;
using CashBridge.SharedKernel;

namespace CashBridge.UnitTests.SharedKernel;

public sealed class JsonTests
{
    private static readonly TransactionId Id = TransactionId.From(Guid.Parse("0199a0b2-6c1d-7f00-8000-000000000001"));

    [Fact]
    public void EmptyId_written_throws() =>
        Should.Throw<JsonException>(() => JsonSerializer.Serialize(default(TransactionId)));

    [Fact]
    public void Money_serialized_usesMinorUnitsAndCurrencyCode() =>
        JsonSerializer.Serialize(new Money(50_000, Currency.PLN)).ShouldBe("""{"minorUnits":50000,"currency":"PLN"}""");

    [Theory]
    [InlineData(long.MinValue)]
    [InlineData(0)]
    [InlineData(long.MaxValue)]
    public void Money_serializedAndRead_isUnchanged(long minorUnits)
    {
        var money = new Money(minorUnits, Currency.EUR);

        JsonSerializer.Deserialize<Money>(JsonSerializer.Serialize(money)).ShouldBe(money);
    }

    [Theory]
    [InlineData("""{"minorUnits":1}""")]
    [InlineData("""{"currency":"PLN"}""")]
    [InlineData("""{"minorUnits":1,"currency":null}""")]
    [InlineData("""{"minorUnits":1,"currency":"USD"}""")]
    [InlineData("""{"minorUnits":1.5,"currency":"PLN"}""")]
    [InlineData("""{"minorUnits":9223372036854775808,"currency":"PLN"}""")]
    [InlineData("null")]
    [InlineData("100")]
    public void InvalidMoney_read_isRejected(string json) =>
        Should.Throw<JsonException>(() => JsonSerializer.Deserialize<Money>(json));

    [Fact]
    public void Id_serialized_isPlainUuid() =>
        JsonSerializer.Serialize(Id).ShouldBe("\"0199a0b2-6c1d-7f00-8000-000000000001\"");

    [Fact]
    public void Id_serializedAndRead_isUnchanged() =>
        JsonSerializer.Deserialize<TransactionId>(JsonSerializer.Serialize(Id)).ShouldBe(Id);

    [Theory]
    [InlineData("\"00000000-0000-0000-0000-000000000000\"")]
    [InlineData("\"not-a-uuid\"")]
    [InlineData("\"\"")]
    [InlineData("null")]
    [InlineData("1")]
    public void InvalidId_read_isRejected(string json) =>
        Should.Throw<JsonException>(() => JsonSerializer.Deserialize<TransactionId>(json));

    [Fact]
    public void EverySharedId_serialized_isPlainUuid()
    {
        var value = Guid.CreateVersion7();
        var expected = $"\"{value}\"";

        JsonSerializer.Serialize(ParticipantId.From(value)).ShouldBe(expected);
        JsonSerializer.Serialize(DeviceId.From(value)).ShouldBe(expected);
        JsonSerializer.Serialize(SessionId.From(value)).ShouldBe(expected);
        JsonSerializer.Serialize(TransactionId.From(value)).ShouldBe(expected);
    }
}
