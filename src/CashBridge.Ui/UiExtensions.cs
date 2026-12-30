using System.Text;
using CashBridge.Ui;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Radzen;

// The namespace of the extended types, so that hosts need no extra using.
namespace Microsoft.Extensions.DependencyInjection;

public static class UiExtensions
{
    /// <summary>Registers what the shared components need: Radzen, translations and the choice of language and theme.</summary>
    public static IServiceCollection AddCashBridgeUi(this IServiceCollection services)
    {
        services.AddRadzenComponents();
        services.AddRadzenCookieThemeService(options => options.Name = UiTheme.CookieName);
        services.AddLocalization();
        services.TryAddSingleton(TimeProvider.System);
        // Below this level SignalR logs everything that people type on a page, also a PIN and codes. A setting for a wider
        // category does not turn it on.
        services.AddLogging(logging => logging.AddFilter("Microsoft.AspNetCore.SignalR.Internal", LogLevel.Information));
        services.Configure<RequestLocalizationOptions>(options => options
            .SetDefaultCulture(UiLanguages.All[0])
            .AddSupportedCultures(UiLanguages.All)
            .AddSupportedUICultures(UiLanguages.All));

        return services;
    }

    /// <summary>
    /// Adds the language choice and the content security policy. Call it before all other middleware, so that error
    /// pages are covered too.
    /// </summary>
    /// <param name="app">The application.</param>
    /// <param name="formTarget">Another address that a form may lead to, also through a redirect.</param>
    public static WebApplication UseCashBridgeUi(this WebApplication app, Uri? formTarget = null)
    {
        var allowDevelopmentTools = app.Environment.IsDevelopment();

        app.UseRequestLocalization();
        app.Use((context, next) => ContentSecurityPolicy.AddAsync(context, next, formTarget, allowDevelopmentTools));

        // A running circuit cannot change its language, so the choice is stored in a cookie and the page is loaded again.
        app.MapGet(UiLanguages.SwitchPath, SwitchLanguage).AllowAnonymous();

        return app;
    }

    private static Results<RedirectHttpResult, BadRequest> SwitchLanguage(HttpContext context, string culture, string? returnUrl)
    {
        if (!UiLanguages.All.Contains(culture))
        {
            return TypedResults.BadRequest();
        }

        context.Response.Cookies.Append(
            CookieRequestCultureProvider.DefaultCookieName,
            CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)),
            new CookieOptions
            {
                MaxAge = TimeSpan.FromDays(365),
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = context.Request.IsHttps,
            });

        // Only a local address is allowed, otherwise a crafted link could send the user to a foreign site. The switch
        // encodes other characters, and a header cannot carry them.
        var isSafe = RedirectHttpResult.IsLocalUrl(returnUrl) && Ascii.IsValid(returnUrl);

        return TypedResults.Redirect(isSafe ? returnUrl! : "/");
    }
}
