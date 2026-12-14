using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using HookR.Core.Dedup;
using HookR.Core.Verification;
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

    public static string GitHub(string secret, string body) =>
        "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body)));
}
