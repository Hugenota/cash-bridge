using System.Text.Json;
using CashBridge.Simulators.Device.Failures;
using CashBridge.Simulators.Device.Journal;

namespace CashBridge.Simulators.Device.Cash;

/// <summary>
/// Plays the physical world: files with the notes that are really in the cassettes and in the box for notes that nobody took.
/// They change note by note, so killing the process in the middle leaves part of the cash paid out, as in a real device.
/// </summary>
internal sealed class SimulatedDispenser(
    string directory, Notes capacity, TimeSpan timePerNote, DeviceFailures failures, TimeProvider clock) : ICashDispenser
{
    private readonly string _cassettes = Path.Combine(directory, "cassettes.json");
    private readonly string _takenBack = Path.Combine(directory, "taken-back.json");

    public async Task<Notes> DispenseAsync(Notes notes)
    {
        var leaving = failures.Begin(notes);
        await MoveAsync(leaving, one => Save(_cassettes, Count().Minus(one)));

        return leaving;
    }

    public async Task<Notes> TakeBackAsync(Notes dispensed)
    {
        var left = failures.LeftBehind(dispensed);
        await MoveAsync(left, one => Save(_takenBack, CountTakenBack().Plus(one)));
        failures.End();

        return left;
    }

    public Notes Load()
    {
        Save(_cassettes, capacity);
        Save(_takenBack, Notes.None);

        return capacity;
    }

    public Notes Count() => Read(_cassettes);

    public Notes CountTakenBack() => Read(_takenBack);

    private static Notes Read(string file) => File.Exists(file) ? JsonSerializer.Deserialize<Notes>(File.ReadAllBytes(file))! : Notes.None;

    private static void Save(string file, Notes notes) => DurableFile.Write(file, JsonSerializer.SerializeToUtf8Bytes(notes));

    private async Task MoveAsync(Notes notes, Action<Notes> move)
    {
        foreach (var (denomination, count) in notes)
        {
            var one = new Notes([KeyValuePair.Create(denomination, 1)]);
            for (var i = 0; i < count; i++)
            {
                await Task.Delay(timePerNote, clock);
                move(one);
            }
        }
    }
}
