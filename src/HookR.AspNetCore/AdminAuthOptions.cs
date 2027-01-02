using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace HookR.AspNetCore;

/// <summary>
/// Whose tokens the admin API accepts (card P-14, ADR 0010), bound from <c>HookR:Admin</c>. With neither setting, every
/// admin route answers <c>401</c>.
/// </summary>
internal sealed class AdminAuthOptions
{
    public const string SectionName = "HookR:Admin";

    /// <summary>
    /// The one trusted issuer, written exactly as its tokens write it in <c>iss</c>. HookR reads its signing keys from
    /// <c>{Issuer}/.well-known/openid-configuration</c>.
    /// </summary>
    public string? Issuer { get; set; }

    /// <summary>The audience a token must name in <c>aud</c>.</summary>
    public string? Audience { get; set; }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Issuer) && !string.IsNullOrWhiteSpace(Audience);
}

/// <summary>Refuses half a configuration, and an issuer whose keys could not be read safely.</summary>
internal sealed class AdminAuthOptionsValidator : IValidateOptions<AdminAuthOptions>
{
    public ValidateOptionsResult Validate(string? name, AdminAuthOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var (issuer, audience) = (!string.IsNullOrWhiteSpace(options.Issuer), !string.IsNullOrWhiteSpace(options.Audience));
        if (issuer != audience)
        {
            return ValidateOptionsResult.Fail(
                $"{AdminAuthOptions.SectionName}:Issuer and {AdminAuthOptions.SectionName}:Audience go together. Set both, or neither to keep the admin API closed.");
        }

        return !issuer || IsIssuer(options.Issuer!)
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail($"{AdminAuthOptions.SectionName}:Issuer must be an https address with no user, query, or fragment.");
    }

    private static bool IsIssuer(string issuer) =>
        Uri.TryCreate(issuer, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.UserInfo.Length == 0
        && uri.Query.Length == 0
        && uri.Fragment.Length == 0;
}

/// <summary>
/// What makes a token valid. The check is written out in full and replaces whatever was there, because ASP.NET Core also
/// reads settings for a bearer scheme from <c>Authentication:Schemes</c>, and a second place to add a key or an issuer is
/// a second way in.
/// </summary>
internal static class AdminBearer
{
    public static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(1);

    public static void Configure(JwtBearerOptions options, IOptions<AdminAuthOptions> admin, TimeProvider timeProvider)
    {
        var issuer = admin.Value.Issuer!;
        options.Authority = issuer;
        options.MetadataAddress = $"{issuer.TrimEnd('/')}/.well-known/openid-configuration";
        options.RequireHttpsMetadata = true;
        options.Audience = admin.Value.Audience;

        // Claims keep the names the token gives them. The answer to a bad token says nothing about why.
        options.MapInboundClaims = false;
        options.IncludeErrorDetails = false;
        options.SaveToken = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256, SecurityAlgorithms.RsaSsaPssSha256, SecurityAlgorithms.EcdsaSha256],
            RequireSignedTokens = true,

            // Exactly the configured issuer. The default also accepts whatever issuer the key document names.
            IssuerValidator = (found, _, _) => string.Equals(found, issuer, StringComparison.Ordinal)
                ? found
                : throw new SecurityTokenInvalidIssuerException("The token is from another issuer."),
            ValidAudience = admin.Value.Audience,
            IgnoreTrailingSlashWhenValidatingAudience = false,

            // The library reads the machine's clock, so the lifetime is checked here.
            LifetimeValidator = (notBefore, expires, _, _) => IsCurrent(notBefore, expires, timeProvider.GetUtcNow().UtcDateTime),
        };
    }

    /// <summary>Whether a token is inside its lifetime, give or take <see cref="ClockSkew"/>. One that never expires is not.</summary>
    internal static bool IsCurrent(DateTime? notBefore, DateTime? expires, DateTime now) =>
        expires > now - ClockSkew && (notBefore is null || notBefore <= now + ClockSkew);
}

/// <summary>Says once, at startup, that the admin API is closed because sign-in is not configured.</summary>
internal sealed partial class AdminSignInNotice(IOptions<AdminAuthOptions> admin, ILogger<AdminSignInNotice> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!admin.Value.IsConfigured)
        {
            NotConfigured(logger);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(EventId = 3001, Level = LogLevel.Warning,
        Message = "Every admin route answers 401, because HookR:Admin:Issuer and HookR:Admin:Audience are not set")]
    private static partial void NotConfigured(ILogger logger);
}
