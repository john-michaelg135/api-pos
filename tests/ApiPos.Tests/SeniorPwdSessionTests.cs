using Api.Middlewares;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace ApiPos.Tests;

/// <summary>
/// The Senior/PWD rule endpoint must go through the Portal session check like every other staff route.
/// It used to be skipped, so the controller never saw a signed-in user and answered "A valid POS session is required."
/// </summary>
public class SeniorPwdSessionTests
{
    private sealed class NoHttpClients : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("No Portal call expected.");
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("PUT")]
    public async Task The_rule_endpoint_is_checked_by_the_Portal_session_middleware(string method)
    {
        var reached = false;
        var middleware = new PortalSessionMiddleware(_ => { reached = true; return Task.CompletedTask; },
            new NoHttpClients(), new ConfigurationBuilder().Build(), NullLogger.For<PortalSessionMiddleware>());
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = "/api-pos/pricing/senior-pwd-discount";
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);

        // No cookie: refused by the middleware itself, which is the step that signs a real session in.
        Assert.False(reached);
        Assert.Equal(401, context.Response.StatusCode);
    }
}
