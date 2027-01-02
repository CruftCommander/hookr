using System.Text.Json;
using HookR.Core.Routing;
using HookR.Core.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace HookR.AspNetCore;

/// <summary>
/// A subscription as the admin API shows it (card P-15). The destination is masked, so a URL shows no path or query, and
/// the secrets are names, never values.
/// </summary>
public sealed record SubscriptionResponse(
    Guid Id,
    string Source,
    IReadOnlyList<string> EventTypePatterns,
    IReadOnlyDictionary<string, string> AttributeFilter,
    SubscriptionDestination Destination,
    IReadOnlyList<string> SigningSecretRefs,
    int MaxAttempts,
    long MaxAgeSeconds,
    bool Paused,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>The answer to <c>GET /api/v1/subscriptions</c>, in the order the subscriptions were created.</summary>
public sealed record SubscriptionListResponse(IReadOnlyList<SubscriptionResponse> Subscriptions);

/// <summary>
/// The handlers of the subscription routes (card P-15). While the subscriptions come from a file (card P-18), the ones that
/// write answer <c>409</c>, so the API and the file can't undo each other.
/// </summary>
internal sealed class SubscriptionEndpoints(
    ISubscriptionStore store, SubscriptionRequestValidator validator, IOptions<SubscriptionFileOptions> file, TimeProvider timeProvider)
{
    public const string Path = "/api/v1/subscriptions";

    public async Task<IResult> ListAsync(string? source, CancellationToken cancellationToken)
    {
        if (source is { Length: 0 })
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["source"] = ["source is empty. Leave it out to list every subscription."] });
        }

        var subscriptions = source is null
            ? await store.ListAllAsync(cancellationToken).ConfigureAwait(false)
            : await store.ListAsync(source, cancellationToken).ConfigureAwait(false);
        return Results.Ok(new SubscriptionListResponse([.. subscriptions.Select(Show)]));
    }

    public async Task<IResult> GetAsync(Guid id, CancellationToken cancellationToken) =>
        await store.GetAsync(id, cancellationToken).ConfigureAwait(false) is { } subscription ? Results.Ok(Show(subscription)) : NotFound();

    public async Task<IResult> CreateAsync(JsonElement body, CancellationToken cancellationToken)
    {
        if (file.Value.IsSet)
        {
            return FromFile();
        }

        var (request, errors) = SubscriptionRequestValidator.Read(body);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var subscription = SubscriptionRequestValidator.New(request!, timeProvider.GetUtcNow());
        errors = await validator.ValidateAsync(subscription, change: null, cancellationToken).ConfigureAwait(false);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        await store.CreateAsync(validator.WithDestinationKey(subscription), cancellationToken).ConfigureAwait(false);
        return Results.Created($"{Path}/{subscription.Id}", Show(subscription));
    }

    public async Task<IResult> ChangeAsync(Guid id, JsonElement body, CancellationToken cancellationToken)
    {
        if (file.Value.IsSet)
        {
            return FromFile();
        }

        var (request, errors) = SubscriptionRequestValidator.Read(body);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        if (await store.GetAsync(id, cancellationToken).ConfigureAwait(false) is not { } current)
        {
            return NotFound();
        }

        var subscription = SubscriptionRequestValidator.Apply(request!, current) with { UpdatedAt = timeProvider.GetUtcNow() };
        errors = await validator.ValidateAsync(subscription, request, cancellationToken).ConfigureAwait(false);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        // False when it was deleted since it was read.
        return await store.UpdateAsync(validator.WithDestinationKey(subscription), cancellationToken).ConfigureAwait(false) ? Results.Ok(Show(subscription)) : NotFound();
    }

    public async Task<IResult> DeleteAsync(Guid id, CancellationToken cancellationToken) =>
        file.Value.IsSet ? FromFile()
        : await store.DeleteAsync(id, cancellationToken).ConfigureAwait(false) ? Results.NoContent() : NotFound();

    internal static IResult NotFound() => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Subscription not found.");

    private static IResult FromFile() => Results.Problem(
        statusCode: StatusCodes.Status409Conflict,
        title: "Subscriptions come from a file.",
        detail: $"{SubscriptionFileOptions.SectionName}:{nameof(SubscriptionFileOptions.File)} is set. Change that file, then restart HookR.");

    private SubscriptionResponse Show(Subscription subscription) => new(
        subscription.Id,
        subscription.Source,
        subscription.EventTypePatterns,
        subscription.AttributeFilter,
        validator.Mask(subscription.Destination),
        subscription.SigningSecretRefs,
        subscription.MaxAttempts,
        (long)subscription.MaxAge.TotalSeconds,
        subscription.Paused,
        subscription.CreatedAt,
        subscription.UpdatedAt);
}
