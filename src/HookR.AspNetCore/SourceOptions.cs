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

    /// <summary>
    /// <c>generic-hmac</c> only: the header that carries the provider's event type. Set this or
    /// <see cref="EventTypeJsonPath"/>, not both. With neither, the type is <c>{source}.webhook</c>.
    /// </summary>
    public string? EventTypeHeader { get; set; }

    /// <summary><c>generic-hmac</c> only: the body field that carries the provider's event type, for example <c>$.type</c>.</summary>
    public string? EventTypeJsonPath { get; set; }

    /// <summary>
    /// The body field that carries the provider's resource version or updated-at, for example
    /// <c>$.data.object.updated</c>. It becomes the <c>resourceversion</c> extension, so subscribers can drop stale
    /// updates (plan, Non-goals). Unset: no extension.
    /// </summary>
    public string? ResourceVersionJsonPath { get; set; }

    /// <summary>
    /// Body fields that identify a data subject, for example <c>$.customer.email</c>. Each value found is stored in the
    /// erasure index as an HMAC (<see cref="SubjectKeyOptions"/>), never as plain text.
    /// </summary>
    public IList<string> SubjectKeyPaths { get; } = [];

    /// <summary>
    /// Field paths the card-number detector skips, exactly as a rejection reports them, for example
    /// <c>$.data.object.id</c>. Write <c>[*]</c> for any index of an array, for example <c>$.line_items[*].id</c>. An
    /// exclusion covers the field and everything under it, so a card number typed there is stored. Use it for a known id
    /// field that a false positive named.
    /// </summary>
    public IList<string> CardDetectionExcludedPaths { get; } = [];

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

    /// <summary>The HMAC keys for the erasure index. Required once any source sets <see cref="SourceOptions.SubjectKeyPaths"/>.</summary>
    public SubjectKeyOptions SubjectKeys { get; set; } = new();
}

/// <summary>
/// HMAC keys for the erasure index, bound from <c>HookR:SubjectKeys</c>. Supply the key values from the environment or
/// a secret store, never a committed file. A retired version stays configured until no stored row uses it; M7 moves
/// the keys to a secret store.
/// </summary>
public sealed class SubjectKeyOptions
{
    /// <summary>The version new rows are written with. It must name one of <see cref="Keys"/>.</summary>
    public int? CurrentVersion { get; set; }

    /// <summary>Base64 keys of at least 32 bytes, by positive version number, for example <c>Keys:1</c>.</summary>
    public IDictionary<string, string> Keys { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
}
