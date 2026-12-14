using System.Text;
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
}

internal sealed class GitHubVerifierProvider : VerifierProvider
{
    public override string Scheme => "github";

    public override IWebhookVerifier Create(SourceOptions source, TimeProvider timeProvider) => new GitHubVerifier(timeProvider);
}

internal sealed class ShopifyVerifierProvider : VerifierProvider
{
    public override string Scheme => "shopify";

    public override IWebhookVerifier Create(SourceOptions source, TimeProvider timeProvider) => new ShopifyVerifier(timeProvider);
}

internal sealed class StripeVerifierProvider : VerifierProvider
{
    public override string Scheme => "stripe";

    public override IWebhookVerifier Create(SourceOptions source, TimeProvider timeProvider) => new StripeVerifier(timeProvider, source.Stripe);
}

internal sealed class SlackVerifierProvider : VerifierProvider
{
    public override string Scheme => "slack";

    public override IWebhookVerifier Create(SourceOptions source, TimeProvider timeProvider) => new SlackVerifier(timeProvider, source.Slack);
}

internal sealed class StandardWebhooksVerifierProvider : VerifierProvider
{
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
}
