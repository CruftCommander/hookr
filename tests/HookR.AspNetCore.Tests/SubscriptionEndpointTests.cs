using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HookR.Core.Delivery;
using HookR.Core.Routing;
using HookR.Core.Storage;
using HookR.Sinks.Aws;
using HookR.Sinks.Http;
using HookR.Sinks.Http.Tests;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;

namespace HookR.AspNetCore.Tests;

/// <summary>
/// The subscription routes (card P-15) on a minimal test server, with a store in memory, the real sinks and validators,
/// and a made-up DNS. Sign-in itself is tested in <see cref="AdminEndpointTests"/>.
/// </summary>
public sealed class SubscriptionEndpointTests : IDisposable
{
    private const string Route = "/api/v1/subscriptions";

    private const string Hidden = "do-not-show-7b1e";

    private const string PublicUrl = "https://public.example/hooks/" + Hidden + "?token=" + Hidden;

    private const string QueueArn = "arn:aws:sqs:us-east-1:123456789012:orders";

    private static readonly DateTimeOffset Now = new(2027, 1, 2, 12, 0, 0, TimeSpan.Zero);

    private readonly TestIssuer _issuer = new(Now);

    private readonly FakeTimeProvider _clock = new(Now);

    private readonly MemoryStore _store = new();

    private readonly CapturingLoggerProvider _logs = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _issuer.Dispose();

    [Fact]
    public async Task Create_saves_the_subscription_with_the_default_limits_and_answers_with_the_URL_masked()
    {
        await using var app = await StartAsync();

        using var response = await SendAsync(app, HttpMethod.Post, Route, Good());

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var saved = _store.Rows.ShouldHaveSingleItem();
        saved.Id.Version.ShouldBe(7);
        response.Headers.Location!.ToString().ShouldBe($"{Route}/{saved.Id}");
        saved.Source.ShouldBe("github");
        saved.EventTypePatterns.ShouldBe(["pull_request.*"]);
        saved.AttributeFilter.ShouldBeEmpty();
        saved.Destination.Settings.GetProperty("url").GetString().ShouldBe(PublicUrl);
        saved.SigningSecretRefs.ShouldBe(["config:orders-2027"]);
        (saved.MaxAttempts, saved.MaxAge, saved.Paused).ShouldBe((10, TimeSpan.FromHours(24), false));
        (saved.CreatedAt, saved.UpdatedAt).ShouldBe((Now, Now));
        (await ReadAsync(response)).ToJsonString().ShouldBe(
            $$$"""{"id":"{{{saved.Id}}}","source":"github","eventTypePatterns":["pull_request.*"],"attributeFilter":{},"destination":{"kind":"http","settings":{"url":"https://public.example/***"}},"signingSecretRefs":["config:orders-2027"],"maxAttempts":10,"maxAgeSeconds":86400,"paused":false,"createdAt":"2027-01-02T12:00:00\u002B00:00","updatedAt":"2027-01-02T12:00:00\u002B00:00"}""");
    }

    [Theory]
    [InlineData("http", "{\"url\": \"" + PublicUrl + "\"}", "https://public.example/hooks/" + Hidden)]
    [InlineData("sqs", "{\"arn\": \"" + QueueArn + "\"}", QueueArn)]
    [InlineData("handler", "{\"name\": \"audit\"}", "handler:audit")]
    public async Task A_saved_destination_gets_its_key_and_no_answer_shows_it(string kind, string settings, string key)
    {
        await using var app = await StartAsync();
        _store.Rows.Add(Existing() with { Destination = Http(PublicUrl) with { Key = "before" } });
        var destination = $$$"""{"kind": "{{{kind}}}", "settings": {{{settings}}}}""";

        using var created = await SendAsync(app, HttpMethod.Post, Route, Good("destination", destination));
        using var changed = await SendAsync(app, HttpMethod.Patch, $"{Route}/{_store.Rows[0].Id}", $$$"""{"destination": {{{destination}}}}""");
        using var listed = await SendAsync(app, HttpMethod.Get, Route);

        (created.StatusCode, changed.StatusCode).ShouldBe((HttpStatusCode.Created, HttpStatusCode.OK));
        _store.Rows.Select(row => row.Destination.Key).ShouldBe([key, key]);
        foreach (var answer in new[] { created, changed, listed })
        {
            (await answer.Content.ReadAsStringAsync(Ct)).ShouldNotContain("\"key\"", Case.Insensitive);
        }
    }

