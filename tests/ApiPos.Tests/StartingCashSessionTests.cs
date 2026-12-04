using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Api.Middlewares;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace ApiPos.Tests;

/// <summary>
/// Starting Cash belongs to no Module. The cash gate sits on the Sales Processing page, so a cashier
/// granted only Sales Processing must still be able to check and record today's starting cash.
/// It used to require Order Management, so such a cashier got "Could not check today's starting cash."
/// </summary>
public class StartingCashSessionTests
{
    /// <summary>A Portal that grants the session only the given Modules.</summary>
    private sealed class FakePortal(params string[] granted) : HttpMessageHandler, IHttpClientFactory
    {
        public List<string> Asked { get; } = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            var module = body.GetProperty("module").GetString()!;
            Asked.Add(module);
            if (!granted.Contains(module)) return new HttpResponseMessage(HttpStatusCode.Forbidden);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    active = true,
                    user_id = "portal-cashier-7",
                    system = "POS",
                    module,
                    staff = new { name = "Ana Cruz", username = "ana", email = "ana@example.test", role = "Cashier" },
                }),
            };
        }
    }

    private static async Task<(bool Reached, int Status, CurrentUserContext? User)> SendAsync(FakePortal portal, string method, string path)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PORTAL_URL"] = "https://portal.test",
            ["PORTAL_SYSTEM_SECRET"] = "secret",
        }).Build();
        var reached = false;
        var middleware = new PortalSessionMiddleware(_ => { reached = true; return Task.CompletedTask; },
            portal, configuration, NullLogger.For<PortalSessionMiddleware>());
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.Headers.Cookie = "pos_session=handle-1";
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);

        return (reached, context.Response.StatusCode, context.Items["CurrentUser"] as CurrentUserContext);
    }

    [Theory]
    [InlineData("GET", "/api-pos/starting-cash/today")]
    [InlineData("POST", "/api-pos/starting-cash")]
    [InlineData("POST", "/api-pos/starting-cash/end-shift")]
    public async Task A_cashier_with_only_Sales_Processing_reaches_starting_cash(string method, string path)
    {
        var portal = new FakePortal("Sales Processing");

        var (reached, _, user) = await SendAsync(portal, method, path);

        Assert.True(reached);
        Assert.Equal("Cashier", user?.Role);
    }

    [Fact]
    public async Task A_cashier_with_only_Order_Management_still_reaches_starting_cash()
    {
        var (reached, _, _) = await SendAsync(new FakePortal("Order Management"), "GET", "/api-pos/starting-cash/today");

        Assert.True(reached);
    }

    [Fact]
    public async Task A_session_with_neither_Module_is_refused()
    {
        var portal = new FakePortal("Stock Management");

        var (reached, status, _) = await SendAsync(portal, "GET", "/api-pos/starting-cash/today");

        Assert.False(reached);
        Assert.Equal(403, status);
        Assert.Equal(["Sales Processing", "Order Management"], portal.Asked);
    }

    [Fact]
    public async Task Other_Order_Management_routes_still_need_Order_Management()
    {
        var (reached, status, _) = await SendAsync(new FakePortal("Sales Processing"), "GET", "/api-pos/refunds");

        Assert.False(reached);
        Assert.Equal(403, status);
    }
}
