namespace CashBridge.Simulators.Device.Cash;

/// <summary>The hardware. It knows nothing about transactions, and nothing in it can be undone.</summary>
internal interface ICashDispenser
{
    /// <summary>
    /// Pays the notes out and says which ones left the device. An exception means that nobody knows how many did.
    /// It cannot be cancelled, because notes on their way cannot be stopped.
    /// </summary>
    Task<Notes> DispenseAsync(Notes notes);

    /// <summary>
    /// Waits until the customer has taken the notes, and takes back those that nobody wants. They go to a box of their own.
    /// Returns the notes in that box from this withdrawal. An exception means the same as above.
    /// </summary>
    Task<Notes> TakeBackAsync(Notes dispensed);

    /// <summary>Fills the cassettes, empties the box, and returns what they contain now.</summary>
    Notes Load();

    /// <summary>What a person finds after opening the cassettes.</summary>
    Notes Count();

    /// <summary>What a person finds in the box with the notes that were taken back.</summary>
    Notes CountTakenBack();
}