    [Fact]
    public async Task Create_takes_every_field()
    {
        await using var app = await StartAsync();

        using var response = await SendAsync(app, HttpMethod.Post, Route, $$$"""
            {
              "source": "stripe",
              "eventTypePatterns": ["customer.created", "*"],
              "attributeFilter": {"datacontenttype": "application/json", "resourceversion": "3"},
              "destination": {"kind": "sqs", "settings": {"arn": "{{{QueueArn}}}"}},
              "signingSecretRefs": [],
              "maxAttempts": 1,
              "maxAgeSeconds": 2147483647,
              "paused": true
            }
            """);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var saved = _store.Rows.ShouldHaveSingleItem();
        saved.Source.ShouldBe("stripe");
        saved.EventTypePatterns.ShouldBe(["customer.created", "*"]);
        saved.AttributeFilter.ShouldBe(new Dictionary<string, string> { ["datacontenttype"] = "application/json", ["resourceversion"] = "3" }, ignoreOrder: true);
        saved.Destination.Kind.ShouldBe("sqs");
        saved.SigningSecretRefs.ShouldBeEmpty();
        (saved.MaxAttempts, saved.MaxAge, saved.Paused).ShouldBe((1, TimeSpan.FromSeconds(int.MaxValue), true));
        var body = await ReadAsync(response);
        ((long)body["maxAgeSeconds"]!).ShouldBe(int.MaxValue);
        ((string?)body["destination"]!["settings"]!["arn"]).ShouldBe(QueueArn, "an ARN opens nothing, so it shows");
    }

    [Fact]
    public async Task Create_takes_a_handler_that_this_host_registers()
    {
        await using var app = await StartAsync();

        using var response = await SendAsync(app, HttpMethod.Post, Route, Good("destination", """{"kind": "handler", "settings": {"name": "audit"}}"""));

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        _store.Rows.ShouldHaveSingleItem().Destination.Settings.GetProperty("name").GetString().ShouldBe("audit");
        (await ReadAsync(response))["destination"]!.ToJsonString().ShouldBe("""{"kind":"handler","settings":{"name":"audit"}}""", "a name opens nothing, so it shows");
    }

