using System.Text.RegularExpressions;
using HookR.Core.Dedup;
using HookR.Core.Verification;
using Microsoft.Extensions.Options;

namespace HookR.AspNetCore;

/// <summary>
/// Checks every configured source at startup, so a bad source fails the deploy instead of the first webhook. Each
/// failure names the source and never contains a secret value.
/// </summary>
public sealed partial class SourceOptionsValidator(IEnumerable<VerifierProvider> providers, TimeProvider timeProvider)
    : IValidateOptions<HookROptions>
{
    private readonly Dictionary<string, VerifierProvider> _providers =
        providers.ToDictionary(p => p.Scheme, StringComparer.Ordinal);

    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, HookROptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = options.Sources.SelectMany(source => ValidateSource(source.Key, source.Value)).ToList();
        if (options.SubjectKeys.Keys.Count > 0 || options.Sources.Values.Any(source => source.SubjectKeyPaths.Count > 0))
        {
            failures.AddRange(SubjectKeyConfiguration.Validate(options.SubjectKeys));
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    // Lowercase letters, digits, and hyphens, up to the 100 characters inbox_events.source holds.
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,99}$", RegexOptions.CultureInvariant)]
    private static partial Regex SourceName();

    // A path as the card check reports it, with [*] also allowed as an index: .name, ['quoted name'], [0], or [*].
    [GeneratedRegex(@"^\$(\.[A-Za-z_][A-Za-z0-9_]*|\['([^'\\]|\\['\\])*'\]|\[([0-9]+|\*)\])+\z", RegexOptions.CultureInvariant)]
    private static partial Regex WildcardPath();

    private IEnumerable<string> ValidateSource(string sourceName, SourceOptions source)
    {
        if (!SourceName().IsMatch(sourceName))
        {
            yield return $"Source '{sourceName}': the name must be 1 to 100 lowercase letters, digits, or hyphens.";
        }

        if (source.MaxBodyBytes <= 0)
        {
            yield return $"Source '{sourceName}': MaxBodyBytes must be positive.";
        }

        if (!_providers.TryGetValue(source.Scheme, out var provider))
        {
            yield return $"Source '{sourceName}': unknown verifier scheme '{source.Scheme}'. Known schemes: {string.Join(", ", _providers.Keys.Order(StringComparer.Ordinal))}.";
            yield break;
        }

        if (source.Secrets.Count == 0)
        {
            yield return $"Source '{sourceName}': no signing secrets are configured.";
            yield break;
        }

        var secrets = new List<SigningSecret>();
        for (var i = 0; i < source.Secrets.Count; i++)
        {
            var error = ToSecret(provider, source.Secrets[i], out var secret);
            if (error is not null)
            {
                yield return $"Source '{sourceName}': secret {i} {error}";
            }
            else
            {
                secrets.Add(secret!);
            }
        }

        foreach (var failure in provider.ValidateSecrets(secrets))
        {
            yield return $"Source '{sourceName}': {failure}";
        }

        foreach (var failure in provider.ValidateDedup(source).Concat(provider.ValidateEventType(source)).Concat(ValidatePaths(source)))
        {
            yield return $"Source '{sourceName}': {failure}";
        }

        var verifierError = TryCreate(provider, source);
        if (verifierError is not null)
        {
            yield return $"Source '{sourceName}': invalid {provider.Scheme} options: {verifierError}";
        }
    }

    private static IEnumerable<string> ValidatePaths(SourceOptions source)
    {
        if (source.ResourceVersionJsonPath is not null && !JsonFieldPath.TryParse(source.ResourceVersionJsonPath, out _))
        {
            yield return $"ResourceVersionJsonPath '{source.ResourceVersionJsonPath}' is not a valid JSON field path.";
        }

        for (var i = 0; i < source.SubjectKeyPaths.Count; i++)
        {
            if (!JsonFieldPath.TryParse(source.SubjectKeyPaths[i], out _))
            {
                yield return $"SubjectKeyPaths[{i}] '{source.SubjectKeyPaths[i]}' is not a valid JSON field path.";
            }
        }

        for (var i = 0; i < source.CardDetectionExcludedPaths.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(source.CardDetectionExcludedPaths[i]) || !source.CardDetectionExcludedPaths[i].StartsWith('$'))
            {
                yield return $"CardDetectionExcludedPaths[{i}] must be a field path as a rejection reports it, starting with $.";
            }
            else if (source.CardDetectionExcludedPaths[i].Contains('*', StringComparison.Ordinal) && !WildcardPath().IsMatch(source.CardDetectionExcludedPaths[i]))
            {
                yield return $"CardDetectionExcludedPaths[{i}] '{source.CardDetectionExcludedPaths[i]}' is not a valid field path: write * only as [*], for any array index, and every other part as a rejection reports it.";
            }
        }
    }

    private static string? ToSecret(VerifierProvider provider, SecretOptions options, out SigningSecret? secret)
    {
        secret = null;
        if (string.IsNullOrEmpty(options.Value))
        {
            return "is empty.";
        }

        try
        {
            secret = provider.ToSecret(options);
            return null;
        }
        catch (FormatException exception)
        {
            // The providers' format errors describe the problem without echoing the value.
            return $"is not a valid {provider.Scheme} secret: {exception.Message}";
        }
    }

    private string? TryCreate(VerifierProvider provider, SourceOptions source)
    {
        try
        {
            provider.Create(source, timeProvider);
            return null;
        }
        catch (Exception exception) when (exception is ArgumentException or OptionsValidationException)
        {
            return exception.Message;
        }
    }
}
