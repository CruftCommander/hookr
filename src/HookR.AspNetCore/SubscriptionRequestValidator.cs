using System.Text.Json;
using System.Text.Json.Serialization;
using HookR.Core.Delivery;
using HookR.Core.Routing;
using Microsoft.Extensions.Options;

namespace HookR.AspNetCore;

/// <summary>
/// The fields of a subscription that a caller can set, by the names the admin API uses (card P-15). In a <c>POST</c>, an
/// absent limit, filter, or list of secrets takes its default. In a <c>PATCH</c>, an absent field stays as it is, and one
/// that is present replaces the old value whole.
/// </summary>
/// <param name="Source">The configured source to listen to, for example <c>github</c>.</param>
/// <param name="EventTypePatterns">At least one pattern (<see cref="EventTypePattern"/>).</param>
/// <param name="AttributeFilter">CloudEvents attributes the event must carry, each with exactly this value.</param>
/// <param name="Destination">Where the events go.</param>
/// <param name="SigningSecretRefs">The names of the signing secrets, such as <c>config:orders-2027</c>; never a secret.</param>
/// <param name="MaxAttempts">Attempts before a delivery dead-letters, counting the first.</param>
/// <param name="MaxAgeSeconds">How long HookR keeps trying one delivery.</param>
/// <param name="Paused">Whether deliveries wait.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SubscriptionRequest(
    string? Source = null,
    IReadOnlyList<string>? EventTypePatterns = null,
    IReadOnlyDictionary<string, string>? AttributeFilter = null,
    DestinationRequest? Destination = null,
    IReadOnlyList<string>? SigningSecretRefs = null,
    int? MaxAttempts = null,
    int? MaxAgeSeconds = null,
    bool? Paused = null);

/// <summary>A destination as a caller gives it.</summary>
/// <param name="Kind">The destination kind, for example <c>http</c>.</param>
/// <param name="Settings">That kind's settings, for example <c>{"url": "https://..."}</c>.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DestinationRequest(string? Kind = null, JsonElement Settings = default);