    // The field the caller sends, its value, and the field the answer names.
    public static TheoryData<string, string, string> Refusals() => new()
    {
        { "source", "\"gitlab\"", "source" },
        { "source", "\"GitHub\"", "source" },
        { "source", "\"\"", "source" },
        { "eventTypePatterns", "[]", "eventTypePatterns" },
        { "eventTypePatterns", "[\"push\", \"*.created\"]", "eventTypePatterns" },
        { "eventTypePatterns", "[null]", "eventTypePatterns" },
        { "attributeFilter", "{\"type\": \"github.push\"}", "attributeFilter" },
        { "attributeFilter", "{\"Resource-Version\": \"3\"}", "attributeFilter" },
        { "attributeFilter", "{\"\": \"3\"}", "attributeFilter" },
        { "attributeFilter", "{\"resourceversion\": null}", "attributeFilter" },
        { "attributeFilter", "{\"resourceversion\": \"\\u0000\"}", "attributeFilter" },
        { "destination", "{}", "destination.kind" },
        { "destination", "{\"kind\": \"kafka\", \"settings\": {}}", "destination.kind" },
        { "destination", "{\"kind\": \"handler\", \"settings\": {\"name\": \"do-not-show-7b1e\"}}", "destination" },
        { "destination", "{\"kind\": \"sqs2\", \"settings\": {}}", "destination.kind" },
        { "destination", "{\"kind\": \"http\"}", "destination" },
        { "destination", "{\"kind\": \"http\", \"settings\": {\"url\": \"http://public.example/do-not-show-7b1e\"}}", "destination" },
        { "destination", "{\"kind\": \"http\", \"settings\": {\"url\": \"https://private.example/do-not-show-7b1e\"}}", "destination" },
        { "destination", "{\"kind\": \"http\", \"settings\": {\"url\": \"https://unknown.example/do-not-show-7b1e\"}}", "destination" },
        { "destination", "{\"kind\": \"http\", \"settings\": {\"url\": \"https://public.example/***\"}}", "destination" },
        { "destination", "{\"kind\": \"sns\", \"settings\": {\"arn\": \"do-not-show-7b1e\"}}", "destination" },
        { "signingSecretRefs", "[]", "destination" },
        { "signingSecretRefs", "[\"config:unknown\"]", "signingSecretRefs" },
        { "signingSecretRefs", "[\"config:orders-2027\", \"config:unknown\"]", "signingSecretRefs" },
        { "signingSecretRefs", "[\"do-not-show-7b1e\"]", "signingSecretRefs" },
        { "signingSecretRefs", "[null]", "signingSecretRefs" },
        { "maxAttempts", "0", "maxAttempts" },
        { "maxAttempts", "-1", "maxAttempts" },
        { "maxAgeSeconds", "0", "maxAgeSeconds" },
        { "maxAgeSeconds", "-1", "maxAgeSeconds" },

        // Not a field, or not a value it can have.
        { "maxAgeSeconds", "2147483648", "maxAgeSeconds" },
        { "maxAttempts", "\"do-not-show-7b1e\"", "maxAttempts" },
        { "paused", "\"yes\"", "paused" },
        { "paused", "null", "paused" },
        { "destination", "null", "destination" },
        { "destination", "{\"url\": \"do-not-show-7b1e\"}", "destination.url" },
        { "source", "\"\\ud800\"", "source" },
        { "secret", "\"do-not-show-7b1e\"", "secret" },
        { "id", "\"0193c1d2-0000-7000-8000-000000000001\"", "id" },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task A_bad_field_gets_400_that_names_it_and_nothing_is_written(string field, string value, string named)
    {
        await using var app = await StartAsync();
        var existing = Existing();
        _store.Rows.Add(existing);

        using var created = await SendAsync(app, HttpMethod.Post, Route, Good(field, value));
        using var changed = await SendAsync(app, HttpMethod.Patch, $"{Route}/{existing.Id}", $$"""{"{{field}}": {{value}}}""");

        foreach (var response in new[] { created, changed })
        {
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
            var text = await response.Content.ReadAsStringAsync(Ct);
            text.ShouldNotContain(Hidden);
            JsonNode.Parse(text)!["errors"]!.AsObject().Select(error => error.Key).ShouldBe([named]);
        }

        _store.Writes.ShouldBeEmpty();
        _store.Rows.ShouldHaveSingleItem().ShouldBeSameAs(existing);
        ShouldNotLog(Hidden);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData("null")]
    public async Task A_body_that_is_not_an_object_gets_400(string body)
    {
        await using var app = await StartAsync();

        using var response = await SendAsync(app, HttpMethod.Post, Route, body);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        _store.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_empty_request_hears_about_every_required_field_at_once()
    {
        await using var app = await StartAsync();

        using var response = await SendAsync(app, HttpMethod.Post, Route, "{}");

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var errors = (await ReadAsync(response))["errors"]!.AsObject();
        errors.Select(error => error.Key).ShouldBe(["source", "eventTypePatterns", "destination.kind"], ignoreOrder: true);
        ((string)errors["destination.kind"]![0]!).ShouldEndWith("this host can check and send to: handler, http, sns, sqs.");
    }

    [Fact]
    public async Task The_same_problem_is_not_listed_under_two_fields()
    {
        await using var app = await StartAsync();

        using var response = await SendAsync(app, HttpMethod.Post, Route, Good("signingSecretRefs", "[\"wrong\"]"));

        (await ReadAsync(response))["errors"]!.AsObject().Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_change_that_only_pauses_changes_nothing_else_even_when_the_rest_would_be_refused_today()
    {
        await using var app = await StartAsync();
        var existing = Existing() with
        {
            Source = "no-longer-configured",
            Destination = Http("https://unknown.example/hooks") with { Key = "https://unknown.example/hooks" },
            SigningSecretRefs = ["config:no-longer-configured"],
            MaxAttempts = 3,
            MaxAge = TimeSpan.FromMinutes(5),
            AttributeFilter = new Dictionary<string, string> { ["resourceversion"] = "3" },
        };
        _store.Rows.Add(existing);
        _clock.Advance(TimeSpan.FromMinutes(3));

        using var paused = await SendAsync(app, HttpMethod.Patch, $"{Route}/{existing.Id}", """{"paused": true}""");

        paused.StatusCode.ShouldBe(HttpStatusCode.OK);
        _store.Rows.ShouldHaveSingleItem().ShouldBe(existing with { Paused = true, UpdatedAt = Now.AddMinutes(3) });
        ((bool)(await ReadAsync(paused))["paused"]!).ShouldBeTrue();

        using var resumed = await SendAsync(app, HttpMethod.Patch, $"{Route}/{existing.Id}", """{"paused": false}""");

        resumed.StatusCode.ShouldBe(HttpStatusCode.OK);
        _store.Rows.ShouldHaveSingleItem().ShouldBe(existing with { UpdatedAt = Now.AddMinutes(3) });
    }

    [Theory]
    [InlineData("""{"source": "stripe"}""")]
    [InlineData("""{"eventTypePatterns": ["push"]}""")]
    [InlineData("""{"attributeFilter": {"resourceversion": "3"}}""")]
    [InlineData("""{"destination": {"kind": "sns", "settings": {"arn": "arn:aws:sns:us-east-1:123456789012:orders"}}}""")]
    [InlineData("""{"destination": {"kind": "handler", "settings": {"name": "audit"}}}""")]
    [InlineData("""{"signingSecretRefs": ["config:orders-2028", "config:orders-2027"]}""")]
    [InlineData("""{"maxAttempts": 4}""")]
    [InlineData("""{"maxAgeSeconds": 60}""")]
    public async Task A_change_replaces_the_field_it_names_and_no_other(string change)
    {
        await using var app = await StartAsync();
        var existing = Existing();
        _store.Rows.Add(existing);
        using var before = await SendAsync(app, HttpMethod.Get, $"{Route}/{existing.Id}");

        using var response = await SendAsync(app, HttpMethod.Patch, $"{Route}/{existing.Id}", change);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var expected = (await ReadAsync(before)).AsObject();
        foreach (var (name, value) in JsonNode.Parse(change)!.AsObject())
        {
            expected[name] = value!.DeepClone();
        }

        using var after = await SendAsync(app, HttpMethod.Get, $"{Route}/{existing.Id}");
        var shown = await after.Content.ReadAsStringAsync(Ct);
        JsonNode.DeepEquals(JsonNode.Parse(shown), expected).ShouldBeTrue(shown);
        (await response.Content.ReadAsStringAsync(Ct)).ShouldBe(shown);
        if (!change.Contains("destination", StringComparison.Ordinal))
        {
            _store.Rows.ShouldHaveSingleItem().Destination.ShouldBe(existing.Destination, "the real URL stays");
        }
    }

    [Fact]
    public async Task Saving_a_subscription_as_it_was_read_is_refused_and_keeps_the_real_URL()
    {
        await using var app = await StartAsync();
        var existing = Existing();
        _store.Rows.Add(existing);
        using var read = await SendAsync(app, HttpMethod.Get, $"{Route}/{existing.Id}");
        var body = (await ReadAsync(read)).AsObject();
        foreach (var name in new[] { "id", "createdAt", "updatedAt" })
        {
            body.Remove(name);
        }

        using var response = await SendAsync(app, HttpMethod.Patch, $"{Route}/{existing.Id}", body.ToJsonString());

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        ((string)(await ReadAsync(response))["errors"]!["destination"]![0]!).ShouldBe("url is a masked one. Give the whole URL.");
        _store.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_subscription_whose_handler_is_gone_shows_no_settings_and_can_still_be_paused()
    {
        await using var app = await StartAsync();
        var existing = Existing() with { Destination = new SubscriptionDestination("handler", JsonSerializer.SerializeToElement(new { name = Hidden }), "handler:" + Hidden) };
        _store.Rows.Add(existing);

        using var response = await SendAsync(app, HttpMethod.Patch, $"{Route}/{existing.Id}", """{"paused": true}""");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ReadAsync(response))["destination"]!.ToJsonString().ShouldBe("""{"kind":"handler","settings":{"name":"***"}}""");
        _store.Rows.ShouldHaveSingleItem().Destination.ShouldBe(existing.Destination);
    }

    [Fact]
    public async Task The_list_shows_every_subscription_or_one_source_with_no_URL_path()
    {
        await using var app = await StartAsync();
        var github = Existing();
        var stripe = Existing() with { Source = "stripe" };
        var unreadable = Existing() with { Destination = new SubscriptionDestination("kafka", JsonSerializer.SerializeToElement(new { password = Hidden })) };
        _store.Rows.AddRange([github, stripe, unreadable]);

        using var all = await SendAsync(app, HttpMethod.Get, Route);
        using var one = await SendAsync(app, HttpMethod.Get, Route + "?source=stripe");
        using var none = await SendAsync(app, HttpMethod.Get, Route + "?source=gone");
        using var empty = await SendAsync(app, HttpMethod.Get, Route + "?source=");

        all.StatusCode.ShouldBe(HttpStatusCode.OK);
        var text = await all.Content.ReadAsStringAsync(Ct);
        text.ShouldNotContain(Hidden);
        var subscriptions = JsonNode.Parse(text)!["subscriptions"]!.AsArray();
        subscriptions.Select(s => (Guid)s!["id"]!).ShouldBe([github.Id, stripe.Id, unreadable.Id]);
        subscriptions[2]!["destination"]!.ToJsonString().ShouldBe("""{"kind":"kafka","settings":{}}""");
        (await ReadAsync(one))["subscriptions"]!.AsArray().Select(s => (Guid)s!["id"]!).ShouldBe([stripe.Id]);
        (await ReadAsync(none))["subscriptions"]!.AsArray().ShouldBeEmpty();
        empty.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_deleted_or_unknown_subscription_gets_404()
    {
        await using var app = await StartAsync();
        var existing = Existing();
        _store.Rows.Add(existing);

        using var deleted = await SendAsync(app, HttpMethod.Delete, $"{Route}/{existing.Id}");

        deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        _store.Rows.ShouldBeEmpty();
        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Patch, HttpMethod.Delete })
        {
            using var response = await SendAsync(app, method, $"{Route}/{existing.Id}", method == HttpMethod.Patch ? """{"paused": true}""" : null);
            response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        }
    }

    [Fact]
    public async Task A_change_to_a_subscription_deleted_meanwhile_gets_404()
    {
        await using var app = await StartAsync();
        var existing = Existing();
        _store.Rows.Add(existing);
        _store.BeforeUpdate = _store.Rows.Clear;

        using var response = await SendAsync(app, HttpMethod.Patch, $"{Route}/{existing.Id}", """{"paused": true}""");

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("subscriptions:read", 200, 200, 403, 403, 403)]
    [InlineData("subscriptions:write", 403, 403, 201, 200, 204)]
    public async Task Reading_and_writing_need_their_own_scopes(string scope, int list, int get, int create, int change, int delete)
    {
        await using var app = await StartAsync();
        var existing = Existing();
        _store.Rows.Add(existing);
        var one = $"{Route}/{existing.Id}";

        var answers = new List<int>();
        foreach (var (method, path, body) in new[]
        {
            (HttpMethod.Get, Route, null),
            (HttpMethod.Get, one, null),
            (HttpMethod.Post, Route, Good()),
            (HttpMethod.Patch, one, """{"paused": true}"""),
            (HttpMethod.Delete, one, null),
        })
        {
            using var response = await SendAsync(app, method, path, body, scope);
            answers.Add((int)response.StatusCode);
        }

        answers.ShouldBe([list, get, create, change, delete]);
    }

    private static SubscriptionDestination Http(string url) => new("http", JsonSerializer.SerializeToElement(new { url }));

    private static Subscription Existing() => new(
        Guid.CreateVersion7(), "github", ["pull_request.*"], new Dictionary<string, string>(), Http(PublicUrl) with { Key = PublicUrl[..PublicUrl.IndexOf('?', StringComparison.Ordinal)] }, ["config:orders-2027"], 10, TimeSpan.FromHours(24), false, Now, Now);

    /// <summary>The smallest request that is accepted, with one field replaced or added.</summary>
    private static string Good(string? field = null, string value = "null")
    {
        var body = new Dictionary<string, string>
        {
            ["source"] = "\"github\"",
            ["eventTypePatterns"] = "[\"pull_request.*\"]",
            ["destination"] = $$$"""{"kind": "http", "settings": {"url": "{{{PublicUrl}}}"}}""",
            ["signingSecretRefs"] = "[\"config:orders-2027\"]",
        };
        if (field is not null)
        {
            body[field] = value;
        }

        return $"{{{string.Join(", ", body.Select(entry => $"\"{entry.Key}\": {entry.Value}"))}}}";
    }

    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response) => JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!;

    private void ShouldNotLog(string text) => _logs.Entries.ShouldNotContain(entry => entry.Text.Contains(text, StringComparison.Ordinal));

    private async Task<HttpResponseMessage> SendAsync(WebApplication app, HttpMethod method, string path, string? body = null, string scope = "subscriptions:read subscriptions:write")
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _issuer.Token(c => c["scope"] = scope));
        request.Content = body is null ? null : new StringContent(body, Encoding.UTF8, "application/json");
        return await app.GetTestClient().SendAsync(request, Ct);
    }

    private async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["HookR:Admin:Issuer"] = TestIssuer.Issuer,
            ["HookR:Admin:Audience"] = TestIssuer.Audience,
            ["HookR:Sources:github:Scheme"] = "github",
            ["HookR:Sources:github:Secrets:0:Value"] = Signing.NewSecret(),
            ["HookR:Sources:stripe:Scheme"] = "stripe",
            ["HookR:Sources:stripe:Secrets:0:Value"] = "whsec_" + Signing.NewSecret(),
            ["HookR:OutboundSecrets:orders-2027"] = "whsec_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["HookR:OutboundSecrets:orders-2028"] = "whsec_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        });
        builder.Logging.ClearProviders().SetMinimumLevel(LogLevel.Trace).AddProvider(_logs);
        builder.Services.AddSingleton<TimeProvider>(_clock);
        builder.Services.AddSingleton<IHostAddresses>(new MadeUpDns());
        builder.Services.AddSingleton<ISubscriptionStore>(_store);
        builder.Services.AddHookRIngest(builder.Configuration);
        builder.Services.AddHookRAdmin(builder.Configuration);
        builder.Services.AddHookRHttpSink();
        builder.Services.AddHookRAwsSinks();
        builder.Services.AddHookROutboundSecrets(builder.Configuration);
        builder.Services.AddSingleton<IDestinationSink, HandlerSink>();
        builder.Services.AddHookRHandler<AuditHandler>("audit");
        builder.Services.AddSingleton<IDestinationValidator>(new ValidatorWithNoSink());
        builder.Services.AddSingleton<DestinationSinkCatalog>();
        builder.Services.Configure<JwtBearerOptions>(HookRAdminExtensions.BearerScheme, options => options.BackchannelHttpHandler = _issuer);

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapHookRAdmin();
        await app.StartAsync(Ct);
        return app;
    }

    private sealed class AuditHandler : IWebhookHandler
    {
        public Task HandleAsync(DestinationMessage message, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class MadeUpDns : IHostAddresses
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) => host switch
        {
            "public.example" => Task.FromResult<IPAddress[]>([IPAddress.Parse("93.184.215.14")]),
            "private.example" => Task.FromResult<IPAddress[]>([IPAddress.Parse("10.0.0.5")]),
            _ => throw new SocketException((int)SocketError.HostNotFound),
        };
    }

    /// <summary>A kind this host could check but not send to.</summary>
    private sealed class ValidatorWithNoSink : IDestinationValidator
    {
        public string Kind => "sqs2";

        public Task<IReadOnlyList<string>> ValidateAsync(Subscription subscription, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public SubscriptionDestination Mask(SubscriptionDestination destination) => destination;

        public string? KeyFor(SubscriptionDestination destination) => null;
    }

    private sealed class MemoryStore : ISubscriptionStore
    {
        public List<Subscription> Rows { get; } = [];

        public List<string> Writes { get; } = [];

        public Action? BeforeUpdate { get; set; }

        public Task<IReadOnlyList<Subscription>> ListAsync(string source, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Subscription>>([.. Rows.Where(row => row.Source == source)]);

        public Task<IReadOnlyList<Subscription>> ListAllAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Subscription>>([.. Rows]);

        public Task<Subscription?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Rows.SingleOrDefault(row => row.Id == id));

        public Task CreateAsync(Subscription subscription, CancellationToken cancellationToken)
        {
            Writes.Add("create");
            Rows.Add(subscription);
            return Task.CompletedTask;
        }

        public Task<bool> UpdateAsync(Subscription subscription, CancellationToken cancellationToken)
        {
            Writes.Add("update");
            BeforeUpdate?.Invoke();
            var index = Rows.FindIndex(row => row.Id == subscription.Id);
            if (index < 0)
            {
                return Task.FromResult(false);
            }

            Rows[index] = subscription;
            return Task.FromResult(true);
        }

        public Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken)
        {
            Writes.Add("delete");
            return Task.FromResult(Rows.RemoveAll(row => row.Id == id) > 0);
        }
    }
}

