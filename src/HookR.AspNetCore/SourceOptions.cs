using HookR.Verifiers;

namespace HookR.AspNetCore;

/// <summary>
/// One webhook source, bound from <c>HookR:Sources:{name}</c>. The name is the <c>{source}</c> in
/// <c>POST /hooks/{source}</c>. <see cref="SourceOptionsValidator"/> checks every source at startup.
/// </summary>
public sealed class SourceOptions
{
    /// <summary>The default body size cap: 1 MiB.</summary>
    public const long DefaultMaxBodyBytes = 1024 * 1024;

    /// <summary>The verifier scheme, for example <c>github</c> or <c>stripe</c>.</summary>
    public string Scheme { get; set; } = string.Empty;

    /// <summary>
    /// Signing secrets, tried in order, so a new secret can be added before the old one expires. Supply the values
    /// from configuration (environment variables or a secret store), never from a committed file.
    /// </summary>
    public IList<SecretOptions> Secrets { get; } = [];

    /// <summary>The largest body accepted, in bytes. A larger body gets <c>413</c> before it is verified.</summary>
    public long MaxBodyBytes { get; set; } = DefaultMaxBodyBytes;

    /// <summary>
    /// <c>generic-hmac</c> only: the header that carries the provider's event id. It must be covered by the signed
    /// template, or a resent body could carry a new id and be stored twice; startup fails when it is not. Set this or
    /// <see cref="DedupJsonPath"/>, not both. With neither, the body hash is the dedup key.
    /// </summary>
    public string? DedupHeader { get; set; }

    /// <summary>
    /// <c>generic-hmac</c> only: the body field that carries the provider's event id, for example <c>$.id</c>
    /// (<see cref="Core.Dedup.JsonFieldPath"/>). The body is signed, so the field always is.
    /// </summary>
    public string? DedupJsonPath { get; set; }

    /// <summary>Options for the <c>stripe</c> scheme.</summary>
    public StripeVerifierOptions Stripe { get; set; } = new();

    /// <summary>Options for the <c>slack</c> scheme.</summary>
    public SlackVerifierOptions Slack { get; set; } = new();

    /// <summary>Options for the <c>standard-webhooks</c> scheme.</summary>
    public StandardWebhooksVerifierOptions StandardWebhooks { get; set; } = new();

    /// <summary>Options for the <c>generic-hmac</c> scheme.</summary>
    public GenericHmacOptions GenericHmac { get; set; } = new();
}

/// <summary>One signing secret of a source.</summary>
public sealed class SecretOptions
{
    /// <summary>The secret as the provider shows it (for Standard Webhooks, the <c>whsec_</c> value).</summary>
    public string Value { get; set; } = string.Empty;

    /// <summary>When the secret stops being accepted; null for no expiry.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }
}

/// <summary>HookR's ingest settings, bound from the <c>HookR</c> configuration section.</summary>
public sealed class HookROptions
{
    /// <summary>The configuration section name.</summary>
    public const string SectionName = "HookR";

    /// <summary>The configured sources, by name.</summary>
    public IDictionary<string, SourceOptions> Sources { get; } = new Dictionary<string, SourceOptions>(StringComparer.Ordinal);
}
