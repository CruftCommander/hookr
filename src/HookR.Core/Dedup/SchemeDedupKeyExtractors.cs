namespace HookR.Core.Dedup;

/// <summary>
/// GitHub: <c>X-GitHub-Delivery</c>. GitHub signs only the body and no timestamp, so the body hash is a second key.
/// </summary>
public sealed class GitHubDedupKeyExtractor() : HeaderDedupKeyExtractor("X-GitHub-Delivery", bodyHashIsSecondKey: true);

/// <summary>
/// Shopify: <c>X-Shopify-Webhook-Id</c>. Shopify signs only the body and no timestamp, so the body hash is a second key.
/// </summary>
public sealed class ShopifyDedupKeyExtractor() : HeaderDedupKeyExtractor("X-Shopify-Webhook-Id", bodyHashIsSecondKey: true);

/// <summary>Standard Webhooks: <c>webhook-id</c>, which the signature covers.</summary>
public sealed class StandardWebhooksDedupKeyExtractor() : HeaderDedupKeyExtractor("webhook-id", bodyHashIsSecondKey: false);

/// <summary>Stripe: the event's top-level <c>id</c>, in the signed body.</summary>
public sealed class StripeDedupKeyExtractor() : JsonFieldDedupKeyExtractor(Path("$.id"));

/// <summary>
/// Slack: the Events API's top-level <c>event_id</c>, in the signed body. Slash commands and interactivity carry none,
/// so they fall back to the body hash.
/// </summary>
public sealed class SlackDedupKeyExtractor() : JsonFieldDedupKeyExtractor(Path("$.event_id"));