/// <summary>
/// The whole product in the real host (card P-15): subscriptions set up with a token, a signed webhook in, and a signed
/// request out to a real HTTPS server.
/// </summary>
[Trait("Category", "Integration")]
[Collection(HostTests.Name)]
public sealed class SubscriptionHostTests(IngestFixture fixture) : IClassFixture<IngestFixture>
{
    private const string HiddenPath = "do-not-show-3c9a";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly string _eventType = "t_" + UniqueToken.New();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_subscription_made_with_a_token_gets_one_signed_request_then_waits_while_paused_and_ends_when_deleted()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var secret = "whsec_" + Convert.ToBase64String(key);
        var logs = new CapturingLoggerProvider();
        using var issuer = new TestIssuer(DateTimeOffset.UtcNow);
        await using var server = await HttpsServer.StartAsync(Ct);
        await using var host = Host(server, issuer, secret, logs);
        using var admin = host.CreateClient();
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", issuer.Token(c => c["scope"] = "subscriptions:read subscriptions:write"));
        var answers = new List<string>();

        // Create one, send the published GitHub vector, and read what arrives.
        var id = await CreateAsync(admin, server, "/first/" + HiddenPath, answers);
        await PostAsync(host, fixture.GitHub.Body, fixture.GitHub.Signature);
        await ArrivedAsync(server, "/first/", count: 1);

