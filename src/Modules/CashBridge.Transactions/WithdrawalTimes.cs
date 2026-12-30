namespace CashBridge.Transactions;

/// <summary>How long a withdrawal may stay in one status. Read from <c>Transactions:Times</c>.</summary>
internal sealed class WithdrawalTimes
{
    public const string Section = "Transactions:Times";

    private static readonly TimeSpan Longest = TimeSpan.FromDays(1);

    /// <summary>For the customer, to confirm the operation in the application of the provider.</summary>
    public TimeSpan Authorization { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>For the device, to take the command over. The customer stands in front of it.</summary>
    public TimeSpan Claim { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>For the device, to report the result after it has taken the command over.</summary>
    public TimeSpan Report { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>For the missing report to arrive, before a person has to look for it.</summary>
    public TimeSpan MissingReport { get; set; } = TimeSpan.FromMinutes(15);

    public bool IsValid() => new[] { Authorization, Claim, Report, MissingReport }
        .All(time => time >= TimeSpan.FromSeconds(1) && time <= Longest);
}
