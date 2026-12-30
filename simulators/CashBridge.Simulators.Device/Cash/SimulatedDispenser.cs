using System.Text.Json;
using CashBridge.Simulators.Device.Journal;

namespace CashBridge.Simulators.Device.Cash;

/// <summary>
/// Plays the physical world: a file with the notes that are really in the cassettes. It changes note by note, so killing the
/// process in the middle leaves part of the cash paid out, as in a real device.
/// </summary>
internal sealed class SimulatedDispenser(string directory, Notes capacity, TimeSpan timePerNote, TimeProvider clock) : ICashDispenser
{
    private readonly string _file = Path.Combine(directory, "cassettes.json");

    public async Task<Notes> DispenseAsync(Notes notes)
    {
        foreach (var (denomination, count) in notes)
        {
            var one = new Notes([KeyValuePair.Create(denomination, 1)]);
            for (var i = 0; i < count; i++)
            {
                await Task.Delay(timePerNote, clock);
                Save(Count().Minus(one));
            }
        }

        return notes;
    }

    public Notes Load()
    {
        Save(capacity);

        return capacity;
    }

    public Notes Count() => File.Exists(_file) ? JsonSerializer.Deserialize<Notes>(File.ReadAllBytes(_file))! : Notes.None;

    private void Save(Notes notes) => DurableFile.Write(_file, JsonSerializer.SerializeToUtf8Bytes(notes));
}
