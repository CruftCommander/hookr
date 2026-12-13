namespace HookR.Verifiers;

/// <summary>How the signature in a Generic HMAC header is written.</summary>
public enum SignatureEncoding
{
    /// <summary>Hexadecimal, either case.</summary>
    Hex,

    /// <summary>Standard base64 with padding.</summary>
    Base64,
}

/// <summary>Whether a Generic HMAC source rejects old or future timestamps.</summary>
public enum ReplayProtection
{
    /// <summary>The signed timestamp must be within <see cref="GenericHmacOptions.Tolerance"/> of now.</summary>
    Timestamp,

    /// <summary>
    /// No replay protection. Must be chosen explicitly; the host logs it once at startup. Use it only for a provider
    /// that signs no timestamp.
    /// </summary>
    None,
}

/// <summary>
/// Settings for <see cref="GenericHmacVerifier"/>, which covers any provider that signs a template of a timestamp and
/// the body with HMAC. <see cref="GenericHmacOptionsValidator"/> checks them at startup. The signing secrets are not
/// here: like every scheme, they belong to the source and reach the verifier on each call.
/// </summary>
public sealed class GenericHmacOptions
{
    /// <summary>The header that carries the signature, for example <c>X-Signature</c>. Required.</summary>
    public string SignatureHeader { get; set; } = string.Empty;

    /// <summary>The hash function: <see cref="HmacAlgorithm.Sha256"/> (default) or <see cref="HmacAlgorithm.Sha512"/>.</summary>
    public HmacAlgorithm Algorithm { get; set; } = HmacAlgorithm.Sha256;

    /// <summary>How the signature is written: <see cref="SignatureEncoding.Hex"/> (default) or base64.</summary>
    public SignatureEncoding Encoding { get; set; } = SignatureEncoding.Hex;

    /// <summary>Text before the encoded signature in the header, such as <c>sha256=</c>. May be empty.</summary>
    public string Prefix { get; set; } = string.Empty;

    /// <summary>The header that carries the Unix timestamp, when the provider signs one.</summary>
    public string? TimestampHeader { get; set; }

    /// <summary>
    /// What is signed. Only two placeholders exist: <c>{timestamp}</c> and <c>{body}</c>. <c>{body}</c> must appear
    /// exactly once, at the end, as every known provider signs it. Defaults to <c>{body}</c>.
    /// </summary>
    public string Template { get; set; } = GenericHmacOptionsValidator.BodyPlaceholder;

    /// <summary>
    /// Whether old and future timestamps are rejected. Left unset, it means <see cref="Verifiers.ReplayProtection.Timestamp"/>
    /// when a timestamp is configured, and a startup error when none is: turning replay protection off must be a choice.
    /// </summary>
    public ReplayProtection? ReplayProtection { get; set; }

    /// <summary>How far the signed timestamp may be from now, in either direction. Defaults to five minutes.</summary>
    public TimeSpan Tolerance { get; set; } = SignedTimestamp.DefaultTolerance;
}
