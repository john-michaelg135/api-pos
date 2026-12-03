using System.Net;
using Api.Controllers;
using Api.Middlewares;
using Applications.Interfaces;
using Applications.Services;
using Applications.Services;
using Domains.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;

namespace ApiPos.Tests;

/// <summary>Tickets #15 and #29: a manager's PIN is issued (once) or replaced only after their account password is confirmed.</summary>
public sealed class ManagerPinRevealTests
{
    private static CurrentUserContext Manager()
    {
        var manager = PosHarness.Staff("portal-user-42", "Mira Reyes", "Manager", 8);
        manager.Email = "mira@example.test";
        return manager;
    }

    private sealed class FakeVerifier(PasswordCheckResult result) : IAccountPasswordVerifier
    {
        public List<(string Email, string Password)> Calls { get; } = [];

        public Task<PasswordCheckResult> VerifyAsync(string email, string password, CancellationToken cancellationToken)
        {
            Calls.Add((email, password));
            return Task.FromResult(result);
        }
    }

    private static PosUserPinController Controller(PosHarness pos, IAccountPasswordVerifier verifier, IMemoryCache? cache = null) =>
        new(pos.Db, verifier, cache ?? new MemoryCache(new MemoryCacheOptions()))
        {
            ControllerContext = new ControllerContext { HttpContext = pos.Accessor.HttpContext! },
        };

    private static int StatusOf(IActionResult result) => result switch
    {
        ObjectResult objectResult => objectResult.StatusCode ?? 200,
        StatusCodeResult statusResult => statusResult.StatusCode,
        _ => throw new InvalidOperationException(result.GetType().Name),
    };

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task An_empty_password_is_refused_without_a_check(string? password)
    {
        using var pos = new PosHarness();
        pos.SignIn(Manager());
        var verifier = new FakeVerifier(PasswordCheckResult.Verified);

        var result = await Controller(pos, verifier).RevealUserPin(new RevealPinRequest(password), default);

        Assert.Equal(400, StatusOf(result));
        Assert.Empty(verifier.Calls);
        Assert.Empty(pos.Db.PosUserPins);
    }

    private static string Json(IActionResult result) =>
        System.Text.Json.JsonSerializer.Serialize(Assert.IsAssignableFrom<ObjectResult>(result).Value);

    private static string? IssuedPin(IActionResult result) =>
        System.Text.Json.JsonDocument.Parse(Json(result)).RootElement.GetProperty("pinCode").GetString();

