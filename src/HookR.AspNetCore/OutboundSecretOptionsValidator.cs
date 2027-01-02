using System.Text.RegularExpressions;
using HookR.Verifiers;
using Microsoft.Extensions.Options;

namespace HookR.AspNetCore;

/// <summary>
/// The outbound signing secrets, from <c>HookR:OutboundSecrets:{name}</c> (card P-10). Supply the values from the
/// environment or a secret store, never a committed file.
/// </summary>
internal sealed class OutboundSecretOptions
{
    public const string SectionName = "HookR:OutboundSecrets";

    /// <summary>Each secret by its name, as configured: <c>whsec_</c> and the key in base64. Null when a name has no value.</summary>
    public Dictionary<string, string?> Values { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Checks every outbound secret at startup, so a bad one fails the deploy instead of the first delivery. A failure names
/// the reference and never contains the value.
/// </summary>
internal sealed partial class OutboundSecretOptionsValidator : IValidateOptions<OutboundSecretOptions>
{
    /// <summary>The Standard Webhooks specification asks for a key of 24 to 64 bytes.</summary>
    public const int MinimumKeyBytes = 24;

    public const int MaximumKeyBytes = 64;

    public ValidateOptionsResult Validate(string? name, OutboundSecretOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = options.Values.Select(secret => Problem(secret.Key, secret.Value)).OfType<string>().ToList();
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    // The same rule as a source's name.
    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,99}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SecretName();

    private static string? Problem(string name, string? value)
    {
        if (!SecretName().IsMatch(name))
        {
            // Not repeated: a name this wrong may be a value that was put in the name's place.
            return $"{OutboundSecretOptions.SectionName}: a name is not 1 to 100 lowercase letters, digits, or hyphens. It is not shown here, in case it is a secret.";
        }

        var reference = ConfigurationOutboundSecretProvider.ReferencePrefix + name;
        if (string.IsNullOrEmpty(value))
        {
            return $"Outbound secret '{reference}' is empty.";
        }

        try
        {
            var length = StandardWebhooksSecret.Parse(value).Length;
            return length is < MinimumKeyBytes or > MaximumKeyBytes
                ? $"Outbound secret '{reference}' has a key of {length} bytes; {MinimumKeyBytes} to {MaximumKeyBytes} are required."
                : null;
        }
        catch (FormatException exception)
        {
            // Parse describes the problem without repeating the value.
            return $"Outbound secret '{reference}' is not valid: {exception.Message}";
        }
    }
}
