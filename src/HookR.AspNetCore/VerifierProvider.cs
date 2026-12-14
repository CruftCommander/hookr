using System.Text;
using HookR.Core.Dedup;
using HookR.Core.Envelope;
using HookR.Core.Verification;
using HookR.Verifiers;

namespace HookR.AspNetCore;

/// <summary>
/// Builds the verifier for one scheme from a source's options. HookR registers one per built-in scheme; a host can
/// register more, and a source naming a scheme no provider knows fails startup.
/// </summary>
public abstract class VerifierProvider
{
    /// <summary>The scheme a source names to use this provider.</summary>
    public abstract string Scheme { get; }

    /// <summary>Creates the source's verifier. Throws when the source's verifier options are invalid.</summary>
    public abstract IWebhookVerifier Create(SourceOptions source, TimeProvider timeProvider);

    /// <summary>Turns a configured secret into key bytes. By default the secret's UTF-8 bytes are the key.</summary>
    public virtual SigningSecret ToSecret(SecretOptions secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        return new SigningSecret(Encoding.UTF8.GetBytes(secret.Value), secret.ExpiresAt);
    }

    /// <summary>Scheme-specific checks on the source's secrets, beyond "at least one, none empty".</summary>
    public virtual IEnumerable<string> ValidateSecrets(IReadOnlyList<SigningSecret> secrets) => [];

    /// <summary>Creates the reader for the source's event type and time. Called only after validation passes.</summary>
    public abstract IEventMetadataReader CreateEventMetadataReader(SourceOptions source);

    /// <summary>
    /// Checks the source's event type settings. By default a scheme reads the type the provider sends, so
    /// <see cref="SourceOptions.EventTypeHeader"/> and <see cref="SourceOptions.EventTypeJsonPath"/> must be unset.
    /// </summary>
    public virtual IEnumerable<string> ValidateEventType(SourceOptions source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.EventTypeHeader is not null || source.EventTypeJsonPath is not null)
        {
            yield return $"EventTypeHeader and EventTypeJsonPath apply only to the generic-hmac scheme; {Scheme} sends its own event type.";
        }
    }

    /// <summary>Creates the source's dedup key extractor. Called only after <see cref="ValidateDedup"/> passes.</summary>
    public abstract IDedupKeyExtractor CreateDedupKeyExtractor(SourceOptions source);

    /// <summary>
    /// Checks the source's dedup settings. By default a scheme takes its keys from the provider's own id, so
    /// <see cref="SourceOptions.DedupHeader"/> and <see cref="SourceOptions.DedupJsonPath"/> must be unset.
    /// </summary>
    public virtual IEnumerable<string> ValidateDedup(SourceOptions source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.DedupHeader is not null || source.DedupJsonPath is not null)
        {
            yield return $"DedupHeader and DedupJsonPath apply only to the generic-hmac scheme; {Scheme} takes its dedup key from the provider's event id.";
        }
    }
}

internal sealed class GitHubVerifierProvider : VerifierProvider
{
    public override IDedupKeyExtractor CreateDedupKeyExtractor(SourceOptions source) => new GitHubDedupKeyExtractor();

    public override IEventMetadataReader CreateEventMetadataReader(SourceOptions source) => new GitHubEventMetadataReader();

    public override string Scheme => "github";

    public override IWebhookVerifier Create(SourceOptions source, TimeProvider timeProvider) => new GitHubVerifier(timeProvider);
}

internal sealed class ShopifyVerifierProvider : VerifierProvider
{
    public override IDedupKeyExtractor CreateDedupKeyExtractor(SourceOptions source) => new ShopifyDedupKeyExtractor();

    public override IEventMetadataReader CreateEventMetadataReader(SourceOptions source) => new ShopifyEventMetadataReader();

    public override string Scheme => "shopify";

    public override IWebhookVerifier Create(SourceOptions source, TimeProvider timeProvider) => new ShopifyVerifier(timeProvider);
}

internal sealed class StripeVerifierProvider : VerifierProvider
{
    public override IDedupKeyExtractor CreateDedupKeyExtractor(SourceOptions source) => new StripeDedupKeyExtractor();

    public override IEventMetadataReader CreateEventMetadataReader(SourceOptions source) => new StripeEventMetadataReader();

    public override string Scheme => "stripe";

    public override IWebhookVerifier Create(SourceOptions source, TimeProvider timeProvider) => new StripeVerifier(timeProvider, source.Stripe);
}

