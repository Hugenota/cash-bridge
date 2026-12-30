extern alias BackOffice;

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using AngleSharp.Dom;
using BackOffice::CashBridge.BackOffice.Cases;
using BackOffice::CashBridge.BackOffice.Components;
using BackOffice::CashBridge.BackOffice.Identity;
using BackOffice::CashBridge.BackOffice.Platform;
using Bunit;
using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace CashBridge.IntegrationTests.BackOffice;

/// <summary>Opens the live screens of a signed-in employee. The API is a stub that answers with <see cref="Rows"/>.</summary>
public abstract class TransactionScreenTest : IAsyncDisposable
{
    protected const string Atm = "019b6a00-0000-7000-8000-000000000001";
    protected const string SecondAtm = "019b6a00-0000-7000-8000-000000000002";
    protected const string Operator = "019b6a00-0000-7000-8000-00000000000b";
    protected const string Bank = "019b6a00-0000-7000-8000-00000000000a";
    protected const string Employee = "7";
    protected const string First = "019b6a4f-7c21-7d3e-9a10-5b2f6c8e4d17";
    protected const string Second = "019b6a4b-90d4-7d3e-9a10-5b2f6c8e4d18";

    private readonly CultureInfo _culture = CultureInfo.CurrentCulture;
    private readonly CultureInfo _uiCulture = CultureInfo.CurrentUICulture;
    private readonly BunitContext _browser = new();

    protected TransactionScreenTest(string role = "Operations")
    {
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
        var sessions = new StaffSessions(Clock);
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", Employee), new Claim("name", "olga"), new Claim("role", role)], "test", "name", "role"));
        var ticket = new AuthenticationTicket(user, new AuthenticationProperties { ExpiresUtc = Clock.GetUtcNow().AddHours(8) }, "test");
        ticket.Properties.StoreTokens(
        [
            new() { Name = "access_token", Value = "a" }, new() { Name = "refresh_token", Value = "r" },
            new() { Name = "expires_at", Value = Clock.GetUtcNow().AddHours(8).ToString("o") },
        ]);
        sessions.StoreAsync(ticket).GetAwaiter().GetResult();

        var services = _browser.Services;
        services.AddSingleton<TimeProvider>(Clock);
        services.AddCashBridgeUi();
        services.AddSingleton(sessions);
        services.AddSingleton<SessionWatch>();
        services.AddSingleton(new PlatformOptions(new Uri("https://api.internal/"), new Uri("https://cashbridge.test/"), "s"));
        services.AddSingleton<AccessTokens>();
        services.AddScoped<AdminApi>();
        services.AddScoped<OpenCases>();
        services.AddHttpClient(AdminApi.HttpClientName, http => http.BaseAddress = new Uri("https://api.internal/"))
            .ConfigurePrimaryHttpMessageHandler(() => new StubHandler(this));
        _browser.AddAuthorization().SetAuthorized("olga").SetClaims([.. user.Claims]);
        _browser.JSInterop.Mode = JSRuntimeMode.Loose;
        _browser.Renderer.SetRendererInfo(new RendererInfo("Server", isInteractive: true));
        BunitContext.DefaultWaitTimeout = TimeSpan.FromSeconds(10);
    }