    private static void SeedPin(PosHarness pos, string authUserId, string pin)
    {
        pos.Db.PosUserPins.Add(new PosUserPin { AuthUserId = authUserId, PinHash = ManagerPins.Hash(pin), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        pos.Db.SaveChanges();
        pos.Db.ChangeTracker.Clear();
    }

    private static PosUserPin StoredPin(PosHarness pos, string authUserId)
    {
        pos.Db.ChangeTracker.Clear();
        return pos.Db.PosUserPins.Single(p => p.AuthUserId == authUserId);
    }

    [Fact]
    public async Task An_incorrect_password_returns_no_pin_and_keeps_the_current_one()
    {
        using var pos = new PosHarness();
        SeedPin(pos, "portal-user-42", "482913");
        var before = StoredPin(pos, "portal-user-42").PinHash;
        pos.SignIn(Manager());

        var result = await Controller(pos, new FakeVerifier(PasswordCheckResult.Incorrect)).RevealUserPin(new RevealPinRequest("wrong", Replace: true), default);

        var refused = Assert.IsType<UnprocessableEntityObjectResult>(result);
        Assert.Contains("Incorrect password. Try again.", System.Text.Json.JsonSerializer.Serialize(refused.Value));
        Assert.Equal(before, StoredPin(pos, "portal-user-42").PinHash);
        Assert.True(ManagerPins.Verify(StoredPin(pos, "portal-user-42"), "482913"));
    }

    [Fact]
    public async Task Unavailable_verification_returns_no_pin()
    {
        using var pos = new PosHarness();
        pos.SignIn(Manager());

        var result = await Controller(pos, new FakeVerifier(PasswordCheckResult.Unavailable)).RevealUserPin(new RevealPinRequest("secret"), default);

        Assert.Equal(503, StatusOf(result));
        Assert.Empty(pos.Db.PosUserPins);
    }

    [Fact]
    public async Task A_first_pin_is_shown_once_works_immediately_and_is_stored_only_as_a_hash()
    {
        using var pos = new PosHarness();
        SeedPin(pos, "portal-user-43", "111222");
        pos.SignIn(Manager());
        var verifier = new FakeVerifier(PasswordCheckResult.Verified);

        var result = await Controller(pos, verifier).RevealUserPin(new RevealPinRequest("secret"), default);

        Assert.IsType<OkObjectResult>(result);
        var pin = IssuedPin(result);
        Assert.Matches("^[0-9]{6}$", pin);
        var stored = StoredPin(pos, "portal-user-42");
        Assert.Null(stored.LegacyPinCode);
        Assert.NotEqual(pin, stored.PinHash);
        Assert.True(ManagerPins.Verify(stored, pin));
        // The response never carries the stored hash.
        Assert.DoesNotContain(stored.PinHash!, Json(result));
        Assert.DoesNotContain("pinHash", Json(result), StringComparison.OrdinalIgnoreCase);
        // The session decides whose password is checked, never the request body.
        Assert.Equal(("mira@example.test", "secret"), Assert.Single(verifier.Calls));
        Assert.Equal("no-store", pos.Accessor.HttpContext!.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public async Task An_existing_pin_cannot_be_read_back()
    {
        using var pos = new PosHarness();
        SeedPin(pos, "portal-user-42", "482913");
        pos.SignIn(Manager());
        var verifier = new FakeVerifier(PasswordCheckResult.Verified);

        var result = await Controller(pos, verifier).RevealUserPin(new RevealPinRequest("secret"), default);

        Assert.Equal(409, StatusOf(result));
        Assert.Contains("pin_exists", Json(result));
        Assert.DoesNotContain("482913", Json(result));
        Assert.Empty(verifier.Calls);
        Assert.True(ManagerPins.Verify(StoredPin(pos, "portal-user-42"), "482913"));
    }

    [Fact]
    public async Task A_confirmed_replacement_shows_the_new_pin_once_and_invalidates_the_old()
    {
        using var pos = new PosHarness();
        SeedPin(pos, "portal-user-42", "482913");
        pos.SignIn(Manager());

        var result = await Controller(pos, new FakeVerifier(PasswordCheckResult.Verified)).RevealUserPin(new RevealPinRequest("secret", Replace: true), default);

        Assert.IsType<OkObjectResult>(result);
        Assert.Contains("\"replaced\":true", Json(result));
        var pin = IssuedPin(result)!;
        var stored = StoredPin(pos, "portal-user-42");
        Assert.True(ManagerPins.Verify(stored, pin));
        if (pin != "482913") Assert.False(ManagerPins.Verify(stored, "482913"));
    }

    [Fact]
    public async Task Demo_accounts_get_the_demo_pin_as_a_hash_with_a_unique_salt()
    {
        using var pos = new PosHarness();
        var hashes = new List<string>();
        foreach (var (id, username) in new[] { ("portal-demo-1", "demo.manager"), ("portal-demo-2", "demo.lead") })
        {
            var demo = PosHarness.Staff(id, username, "Manager", 8);
            demo.Email = $"{username}@example.test";
            demo.Username = username;
            pos.SignIn(demo);

            var result = await Controller(pos, new FakeVerifier(PasswordCheckResult.Verified)).RevealUserPin(new RevealPinRequest("secret"), default);

            Assert.Equal(ManagerPins.DemoPin, IssuedPin(result));
            var stored = StoredPin(pos, id);
            Assert.NotEqual(ManagerPins.DemoPin, stored.PinHash);
            Assert.True(ManagerPins.Verify(stored, ManagerPins.DemoPin));
            hashes.Add(stored.PinHash!);
        }
        // Same PIN, different stored hashes.
        Assert.NotEqual(hashes[0], hashes[1]);
    }

    [Fact]
    public async Task Status_says_only_whether_a_pin_exists()
    {
        using var pos = new PosHarness();
        pos.SignIn(Manager());
        var controller = Controller(pos, new FakeVerifier(PasswordCheckResult.Verified));

        Assert.Contains("\"hasPin\":false", Json(await controller.PinStatus(default)));
        SeedPin(pos, "portal-user-42", "482913");
        var status = await Controller(pos, new FakeVerifier(PasswordCheckResult.Verified)).PinStatus(default);
        Assert.Equal("{\"hasPin\":true}", Json(status));

        var cashier = PosHarness.Staff("portal-cashier-7", "Ana Cruz", "Cashier", 8);
        pos.SignIn(cashier);
        Assert.Equal(403, StatusOf(await Controller(pos, new FakeVerifier(PasswordCheckResult.Verified)).PinStatus(default)));
    }

    [Fact]
    public async Task A_cashier_cannot_reveal_a_pin()
    {
        using var pos = new PosHarness();
        var cashier = PosHarness.Staff("portal-cashier-7", "Ana Cruz", "Cashier", 8);
        cashier.Email = "ana@example.test";
        pos.SignIn(cashier);
        var verifier = new FakeVerifier(PasswordCheckResult.Verified);

        var result = await Controller(pos, verifier).RevealUserPin(new RevealPinRequest("secret"), default);

        Assert.Equal(403, StatusOf(result));
        Assert.Empty(verifier.Calls);
    }

    [Fact]
    public async Task Without_a_session_no_pin_is_returned()
    {
        using var pos = new PosHarness();
        var verifier = new FakeVerifier(PasswordCheckResult.Verified);

        var result = await Controller(pos, verifier).RevealUserPin(new RevealPinRequest("secret"), default);

        Assert.Equal(401, StatusOf(result));
        Assert.Empty(verifier.Calls);
    }

    [Fact]
    public async Task Repeated_wrong_passwords_lock_the_reveal()
    {
        using var pos = new PosHarness();
        pos.SignIn(Manager());
        var cache = new MemoryCache(new MemoryCacheOptions());
        var verifier = new FakeVerifier(PasswordCheckResult.Incorrect);

        for (var i = 0; i < PosUserPinController.MaxFailedAttempts; i++)
            Assert.Equal(422, StatusOf(await Controller(pos, verifier, cache).RevealUserPin(new RevealPinRequest("wrong"), default)));

        var locked = await Controller(pos, verifier, cache).RevealUserPin(new RevealPinRequest("wrong"), default);

        Assert.Equal(429, StatusOf(locked));
        Assert.Equal(PosUserPinController.MaxFailedAttempts, verifier.Calls.Count);
    }
}

public sealed class NeonAuthPasswordVerifierTests
{
    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request, body));
            return respond(request);
        }
    }

