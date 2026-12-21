using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using HookR.Core.Dedup;
using HookR.Core.Envelope;
using HookR.Core.Storage;
using HookR.Core.Verification;
using HookR.Storage.Postgres;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HookR.AspNetCore.Tests;

/// <summary>A verifier that counts its calls and rejects everything, to prove a path never reached it.</summary>
public sealed class SpyVerifierProvider : VerifierProvider
{
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public override string Scheme => "spy";

    public override IWebhookVerifier Create(SourceOptions source, TimeProvider timeProvider) => new SpyVerifier(this);

    public override IDedupKeyExtractor CreateDedupKeyExtractor(SourceOptions source) => new GenericHmacDedupKeyExtractor(null, null);

    public override IEventMetadataReader CreateEventMetadataReader(SourceOptions source) => new GenericHmacEventMetadataReader(null, null);

    private sealed class SpyVerifier(SpyVerifierProvider owner) : IWebhookVerifier
    {
        public string Scheme => "spy";

        public VerificationResult Verify(WebhookRequest request, IReadOnlyList<SigningSecret> secrets)
        {
            Interlocked.Increment(ref owner._calls);
            return VerificationResult.Failed(VerificationFailure.SignatureMismatch);
        }
    }
}

/// <summary>Keeps every log message and every structured value, so a test can search them for leaked data.</summary>
public sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<(string Category, LogLevel Level, string Text)> _entries = new();

    public IReadOnlyList<(string Category, LogLevel Level, string Text)> Entries => [.. _entries];

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName, _entries);

    public void Dispose()
    {
    }

    private sealed class Logger(string category, ConcurrentQueue<(string, LogLevel, string)> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var text = new StringBuilder(formatter(state, exception));
            if (state is IEnumerable<KeyValuePair<string, object?>> values)
            {
                foreach (var (key, value) in values)
                {
                    text.Append(" | ").Append(key).Append('=').Append(value);
                }
            }

            if (exception is not null)
            {
                text.Append(" | ").Append(exception);
            }

            entries.Enqueue((category, logLevel, text.ToString()));
        }
    }
}

/// <summary>Signs test requests with generated secrets, the way each provider does.</summary>
public static class Signing
{
    public static string NewSecret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    public static string Slack(string secret, long timestamp, string body) =>
        "v0=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"v0:{timestamp}:{body}")));

    public static string Stripe(string secret, long timestamp, string body) =>
        $"t={timestamp},v1=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{timestamp}.{body}")));

    public static string StandardWebhooks(byte[] key, string id, long timestamp, byte[] body)
    {
        var signed = Encoding.UTF8.GetBytes($"{id}.{timestamp}.").Concat(body).ToArray();
        return "v1," + Convert.ToBase64String(HMACSHA256.HashData(key, signed));
    }

    public static string GitHub(string secret, string body) =>
        "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body)));
}

/// <summary>
/// Unique values for webhook bodies that ingest must store. Ingest refuses any body with a card number in it (plan,
/// Compliance), and a random hex GUID holds a run of 13 to 19 digits that starts with a card prefix and passes the Luhn
/// check about once in every 1,500 draws, so a GUID in a body made a test fail at random. A token carries the same 128
/// random bits as the letters a to p: just as unique, and with no digit the card check could match.
/// </summary>
public static class UniqueToken
{
    public const int Length = 32;

    public static string New() => string.Create(Length, Guid.NewGuid(), static (letters, guid) =>
    {
        Span<byte> bytes = stackalloc byte[16];
        guid.TryWriteBytes(bytes);
        for (var i = 0; i < bytes.Length; i++)
        {
            letters[2 * i] = (char)('a' + (bytes[i] >> 4));
            letters[(2 * i) + 1] = (char)('a' + (bytes[i] & 0xF));
        }
    });
}

/// <summary>Passes every event to PostgreSQL and keeps a copy, so a test can read the envelope the host built.</summary>
public sealed class CapturingInboxStore(PostgresInboxStore inner) : IInboxStore
{
    private readonly ConcurrentQueue<InboxEvent> _events = new();

    public IReadOnlyList<InboxEvent> Events => [.. _events];

    public Task<AcceptResult> AcceptAsync(InboxEvent inboxEvent, IReadOnlyList<Guid> subscriptionIds, CancellationToken cancellationToken)
    {
        _events.Enqueue(inboxEvent);
        return inner.AcceptAsync(inboxEvent, subscriptionIds, cancellationToken);
    }
}

/// <summary>A store that fails, to prove an unhandled error becomes Problem Details with nothing leaked.</summary>
public sealed class FailingInboxStore : IInboxStore
{
    public const string Secret = "do-not-leak-0f3c";

    public Task<AcceptResult> AcceptAsync(InboxEvent inboxEvent, IReadOnlyList<Guid> subscriptionIds, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("store failed: " + Secret);
}

public static class TestServices
{
    public static void CaptureInboxEvents(this IServiceCollection services)
    {
        services.AddSingleton<PostgresInboxStore>();
        services.AddSingleton<CapturingInboxStore>();
        services.AddSingleton<IInboxStore>(provider => provider.GetRequiredService<CapturingInboxStore>());
    }
}
