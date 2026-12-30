using AngleSharp.Dom;
using Bunit;
using CashBridge.Ui.Components;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Radzen;

namespace CashBridge.ComponentTests;

public sealed class SideNavigationLayoutTests : UiTestContext
{
    [Fact]
    public void AnyScreen_displayed_statesThatFundsAreSimulated()
    {
        var layout = Layout();

        layout.FindAll("[role=note]").ShouldHaveSingleItem().TextContent.ShouldContain("Demo version. Funds are simulated.");
        layout.Find("main #content").TextContent.ShouldBe("Screen");
    }

    // The browser opens and closes the menu, so it works also before the page is live and returns the focus by itself.
    [Fact]
    public void NarrowWindow_menuButtons_controlTheNavigation()
    {
        var layout = Layout();

        var menu = layout.Find("[popover]");
        menu.QuerySelectorAll(".side-navigation a").Length.ShouldBe(2);
        var open = layout.Find("header button");
        open.GetAttribute("aria-label").ShouldBe("Open menu");
        open.GetAttribute("popovertarget").ShouldBe(menu.Id);
        var close = menu.QuerySelector("button[aria-label='Close menu']")!;
        close.GetAttribute("popovertarget").ShouldBe(menu.Id);
        close.GetAttribute("popovertargetaction").ShouldBe("hide");
    }

    [Fact]
    public void Navigation_displayed_marksOnlyTheCurrentPage()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo("transactions/1");

        var current = Layout().FindAll("nav a[aria-current=page]").ShouldHaveSingleItem();

        current.TextContent.Trim().ShouldEndWith("Transactions");
        current.QuerySelector(".rzi")!.GetAttribute("aria-hidden").ShouldBe("true");
    }

    [Fact]
    public void ThemeButton_pressed_changesThemeAndNamesTheOtherOne()
    {
        var themes = Services.GetRequiredService<ThemeService>();
        themes.SetTheme(new ThemeOptions { Theme = "material", TriggerChange = false });
        var layout = Layout();
        IElement Button() => layout.FindAll(".side-settings button").ShouldHaveSingleItem();
        Button().TextContent.ShouldEndWith("Dark theme");

        Button().Click();

        themes.Theme.ShouldBe("material-dark");
        Button().TextContent.ShouldEndWith("Light theme");

        Button().Click();

        themes.Theme.ShouldBe("material");
        Button().TextContent.ShouldEndWith("Dark theme");
    }

    private IRenderedComponent<SideNavigationLayout> Layout() =>
        Render<SideNavigationLayout>(parameters => parameters
            .Add(layout => layout.Title, "CashBridge")
            .Add(layout => layout.Subtitle, "Any application")
            .Add(layout => layout.Navigation, builder =>
            {
                AddItem(builder, "/", "Home", exact: true);
                AddItem(builder, "/transactions", "Transactions", exact: false);
            })
            .AddChildContent("<p id=\"content\">Screen</p>"));

    private static void AddItem(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder, string href, string text, bool exact)
    {
        builder.OpenComponent<SideNavigationItem>(0);
        builder.AddComponentParameter(1, nameof(SideNavigationItem.Href), href);
        builder.AddComponentParameter(2, nameof(SideNavigationItem.Icon), "home");
        builder.AddComponentParameter(3, nameof(SideNavigationItem.Text), text);
        builder.AddComponentParameter(4, nameof(SideNavigationItem.Exact), exact);
        builder.CloseComponent();
    }
}
