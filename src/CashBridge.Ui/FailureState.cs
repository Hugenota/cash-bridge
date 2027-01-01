namespace CashBridge.Ui;

/// <summary>A failure that a person can prepare in a simulator.</summary>
/// <param name="Name">Its name in the simulator.</param>
/// <param name="Icon">The icon next to its title.</param>
/// <param name="Title">Its name on the screen.</param>
/// <param name="Text">What is going to happen.</param>
public sealed record FailureChoice(string Name, string Icon, string Title, string Text);

/// <summary>A failure that lasts now.</summary>
/// <param name="Icon">The icon next to the heading.</param>
/// <param name="Heading">What does not work.</param>
/// <param name="Text">What it means.</param>
/// <param name="EndText">The text of the button that ends it.</param>
/// <param name="Until">When it ends by itself. Null when that is not known.</param>
public sealed record FailureProgress(string Icon, string Heading, string Text, string EndText, DateTimeOffset? Until = null);

/// <summary>What a simulator is asked for at the moment.</summary>
/// <param name="Armed">The names of the failures that have not happened yet.</param>
/// <param name="Progress">The failure that lasts now, if any.</param>
public sealed record FailureState(IReadOnlyCollection<string> Armed, FailureProgress? Progress);
