using System.Text.Json;
using System.Text.Json.Serialization;
using HookR.Core.Storage;
using Microsoft.AspNetCore.Http;

namespace HookR.AspNetCore;

/// <summary>
/// The body of <c>POST /api/v1/replays</c>. <see cref="DryRun"/> and the two times are required. The times are over each
/// event's received time, from inclusive and to exclusive. An unknown field is refused: a misspelled
/// <c>subscriptionId</c> that was ignored would replay to every subscription.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FilteredReplayRequest(
    bool? DryRun = null,
    DateTimeOffset? ReceivedFrom = null,
    DateTimeOffset? ReceivedTo = null,
    Guid? SubscriptionId = null,
    string? Source = null,
    string? Type = null);

/// <summary>
/// The answer to a filtered replay: how many deliveries matched or were queued, and the replay's id, which is null for a
/// dry run.
/// </summary>
public sealed record FilteredReplayResponse(bool DryRun, int Count, Guid? ReplayId);

/// <summary>The handler of the filtered replay route (card P-19).</summary>
internal sealed class ReplayEndpoints(IFilteredReplayStore store, TimeProvider timeProvider)
{
    /// <summary>The most deliveries one call writes, so its transaction stays short.</summary>
    public const int MaxDeliveries = 10_000;

    public async Task<IResult> ReplayAsync(JsonElement body, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (Read(body, errors) is not { } filter)
        {
            return Results.ValidationProblem(errors);
        }

        var replayId = filter.DryRun ? (Guid?)null : Guid.CreateVersion7(timeProvider.GetUtcNow());
        var result = replayId is { } id
            ? await store.ReplayAsync(filter.Events, id, MaxDeliveries, cancellationToken).ConfigureAwait(false)
            : await store.CountAsync(filter.Events, cancellationToken).ConfigureAwait(false);
        return result.Status switch
        {
            FilteredReplayStatus.Counted => Results.Ok(new FilteredReplayResponse(DryRun: true, result.Count, ReplayId: null)),
            FilteredReplayStatus.Replayed => Results.Accepted(value: new FilteredReplayResponse(DryRun: false, result.Count, replayId)),
            FilteredReplayStatus.SubscriptionNotFound => SubscriptionEndpoints.NotFound(),
            _ => Results.Problem(
                statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "Too many deliveries for one replay.",
                detail: $"{result.Count} deliveries match, and one call queues at most {MaxDeliveries}. Nothing was queued. Use a shorter time range.",
                extensions: new Dictionary<string, object?> { ["count"] = result.Count, ["limit"] = MaxDeliveries }),
        };
    }

    private static (bool DryRun, ReplayFilter Events)? Read(JsonElement body, Dictionary<string, string[]> errors)
    {
        FilteredReplayRequest? request;
        try
        {
            request = body.Deserialize<FilteredReplayRequest>(JsonSerializerOptions.Web);
        }
        catch (JsonException exception)
        {
            // The path names the field. The exception's message can hold part of the value.
            errors[exception.Path!.TrimStart('$', '.')] = ["This is not a field of a replay, or its value has the wrong type."];
            return null;
        }

        if (request?.DryRun is null)
        {
            errors["dryRun"] = ["dryRun is required: true returns the count and changes nothing, false replays."];
        }

        if (request?.ReceivedFrom is null)
        {
            errors["receivedFrom"] = ["receivedFrom is required."];
        }

        if (request?.ReceivedTo is null)
        {
            errors["receivedTo"] = ["receivedTo is required."];
        }
        else if (request.ReceivedFrom >= request.ReceivedTo)
        {
            errors["receivedTo"] = ["receivedTo must be after receivedFrom."];
        }

        if (request?.Source?.Length > AdminEndpoints.MaxSourceLength)
        {
            errors["source"] = [$"source is at most {AdminEndpoints.MaxSourceLength} characters."];
        }

        if (request?.Type?.Length > AdminEndpoints.MaxTypeLength)
        {
            errors["type"] = [$"type is at most {AdminEndpoints.MaxTypeLength} characters."];
        }

        return errors.Count > 0
            ? null
            : (request!.DryRun!.Value, new ReplayFilter(request.ReceivedFrom!.Value, request.ReceivedTo!.Value, request.SubscriptionId, request.Source, request.Type));
    }
}
