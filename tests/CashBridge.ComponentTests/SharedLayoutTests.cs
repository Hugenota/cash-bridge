using Bunit;
using CashBridge.Ui;
using CashBridge.Ui.Components;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Radzen;

namespace CashBridge.ComponentTests;

public sealed class SharedLayoutTests : UiTestContext
{
    [Theory]
    [InlineData("en", "Demo version. Funds are simulated.")]
    [InlineData("pl", "Wersja demonstracyjna. \u015arodki s\u0105 symulowane.")]
    public void AnyScreen_displayed_statesThatFundsAreSimulated(string language, string expected)
    {
        UseLanguage(language);

        var layout = Render<UiLayout>(parameters => parameters
            .Add(shared => shared.Title, "Any application")
            .AddChildContent("<p id=\"content\">Screen</p>"));

        layout.Find("[role=note]").TextContent.ShouldContain(expected);
        layout.Find("header").TextContent.ShouldContain("Any application");
        layout.Find("main #content").TextContent.ShouldBe("Screen");
    }

    [Fact]
    public void PageWithBackLink_displayed_hasItInTheHeader()
    {
        var layout = Render<UiLayout>(parameters => parameters
            .Add(shared => shared.Title, "Any application")
            .Add(shared => shared.HeaderStart, "<a id=\"back\" href=\"/\">Back</a>"));

        layout.Find("header #back").NextElementSibling!.TextContent.ShouldBe("Any application");
    }

    [Theory]
    [InlineData(Variant.Filled, "rz-variant-filled")]
    [InlineData(Variant.Outlined, "rz-variant-outlined")]
    public void ButtonLink_displayed_looksLikeButtonOfItsVariant(Variant variant, string expectedClass)
    {
        var link = Render<ButtonLink>(parameters => parameters
            .Add(button => button.Href, "/scan")
            .Add(button => button.Variant, variant)
            .AddChildContent("Next")).Find("a[href='/scan']");

        link.ClassList.ShouldContain(expectedClass);
    }

    [Fact]
    public void TextWithMarkup_displayed_staysText()
    {
        var layout = Render<UiLayout>(parameters => parameters.Add(shared => shared.Title, "<script>alert(1)</script>"));

        layout.FindAll("script").ShouldBeEmpty();
        layout.Find("header").TextContent.ShouldContain("<script>alert(1)</script>");
    }

    [Fact]
    public void LanguageSwitch_displayed_marksCurrentLanguage()
    {
        UseLanguage("pl");

        Render<LanguageSwitch>().Find("[aria-current=true]").TextContent.Trim().ShouldBe("PL");
    }

    [Fact]
    public void LanguageSwitch_afterNavigation_returnsToTheNewPage()
    {
        var languageSwitch = Render<LanguageSwitch>();

        Services.GetRequiredService<NavigationManager>().NavigateTo("transactions?page=2&sort=date");

        languageSwitch.Find("a[lang=pl]").GetAttribute("href")
            .ShouldBe("/language?culture=pl&returnUrl=%2Ftransactions%3Fpage%3D2%26sort%3Ddate");
    }

    // Radzen drops the contrast styles when only the theme name changes, and that also breaks the running page.
    [Fact]
    public async Task DarkTheme_chosen_keepsContrastStylesAndIsRemembered()
    {
        var page = Render<ThemeStyles>(parameters => parameters.Add(styles => styles.Theme, "material"));

        await page.InvokeAsync(() => Services.GetRequiredService<ThemeService>().SetTheme("material-dark"));

        page.Find("link:last-of-type").GetAttribute("href").ShouldBe("_content/CashBridge.Ui/tokens-dark.css");
        JSInterop.Invocations["Radzen.setTheme"].ShouldHaveSingleItem()
            .Arguments[1].ShouldBeOfType<string>().ShouldContain("material-dark-wcag.css");
        JSInterop.Invocations["Radzen.setCookie"].ShouldHaveSingleItem()
            .Arguments[0].ShouldBeOfType<string>().ShouldStartWith("CashBridge.Theme=material-dark;");
    }

    [Theory]
    [InlineData(null, "material")]
    [InlineData("material", "material")]
    [InlineData("material-dark", "material-dark")]
    [InlineData("../../evil", "material")]
    public void ThemeCookie_read_acceptsOnlyKnownThemes(string? cookie, string expected) =>
        UiTheme.FromCookie(cookie).ShouldBe(expected);
}
