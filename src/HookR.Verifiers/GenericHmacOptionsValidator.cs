using System.Text.RegularExpressions;
using HookR.Core.Verification;
using Microsoft.Extensions.Options;

namespace HookR.Verifiers;

/// <summary>
/// Checks <see cref="GenericHmacOptions"/> at startup, so a bad setting fails the deploy, not the first webhook. Every
/// message names the setting at fault. <see cref="ValidateSecrets"/> checks a source's secrets, which live with the
/// source rather than in these options; the host calls it for each Generic HMAC source at startup.
/// </summary>
public sealed partial class GenericHmacOptionsValidator : IValidateOptions<GenericHmacOptions>
{
    /// <summary>The fewest key bytes a Generic HMAC secret may have: 32, the SHA-256 output size.</summary>
    public const int MinimumSecretBytes = 32;

    internal const string BodyPlaceholder = "{body}";
    internal const string TimestampPlaceholder = "{timestamp}";

    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, GenericHmacOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.SignatureHeader))
        {
            failures.Add("SignatureHeader is required.");
        }

        if (!Enum.IsDefined(options.Algorithm))
        {
            failures.Add("Algorithm must be Sha256 or Sha512.");
        }

        if (!Enum.IsDefined(options.Encoding))
        {
            failures.Add("Encoding must be Hex or Base64.");
        }

        ValidateTemplate(options, failures);
        ValidateReplayProtection(options, failures);

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    /// <summary>
    /// Fails when any secret is shorter than <see cref="MinimumSecretBytes"/>. A message gives the secret's position in
    /// the list, never its value.
    /// </summary>
    /// <param name="secrets">The source's secrets.</param>
    public static ValidateOptionsResult ValidateSecrets(IEnumerable<SigningSecret> secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        var failures = secrets
            .Select((secret, index) => (secret, index))
            .Where(pair => pair.secret.Key.Length < MinimumSecretBytes)
            .Select(pair => $"Secrets[{pair.index}] is {pair.secret.Key.Length} bytes; Generic HMAC needs at least {MinimumSecretBytes}.")
            .ToList();

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void ValidateTemplate(GenericHmacOptions options, List<string> failures)
    {
        var template = options.Template ?? string.Empty;
        var placeholders = Placeholder().Matches(template).Select(match => match.Value).ToList();

        foreach (var unknown in placeholders.Where(p => p is not BodyPlaceholder and not TimestampPlaceholder).Distinct())
        {
            failures.Add($"Template may use only {TimestampPlaceholder} and {BodyPlaceholder}; {unknown} is not one of them.");
        }

        var bodyCount = placeholders.Count(p => p == BodyPlaceholder);
        if (bodyCount == 0)
        {
            failures.Add($"Template must contain {BodyPlaceholder}.");
        }
        else if (bodyCount > 1 || !template.EndsWith(BodyPlaceholder, StringComparison.Ordinal))
        {
            failures.Add($"Template must contain {BodyPlaceholder} once, at the end.");
        }

        var timestampCount = placeholders.Count(p => p == TimestampPlaceholder);
        var hasTimestampHeader = !string.IsNullOrWhiteSpace(options.TimestampHeader);
        if (timestampCount > 1)
        {
            failures.Add($"Template may contain {TimestampPlaceholder} at most once.");
        }

        if (timestampCount > 0 && !hasTimestampHeader)
        {
            failures.Add($"Template uses {TimestampPlaceholder}, so TimestampHeader is required.");
        }

        if (timestampCount == 0 && hasTimestampHeader)
        {
            failures.Add($"TimestampHeader is set, so Template must contain {TimestampPlaceholder}.");
        }
    }

    private static void ValidateReplayProtection(GenericHmacOptions options, List<string> failures)
    {
        var hasTimestampHeader = !string.IsNullOrWhiteSpace(options.TimestampHeader);
        switch (options.ReplayProtection)
        {
            case null or Verifiers.ReplayProtection.Timestamp when !hasTimestampHeader:
                failures.Add("ReplayProtection must be set to None explicitly when no TimestampHeader is configured.");
                break;
            case Verifiers.ReplayProtection.None when hasTimestampHeader:
                failures.Add("ReplayProtection is None but a TimestampHeader is configured; remove one of them.");
                break;
            case null or Verifiers.ReplayProtection.Timestamp or Verifiers.ReplayProtection.None:
                break;
            default:
                failures.Add("ReplayProtection must be Timestamp or None.");
                return;
        }

        if (options.ReplayProtection is not Verifiers.ReplayProtection.None && options.Tolerance <= TimeSpan.Zero)
        {
            failures.Add("Tolerance must be positive.");
        }
    }

    [GeneratedRegex(@"\{[^{}]*\}", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();
}