/// <summary>
/// Reads a subscription request, applies it, and checks the result (card P-15). Every problem is listed under the field it
/// is about, and no message repeats a value, because a wrong one may be a secret in the wrong place.
/// </summary>
internal sealed class SubscriptionRequestValidator(
    IOptions<HookROptions> options,
    DestinationSinkCatalog sinks,
    IEnumerable<IDestinationValidator> validators,
    IOutboundSecretProvider secrets)
{
    public const int DefaultMaxAttempts = 10;

    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromHours(24);

    // The attributes of CloudEvents 1.0 that a filter can't name (ADR 0008, decision 2). With one of them, or a name that
    // no attribute can have, the subscription would never match and nothing would say why.
    private static readonly HashSet<string> NotFilterNames =
        new(StringComparer.Ordinal) { "specversion", "id", "source", "type", "subject", "time", "dataschema", "data" };

    private readonly Dictionary<string, IDestinationValidator> _validators = validators.ToDictionary(v => v.Kind, StringComparer.Ordinal);

    /// <summary>The validator for a kind that this host can both check and send to; null when it can't do one of them.</summary>
    private IDestinationValidator? ValidatorFor(string kind) => sinks.Find(kind) is null ? null : _validators.GetValueOrDefault(kind);

    /// <summary>
    /// The subscription with its destination's key filled in (card P-16), ready to save. When this host can't read the
    /// destination, which can only be one that is already stored, the key stays as it is.
    /// </summary>
    public Subscription WithDestinationKey(Subscription subscription) => subscription with
    {
        Destination = subscription.Destination with
        {
            Key = ValidatorFor(subscription.Destination.Kind)?.KeyFor(subscription.Destination) ?? subscription.Destination.Key,
        },
    };

    /// <summary>Reads the body. An unknown field is refused, so a misspelled one can't be ignored in silence.</summary>
    /// <returns>The request, or the problems when the body isn't one.</returns>
    public static (SubscriptionRequest? Request, Dictionary<string, string[]> Errors) Read(JsonElement body)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (body.ValueKind != JsonValueKind.Object)
        {
            errors["body"] = ["The body must be a JSON object."];
            return (null, errors);
        }

        try
        {
            var request = body.Deserialize<SubscriptionRequest>(JsonSerializerOptions.Web);
            foreach (var field in body.EnumerateObject().Where(field => field.Value.ValueKind == JsonValueKind.Null))
            {
                errors[field.Name] = ["null is not a value this field can have. Leave the field out instead."];
            }

            return (request, errors);
        }
        catch (JsonException exception)
        {
            // The path, such as $.destination.kind, names the field. The exception's message can hold part of the value.
            errors[exception.Path!.TrimStart('$', '.')] = ["This is not a field of a subscription, or its value has the wrong type."];
            return (null, errors);
        }
    }

    /// <summary>A new subscription with the request's fields and the defaults, not yet checked.</summary>
    public static Subscription New(SubscriptionRequest request, DateTimeOffset now) => Apply(
        request,
        new Subscription(
            Guid.CreateVersion7(now),
            Source: string.Empty,
            EventTypePatterns: [],
            new Dictionary<string, string>(),
            new SubscriptionDestination(string.Empty, default),
            SigningSecretRefs: [],
            DefaultMaxAttempts,
            DefaultMaxAge,
            Paused: false,
            now,
            now));

    /// <summary>The subscription with the fields the request names replaced, not yet checked.</summary>
    public static Subscription Apply(SubscriptionRequest request, Subscription subscription) => subscription with
    {
        Source = request.Source ?? subscription.Source,
        EventTypePatterns = request.EventTypePatterns ?? subscription.EventTypePatterns,
        AttributeFilter = request.AttributeFilter ?? subscription.AttributeFilter,
        Destination = request.Destination is { } destination
            ? new SubscriptionDestination(destination.Kind ?? string.Empty, destination.Settings)
            : subscription.Destination,
        SigningSecretRefs = request.SigningSecretRefs ?? subscription.SigningSecretRefs,
        MaxAttempts = request.MaxAttempts ?? subscription.MaxAttempts,
        MaxAge = request.MaxAgeSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : subscription.MaxAge,
        Paused = request.Paused ?? subscription.Paused,
    };

    /// <summary>
    /// Every problem, by field; empty when the subscription can be saved. With <paramref name="change"/>, only the fields
    /// it names are checked. So a subscription can always be paused, even one whose source or secret is gone from the
    /// configuration, or whose destination no longer resolves.
    /// </summary>
    /// <param name="subscription">The subscription as it would be saved.</param>
    /// <param name="change">The change that made it; null for a new one.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    public async Task<Dictionary<string, string[]>> ValidateAsync(
        Subscription subscription, SubscriptionRequest? change, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (Names(change?.Source) && !options.Value.Sources.ContainsKey(subscription.Source))
        {
            errors["source"] = ["source must name a source in this host's configuration."];
        }

        if (Names(change?.EventTypePatterns) && !(subscription.EventTypePatterns.Count > 0 && subscription.EventTypePatterns.All(EventTypePattern.IsValid)))
        {
            errors["eventTypePatterns"] = ["eventTypePatterns needs at least one pattern, each an event type such as pull_request.opened, a name that ends in .*, or * alone."];
        }

        if (Names(change?.AttributeFilter) && !subscription.AttributeFilter.All(entry => IsFilter(entry.Key, entry.Value)))
        {
            errors["attributeFilter"] = ["attributeFilter takes datacontenttype or an extension attribute, in lowercase letters and digits, each with a text value."];
        }

        if (Names(change?.SigningSecretRefs) && await SecretProblemAsync(subscription.SigningSecretRefs, cancellationToken).ConfigureAwait(false) is { } secretProblem)
        {
            errors["signingSecretRefs"] = [secretProblem];
        }

        if (Names(change?.MaxAttempts) && subscription.MaxAttempts < 1)
        {
            errors["maxAttempts"] = ["maxAttempts must be at least 1."];
        }

        if (Names(change?.MaxAgeSeconds) && subscription.MaxAge <= TimeSpan.Zero)
        {
            errors["maxAgeSeconds"] = ["maxAgeSeconds must be at least 1."];
        }

        // A kind can have a rule about the secrets too, so a change to either one is checked against it.
        if (change is null || change.Destination is not null || change.SigningSecretRefs is not null)
        {
            if (ValidatorFor(subscription.Destination.Kind) is not { } validator)
            {
                errors["destination.kind"] = [$"destination.kind must be one this host can check and send to: {string.Join(", ", _validators.Keys.Where(kind => ValidatorFor(kind) is not null).Order(StringComparer.Ordinal))}."];
            }
            else
            {
                var problems = await validator.ValidateAsync(subscription, cancellationToken).ConfigureAwait(false);
                var news = problems.Except(errors.Values.SelectMany(messages => messages)).ToArray();
                if (news.Length > 0)
                {
                    errors["destination"] = news;
                }
            }
        }

        return errors;

        bool Names(object? field) => change is null || field is not null;
    }

    /// <summary>The destination as a response may show it. Settings of a kind this host can't read show nothing.</summary>
    public SubscriptionDestination Mask(SubscriptionDestination destination) =>
        _validators.TryGetValue(destination.Kind, out var validator)
            ? validator.Mask(destination)
            : destination with { Settings = JsonSerializer.SerializeToElement(new { }) };

    private static bool IsFilter(string name, string? value) =>
        name.Length > 0
        && name.All(character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character))
        && !NotFilterNames.Contains(name)
        && value is not null
        && !value.Any(char.IsControl);

    private async Task<string?> SecretProblemAsync(IReadOnlyList<string> references, CancellationToken cancellationToken)
    {
        if (references.Count == 0)
        {
            return null;
        }

        return SigningSecretReference.Problem(references)
            ?? (await secrets.ResolveAsync(references, cancellationToken).ConfigureAwait(false) is null
                ? "signingSecretRefs names a secret that this host's configuration doesn't have."
                : null);
    }
}
