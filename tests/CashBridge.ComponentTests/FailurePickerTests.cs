using AngleSharp.Dom;
using Bunit;
using CashBridge.Ui;
using CashBridge.Ui.Components;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace CashBridge.ComponentTests;

public sealed class FailurePickerTests : UiTestContext
{
    private static readonly FailureChoice[] Choices =
    [
        new("Jam", "money_off", "Cash jam", "No cash comes out."),
        new("Late", "schedule_send", "Late result", "The report waits."),
        new("Twice", "content_copy", "Duplicate result", "It is reported twice."),
    ];

    private readonly FakeTimeProvider _clock = new();
    private readonly List<string> _actions = [];
    private readonly HashSet<string> _armed = [];
    private FailureProgress? _progress;

    public FailurePickerTests() => Services.AddSingleton<TimeProvider>(_clock);

    [Fact]
    public void Failure_offered_isOneButtonWithNameAndDescription()
    {
        var picker = Picker();

        ButtonsOf(picker).ShouldBe(["Prepare: Cash jam", "Prepare: Late result", "Prepare: Duplicate result"]);
        var button = Button(picker, "Prepare: Cash jam");
        picker.Find("#" + button.GetAttribute("aria-describedby")).TextContent.ShouldBe("No cash comes out.");
        picker.Find("[role=status]").TextContent.Trim().ShouldBeEmpty();
    }

    [Fact]
    public async Task Failure_chosen_isReadyAndCanBeTurnedOff()
    {
        var picker = Picker();

        await Button(picker, "Prepare: Cash jam").ClickAsync();

        _actions.ShouldBe(["clear", "arm Jam"]);
        var status = Text(picker, "[role=status]");
        status.ShouldContain("Ready: Cash jam");
        status.ShouldContain("No cash comes out.");
        status.ShouldContain("It happens once.");
        ButtonsOf(picker).ShouldBe(["Turn off", "Prepare: Late result", "Prepare: Duplicate result"]);
        FocusedElement().ShouldBe(Button(picker, "Turn off").GetAttribute("blazor:elementreference"));

        await Button(picker, "Turn off").ClickAsync();

        _actions[^2..].ShouldBe(["clear", "focus heading"]);
        ButtonsOf(picker).Count.ShouldBe(3);
    }

    [Fact]
    public async Task AnotherFailure_chosen_replacesTheFirst()
    {
        _armed.Add("Jam");
        var picker = Picker();

        await Button(picker, "Prepare: Late result").ClickAsync();

        _armed.ShouldBe(["Late"]);
        Text(picker, "[role=status]").ShouldNotContain("Cash jam");
    }

    [Fact]
    public void SeveralFailures_preparedElsewhere_areAllShown()
    {
        var picker = Picker();
        _armed.UnionWith(["Jam", "Twice"]);

        _clock.Advance(TimeSpan.FromSeconds(1));

        picker.WaitForAssertion(() => ButtonsOf(picker).ShouldBe(["Turn off", "Prepare: Late result"]));
        var status = Text(picker, "[role=status]");
        status.ShouldContain("Ready: Cash jam");
        status.ShouldContain("Ready: Duplicate result");
    }

    // A new choice would bring the connection back in the middle of the demonstration.
    [Fact]
    public async Task Failure_inProgress_canOnlyBeEnded()
    {
        _progress = Progress(_clock.GetUtcNow().AddSeconds(72));
        var picker = Picker();

        ButtonsOf(picker).ShouldBe(["Send the result now"]);
        Text(picker, "[role=status]").ShouldContain("The result waits");

        await Button(picker, "Send the result now").ClickAsync();
        _actions.ShouldBe(["clear", "focus heading"]);
    }

    [Fact]
    public async Task Failure_begunAfterTheLastRefresh_isNotEndedByAChoice()
    {
        var picker = Picker();
        _progress = Progress(null);

        await Button(picker, "Prepare: Cash jam").ClickAsync();

        _actions.ShouldBeEmpty();
        ButtonsOf(picker).ShouldBe(["Send the result now"]);
    }

    // The button disappears. Somebody who works elsewhere on the page must not lose the place.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Failure_endedByItself_movesTheFocusOnlyFromItsButton(bool hasFocus)
    {
        JSInterop.SetupModule("./_content/CashBridge.Ui/Components/FailurePicker.razor.js").Setup<bool>("hasFocus", _ => true).SetResult(hasFocus);
        _progress = Progress(null);
        var picker = Picker();
        _progress = null;

        _clock.Advance(TimeSpan.FromSeconds(1));

        picker.WaitForAssertion(() => ButtonsOf(picker).Count.ShouldBe(3));
        _actions.ShouldBe(hasFocus ? ["focus heading"] : []);
    }

    [Fact]
    public void Countdown_displayed_isNotAnnouncedEverySecond()
    {
        _progress = Progress(_clock.GetUtcNow().AddSeconds(72));

        var picker = Picker();

        picker.Find("[role=timer]").TextContent.ShouldBe("1:12");
        picker.FindAll("[role=status] [role=timer]").ShouldBeEmpty();
    }

    private static FailureProgress Progress(DateTimeOffset? until) =>
        new("schedule_send", "The result waits", "The cash is out.", "Send the result now", until);

    private static List<string> ButtonsOf(IRenderedComponent<FailurePicker> picker) => [.. picker.FindAll("button").Select(NameOf)];

    private static IElement Button(IRenderedComponent<FailurePicker> picker, string name) =>
        picker.FindAll("button").Single(button => NameOf(button) == name);

    private static string NameOf(IElement button) => button.GetAttribute("aria-label") ?? button.TextContent.Trim();

    private static string Text(IRenderedComponent<FailurePicker> picker, string selector) => picker.Find(selector).TextContent;

    private string FocusedElement() =>
        ((ElementReference)JSInterop.Invocations["Blazor._internal.domWrapper.focus"][^1].Arguments[0]!).Id;

    private IRenderedComponent<FailurePicker> Picker() => Render<FailurePicker>(parameters => parameters
        .Add(picker => picker.Choices, Choices)
        .Add(picker => picker.OnceText, "It happens once.")
        .Add(picker => picker.Read, () => new FailureState([.. _armed], _progress))
        .Add(picker => picker.Arm, name =>
        {
            _actions.Add("arm " + name);
            _armed.Add(name);
        })
        .Add(picker => picker.Clear, () =>
        {
            _actions.Add("clear");
            _armed.Clear();
            _progress = null;
        })
        .Add(picker => picker.OnEnded, () => _actions.Add("focus heading")));
}
