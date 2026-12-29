extern alias ProviderSimulator;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Bunit;
using CashBridge.IntegrationTests.Infrastructure;
using ProviderSimulator::CashBridge.Simulators.Provider.Components;

namespace CashBridge.IntegrationTests.ProviderSimulator;

public sealed class ScanScreenTests(PostgresFixture postgres) : BankScreenTest(postgres)
{
    [Fact]
    public async Task ValidCode_pasted_asksForConsent()
    {
        Open($"/scan?account={Account}");

        await PasteAsync($"  {Qr}\n");

        See("Confirm only if you are standing at this ATM.");
        Path.ShouldStartWith("/payments/");
    }

    [Fact]
    public async Task CodeInFrontOfCamera_read_turnsCameraOffAndAsksForConsent()
    {
        HasCamera = true;
        Open($"/scan?account={Account}");
        See("Point the camera at the code on the ATM screen.");

        var camera = Screen.FindComponent<ScanCamera>();
        await Screen.InvokeAsync(() => camera.Instance.CodeReadAsync(Qr));

        See("Confirm only if you are standing at this ATM.");
        Camera.Invocations["stop"].ShouldNotBeEmpty();
    }

    [Theory]
    [InlineData("en", "The camera is not available. Paste the code.")]
    [InlineData("pl", "Aparat jest niedost\u0119pny. Wklej kod.")]
    public void Camera_missingOrDenied_leavesPasting(string language, string expected)
    {
        Open($"/scan?account={Account}", language);

        See(expected);
        Screen.FindComponents<ScanCamera>().ShouldBeEmpty();
        Screen.Find("input[name=code]").ShouldNotBeNull();
    }

    // The bank accepts only the configured address, and the application neither opens nor repeats a foreign one.
    [Theory]
    [InlineData("https://example.com/abc")]
    [InlineData("")]
    public async Task ForeignCode_pasted_isExplainedAndNeverSent(string code)
    {
        Open($"/scan?account={Account}");

        await PasteAsync(code);

        See("This is not an ATM withdrawal code. Check that you copied all of it.");
        Screen.Find("[role=alert]").TextContent.ShouldNotContain("example.com");
        Screen.Find("input[name=code]").GetAttribute("value").ShouldBe(code);
        Screen.Find("input[name=code]").GetAttribute("aria-invalid").ShouldBe("true");
        CashBridge.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task ForeignCode_scanned_isNotRepeatedOnTheScreen()
    {
        HasCamera = true;
        Open($"/scan?account={Account}");
        See("Point the camera");
        var camera = Screen.FindComponent<ScanCamera>();

        await Screen.InvokeAsync(() => camera.Instance.CodeReadAsync("https://example.com/abc"));

        See("This is not an ATM withdrawal code.");
        Screen.Markup.ShouldNotContain("example.com");

        await PressAsync("Scan again");
        Screen.WaitForAssertion(() => Screen.FindComponents<ScanCamera>().Count.ShouldBe(1));
    }

    [Theory]
    [InlineData("session_not_found", "Nie znamy tego kodu.")]
    [InlineData("session_expired", "Ten kod wygas\u0142.")]
    [InlineData("session_already_claimed", "Ten kod zosta\u0142 ju\u017c u\u017cyty.")]
    [InlineData("too_many_failed_claims", "Za du\u017co b\u0142\u0119dnych kod\u00f3w.")]
    [InlineData("something_new", "Nie uda\u0142o si\u0119 odczyta\u0107 kodu, bo us\u0142uga nie odpowiada.")]
    public async Task Code_refusedByCashBridge_isExplainedWithoutErrorCode(string code, string expected)
    {
        Answer(code);
        Open($"/scan?account={Account}", "pl");

        await PasteAsync(Qr);

        See(expected);
        Screen.Markup.ShouldNotContain(code);
        Screen.Find("[role=alert]").TextContent.ShouldNotContain(CashBridgeStub.Token);
    }

    [Fact]
    public async Task Code_beingRead_showsWaitingAndLeavesNoWayToReadAnother()
    {
        Answer("idempotency_request_in_progress", TimeSpan.FromSeconds(7));
        Open($"/scan?account={Account}");

        await PasteAsync(Qr);

        See("This can take up to a minute.");
        SeeHeading("Reading the code");
        Screen.FindAll("form, video").ShouldBeEmpty();

        Screen.WaitForAssertion(() => CashBridge.CountOf("claim").ShouldBe(1));
        await Task.Delay(100, CancellationToken);
        Clock.Advance(TimeSpan.FromSeconds(7));
        See("Confirm only if you are standing at this ATM.");
    }

    // The code is used up, so the consent must wait on the account even when the customer did not.
    [Fact]
    public async Task Screen_leftWhileReading_keepsPaymentAndDoesNotPullCustomerBack()
    {
        Answer("idempotency_request_in_progress", TimeSpan.FromSeconds(7));
        Open($"/scan?account={Account}");
        await PasteAsync(Qr);
        SeeHeading("Reading the code");
        Screen.WaitForAssertion(() => CashBridge.CountOf("claim").ShouldBe(1));

        await GoAsync($"/?account={Account}");
        await Task.Delay(100, CancellationToken);
        Clock.Advance(TimeSpan.FromSeconds(7));

        Screen.WaitForAssertion(() => CashBridge.CountOf("claim").ShouldBe(2));
        await Task.Delay(300, CancellationToken);
        Clock.Advance(TimeSpan.FromSeconds(3));
        See("Awaiting consent");
        Path.ShouldStartWith("/?");
    }

    private void Answer(string code, TimeSpan? retryAfter = null)
    {
        var answer = new HttpResponseMessage(HttpStatusCode.Conflict) { Content = JsonContent.Create(new { status = 409, code }) };
        answer.Headers.RetryAfter = retryAfter is { } time ? new RetryConditionHeaderValue(time) : null;
        CashBridge.OtherAnswers["claim"] = new([answer]);
    }
}
