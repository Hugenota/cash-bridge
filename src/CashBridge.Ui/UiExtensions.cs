using System.Globalization;
using CashBridge.Ui;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Radzen;

// The namespace of the extended types, so that hosts need no extra using.
namespace Microsoft.Extensions.DependencyInjection;

public static class UiExtensions
{
    /// <summary>Registers what the shared components need: Radzen, texts and the choice of the theme.</summary>
    public static IServiceCollection AddCashBridgeUi(this IServiceCollection services)
    {
        services.AddRadzenComponents();
        services.AddRadzenCookieThemeService(options => options.Name = UiTheme.CookieName);
        services.AddLocalization();
        services.TryAddSingleton(TimeProvider.System);
        // Below this level SignalR logs everything that people type on a page, also a PIN and codes. A setting for a wider
        // category does not turn it on.
        services.AddLogging(logging => logging.AddFilter("Microsoft.AspNetCore.SignalR.Internal", LogLevel.Information));
        // English everywhere, whatever the browser or the server prefers. It also gives the format of amounts and dates.
        // Calendars start on Monday, as is usual where the banks and ATMs are.
        var culture = new CultureInfo("en") { DateTimeFormat = { FirstDayOfWeek = DayOfWeek.Monday } };
        services.Configure<RequestLocalizationOptions>(options =>
        {
            options.DefaultRequestCulture = new RequestCulture(culture);
            options.SupportedCultures = options.SupportedUICultures = [culture];
            options.RequestCultureProviders.Clear();
        });

        return services;
    }

    /// <summary>
    /// Sets the language and adds the content security policy. Call it before all other middleware, so that error
    /// pages are covered too.
    /// </summary>
    /// <param name="app">The application.</param>
    /// <param name="formTarget">Another address that a form may lead to, also through a redirect.</param>
    public static WebApplication UseCashBridgeUi(this WebApplication app, Uri? formTarget = null)
    {
        var allowDevelopmentTools = app.Environment.IsDevelopment();

        app.UseRequestLocalization();
        app.Use((context, next) => ContentSecurityPolicy.AddAsync(context, next, formTarget, allowDevelopmentTools));

        return app;
    }
}