    private static IConfiguration Config(string? baseUrl = "https://auth.neon.test/neondb/auth", string? portal = "https://portal.test") =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NEON_AUTH_BASE_URL"] = baseUrl,
            ["PORTAL_URL"] = portal,
        }).Build();

    private static NeonAuthPasswordVerifier Verifier(HttpMessageHandler handler, IConfiguration? config = null) =>
        new(new StubHttpClientFactory(handler), config ?? Config(), NullLogger.For<NeonAuthPasswordVerifier>());

    [Fact]
    public async Task A_correct_password_is_verified_and_its_session_signed_out()
    {
        var handler = new RecordingHandler(request =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            if (request.RequestUri!.AbsolutePath.EndsWith("/sign-in/email"))
            {
                response.Headers.Add("Set-Cookie", "__Secure-neon-auth.session_token=abc.def; Path=/; HttpOnly; Secure");
                response.Headers.Add("Set-Cookie", "unrelated=1; Path=/");
            }
            return response;
        });

        var result = await Verifier(handler).VerifyAsync("mira@example.test", "secret", default);

        Assert.Equal(PasswordCheckResult.Verified, result);
        Assert.Equal(2, handler.Requests.Count);
        var (signIn, signInBody) = handler.Requests[0];
        Assert.Equal("https://auth.neon.test/neondb/auth/sign-in/email", signIn.RequestUri!.ToString());
        Assert.Equal("https://portal.test", signIn.Headers.GetValues("Origin").Single());
        Assert.Contains("\"email\":\"mira@example.test\"", signInBody);
        // The password travels only in the body, never in the URL.
        Assert.DoesNotContain("secret", signIn.RequestUri.ToString());
        var (signOut, _) = handler.Requests[1];
        Assert.Equal("https://auth.neon.test/neondb/auth/sign-out", signOut.RequestUri!.ToString());
        Assert.Equal("__Secure-neon-auth.session_token=abc.def", signOut.Headers.GetValues("Cookie").Single());
    }

    [Fact]
    public async Task A_wrong_password_is_incorrect()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        Assert.Equal(PasswordCheckResult.Incorrect, await Verifier(handler).VerifyAsync("mira@example.test", "wrong", default));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Other_answers_are_unavailable(HttpStatusCode status)
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(status));

        Assert.Equal(PasswordCheckResult.Unavailable, await Verifier(handler).VerifyAsync("mira@example.test", "secret", default));
    }

    [Fact]
    public async Task A_network_failure_is_unavailable()
    {
        var handler = new RecordingHandler(_ => throw new HttpRequestException("down"));

        Assert.Equal(PasswordCheckResult.Unavailable, await Verifier(handler).VerifyAsync("mira@example.test", "secret", default));
    }

    [Fact]
    public async Task Missing_configuration_is_unavailable_without_a_call()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));

        var result = await Verifier(handler, Config(baseUrl: null)).VerifyAsync("mira@example.test", "secret", default);

        Assert.Equal(PasswordCheckResult.Unavailable, result);
        Assert.Empty(handler.Requests);
    }
}
