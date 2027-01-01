extern alias DeviceSimulator;

using System.Globalization;
using AngleSharp.Dom;
using Bunit;
using CashBridge.IntegrationTests.Infrastructure;
using DeviceSimulator::CashBridge.Simulators.Device.Components;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CashBridge.IntegrationTests.DeviceSimulator;

/// <summary>Opens the screen of the ATM on top of the real engine and the real API.</summary>
public abstract class AtmScreenTest(PostgresFixture postgres) : AtmTest(postgres), IAsyncDisposable
{
    protected const string Customer = ".atm";
    protected const string Panel = ".panel";

    private readonly CultureInfo _culture = CultureInfo.CurrentCulture;
    private readonly CultureInfo _uiCulture = CultureInfo.CurrentUICulture;
    private readonly BunitContext _browser = new();

    private protected IRenderedComponent<Routes> Page { get; private set; } = null!;

    private protected BunitJSModuleInterop Focus { get; private set; } = null!;

    /// <summary>The references of elements that a component gave the focus to.</summary>
    private protected IEnumerable<string> FocusCalls => _browser.JSInterop.Invocations
        .Where(call => call.Identifier == "Blazor._internal.domWrapper.focus")
        .Select(call => ((ElementReference)call.Arguments[0]!).Id);

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        await _browser.DisposeAsync();
        (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (_culture, _uiCulture);
        await DisposeAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>The device has to run already.</summary>
    private protected void Open()
    {
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
        _browser.Services.AddSingleton<TimeProvider>(DeviceClock);
        _browser.Services.AddCashBridgeUi();
        _browser.Services.AddSingleton(Atm);
        _browser.Services.AddSingleton(Failures);
        _browser.Services.AddSingleton(GetService<IConfiguration>());
        // Without the messages of bUnit, which repeat everything that a test types.
        _browser.Services.AddSingleton(_ => LoggerFactory.Create(logging => logging
            .AddProvider(Logs).SetMinimumLevel(LogLevel.Trace).AddFilter("Bunit", LogLevel.None)));
        _browser.JSInterop.Mode = JSRuntimeMode.Loose;
        Focus = _browser.JSInterop.SetupModule("./Components/CustomerScreen.razor.js");
        Focus.Mode = JSRuntimeMode.Loose;
        _browser.Renderer.SetRendererInfo(new RendererInfo("Server", isInteractive: true));
        BunitContext.DefaultWaitTimeout = TimeSpan.FromSeconds(10);
        Page = _browser.Render<Routes>();
    }

    private protected async Task OpenRegisteredAsync()
    {
        await StartAsync(withCode: true);
        Open();
    }

    private protected void SeeHeading(string text) => Page.WaitForAssertion(() => TextOf("h1").ShouldBe(text));

    private protected void See(string area, params string[] texts) => Page.WaitForAssertion(() =>
    {
        foreach (var text in texts)
        {
            TextOf(area).ShouldContain(text);
        }
    });

    private protected void DoNotSee(string area, string text) => Page.WaitForAssertion(() => TextOf(area).ShouldNotContain(text));

    /// <summary>The text as the browser displays it, with single spaces. The no-break space of amounts stays.</summary>
    private protected string TextOf(string selector) =>
        string.Join(' ', Page.Find(selector).TextContent.Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));

    private protected List<string> ButtonsOf(string area) =>
        [.. Page.FindAll($"{area} button").Select(button => button.GetAttribute("aria-label") ?? button.TextContent.Trim())];

    private protected IElement ButtonOf(string area, string text) =>
        Page.FindAll($"{area} button").Single(button => (button.GetAttribute("aria-label") ?? button.TextContent.Trim()) == text);

    private protected Task PressAsync(string text, string area = Customer) => ButtonOf(area, text).ClickAsync();

    /// <summary>Lets the timers of the screen run once in every second.</summary>
    private protected void Wait(int seconds)
    {
        for (var second = 0; second < seconds; second++)
        {
            PassTime(TimeSpan.FromSeconds(1));
        }
    }
}
