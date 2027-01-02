using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using HookR.Core.Delivery;
using HookR.Core.Envelope;
using HookR.Core.Routing;
using HookR.Core.Verification;
using HookR.Verifiers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace HookR.Sinks.Http.Tests;

/// <summary>The HTTP sink against a real HTTPS server on localhost (card P-11). Every secret is generated.</summary>
public sealed class HttpSinkTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Now);
    private readonly StubSecrets _secrets = new(RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(24));
    private HttpsServer _server = null!;
    private HttpSink _sink = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _server = await HttpsServer.StartAsync(Ct);
        _sink = new HttpSink(_secrets, _clock, Listing($"localhost:{_server.Port}"), _server.Trust());
    }

    public async ValueTask DisposeAsync()
    {
        _sink.Dispose();
        await _server.DisposeAsync();
    }

    [Fact]
    public async Task It_posts_the_envelope_signed_so_that_HookRs_own_verifier_accepts_it_with_either_secret()
    {
        var message = Message(_server.Url("/hooks/in?tenant=a%20b"));

        (await _sink.SendAsync(message, Ct)).ShouldBe(DeliveryAttemptResult.Success);

        var request = _server.Requests.ShouldHaveSingleItem();
        request.Method.ShouldBe("POST");
        request.PathAndQuery.ShouldBe("/hooks/in?tenant=a%20b");
        request.ContentType.ShouldBe("application/cloudevents+json");
        request.Body.ShouldBe(message.Envelope.ToJson());
        request.Headers["webhook-id"].ShouldBe("key-1");
        request.Headers["webhook-timestamp"].ShouldBe(Now.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers["webhook-signature"].Split(' ').Length.ShouldBe(2);

        var verifier = new StandardWebhooksVerifier(_clock, new StandardWebhooksVerifierOptions());
        var received = new WebhookRequest(request.Body, request.Headers, null);
        verifier.Verify(received, [new SigningSecret(_secrets.Keys[0], null)]).IsValid.ShouldBeTrue();
        verifier.Verify(received, [new SigningSecret(_secrets.Keys[1], null)]).IsValid.ShouldBeTrue();
        verifier.Verify(received, [new SigningSecret(RandomNumberGenerator.GetBytes(32), null)]).IsValid.ShouldBeFalse();
    }

    [Fact]
    public async Task A_retry_keeps_the_id_and_carries_a_new_timestamp_and_signature()
    {
        var message = Message(_server.Url("/"));

        await _sink.SendAsync(message, Ct);
        _clock.Advance(TimeSpan.FromMinutes(20));
        await _sink.SendAsync(message with { Attempt = 2 }, Ct);

        var (first, second) = (_server.Requests[0], _server.Requests[1]);
        second.Headers["webhook-id"].ShouldBe(first.Headers["webhook-id"]);
        second.Headers["webhook-timestamp"].ShouldBe((Now.ToUnixTimeSeconds() + 1200).ToString(System.Globalization.CultureInfo.InvariantCulture));
        second.Headers["webhook-signature"].ShouldNotBe(first.Headers["webhook-signature"]);
        new StandardWebhooksVerifier(_clock, new StandardWebhooksVerifierOptions())
            .Verify(new WebhookRequest(second.Body, second.Headers, null), [new SigningSecret(_secrets.Keys[0], null)]).IsValid.ShouldBeTrue();
    }

    [Theory]
    [InlineData(200, null)]
    [InlineData(202, null)]
    [InlineData(204, null)]
    [InlineData(299, null)]
    [InlineData(304, "http_304")]
    [InlineData(400, "http_400")]
    [InlineData(410, "http_410")]
    [InlineData(500, "http_500")]
    public async Task Only_a_2xx_succeeds(int status, string? errorCode)
    {
        _server.Respond = Answer(status);

        (await _sink.SendAsync(Message(_server.Url("/")), Ct)).ShouldBe(new DeliveryAttemptResult(errorCode is null, errorCode, null));
    }

    [Theory]
    [InlineData(503, "120", 120)]
    [InlineData(429, "Sun, 13 Dec 2026 12:05:00 GMT", 300)]
    [InlineData(500, "120", null)]
    [InlineData(503, "soon", null)]
    public async Task Retry_After_is_passed_on_for_429_and_503(int status, string retryAfter, int? seconds)
    {
        _server.Respond = Answer(status, ("Retry-After", retryAfter));

        var result = await _sink.SendAsync(Message(_server.Url("/")), Ct);

        result.ShouldBe(DeliveryAttemptResult.Failure($"http_{status}", seconds is { } s ? TimeSpan.FromSeconds(s) : null));
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task A_redirect_fails_and_its_target_gets_no_request(int status)
    {
        _server.Respond = Answer(status, ("Location", _server.Url("/target")));

        (await _sink.SendAsync(Message(_server.Url("/start")), Ct)).ShouldBe(DeliveryAttemptResult.Failure($"http_{status}"));

        _server.Requests.Select(request => request.PathAndQuery).ShouldBe(["/start"]);
    }

    [Fact]
    public async Task With_no_resolvable_secret_or_none_named_nothing_is_sent()
    {
        var message = Message(_server.Url("/"));

        (await _sink.SendAsync(message with { SigningSecretRefs = ["config:missing"] }, Ct)).ShouldBe(DeliveryAttemptResult.Failure("secret_unavailable"));
        (await _sink.SendAsync(message with { SigningSecretRefs = [] }, Ct)).ShouldBe(DeliveryAttemptResult.Failure("secret_unavailable"));

        // A provider that breaks its contract still can't make the sink send unsigned.
        _secrets.Override = [];
        (await _sink.SendAsync(message, Ct)).ShouldBe(DeliveryAttemptResult.Failure("secret_unavailable"));

        _server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Settings_the_validator_would_refuse_send_nothing()
    {
        (await _sink.SendAsync(Message($"http://localhost:{_server.Port}/"), Ct)).ShouldBe(DeliveryAttemptResult.Failure("sink_error"));

        _server.Requests.ShouldBeEmpty();
        await Should.ThrowAsync<ArgumentNullException>(() => _sink.SendAsync(null!, Ct));
    }

    [Fact]
    public async Task A_certificate_that_is_not_trusted_is_tls_failed_and_sends_nothing()
    {
        using var strict = new HttpSink(_secrets, _clock, Listing($"localhost:{_server.Port}"), new ServerTrust());

        (await strict.SendAsync(Message(_server.Url("/")), Ct)).ShouldBe(DeliveryAttemptResult.Failure("tls_failed"));

        _server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_port_nobody_listens_on_and_a_connection_that_breaks_are_connect_failed()
    {
        int freePort;
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            freePort = ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        using var other = new HttpSink(_secrets, _clock, Listing($"localhost:{freePort}"), new ServerTrust());
        (await other.SendAsync(Message($"https://localhost:{freePort}/"), Ct)).ShouldBe(DeliveryAttemptResult.Failure("connect_failed"));

        _server.Respond = context =>
        {
            context.Abort();
            return Task.CompletedTask;
        };
        (await _sink.SendAsync(Message(_server.Url("/")), Ct)).ShouldBe(DeliveryAttemptResult.Failure("connect_failed"));
    }

    [Fact]
    public async Task The_attempt_ends_at_the_response_headers_and_never_waits_for_the_body()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.Respond = async context =>
        {
            await context.Response.WriteAsync("the first part", CancellationToken.None);
            await context.Response.Body.FlushAsync(CancellationToken.None);
            await release.Task;
        };

        (await _sink.SendAsync(Message(_server.Url("/")), Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBe(DeliveryAttemptResult.Success);

        release.SetResult();
    }

    [Fact]
    public async Task A_cancelled_attempt_stops_and_throws_so_the_dispatcher_can_name_it()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.Respond = async _ =>
        {
            arrived.SetResult();
            await release.Task;
        };
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var sending = _sink.SendAsync(Message(_server.Url("/")), attempt.Token);
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await attempt.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => sending);
        release.SetResult();
    }

    [Fact]
    public async Task A_cookie_is_not_sent_back_and_no_proxy_or_redirect_is_used()
    {
        _server.Respond = Answer(200, ("Set-Cookie", "session=1; Path=/"));

        await _sink.SendAsync(Message(_server.Url("/")), Ct);
        await _sink.SendAsync(Message(_server.Url("/")), Ct);

        _server.Requests.Count.ShouldBe(2);
        _server.Requests.ShouldAllBe(request => !request.Headers.ContainsKey("Cookie"));
        using var handler = HttpSink.CreateHandler(Listing(), new ServerTrust());
        handler.UseProxy.ShouldBeFalse();
        handler.AllowAutoRedirect.ShouldBeFalse();
        _sink.Kind.ShouldBe("http");
    }

    private static DestinationConnector Listing(params string[] pairs)
    {
        var options = new HttpDestinationOptions();
        foreach (var pair in pairs)
        {
            options.AllowedDestinations.Add(pair);
        }

        return new DestinationConnector(Options.Create(options), new SystemHostAddresses(), new TcpDialer());
    }

    private static Func<HttpContext, Task> Answer(int status, params (string Name, string Value)[] headers) => context =>
    {
        context.Response.StatusCode = status;
        foreach (var (name, value) in headers)
        {
            context.Response.Headers[name] = value;
        }

        return Task.CompletedTask;
    };

    private static DestinationMessage Message(string url) => new(
        new CloudEventEnvelope(
            Guid.CreateVersion7(), "github", "github.push", Now, "application/json", null, new Dictionary<string, string>(), """{"ref":"main"}"""u8.ToArray()),
        new SubscriptionDestination("http", JsonSerializer.SerializeToElement(new { url })),
        ["config:new", "config:old"],
        "key-1",
        Attempt: 1);

    /// <summary>Two named secrets, all or nothing, as the port asks.</summary>
    private sealed class StubSecrets(params byte[][] keys) : IOutboundSecretProvider
    {
        private readonly Dictionary<string, ReadOnlyMemory<byte>> _byName = new() { ["config:new"] = keys[0], ["config:old"] = keys[1] };

        public byte[][] Keys => keys;

        public IReadOnlyList<ReadOnlyMemory<byte>>? Override { get; set; }

        public ValueTask<IReadOnlyList<ReadOnlyMemory<byte>>?> ResolveAsync(IReadOnlyList<string> references, CancellationToken cancellationToken) =>
            new(Override ?? (references.Count > 0 && references.All(_byName.ContainsKey) ? [.. references.Select(name => _byName[name])] : null));
    }
}