        var request = server.Requests.ShouldHaveSingleItem();
        request.PathAndQuery.ShouldBe($"/first/{HiddenPath}?token={HiddenPath}");
        byte[] signed = [.. Encoding.UTF8.GetBytes($"{request.Headers["webhook-id"]}.{request.Headers["webhook-timestamp"]}."), .. request.Body];
        request.Headers["webhook-signature"].ShouldBe("v1," + Convert.ToBase64String(HMACSHA256.HashData(key, signed)));

        // Paused, it gets nothing. A second subscription to the same event shows that the dispatcher went past it.
        await ChangeAsync(admin, id, """{"paused": true}""", answers);
        var second = await CreateAsync(admin, server, "/second/" + HiddenPath, answers);
        await PostNewAsync(host);
        await ArrivedAsync(server, "/second/", count: 1);
        (await StatesAsync(id)).ShouldBe([("Delivered", 1), ("Pending", 0)]);

        await ChangeAsync(admin, id, """{"paused": false}""", answers);
        await ArrivedAsync(server, "/first/", count: 2);

        // Deleted while it waits, its delivery is cancelled.
        await ChangeAsync(admin, id, """{"paused": true}""", answers);
        await PostNewAsync(host);
        await ArrivedAsync(server, "/second/", count: 2);
        using var deleted = await admin.DeleteAsync($"/api/v1/subscriptions/{id}", Ct);
        deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await StatesAsync(id))[^1].ShouldBe(("Cancelled", 0));
        server.Requests.Count(r => r.PathAndQuery.StartsWith("/first/", StringComparison.Ordinal)).ShouldBe(2);

        answers.Add(await admin.GetStringAsync("/api/v1/subscriptions", Ct));
        answers[^1].ShouldContain(second.ToString());
        answers[^1].ShouldNotContain(id.ToString());
        foreach (var hidden in new[] { HiddenPath, secret, secret["whsec_".Length..], Convert.ToHexString(key) })
        {
            answers.ShouldAllBe(answer => !answer.Contains(hidden, StringComparison.Ordinal));
            logs.Entries.ShouldNotContain(entry => entry.Text.Contains(hidden, StringComparison.OrdinalIgnoreCase));
        }

        logs.Entries.ShouldContain(entry => entry.Text.StartsWith("Admin call DELETE /api/v1/subscriptions/{id:guid} by operator-1: 204", StringComparison.Ordinal));
    }

    private WebApplicationFactory<Program> Host(HttpsServer server, TestIssuer issuer, string secret, CapturingLoggerProvider logs) => fixture.Create(
        new Dictionary<string, string?>
        {
            ["ConnectionStrings:HookR"] = fixture.Database.ConnectionString,
            ["HookR:Admin:Issuer"] = TestIssuer.Issuer,
            ["HookR:Admin:Audience"] = TestIssuer.Audience,
            ["HookR:Sources:github:Scheme"] = "github",
            ["HookR:Sources:github:Secrets:0:Value"] = fixture.GitHub.Secret,
            ["HookR:Dispatcher:PollInterval"] = "00:00:00.020",
            ["HookR:OutboundSecrets:orders-2027"] = secret,
            ["HookR:Http:AllowedDestinations:0"] = string.Create(CultureInfo.InvariantCulture, $"localhost:{server.Port}"),
        },
        services =>
        {
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<ServerTrust>(server.Trust());
            services.AddSingleton<ILoggerProvider>(logs);
            services.Configure<JwtBearerOptions>(HookRAdminExtensions.BearerScheme, options => options.BackchannelHttpHandler = issuer);
        },
        runDispatcher: true);

    private async Task<Guid> CreateAsync(HttpClient admin, HttpsServer server, string path, List<string> answers)
    {
        var body = $$$"""
            {
              "source": "github",
              "eventTypePatterns": ["{{{_eventType}}}"],
              "destination": {"kind": "http", "settings": {"url": "{{{server.Url(path)}}}?token={{{HiddenPath}}}"}},
              "signingSecretRefs": ["config:orders-2027"]
            }
            """;
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await admin.PostAsync("/api/v1/subscriptions", content, Ct);
        var answer = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, answer);
        answers.Add(answer);
        return (Guid)JsonNode.Parse(answer)!["id"]!;
    }

    private static async Task ChangeAsync(HttpClient admin, Guid id, string body, List<string> answers)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await admin.PatchAsync($"/api/v1/subscriptions/{id}", content, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        answers.Add(await response.Content.ReadAsStringAsync(Ct));
    }

    private Task PostNewAsync(WebApplicationFactory<Program> host)
    {
        var body = $$"""{"n":"{{UniqueToken.New()}}"}""";
        return PostAsync(host, body, Signing.GitHub(fixture.GitHub.Secret, body));
    }

    private async Task PostAsync(WebApplicationFactory<Program> host, string body, string signature)
    {
        using var client = host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/hooks/github") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Hub-Signature-256", signature);
        request.Headers.Add("X-GitHub-Delivery", Guid.NewGuid().ToString());
        request.Headers.Add("X-GitHub-Event", _eventType);
        using var response = await client.SendAsync(request, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
    }

    private static async Task ArrivedAsync(HttpsServer server, string path, int count)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(Patience);
        while (server.Requests.Count(request => request.PathAndQuery.StartsWith(path, StringComparison.Ordinal)) < count)
        {
            await Task.Delay(20, timeout.Token);
        }
    }

    /// <summary>The subscription's deliveries, oldest first, once none of them is being attempted.</summary>
    private async Task<IReadOnlyList<(string State, int Attempts)>> StatesAsync(Guid subscription)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(Patience);
        await using var connection = new NpgsqlConnection(fixture.Database.MigratorConnectionString);
        await connection.OpenAsync(timeout.Token);
        while (true)
        {
            var rows = new List<(string State, int Attempts)>();
            await using (var command = new NpgsqlCommand(
                "SELECT state, attempt_count FROM outbox_deliveries WHERE subscription_id = @id ORDER BY created_at", connection))
            {
                command.Parameters.AddWithValue("id", subscription);
                await using var reader = await command.ExecuteReaderAsync(timeout.Token);
                while (await reader.ReadAsync(timeout.Token))
                {
                    rows.Add((reader.GetString(0), reader.GetInt32(1)));
                }
            }

            if (rows.All(row => row.State != nameof(DeliveryState.Leased)))
            {
                return rows;
            }

            await Task.Delay(20, timeout.Token);
        }
    }
}
