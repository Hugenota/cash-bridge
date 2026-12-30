using System.Collections;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CashBridge.Simulators.Device.Cash;

/// <summary>Numbers of notes by denomination, in minor units. In JSON it is an object such as <c>{"10000":2}</c>.</summary>
[JsonConverter(typeof(NotesConverter))]
internal sealed class Notes(IEnumerable<KeyValuePair<long, int>> counts) : IEnumerable<KeyValuePair<long, int>>, IEquatable<Notes>
{
    public static readonly Notes None = new([]);

    // The largest denomination first, everywhere.
    private readonly KeyValuePair<long, int>[] _counts = [.. counts.OrderByDescending(note => note.Key)];

    public long Total => _counts.Sum(note => note.Key * note.Value);

    public int this[long denomination] => _counts.FirstOrDefault(note => note.Key == denomination).Value;

    public Notes Plus(Notes other) => Combine(other, 1);

    public Notes Minus(Notes other) => Combine(other, -1);

    /// <summary>As much of these notes as fits in the amount, the largest first.</summary>
    public Notes AtMost(long amount)
    {
        var left = amount;

        return new(_counts.Select(note =>
        {
            var count = (int)Math.Min(note.Value, left / note.Key);
            left -= count * note.Key;

            return KeyValuePair.Create(note.Key, count);
        }).ToList());
    }

    public bool Equals(Notes? other) => other is not null && _counts.SequenceEqual(other._counts);

    public override bool Equals(object? obj) => Equals(obj as Notes);

    public override int GetHashCode() => Total.GetHashCode();

    public override string ToString() => string.Join(' ', _counts.Where(note => note.Value != 0).Select(note => $"{note.Key}x{note.Value}"));

    public IEnumerator<KeyValuePair<long, int>> GetEnumerator() => _counts.AsEnumerable().GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private Notes Combine(Notes other, int sign) => new(_counts.Concat(other._counts).Select(note => note.Key).Distinct()
        .Select(denomination => KeyValuePair.Create(denomination, this[denomination] + (sign * other[denomination]))));
}

internal sealed class NotesConverter : JsonConverter<Notes>
{
    public override Notes Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        new(JsonSerializer.Deserialize<Dictionary<long, int>>(ref reader, options)!);

    public override void Write(Utf8JsonWriter writer, Notes value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value.ToDictionary(), options);
}
