using System.Buffers;
using System.Security.Cryptography;
using HookR.Core.Verification;

namespace HookR.Verifiers;

/// <summary>The HMAC hash functions the built-in verifiers use.</summary>
public enum HmacAlgorithm
{
    /// <summary>HMAC-SHA256, used by every built-in provider scheme.</summary>
    Sha256,

    /// <summary>HMAC-SHA512, available to the Generic HMAC verifier.</summary>
    Sha512,
}

/// <summary>
/// Shared primitives for HMAC-based verifiers: compute a MAC over the signed content without copying the
/// body, compare in constant time, and decode a signature from hex or base64. Decoding never throws on
/// untrusted input; it returns false, which a verifier reports as <c>MalformedSignature</c>.
/// </summary>
public static class HmacSignature
{
    /// <summary>The digest length in bytes for <paramref name="algorithm"/>.</summary>
    /// <param name="algorithm">The hash function.</param>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined <see cref="HmacAlgorithm"/>.</exception>
    public static int DigestLength(HmacAlgorithm algorithm) => algorithm switch
    {
        HmacAlgorithm.Sha256 => HMACSHA256.HashSizeInBytes,
        HmacAlgorithm.Sha512 => HMACSHA512.HashSizeInBytes,
        _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "Unknown HMAC algorithm."),
    };

    /// <summary>Computes the HMAC of <paramref name="data"/>.</summary>
    /// <param name="algorithm">The hash function.</param>
    /// <param name="key">The secret key.</param>
    /// <param name="data">The signed content.</param>
    public static byte[] Compute(HmacAlgorithm algorithm, ReadOnlySpan<byte> key, ReadOnlySpan<byte> data) =>
        Compute(algorithm, key, [], data);

    /// <summary>
    /// Computes the HMAC of <paramref name="prefix"/> followed by <paramref name="body"/>, without joining them
    /// into one buffer. Schemes that sign a timestamp put it in the prefix, such as <c>v0:1531420618:</c>.
    /// </summary>
    /// <param name="algorithm">The hash function.</param>
    /// <param name="key">The secret key.</param>
    /// <param name="prefix">The bytes signed before the body.</param>
    /// <param name="body">The raw request body.</param>
    public static byte[] Compute(
        HmacAlgorithm algorithm, ReadOnlySpan<byte> key, ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> body)
    {
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithm(algorithm), key);
        hmac.AppendData(prefix);
        hmac.AppendData(body);
        return hmac.GetHashAndReset();
    }

    /// <summary>
    /// Compares two digests in time that depends only on their length, so a caller cannot learn how many
    /// leading bytes of a forged signature were right.
    /// </summary>
    /// <param name="expected">The digest computed from a secret.</param>
    /// <param name="actual">The digest decoded from the request.</param>
    public static bool FixedTimeEquals(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual) =>
        CryptographicOperations.FixedTimeEquals(expected, actual);

    /// <summary>
    /// Decodes a hex digest of exactly <paramref name="expectedLength"/> bytes. Upper- and lowercase digits are
    /// accepted. Returns false, never throws, for a wrong length or a character that is not a hex digit.
    /// </summary>
    /// <param name="text">The hex text from the request.</param>
    /// <param name="expectedLength">The digest length in bytes.</param>
    /// <param name="digest">The decoded bytes, or an empty array when decoding fails.</param>
    public static bool TryDecodeHex(ReadOnlySpan<char> text, int expectedLength, out byte[] digest)
    {
        digest = [];
        if (text.Length != expectedLength * 2)
        {
            return false;
        }

        var buffer = new byte[expectedLength];
        if (Convert.FromHexString(text, buffer, out _, out _) != OperationStatus.Done)
        {
            return false;
        }

        digest = buffer;
        return true;
    }

    /// <summary>
    /// Decodes a standard (not URL-safe) base64 digest of exactly <paramref name="expectedLength"/> bytes.
    /// Returns false, never throws, for invalid base64 or a digest of the wrong length.
    /// </summary>
    /// <param name="text">The base64 text from the request.</param>
    /// <param name="expectedLength">The digest length in bytes.</param>
    /// <param name="digest">The decoded bytes, or an empty array when decoding fails.</param>
    public static bool TryDecodeBase64(ReadOnlySpan<char> text, int expectedLength, out byte[] digest)
    {
        digest = [];
        // Padded base64 of n bytes is 4 * ceil(n / 3) characters; anything else cannot be the digest.
        if (text.Length != (expectedLength + 2) / 3 * 4)
        {
            return false;
        }

        var buffer = new byte[text.Length / 4 * 3];
        if (!Convert.TryFromBase64Chars(text, buffer, out var written) || written != expectedLength)
        {
            return false;
        }

        digest = buffer[..written];
        return true;
    }

    /// <summary>
    /// Tries each usable secret in order against the decoded <paramref name="signatures"/>, where the signed content
    /// is <paramref name="prefix"/> followed by <paramref name="body"/>. This is the one place the rotation rules live:
    /// a secret that has expired at <paramref name="now"/> is skipped; the first secret that produces any of the
    /// signatures wins and its index is reported; when no secret is usable the result is
    /// <see cref="VerificationFailure.NoUsableSecret"/>, otherwise <see cref="VerificationFailure.SignatureMismatch"/>.
    /// </summary>
    /// <param name="secrets">The source's secrets, in the order to try them.</param>
    /// <param name="now">The current time, from the verifier's <see cref="TimeProvider"/>.</param>
    /// <param name="algorithm">The hash function.</param>
    /// <param name="prefix">The bytes signed before the body; empty for schemes that sign the body alone.</param>
    /// <param name="body">The raw request body.</param>
    /// <param name="signatures">The decoded signatures from the request; a match with any one is enough.</param>
    /// <param name="signedAt">The provider's signed timestamp, carried onto the result; null when the scheme signs none.</param>
    public static VerificationResult MatchSecret(
        IReadOnlyList<SigningSecret> secrets,
        DateTimeOffset now,
        HmacAlgorithm algorithm,
        ReadOnlySpan<byte> prefix,
        ReadOnlySpan<byte> body,
        IReadOnlyList<byte[]> signatures,
        DateTimeOffset? signedAt = null)
    {
        var anyUsable = false;
        for (var i = 0; i < secrets.Count; i++)
        {
            if (!secrets[i].IsUsableAt(now))
            {
                continue;
            }

            anyUsable = true;
            var expected = Compute(algorithm, secrets[i].Key.Span, prefix, body);
            foreach (var signature in signatures)
            {
                if (FixedTimeEquals(expected, signature))
                {
                    return VerificationResult.Valid(i, signedAt);
                }
            }
        }

        return VerificationResult.Failed(
            anyUsable ? VerificationFailure.SignatureMismatch : VerificationFailure.NoUsableSecret, signedAt);
    }

    private static HashAlgorithmName HashAlgorithm(HmacAlgorithm algorithm) => algorithm switch
    {
        HmacAlgorithm.Sha256 => HashAlgorithmName.SHA256,
        HmacAlgorithm.Sha512 => HashAlgorithmName.SHA512,
        _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "Unknown HMAC algorithm."),
    };
}
