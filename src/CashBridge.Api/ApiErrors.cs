using System.Globalization;
using CashBridge.SharedKernel.Http;
using Npgsql;

namespace CashBridge.Api;

/// <summary>Gives every error the same shape: ProblemDetails with a stable <c>code</c>, also when ASP.NET Core refuses a request.</summary>
internal static class ApiErrors
{
    public static IServiceCollection AddApiErrors(this IServiceCollection services)
    {
        services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
            context.ProblemDetails.Extensions.TryAdd(ErrorHttpExtensions.CodeKey, CodeFor(context.ProblemDetails.Status)));

        // Without it, an invalid body gives 400 without a code in Production and an exception in Development.
        services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);

        // A missing or null field is an invalid request, not a default value.
        services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.RespectNullableAnnotations = true;
            options.SerializerOptions.RespectRequiredConstructorParameters = true;
        });

        return services;
    }

    public static IApplicationBuilder UseApiErrors(this IApplicationBuilder app) => app
        .UseExceptionHandler(new ExceptionHandlerOptions
        {
            StatusCodeSelector = exception => StatusOfMistake(exception) ?? StatusCodes.Status500InternalServerError,

            // A mistake of a client is not an error of the platform.
            SuppressDiagnosticsCallback = context => StatusOfMistake(context.Exception) is not null,
        })
        .UseStatusCodePages();

    /// <summary>Returns null when the platform is to blame, not the client.</summary>
    private static int? StatusOfMistake(Exception? exception) => exception switch
    {
        null => null,
        BadHttpRequestException refused => refused.StatusCode,
        // The database cannot keep the character U+0000, so no correct client sends it.
        PostgresException { SqlState: PostgresErrorCodes.CharacterNotInRepertoire } => StatusCodes.Status400BadRequest,
        _ => StatusOfMistake(exception.InnerException),
    };

    private static string CodeFor(int? status) => status switch
    {
        StatusCodes.Status400BadRequest => "invalid_request",
        StatusCodes.Status401Unauthorized => "unauthorized",
        StatusCodes.Status403Forbidden => "forbidden",
        StatusCodes.Status404NotFound => "not_found",
        StatusCodes.Status405MethodNotAllowed => "method_not_allowed",
        StatusCodes.Status413PayloadTooLarge => "request_too_large",
        StatusCodes.Status415UnsupportedMediaType => "unsupported_media_type",
        StatusCodes.Status429TooManyRequests => "too_many_requests",
        >= StatusCodes.Status500InternalServerError or null => "internal_error",
        _ => string.Create(CultureInfo.InvariantCulture, $"http_{status}"),
    };
}