internal sealed class SlackVerifierProvider : VerifierProvider
{
    public override IDedupKeyExtractor CreateDedupKeyExtractor(SourceOptions source) => new SlackDedupKeyExtractor();

    public override IEventMetadataReader CreateEventMetadataReader(SourceOptions source) => new SlackEventMetadataReader();

    public override string Scheme => "slack";

    public override IWebhookVerifier Create(SourceOptions source, TimeProvider timeProvider) => new SlackVerifier(timeProvider, source.Slack);
}

internal sealed class StandardWebhooksVerifierProvider : VerifierProvider
{
    public override IDedupKeyExtractor CreateDedupKeyExtractor(SourceOptions source) => new StandardWebhooksDedupKeyExtractor();

    public override IEventMetadataReader CreateEventMetadataReader(SourceOptions source) => new StandardWebhooksEventMetadataReader();

    public override string Scheme => "standard-webhooks";

    public override IWebhookVerifier Create(SourceOptions source, TimeProvider timeProvider) =>
        new StandardWebhooksVerifier(timeProvider, source.StandardWebhooks);

    // The whsec_ value is base64 key bytes behind a prefix; Parse throws a FormatException that never echoes the value.
    public override SigningSecret ToSecret(SecretOptions secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        return new SigningSecret(StandardWebhooksSecret.Parse(secret.Value), secret.ExpiresAt);
    }
}

internal sealed class GenericHmacVerifierProvider : VerifierProvider
{
    public override string Scheme => "generic-hmac";

    public override IWebhookVerifier Create(SourceOptions source, TimeProvider timeProvider) =>
        new GenericHmacVerifier(timeProvider, source.GenericHmac);

    public override IEnumerable<string> ValidateSecrets(IReadOnlyList<SigningSecret> secrets)
    {
        var result = GenericHmacOptionsValidator.ValidateSecrets(secrets);
        return result.Failed ? [result.FailureMessage] : [];
    }

    public override IDedupKeyExtractor CreateDedupKeyExtractor(SourceOptions source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var path = JsonFieldPath.TryParse(source.DedupJsonPath, out var parsed) ? parsed : null;
        return new GenericHmacDedupKeyExtractor(source.DedupHeader, path);
    }

    public override IEventMetadataReader CreateEventMetadataReader(SourceOptions source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var path = JsonFieldPath.TryParse(source.EventTypeJsonPath, out var parsed) ? parsed : null;
        return new GenericHmacEventMetadataReader(source.EventTypeHeader, path);
    }

    public override IEnumerable<string> ValidateEventType(SourceOptions source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.EventTypeHeader is not null && source.EventTypeJsonPath is not null)
        {
            yield return "set EventTypeHeader or EventTypeJsonPath, not both.";
        }
        else if (source.EventTypeHeader is { } header && string.IsNullOrWhiteSpace(header))
        {
            yield return "EventTypeHeader must not be blank.";
        }
        else if (source.EventTypeJsonPath is not null && !JsonFieldPath.TryParse(source.EventTypeJsonPath, out _))
        {
            yield return $"EventTypeJsonPath '{source.EventTypeJsonPath}' is not a valid JSON field path: use $ followed by .name segments, for example $.type.";
        }
    }

    // The template signs only {timestamp} and {body}, so the one header it covers is the timestamp header. An unsigned
    // id header would let a captured body be resent under a new id and stored twice.
    public override IEnumerable<string> ValidateDedup(SourceOptions source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.DedupHeader is not null && source.DedupJsonPath is not null)
        {
            yield return "set DedupHeader or DedupJsonPath, not both.";
            yield break;
        }

        if (source.DedupJsonPath is not null && !JsonFieldPath.TryParse(source.DedupJsonPath, out _))
        {
            yield return $"DedupJsonPath '{source.DedupJsonPath}' is not a valid JSON field path: use $ followed by .name segments, for example $.id.";
        }

        if (source.DedupHeader is not null && !IsSigned(source.DedupHeader, source.GenericHmac))
        {
            yield return $"DedupHeader '{source.DedupHeader}' is not covered by the signed template, so a resent body could carry a new id. Use DedupJsonPath, or leave both unset to deduplicate on the body hash.";
        }
    }

    private static bool IsSigned(string header, GenericHmacOptions options) =>
        !string.IsNullOrWhiteSpace(options.TimestampHeader)
        && string.Equals(header, options.TimestampHeader, StringComparison.OrdinalIgnoreCase)
        && options.Template.Contains("{timestamp}", StringComparison.Ordinal);
}
