namespace HookR.AspNetCore;

/// <summary>Where the subscriptions come from (card P-18). Bound from <c>HookR:Subscriptions</c>.</summary>
internal sealed class SubscriptionFileOptions
{
    public const string SectionName = "HookR:Subscriptions";

    /// <summary>
    /// A JSON file that holds every subscription, read once at startup. A relative path starts at the host's content root.
    /// Without it, subscriptions are set up through the admin API.
    /// </summary>
    public string? File { get; set; }

    public bool IsSet => !string.IsNullOrWhiteSpace(File);
}
