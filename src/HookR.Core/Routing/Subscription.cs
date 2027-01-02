namespace HookR.Core.Routing;

/// <summary>
/// One subscription, as stored in <c>subscriptions</c>: which events of one source it wants, where they go, and how long
/// HookR keeps trying (ADR 0008). An event matches when its source is <paramref name="Source"/>, at least one pattern
/// matches its type, and every filter entry matches. The tenant id is not here: the store takes it from
/// <see cref="Storage.ITenantDatabaseResolver"/>.
/// </summary>
/// <param name="Id">The subscription's id, a version 7 GUID.</param>
/// <param name="Source">The configured source name it listens to, for example <c>github</c>.</param>
/// <param name="EventTypePatterns">
/// At least one pattern, matched by exact case against the event type after the <c>{source}.</c> prefix:
/// <c>pull_request.opened</c> matches that type, <c>pull_request.*</c> matches anything below <c>pull_request.</c> at any
/// depth, and <c>*</c> matches everything. A <c>*</c> anywhere else is invalid.
/// </param>
/// <param name="AttributeFilter">
/// CloudEvents attributes the event must carry, each with exactly this value. A name is <c>datacontenttype</c> or an
/// extension name. An event without the attribute does not match. Empty means no filter.
/// </param>
/// <param name="Destination">Where its events go. Read again for each attempt, so a change applies to the next one.</param>
/// <param name="SigningSecretRefs">
/// The names of the secrets its requests are signed with, such as <c>config:orders-2027</c>, in order; never a secret
/// (ADR 0008, decision 6). One, or two while a secret is being replaced. Empty when nothing is signed. It has no default,
/// so code that builds a subscription to save can't drop the names without saying so.
/// </param>
/// <param name="MaxAttempts">Attempts before a delivery dead-letters, counting the first.</param>
/// <param name="MaxAge">How long after a delivery is written, or last requeued, it dead-letters; whole seconds.</param>
/// <param name="Paused">Whether its deliveries wait unclaimed. A paused subscription still matches new events.</param>
/// <param name="CreatedAt">When it was created (application <see cref="TimeProvider"/>); for audit only.</param>
/// <param name="UpdatedAt">When it was last changed (application <see cref="TimeProvider"/>); for audit only.</param>
public sealed record Subscription(
    Guid Id,
    string Source,
    IReadOnlyList<string> EventTypePatterns,
    IReadOnlyDictionary<string, string> AttributeFilter,
    SubscriptionDestination Destination,
    IReadOnlyList<string> SigningSecretRefs,
    int MaxAttempts,
    TimeSpan MaxAge,
    bool Paused,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);
