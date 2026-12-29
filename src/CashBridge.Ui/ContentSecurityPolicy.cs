using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;

namespace CashBridge.Ui;

/// <summary>
/// The browser runs only scripts served by the application, so injected markup stays harmless even if some text was
/// displayed without encoding.
/// </summary>
internal static class ContentSecurityPolicy
{
    private static readonly object NonceKey = new();

    /// <summary>A random value for the one inline script of a page, the import map. It is new in every response.</summary>
    public static string GetNonce(HttpContext context)
    {
        if (context.Items[NonceKey] is not string nonce)
        {
            context.Items[NonceKey] = nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        }

        return nonce;
    }

    public static Task AddAsync(HttpContext context, RequestDelegate next, bool allowDevelopmentTools)
    {
        // Set when the response starts, because the exception handler removes headers that were set earlier.
        context.Response.OnStarting(() =>
        {
            context.Response.Headers.ContentSecurityPolicy = Build(GetNonce(context), allowDevelopmentTools);

            return Task.CompletedTask;
        });

        return next(context);
    }

    private static string Build(string nonce, bool allowDevelopmentTools)
    {
        // Hot reload and Visual Studio load a script from another local port.
        var (toolScripts, toolConnections) = allowDevelopmentTools
            ? (" http://localhost:*", " http://localhost:* ws://localhost:* wss://localhost:*")
            : (string.Empty, string.Empty);

        // Radzen sets inline styles, so they have to be allowed.
        return "default-src 'self'; " +
            $"script-src 'self' 'nonce-{nonce}'{toolScripts}; " +
            $"connect-src 'self'{toolConnections}; " +
            "style-src 'self' 'unsafe-inline'; " +
            "img-src 'self' data:; " +
            "object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'self'";
    }
}
