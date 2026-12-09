namespace Api.Middlewares;

/// <summary>
/// Issue #94: POS reads are per person, per branch and change with every sale, so no browser, proxy or CDN may keep
/// a copy. Every JSON answer to a GET or HEAD under <c>/api-pos</c> that sets no <c>Cache-Control</c> of its own is
/// sent with <c>private, no-store</c>. web-pos keeps the only copy, in the tab's memory, for at most its display
/// age (web-pos <c>lib/revisit-cache.ts</c>), and asks this API again on every revisit. A controller that sets its
/// own header (an image, say) keeps it.
/// </summary>
public sealed class PrivateNoStoreMiddleware(RequestDelegate next)
{
    public const string Value = "private, no-store";

    public Task InvokeAsync(HttpContext context)
    {
        if (Applies(context.Request))
        {
            context.Response.OnStarting(() =>
            {
                Apply(context.Response);
                return Task.CompletedTask;
            });
        }

        return next(context);
    }

    /// <summary>A read of POS data: GET or HEAD under /api-pos.</summary>
    public static bool Applies(HttpRequest request) =>
        (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
        && request.Path.StartsWithSegments("/api-pos", StringComparison.OrdinalIgnoreCase);

    /// <summary>Marks a JSON answer that has no caching rule of its own.</summary>
    public static void Apply(HttpResponse response)
    {
        if (!string.IsNullOrEmpty(response.Headers.CacheControl)) return;
        var type = response.ContentType;
        if (type is null || !type.Contains("json", StringComparison.OrdinalIgnoreCase)) return;
        response.Headers.CacheControl = Value;
    }
}
