using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using HookR.Core.Storage;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace HookR.AspNetCore.Tests;

/// <summary>
/// The admin recovery routes (card M4-06) and their sign-in (card P-14) on a minimal test server with a fake store.
/// Tokens are signed with keys made for the run, and a fake handler serves the issuer's documents, so nothing leaves the
/// process.
/// </summary>
public sealed class AdminEndpointTests : IDisposable
{
    private const string Requeue = "/api/v1/dead-letters/requeue";

    private const string DryRun = """{"dryRun":true}""";

    private static readonly DateTimeOffset Now = new(2026, 12, 15, 23, 0, 0, TimeSpan.Zero);

    private readonly TestIssuer _issuer = new(Now);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _issuer.Dispose();

    [Theory]
    [InlineData("/api/v1/events/0193c1d2-0000-7000-8000-000000000001/replay", null)]
    [InlineData("/api/v1/dead-letters/requeue", """{"dryRun":true}""")]
    public async Task Without_settings_every_admin_route_returns_401_even_to_a_good_token(string path, string? body)
    {
        var store = new FakeRecoveryStore();
        var logs = new CapturingLoggerProvider();
        await using var app = await StartAsync(store, logs, settings: []);

        using var response = await SignedIn(app).PostAsync(path, Json(body), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        store.Calls.ShouldBeEmpty();
        _issuer.Requests.ShouldBeEmpty();
        logs.Entries.Where(entry => entry.Level == LogLevel.Warning).ShouldHaveSingleItem().Text
            .ShouldStartWith("Every admin route answers 401, because HookR:Admin:Issuer and HookR:Admin:Audience are not set");
    }

    [Theory]
    [InlineData("no token")]
    [InlineData("not a token")]
    [InlineData("expired")]
    [InlineData("not valid yet")]
    [InlineData("never expires")]
    [InlineData("another issuer")]
    [InlineData("the issuer its key document names")]
    [InlineData("the issuer with a slash")]
    [InlineData("no issuer")]
    [InlineData("another audience")]
    [InlineData("the audience with a slash")]
    [InlineData("no audience")]
    [InlineData("an unknown key")]
    [InlineData("its own key in the header")]
    [InlineData("its own key address in the header")]
    [InlineData("its own certificate in the header")]
    [InlineData("alg none")]
    [InlineData("alg none, signed")]
    [InlineData("the public key as an HMAC secret")]
    [InlineData("RS512")]
    [InlineData("changed after signing")]
    public async Task Any_token_but_a_good_one_gets_401_and_never_reaches_the_store(string which)
    {
        using var stranger = RSA.Create(2048);
        var publicKey = _issuer.Rsa.ExportParameters(includePrivateParameters: false);
        var token = which switch
        {
            "no token" => null,
            "not a token" => "abc.def",
            "expired" => _issuer.Token(c => c["exp"] = Seconds(-61)),
            "not valid yet" => _issuer.Token(c => c["nbf"] = Seconds(61)),
            "never expires" => _issuer.Token(c => c.Remove("exp")),
            "another issuer" => _issuer.Token(c => c["iss"] = "https://evil.example"),
            "the issuer its key document names" => _issuer.Token(c => c["iss"] = TestIssuer.DocumentIssuer),
            "the issuer with a slash" => _issuer.Token(c => c["iss"] = TestIssuer.Issuer + "/"),
            "no issuer" => _issuer.Token(c => c.Remove("iss")),
            "another audience" => _issuer.Token(c => c["aud"] = "another-api"),
            "the audience with a slash" => _issuer.Token(c => c["aud"] = TestIssuer.Audience + "/"),
            "no audience" => _issuer.Token(c => c.Remove("aud")),
            "an unknown key" => _issuer.Token(signer: stranger),
            "its own key in the header" => _issuer.Token(signer: stranger, header: h => h["jwk"] = TestIssuer.Jwk(stranger, "own")),
            "its own key address in the header" => _issuer.Token(signer: stranger, header: h => h["jku"] = "https://evil.example/keys"),
            "its own certificate in the header" => _issuer.Token(signer: stranger, header: h => h["x5c"] = new[] { Certificate(stranger) }),
            "alg none" => _issuer.Token(header: h => h["alg"] = "none", sign: _ => []),
            "alg none, signed" => _issuer.Token(header: h => h["alg"] = "none"),
            "the public key as an HMAC secret" => _issuer.Token(header: h => h["alg"] = "HS256", sign: data => HMACSHA256.HashData(publicKey.Modulus!, data)),
            "RS512" => _issuer.Token(header: h => h["alg"] = "RS512", sign: data => _issuer.Rsa.SignData(data, HashAlgorithmName.SHA512, RSASignaturePadding.Pkcs1)),
            "changed after signing" => Changed(_issuer.Token(c => c["scope"] = "events:read")),
            _ => throw new ArgumentOutOfRangeException(nameof(which)),
        };
        var store = new FakeRecoveryStore();
        await using var app = await StartAsync(store);

        using var response = await With(app, token).PostAsync(Requeue, Json(DryRun), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ToString().ShouldStartWith("Bearer");
        response.Headers.WwwAuthenticate.ToString().ShouldNotContain("description", customMessage: "the answer does not say why");
        store.Calls.ShouldBeEmpty();
        _issuer.Requests.ShouldAllBe(url => url.StartsWith(TestIssuer.Issuer + "/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("RS256")]
    [InlineData("PS256")]
    [InlineData("ES256")]
    public async Task A_token_signed_with_an_accepted_algorithm_reaches_the_store(string algorithm)
    {
        var token = algorithm switch
        {
            "RS256" => _issuer.Token(),
            "PS256" => _issuer.Token(header: h => h["alg"] = "PS256", sign: data => _issuer.Rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pss)),
            _ => _issuer.Token(header: h => (h["alg"], h["kid"]) = ("ES256", "ec"), sign: data => _issuer.Ec.SignData(data, HashAlgorithmName.SHA256)),
        };
        var store = new FakeRecoveryStore();
        await using var app = await StartAsync(store);

        using var response = await With(app, token).PostAsync(Requeue, Json(DryRun), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        store.Calls.Count.ShouldBe(1);
        _issuer.Requests.ShouldBe([TestIssuer.Issuer + "/.well-known/openid-configuration", TestIssuer.Issuer + "/keys"]);
    }

    [Fact]
    public async Task The_lifetime_has_one_minute_of_slack_on_the_injected_clock()
    {
        await using var app = await StartAsync(new FakeRecoveryStore());

        using var justExpired = await With(app, _issuer.Token(c => c["exp"] = Seconds(-59))).PostAsync(Requeue, Json(DryRun), Ct);
        using var almostValid = await With(app, _issuer.Token(c => c["nbf"] = Seconds(60))).PostAsync(Requeue, Json(DryRun), Ct);

        justExpired.StatusCode.ShouldBe(HttpStatusCode.OK);
        almostValid.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_token_that_does_not_say_when_it_starts_is_accepted_until_it_expires()
    {
        await using var app = await StartAsync(new FakeRecoveryStore());

        using var current = await With(app, _issuer.Token(c => c.Remove("nbf"))).PostAsync(Requeue, Json(DryRun), Ct);
        using var expired = await With(app, _issuer.Token(c =>
        {
            c.Remove("nbf");
            c["exp"] = Seconds(-61);
        })).PostAsync(Requeue, Json(DryRun), Ct);

        current.StatusCode.ShouldBe(HttpStatusCode.OK);
        expired.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public void HookRs_own_lifetime_check_refuses_a_token_that_never_expires() =>
        AdminBearer.IsCurrent(notBefore: null, expires: null, Now.UtcDateTime).ShouldBeFalse();

    [Theory]
    [InlineData("scope", "events:replay")]
    [InlineData("scope", "events:read events:replay audit:read")]
    [InlineData("scp", "events:replay")]
    [InlineData("scp", "events:read events:replay")]
    [InlineData("scp", "events:read", "events:replay")]
    [InlineData("scope", "events:read", "events:replay")]
    public async Task The_right_scope_reaches_the_store(string claim, params string[] values)
    {
        var store = new FakeRecoveryStore();
        await using var app = await StartAsync(store);

        using var response = await With(app, Scoped(claim, values)).PostAsync(Requeue, Json(DryRun), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        store.Calls.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("scope", "")]
    [InlineData("scope", "events:read subscriptions:read subscriptions:write data:erase audit:read events:rebuild")]
    [InlineData("scope", "events:replays")]
    [InlineData("scope", "EVENTS:REPLAY")]
    [InlineData("scope", "events:*")]
    [InlineData("roles", "events:replay")]
    public async Task A_good_token_without_the_scope_gets_403_and_never_reaches_the_store(string claim, string value)
    {
        var store = new FakeRecoveryStore();
        await using var app = await StartAsync(store);

        using var response = await With(app, Scoped(claim, value)).PostAsync(Requeue, Json(DryRun), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        store.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Every_route_names_a_scope_and_refuses_a_good_token_without_it()
    {
        var store = new FakeRecoveryStore();
        await using var app = await StartAsync(store);
        var routes = app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(route => route.RoutePattern.RawText!.StartsWith("/api/", StringComparison.Ordinal)).ToList();

        routes.Count.ShouldBe(2);
        foreach (var route in routes)
        {
            var policies = route.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(data => data.Policy).ToList();
            var scopes = AdminScopes.All.Where(scope => policies.Contains(AdminScopes.Policy(scope))).ToList();
            scopes.ShouldNotBeEmpty($"{route.RoutePattern.RawText} has no scope");
            route.Metadata.GetMetadata<IAllowAnonymous>().ShouldBeNull();

            foreach (var method in route.Metadata.GetRequiredMetadata<HttpMethodMetadata>().HttpMethods)
            {
                var path = route.RoutePattern.RawText!.Replace("{id:guid}", Guid.CreateVersion7().ToString(), StringComparison.Ordinal);
                (await SendAsync(app, method, path, token: null)).ShouldBe(HttpStatusCode.Unauthorized);
                foreach (var scope in scopes)
                {
                    var others = string.Join(' ', AdminScopes.All.Where(other => other != scope));
                    (await SendAsync(app, method, path, Scoped("scope", others))).ShouldBe(HttpStatusCode.Forbidden, $"{method} {path} without {scope}");
                }
            }
        }

        store.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Each_of_the_seven_scopes_has_a_policy_of_its_own()
    {
        await using var app = await StartAsync(new FakeRecoveryStore());
        var policies = app.Services.GetRequiredService<IAuthorizationPolicyProvider>();
        var authorization = app.Services.GetRequiredService<IAuthorizationService>();

        AdminScopes.All.ShouldBe(
            ["events:read", "events:replay", "subscriptions:read", "subscriptions:write", "data:erase", "audit:read", "events:rebuild"]);
        foreach (var scope in AdminScopes.All)
        {
            var policy = (await policies.GetPolicyAsync(AdminScopes.Policy(scope))).ShouldNotBeNull();
            foreach (var held in AdminScopes.All)
            {
                var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim("scope", held)], "test"));
                (await authorization.AuthorizeAsync(user, null, policy)).Succeeded.ShouldBe(held == scope);
            }
        }
    }

    [Theory]
    [InlineData("the document does not load")]
    [InlineData("the keys are on plain http")]
    public async Task When_the_keys_cannot_be_read_safely_no_token_is_accepted(string which)
    {
        _issuer.Down = which == "the document does not load";
        _issuer.KeyAddress = which == "the keys are on plain http" ? "http://issuer.example/keys" : _issuer.KeyAddress;
        var store = new FakeRecoveryStore();
        await using var app = await StartAsync(store);

        using var response = await SignedIn(app).PostAsync(Requeue, Json(DryRun), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        store.Calls.ShouldBeEmpty();
        _issuer.Requests.ShouldAllBe(url => url.StartsWith("https://", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Keys_issuers_and_audiences_from_any_other_setting_count_for_nothing()
    {
        // ASP.NET Core reads these for every bearer scheme.
        var key = RandomNumberGenerator.GetBytes(32);
        const string section = "Authentication:Schemes:" + HookRAdminExtensions.BearerScheme;
        var store = new FakeRecoveryStore();
        await using var app = await StartAsync(store, settings: new Dictionary<string, string?>(Settings)
        {
            [section + ":ValidIssuer"] = "https://evil.example",
            [section + ":ValidAudiences:0"] = "another-api",
            [section + ":SigningKeys:0:Issuer"] = "https://evil.example",
            [section + ":SigningKeys:0:Value"] = Convert.ToBase64String(key),
        });
        var local = _issuer.Token(c => c["iss"] = "https://evil.example", h => h["alg"] = "HS256", sign: data => HMACSHA256.HashData(key, data));
        var theirIssuer = _issuer.Token(c => c["iss"] = "https://evil.example");
        var theirAudience = _issuer.Token(c => c["aud"] = "another-api");

        foreach (var token in new[] { local, theirIssuer, theirAudience })
        {
            using var response = await With(app, token).PostAsync(Requeue, Json(DryRun), Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        store.Calls.ShouldBeEmpty();
        using var good = await SignedIn(app).PostAsync(Requeue, Json(DryRun), Ct);
        good.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("https://issuer.example", null, "HookR:Admin:Issuer and HookR:Admin:Audience go together.")]
    [InlineData(null, "hookr-admin", "HookR:Admin:Issuer and HookR:Admin:Audience go together.")]
    [InlineData("https://issuer.example", " ", "HookR:Admin:Issuer and HookR:Admin:Audience go together.")]
    [InlineData("http://issuer.example", "hookr-admin", "HookR:Admin:Issuer must be an https address")]
    [InlineData("issuer.example", "hookr-admin", "HookR:Admin:Issuer must be an https address")]
    [InlineData("https://someone@issuer.example", "hookr-admin", "HookR:Admin:Issuer must be an https address")]
    [InlineData("https://issuer.example/?tenant=a", "hookr-admin", "HookR:Admin:Issuer must be an https address")]
    [InlineData("https://issuer.example/#a", "hookr-admin", "HookR:Admin:Issuer must be an https address")]
    public async Task Startup_fails_with_half_a_configuration_or_an_unsafe_issuer(string? issuer, string? audience, string expected)
    {
        var error = await Should.ThrowAsync<OptionsValidationException>(() => StartAsync(
            new FakeRecoveryStore(), settings: new() { ["HookR:Admin:Issuer"] = issuer, ["HookR:Admin:Audience"] = audience }));

        error.Message.ShouldStartWith(expected);
    }

    [Fact]
    public async Task An_issuer_with_a_path_and_a_trailing_slash_is_read_as_its_tokens_write_it()
    {
        await using var app = await StartAsync(new FakeRecoveryStore(), settings: new() { ["HookR:Admin:Issuer"] = TestIssuer.Issuer + "/realm/", ["HookR:Admin:Audience"] = TestIssuer.Audience });

        using var response = await With(app, _issuer.Token(c => c["iss"] = TestIssuer.Issuer + "/realm/")).PostAsync(Requeue, Json(DryRun), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        _issuer.Requests[0].ShouldBe(TestIssuer.Issuer + "/realm/.well-known/openid-configuration");
    }

    [Fact]
    public async Task Each_call_logs_who_the_route_and_the_answer_and_never_the_token()
    {
        var logs = new CapturingLoggerProvider();
        await using var app = await StartAsync(new FakeRecoveryStore { Fails = true }, logs);
        string[] tokens =
        [
            _issuer.Token(),
            _issuer.Token(c => c["scope"] = "events:read"),
            _issuer.Token(c => c["exp"] = Seconds(-600)),
            _issuer.Token(c => c.Remove("sub")),
        ];

        foreach (var token in tokens)
        {
            using var response = await With(app, token).PostAsync(Requeue, Json("{}"), Ct);
        }

        using var malformed = await With(app, tokens[0]).PostAsync(Requeue, Json("{"), Ct);
        await Should.ThrowAsync<InvalidOperationException>(() => With(app, tokens[0]).PostAsync(Requeue, Json(DryRun), Ct));

        logs.Entries.Select(entry => entry.Text.Split(" | ")[0]).Where(text => text.StartsWith("Admin call", StringComparison.Ordinal)).ShouldBe(
        [
            "Admin call POST /api/v1/dead-letters/requeue by operator-1: 400",
            "Admin call POST /api/v1/dead-letters/requeue by operator-1: 403",
            "Admin call POST /api/v1/dead-letters/requeue by (none): 401",
            "Admin call POST /api/v1/dead-letters/requeue by (none): 400",
            "Admin call POST /api/v1/dead-letters/requeue by operator-1: 400",
            "Admin call POST /api/v1/dead-letters/requeue by operator-1: 500",
        ]);
        foreach (var part in tokens.SelectMany(token => token.Split('.').Skip(1)))
        {
            logs.Entries.ShouldNotContain(entry => entry.Text.Contains(part, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task A_route_outside_the_admin_API_is_not_logged_as_an_admin_call()
    {
        var logs = new CapturingLoggerProvider();
        await using var app = await StartAsync(new FakeRecoveryStore(), logs);

        using var response = await SignedIn(app).GetAsync("/elsewhere", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        logs.Entries.ShouldNotContain(entry => entry.Text.StartsWith("Admin call", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_host_that_signs_in_every_request_can_still_answer_one_that_matches_no_route()
    {
        var logs = new CapturingLoggerProvider();
        await using var app = await StartAsync(new FakeRecoveryStore(), logs, configure: services =>
            services.AddAuthorization(options => options.FallbackPolicy = options.GetPolicy(HookRAdminExtensions.AdminPolicy)));

        using var signedIn = await SignedIn(app).GetAsync("/nowhere", Ct);
        using var stranger = await With(app, token: null).GetAsync("/nowhere", Ct);

        signedIn.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        stranger.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        logs.Entries.ShouldNotContain(entry => entry.Text.StartsWith("Admin call", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Replay_returns_202_with_the_replay_id_and_count()
    {
        var eventId = Guid.CreateVersion7();
        var store = new FakeRecoveryStore { Replay = new ReplayResult(ReplayStatus.Replayed, 2) };
        await using var app = await StartAsync(store);

        using var response = await SignedIn(app).PostAsync($"/api/v1/events/{eventId}/replay", null, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var body = (await response.Content.ReadFromJsonAsync<ReplayResponse>(Ct)).ShouldNotBeNull();
        body.DeliveryCount.ShouldBe(2);
        body.ReplayId.Version.ShouldBe(7);
        store.Calls.ShouldBe([$"replay {eventId} {body.ReplayId}"]);
        Guid.CreateVersion7(Now).ToString()[..13].ShouldBe(body.ReplayId.ToString()[..13], "the replay id's time comes from the TimeProvider");
    }

    [Theory]
    [InlineData(ReplayStatus.NotFound, HttpStatusCode.NotFound)]
    [InlineData(ReplayStatus.NothingToReplay, HttpStatusCode.Conflict)]
    public async Task Replay_maps_a_refusal_to_a_problem(ReplayStatus status, HttpStatusCode expected)
    {
        await using var app = await StartAsync(new FakeRecoveryStore { Replay = new ReplayResult(status, 0) });

        using var response = await SignedIn(app).PostAsync($"/api/v1/events/{Guid.CreateVersion7()}/replay", null, Ct);

        response.StatusCode.ShouldBe(expected);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("""{"source":"github"}""")]
    [InlineData("""{"dryRun":null}""")]
    public async Task Requeue_without_dryRun_returns_400_and_changes_nothing(string? body)
    {
        var store = new FakeRecoveryStore();
        await using var app = await StartAsync(store);

        using var response = await SignedIn(app).PostAsync("/api/v1/dead-letters/requeue", Json(body), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        store.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{"dryRun":"yes"}""")]
    [InlineData("""{"dryRun":true,"receivedFrom":"2026-12-15T00:00:00Z","receivedTo":"2026-12-15T00:00:00Z"}""")]
    [InlineData("""{"dryRun":true,"receivedFrom":"2026-12-16T00:00:00Z","receivedTo":"2026-12-15T00:00:00Z"}""")]
    public async Task Requeue_with_an_invalid_body_returns_400(string body)
    {
        var store = new FakeRecoveryStore();
        await using var app = await StartAsync(store);

        using var response = await SignedIn(app).PostAsync("/api/v1/dead-letters/requeue", Json(body), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        store.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Requeue_rejects_a_source_or_type_longer_than_its_column()
    {
        var store = new FakeRecoveryStore();
        await using var app = await StartAsync(store);
        var client = SignedIn(app);

        using var source = await client.PostAsJsonAsync("/api/v1/dead-letters/requeue", new { dryRun = true, source = new string('s', 101) }, Ct);
        using var type = await client.PostAsJsonAsync("/api/v1/dead-letters/requeue", new { dryRun = true, type = new string('t', 201) }, Ct);
        using var longest = await client.PostAsJsonAsync(
            "/api/v1/dead-letters/requeue", new { dryRun = true, source = new string('s', 100), type = new string('t', 200) }, Ct);

        source.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await source.Content.ReadAsStringAsync(Ct)).ShouldContain("source");
        type.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await type.Content.ReadAsStringAsync(Ct)).ShouldContain("type");
        longest.StatusCode.ShouldBe(HttpStatusCode.OK);
        store.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Requeue_dry_run_returns_the_count_and_calls_only_the_count()
    {
        var store = new FakeRecoveryStore { DeadLetters = 4 };
        await using var app = await StartAsync(store);

        using var response = await SignedIn(app).PostAsync("/api/v1/dead-letters/requeue", Json("""{"dryRun":true}"""), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<RequeueResponse>(Ct)).ShouldBe(new RequeueResponse(true, 4));
        store.Calls.ShouldBe([$"count {new DeadLetterFilter()}"]);
    }

    [Fact]
    public async Task Requeue_without_dry_run_requeues_with_the_filter_and_returns_how_many_moved()
    {
        var store = new FakeRecoveryStore { DeadLetters = 3 };
        await using var app = await StartAsync(store);
        var subscription = Guid.CreateVersion7();
        var from = new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);

        using var response = await SignedIn(app).PostAsJsonAsync(
            "/api/v1/dead-letters/requeue",
            new { dryRun = false, subscriptionId = subscription, source = "github", type = "github.push", receivedFrom = from, receivedTo = from.AddDays(1) },
            Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<RequeueResponse>(Ct)).ShouldBe(new RequeueResponse(false, 3));
        store.Calls.ShouldBe([$"requeue {new DeadLetterFilter(subscription, "github", "github.push", from, from.AddDays(1))}"]);
    }

    private static StringContent? Json(string? body) =>
        body is null ? null : new StringContent(body, Encoding.UTF8, "application/json");

    private static Dictionary<string, string?> Settings => new()
    {
        ["HookR:Admin:Issuer"] = TestIssuer.Issuer,
        ["HookR:Admin:Audience"] = TestIssuer.Audience,
    };

    private static long Seconds(int fromNow) => Now.AddSeconds(fromNow).ToUnixTimeSeconds();

    private static string Changed(string token)
    {
        var parts = token.Split('.');
        var claims = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(parts[1])).Replace("events:read", "events:replay", StringComparison.Ordinal);
        return $"{parts[0]}.{Base64Url.EncodeToString(Encoding.UTF8.GetBytes(claims))}.{parts[2]}";
    }

    private static string Certificate(RSA key)
    {
        using var certificate = new CertificateRequest("CN=evil.example", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(Now.AddDays(-1), Now.AddDays(1));
        return Convert.ToBase64String(certificate.RawData);
    }

    private static HttpClient With(WebApplication app, string? token)
    {
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = token is null ? null : new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private HttpClient SignedIn(WebApplication app) => With(app, _issuer.Token());

    private string Scoped(string claim, params string[] values) => _issuer.Token(claims =>
    {
        claims.Remove("scope");
        claims[claim] = values.Length == 1 ? values[0] : values;
    });

    private static async Task<HttpStatusCode> SendAsync(WebApplication app, string method, string path, string? token)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = Json(DryRun) };
        using var response = await With(app, token).SendAsync(request, Ct);
        return response.StatusCode;
    }

    private async Task<WebApplication> StartAsync(
        FakeRecoveryStore store, CapturingLoggerProvider? logs = null, Dictionary<string, string?>? settings = null, Action<IServiceCollection>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(settings ?? Settings);
        builder.Logging.ClearProviders().SetMinimumLevel(LogLevel.Trace).AddProvider(logs ?? new CapturingLoggerProvider());
        builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
        builder.Services.AddSingleton<IDeliveryRecoveryStore>(store);
        builder.Services.AddHookRAdmin(builder.Configuration);
        builder.Services.Configure<JwtBearerOptions>(HookRAdminExtensions.BearerScheme, options => options.BackchannelHttpHandler = _issuer);
        configure?.Invoke(builder.Services);

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapHookRAdmin();
        app.MapGet("/elsewhere", () => "hello").RequireAuthorization(HookRAdminExtensions.AdminPolicy);
        await app.StartAsync(Ct);
        return app;
    }

    private sealed class FakeRecoveryStore : IDeliveryRecoveryStore
    {
        public List<string> Calls { get; } = [];

        public ReplayResult Replay { get; init; } = new(ReplayStatus.Replayed, 1);

        public int DeadLetters { get; init; }

        public bool Fails { get; init; }

        public Task<ReplayResult> ReplayAsync(Guid eventId, Guid replayId, CancellationToken cancellationToken)
        {
            Calls.Add($"replay {eventId} {replayId}");
            return Task.FromResult(Replay);
        }

        public Task<int> CountDeadLettersAsync(DeadLetterFilter filter, CancellationToken cancellationToken)
        {
            Calls.Add($"count {filter}");
            if (Fails)
            {
                throw new InvalidOperationException("database unavailable");
            }

            return Task.FromResult(DeadLetters);
        }

        public Task<int> RequeueAsync(DeadLetterFilter filter, CancellationToken cancellationToken)
        {
            Calls.Add($"requeue {filter}");
            return Task.FromResult(DeadLetters);
        }
    }
}

/// <summary>
/// An OpenID Connect issuer made for one test: its keys, its tokens, and a handler that serves its two documents. Tokens
/// are built by hand, so a test can make ones that no library would.
/// </summary>
internal sealed class TestIssuer(DateTimeOffset now) : HttpMessageHandler
{
    public const string Issuer = "https://issuer.example";
    public const string Audience = "hookr-admin";

    /// <summary>What the issuer's document calls itself. ASP.NET Core trusts this name by default, and HookR must not.</summary>
    public const string DocumentIssuer = "https://a-different-issuer.example";

    private readonly ConcurrentQueue<string> _requests = new();

    public RSA Rsa { get; } = RSA.Create(2048);

    public ECDsa Ec { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public bool Down { get; set; }

    public string KeyAddress { get; set; } = Issuer + "/keys";

    /// <summary>Every address HookR asked for.</summary>
    public IReadOnlyList<string> Requests => [.. _requests];

    public static Dictionary<string, object> Jwk(RSA key, string kid)
    {
        var parameters = key.ExportParameters(includePrivateParameters: false);
        return new()
        {
            ["kty"] = "RSA",
            ["kid"] = kid,
            ["use"] = "sig",
            ["n"] = Base64Url.EncodeToString(parameters.Modulus),
            ["e"] = Base64Url.EncodeToString(parameters.Exponent),
        };
    }

    /// <summary>A good token that can replay, after the changes a test asks for.</summary>
    public string Token(
        Action<Dictionary<string, object>>? claims = null,
        Action<Dictionary<string, object>>? header = null,
        RSA? signer = null,
        Func<byte[], byte[]>? sign = null)
    {
        var headers = new Dictionary<string, object> { ["alg"] = "RS256", ["typ"] = "JWT", ["kid"] = "rsa" };
        header?.Invoke(headers);
        var body = new Dictionary<string, object>
        {
            ["iss"] = Issuer,
            ["aud"] = Audience,
            ["sub"] = "operator-1",
            ["nbf"] = now.AddMinutes(-5).ToUnixTimeSeconds(),
            ["exp"] = now.AddMinutes(5).ToUnixTimeSeconds(),
            ["scope"] = "events:replay",
        };
        claims?.Invoke(body);
        var signed = $"{Encode(headers)}.{Encode(body)}";
        sign ??= data => (signer ?? Rsa).SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{signed}.{Base64Url.EncodeToString(sign(Encoding.ASCII.GetBytes(signed)))}";
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.ToString();
        _requests.Enqueue(url);
        if (Down)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent(string.Empty) });
        }

        object document = url.EndsWith("/keys", StringComparison.Ordinal)
            ? new { keys = new[] { Jwk(Rsa, "rsa"), EcJwk() } }
            : new { issuer = DocumentIssuer, jwks_uri = KeyAddress };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(document) });
    }

    protected override void Dispose(bool disposing)
    {
        Rsa.Dispose();
        Ec.Dispose();
        base.Dispose(disposing);
    }

    private static string Encode(Dictionary<string, object> part) => Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(part));

    private Dictionary<string, object> EcJwk()
    {
        var point = Ec.ExportParameters(includePrivateParameters: false).Q;
        return new()
        {
            ["kty"] = "EC",
            ["kid"] = "ec",
            ["use"] = "sig",
            ["crv"] = "P-256",
            ["x"] = Base64Url.EncodeToString(point.X),
            ["y"] = Base64Url.EncodeToString(point.Y),
        };
    }
}
