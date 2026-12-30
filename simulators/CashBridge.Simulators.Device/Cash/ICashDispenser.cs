namespace CashBridge.Simulators.Device.Cash;

/// <summary>The hardware. It knows nothing about transactions, and nothing in it can be undone.</summary>
internal interface ICashDispenser
{
    /// <summary>
    /// Pays the notes out and says which ones left the device. An exception means that nobody knows how many did.
    /// It cannot be cancelled, because notes on their way cannot be stopped.
    /// </summary>
    Task<Notes> DispenseAsync(Notes notes);

    /// <summary>Fills the cassettes and returns what they contain now.</summary>
    Notes Load();

    /// <summary>What a person finds after opening the cassettes.</summary>
    Notes Count();
}
