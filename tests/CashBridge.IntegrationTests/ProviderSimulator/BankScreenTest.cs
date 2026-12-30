extern alias ProviderSimulator;

using System.Globalization;
using Bunit;
using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ProviderSimulator::CashBridge.Simulators.Provider.Components;

namespace CashBridge.IntegrationTests.ProviderSimulator;

/// <summary>Opens the screens of the customer on top of the real bank. Only CashBridge and the browser are played by stubs.</summary>
public abstract class BankScreenTest(PostgresFixture postgres) : BankTest(postgres), IAsyncDisposable
{
    protected static readonly string Qr = QrPrefix + CashBridgeStub.Token;

    private readonly CultureInfo _culture = CultureInfo.CurrentCulture;
    private readonly CultureInfo _uiCulture = CultureInfo.CurrentUICulture;
    private readonly BunitContext _browser = new();

    private protected IRenderedComponent<Routes> Screen { get; private set; } = null!;

    protected Guid Account { get; private set; }

    /// <summary>What the page script answers when the camera is started.</summary>
    protected bool HasCamera { get; set; }

    protected string? TimeZone { get; set; } = "Europe/Warsaw";

    private protected BunitJSModuleInterop Camera { get; private set; } = null!;

    protected string Path => new Uri(Navigation.Uri).PathAndQuery;

    /// <summary>The references of elements that a component gave the focus to.</summary>
    private protected IEnumerable<string> FocusedElements => _browser.JSInterop.Invocations
        .Where(call => call.Identifier == "Blazor._internal.domWrapper.focus")
        .Select(call => ((ElementReference)call.Arguments[0]!).Id);

    private NavigationManager Navigation => _browser.Services.GetRequiredService<NavigationManager>();

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        Account = await OpenAccountAsync(100_000);
        _browser.Services.AddSingleton<TimeProvider>(Clock);
        _browser.Services.AddCashBridgeUi();
        _browser.Services.AddSingleton(Payments);
        _browser.Services.AddSingleton(Prepared);
        _browser.Services.AddSingleton(Bank.Services.GetRequiredService<IConfiguration>());
        _browser.JSInterop.Mode = JSRuntimeMode.Loose;
        _browser.Renderer.SetRendererInfo(new RendererInfo("Server", isInteractive: true));
        BunitContext.DefaultWaitTimeout = TimeSpan.FromSeconds(10);
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        await _browser.DisposeAsync();
        (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (_culture, _uiCulture);
        await DisposeAsync();
        GC.SuppressFinalize(this);
    }

    private protected void Open(string path)
    {
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
        _browser.JSInterop.SetupModule("./Components/WithdrawalList.razor.js").Setup<string?>("getTimeZone").SetResult(TimeZone);
        Camera = _browser.JSInterop.SetupModule("./Components/ScanCamera.razor.js");
        Camera.Mode = JSRuntimeMode.Loose;
        Camera.Setup<bool>("start", _ => true).SetResult(HasCamera);
        Navigation.NavigateTo(path);
        Screen = _browser.Render<Routes>();
    }

    private protected void See(string text) =>
        Screen.WaitForAssertion(() => TextOf("main").ShouldContain(text));

    private protected void SeeHeading(string text) =>
        Screen.WaitForAssertion(() => TextOf("h1").ShouldBe(text));

    /// <summary>The text as the browser displays it, with single spaces. The no-break space of amounts stays.</summary>
    private protected string TextOf(string selector) =>
        string.Join(' ', Screen.Find(selector).TextContent.Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Opens the address of a link, as the browser would.</summary>
    private protected async Task FollowAsync(string text)
    {
        var href = Screen.FindAll("main a").Single(link => link.TextContent.Contains(text, StringComparison.Ordinal)).GetAttribute("href")!;
        await GoAsync(href);
    }

    private protected Task GoAsync(string path) => Screen.InvokeAsync(() => Navigation.NavigateTo(path));

    private protected Task PressAsync(string text) =>
        Screen.FindAll("main button").Single(button => button.TextContent.Trim() == text).ClickAsync();

    private protected async Task PasteAsync(string code)
    {
        await Screen.WaitForElement("#code").ChangeAsync(code);
        // Not awaited, because reading can wait for CashBridge.
        _ = Screen.Find("form").SubmitAsync();
    }

    private protected async Task EnterPinAsync(string pin)
    {
        var field = Screen.FindComponent<Radzen.Blazor.RadzenSecurityCode>();
        await Screen.InvokeAsync(() => field.Instance.ValueChanged.InvokeAsync(pin));
        await Screen.Find("form").SubmitAsync();
    }

    /// <summary>Lets the timers of the screen run once in every second.</summary>
    private protected void Wait(TimeSpan time)
    {
        for (var second = 0; second < time.TotalSeconds; second++)
        {
            Clock.AdvanceAndSettle(TimeSpan.FromSeconds(1));
        }
    }

    /// <summary>
    /// Moves the clock second by second until the condition is met. The work started by a timer needs real time, so the
    /// moment at which its result appears is not known.
    /// </summary>
    private protected async Task PassTimeUntilAsync(Func<bool> condition, string expected)
    {
        for (var second = 0; second < 60; second++)
        {
            if (await Screen.InvokeAsync(condition))
            {
                return;
            }

            Clock.AdvanceAndSettle(TimeSpan.FromSeconds(1));
            await Task.Delay(100, CancellationToken);
        }

        TextOf("main").ShouldContain(expected);
        Assert.Fail($"Not met: {expected}");
    }

    private protected Task SeeLaterAsync(string text) =>
        PassTimeUntilAsync(() => TextOf("main").Contains(text, StringComparison.Ordinal), text);

    /// <summary>For requests, which do not change the screen.</summary>
    private protected static async Task EventuallyAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 200 && !condition(); attempt++)
        {
            await Task.Delay(50, CancellationToken);
        }

        condition().ShouldBeTrue();
    }
}
