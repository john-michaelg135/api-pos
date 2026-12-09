using Api.Middlewares;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace ApiPos.Tests;

/// <summary>Issue #94: POS reads are sent with private, no-store unless the endpoint set its own caching rule.</summary>
public sealed class PrivateNoStoreTests
{
    /// <summary>A response whose OnStarting callbacks run when the test says the response starts.</summary>
    private sealed class StartableResponse : HttpResponseFeature
    {
        private readonly List<(Func<object, Task> Callback, object State)> _starting = [];
        public override void OnStarting(Func<object, Task> callback, object state) => _starting.Add((callback, state));

        public async Task StartAsync()
        {
            for (var i = _starting.Count - 1; i >= 0; i--) await _starting[i].Callback(_starting[i].State);
        }
    }

    private static async Task<string?> CacheControlFor(string method, string path, string? contentType, string? own = null)
    {
        var context = new DefaultHttpContext();
        var response = new StartableResponse();
        context.Features.Set<IHttpResponseFeature>(response);
        context.Request.Method = method;
        context.Request.Path = path;

        var middleware = new PrivateNoStoreMiddleware(ctx =>
        {
            if (contentType is not null) ctx.Response.ContentType = contentType;
            if (own is not null) ctx.Response.Headers.CacheControl = own;
            return Task.CompletedTask;
        });
        await middleware.InvokeAsync(context);
        await response.StartAsync();
        var value = context.Response.Headers.CacheControl.ToString();
        return value.Length == 0 ? null : value;
    }

    [Theory]
    [InlineData("GET", "/api-pos/inventory/stock/all")]
    [InlineData("GET", "/api-pos/order-management/orders/page")]
    [InlineData("HEAD", "/api-pos/stock-requests/open-counts")]
    [InlineData("GET", "/API-POS/locations")]
    public async Task Pos_reads_are_never_kept_by_a_browser_or_proxy(string method, string path)
    {
        Assert.Equal("private, no-store", await CacheControlFor(method, path, "application/json; charset=utf-8"));
    }

    [Fact]
    public async Task Problem_details_are_marked_too()
    {
        Assert.Equal("private, no-store", await CacheControlFor("GET", "/api-pos/locations", "application/problem+json"));
    }

    [Fact]
    public async Task An_endpoint_that_sets_its_own_rule_keeps_it()
    {
        Assert.Equal("public, max-age=3600", await CacheControlFor("GET", "/api-pos/products/1/image", "application/json", "public, max-age=3600"));
    }

    [Theory]
    [InlineData("POST", "/api-pos/inventory/adjustments/losses", "application/json")]
    [InlineData("GET", "/health", "application/json")]
    [InlineData("GET", "/api-pos/products/1/image", "image/webp")]
    [InlineData("GET", "/api-pos/locations", null)]
    public async Task Other_answers_are_left_alone(string method, string path, string? contentType)
    {
        Assert.Null(await CacheControlFor(method, path, contentType));
    }
}
