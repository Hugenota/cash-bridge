namespace CashBridge.Api;

internal static class ReadableForms
{
    /// <summary>
    /// Reads a form before authentication does, so a form that cannot be read gives 400. Otherwise it would look like an
    /// error of the platform. Parameters with the character U+0000 are refused here as well, before they reach the database.
    /// </summary>
    public static IApplicationBuilder UseReadableForms(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        var request = context.Request;
        var unreadable = request.Query.Any(HasNull);
        if (request.HasFormContentType)
        {
            try
            {
                unreadable |= (await request.ReadFormAsync(context.RequestAborted)).Any(HasNull);
            }
            // Too many or too long fields, an unknown encoding, or a multipart form that ends too early.
            catch (Exception exception) when (
                exception is InvalidDataException or NotSupportedException or IOException and not BadHttpRequestException)
            {
                unreadable = true;
            }
        }

        if (unreadable)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;

            return;
        }

        await next(context);
    });

    private static bool HasNull(KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues> parameter) =>
        parameter.Key.Contains('\0', StringComparison.Ordinal) || parameter.Value.Any(value => value!.Contains('\0', StringComparison.Ordinal));
}