    private protected FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 30, 12, 4, 41, TimeSpan.Zero));

    /// <summary>What the API has, from the newest.</summary>
    private protected List<Dictionary<string, object?>> Rows { get; } = [];

    protected int? Total { get; set; }

    /// <summary>The API does not answer.</summary>
    protected bool IsDown { get; set; }

    protected bool HasNoCounts { get; set; }

    /// <summary>The cases, open and closed. A list has all of them, because the API filters.</summary>
    private protected List<Dictionary<string, object?>> Cases { get; } = [];

    /// <summary>Answers a step of a person. Null as long as the test expects none.</summary>
    private protected Func<Step, HttpResponseMessage>? OnStep { get; set; }

    private protected ConcurrentQueue<Step> Steps { get; } = [];

    /// <summary>The only address that does not work.</summary>
    private protected string? BrokenPath { get; set; }

    private protected ConcurrentQueue<string> Requests { get; } = [];

    private protected IRenderedComponent<Routes> Screen { get; private set; } = null!;

    protected string Path => new Uri(Navigation.Uri).PathAndQuery;

    private protected BunitJSInterop JavaScript => _browser.JSInterop;

    /// <summary>The last request for the list.</summary>
    private protected string ListRequest => Requests.Last(path => path.StartsWith("/admin/transactions?", StringComparison.Ordinal));

    private NavigationManager Navigation => _browser.Services.GetRequiredService<NavigationManager>();

    public async ValueTask DisposeAsync()
    {
        await _browser.DisposeAsync();
        (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (_culture, _uiCulture);
        GC.SuppressFinalize(this);
    }

    private protected static Dictionary<string, object?> Money(long minorUnits, string currency = "PLN") =>
        new() { ["minorUnits"] = minorUnits, ["currency"] = currency };

    /// <summary>Adds a withdrawal of 500 zl that began at 12:00:03. The history is only in the details.</summary>
    private protected Dictionary<string, object?> Add(string id, string status, params object[] history)
    {
        var row = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["status"] = status,
            ["amount"] = Money(50_000),
            ["dispensedAmount"] = null,
            ["deviceId"] = Atm,
            ["providerId"] = Bank,
            ["createdAt"] = "2026-12-30T12:00:03Z",
            ["providerAttempts"] = 0,
            ["history"] = history,
        };
        Rows.Add(row);

        return row;
    }

    private protected static object Event(string name, string to, string actor, string time, long? amount = null, string? reason = null) => new
    {
        sequence = 1,
        name,
        from = to,
        to,
        actor,
        occurredAt = $"2026-12-30T{time}Z",
        amount = amount is { } value ? Money(value) : null,
        reason,
    };

    private protected void Open(string path)
    {
        Navigation.NavigateTo(path);
        Screen = _browser.Render<Routes>();
    }

    private protected void See(string text) => Screen.WaitForAssertion(() => TextOf("main").ShouldContain(text));

    private protected void SeeNo(string text) => Screen.WaitForAssertion(() => TextOf("main").ShouldNotContain(text));

    private protected string TextOf(string selector) => TextOf(Screen.Find(selector));

    /// <summary>What a person reads: the texts of all elements with single spaces between them, without names of icons.</summary>
    private protected static string TextOf(IElement element) => string.Join(' ', element.Descendants<IText>()
        .Where(text => text.ParentElement?.ClassList.Contains("rzi") != true)
        .SelectMany(text => text.Data.Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)))
        .Replace(" .", ".", StringComparison.Ordinal).Replace(" ,", ",", StringComparison.Ordinal);

    private protected Task PressAsync(string name) => Screen.FindAll("main button")
        .First(button => button.GetAttribute("aria-label") == name || button.TextContent.Contains(name, StringComparison.Ordinal)).ClickAsync();

    private protected Task GoAsync(string path) => Screen.InvokeAsync(() => Navigation.NavigateTo(path));

    /// <summary>Lets the screen refresh itself.</summary>
    private protected void WaitTenSeconds() => Clock.AdvanceAndSettle(TimeSpan.FromSeconds(10));

    private object? Answer(string path) => path switch
    {
        "/admin/devices" => new[]
        {
            new { id = Atm, operatorId = Operator, address = "1 Sample Street, Warsaw" },
            new { id = SecondAtm, operatorId = Operator, address = "14 Long Street, <b>Krakow</b>" },
        },
        "/admin/participants" => new[]
        {
            new { id = Operator, name = "Demo operator", type = "Operator", clientId = (string?)null },
            new { id = Bank, name = "Demo Bank", type = "Provider", clientId = (string?)"demo-bank" },
        },
        "/admin/transactions" => new { items = Rows, total = Total ?? Rows.Count },
        "/admin/transactions/counts" => HasNoCounts ? null : new
        {
            counts = new Dictionary<string, int>
            {
                ["Completed"] = 1200,
                ["SettledManually"] = 3,
                ["DispenseUnknown"] = 1,
                ["ReconciliationRequired"] = 2,
                ["Expired"] = 4,
                ["Dispensing"] = 5,
                ["SomethingNew"] = 1,
            },
        },
        "/admin/cases" => new { items = Cases, total = Cases.Count },
        _ when path.StartsWith("/admin/cases/", StringComparison.Ordinal) =>
            Cases.FirstOrDefault(found => path.EndsWith((string)found["id"]!, StringComparison.Ordinal)),
        _ => Rows.FirstOrDefault(row => path.EndsWith((string)row["id"]!, StringComparison.Ordinal)),
    };

    private protected sealed record Step(string Name, JsonElement Body, string Key);

    private sealed class StubHandler(TransactionScreenTest test) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            test.Requests.Enqueue(request.RequestUri!.PathAndQuery);
            if (request.Method == HttpMethod.Post)
            {
                var step = new Step(
                    request.RequestUri.Segments[^1],
                    await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken),
                    request.Headers.GetValues("Idempotency-Key").ShouldHaveSingleItem());
                test.Steps.Enqueue(step);

                return test.OnStep.ShouldNotBeNull()(step);
            }

            if (test.IsDown || request.RequestUri.AbsolutePath == test.BrokenPath)
            {
                throw new HttpRequestException("No connection.");
            }

            return test.Answer(request.RequestUri.AbsolutePath) is { } answer
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(answer) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}
