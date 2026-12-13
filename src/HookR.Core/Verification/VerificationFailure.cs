namespace HookR.Core.Verification;

/// <summary>Why a webhook failed verification. The ingest route maps every value to 401 without detail.</summary>
public enum VerificationFailure
{
    /// <summary>The signature header, or a part the signature covers (such as Standard Webhooks' id), is absent.</summary>
    MissingSignature,

    /// <summary>The signature is present but cannot be parsed or decoded (bad prefix, bad hex or base64, wrong length).</summary>
    MalformedSignature,

    /// <summary>The signature decodes, but no usable secret produces it.</summary>
    SignatureMismatch,

    /// <summary>The scheme signs a timestamp and the request carries none.</summary>
    MissingTimestamp,

    /// <summary>The timestamp is present but is not a valid Unix time in seconds.</summary>
    MalformedTimestamp,

    /// <summary>The signed timestamp is too far in the past or the future.</summary>
    TimestampOutsideTolerance,

    /// <summary>The secrets list is empty or every secret has expired.</summary>
    NoUsableSecret,
}
