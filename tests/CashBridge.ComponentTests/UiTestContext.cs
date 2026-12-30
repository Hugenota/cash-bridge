using System.Globalization;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.ComponentTests;

/// <summary>Renders components with the services that the applications register, in their only language.</summary>
public abstract class UiTestContext : BunitContext
{
    private readonly CultureInfo _culture = CultureInfo.CurrentCulture;
    private readonly CultureInfo _uiCulture = CultureInfo.CurrentUICulture;

    protected UiTestContext()
    {
        Services.AddCashBridgeUi();
        JSInterop.Mode = JSRuntimeMode.Loose;
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
    }

    protected override void Dispose(bool disposing)
    {
        CultureInfo.CurrentCulture = _culture;
        CultureInfo.CurrentUICulture = _uiCulture;
        base.Dispose(disposing);
    }
}
