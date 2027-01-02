using System.Text.Json;

namespace HookR.Sinks.Http;

/// <summary>
/// The settings of an <c>http</c> destination (card P-11): one <c>url</c> and nothing else. The sink and the validator read
/// them here, so what is checked when a subscription is saved is what is checked again on every attempt.
/// </summary>
internal static class HttpDestination
{
    /// <summary>The destination kind, as stored on a subscription.</summary>
    public const string Kind = "http";

    /// <summary>What a masked URL shows in place of its path and query.</summary>
    public const string MaskText = "***";

    public const string UrlSetting = "url";

    /// <summary>Reads the URL. A problem names the setting and never repeats its value, whose path may be a secret.</summary>
    /// <param name="settings">The destination's settings.</param>
    /// <param name="url">The URL to post to; null when there is a problem.</param>
    /// <returns>What is wrong; null when the settings are valid.</returns>
    public static string? Read(JsonElement settings, out Uri? url)
    {
        url = null;
        if (settings.ValueKind != JsonValueKind.Object
            || !settings.TryGetProperty(UrlSetting, out var value)
            || value.ValueKind != JsonValueKind.String)
        {
            return "url is required, as text.";
        }

        if (settings.EnumerateObject().Any(setting => setting.Name != UrlSetting))
        {
            return "url is the only setting an http destination has.";
        }

        var text = value.GetString()!;
        if (text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) || !Uri.TryCreate(text, UriKind.Absolute, out var parsed))
        {
            return "url is not an absolute URL.";
        }

        if (parsed.Scheme != Uri.UriSchemeHttps)
        {
            return "url must use https.";
        }

        if (parsed.UserInfo.Length > 0)
        {
            return "url must not hold a user name or a password.";
        }

        if (text.Contains('#', StringComparison.Ordinal))
        {
            return "url must not have a fragment.";
        }

        if (parsed.AbsolutePath == "/" + MaskText)
        {
            return "url is a masked one. Give the whole URL.";
        }

        url = parsed;
        return null;
    }
}
