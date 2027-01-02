using HookR.Core.Delivery;
using HookR.Core.Envelope;
using HookR.Core.Routing;
using HookR.Core.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace HookR.AspNetCore;

/// <summary>The answer to <c>POST /api/v1/subscriptions/{id}/test</c>. It never holds what the destination answered.</summary>
/// <param name="Delivered">Whether the destination accepted the test event.</param>
/// <param name="ErrorCode">When it did not, the code a real delivery would record, for example <c>http_503</c>.</param>
/// <param name="DurationMilliseconds">How long the attempt took.</param>
public sealed record SubscriptionTestResponse(bool Delivered, string? ErrorCode, long DurationMilliseconds);

/// <summary>
/// Sends one made-up event to a subscription's destination at once (card P-17), through the same sink, signature, address
/// check, and time limit as a real delivery. Nothing is stored: no event, no delivery, no retry, and nothing the
/// destination's circuit counts. It also doesn't count toward the destination's concurrency limit.
/// </summary>
internal sealed class SubscriptionTestEndpoint(
    ISubscriptionStore store, DestinationSinkCatalog sinks, IOptions<DispatcherOptions> options, TimeProvider timeProvider)
{
    /// <summary>The type of every test event. It has no source's name in front, as a real event's type does.</summary>
    public const string EventType = "hookr.test";

    private static readonly byte[] Body = """{"message":"A test event from HookR. Nothing happened, and there is nothing to do."}"""u8.ToArray();

    public async Task<IResult> SendAsync(Guid id, CancellationToken cancellationToken)
    {
        if (await store.GetAsync(id, cancellationToken).ConfigureAwait(false) is not { } subscription)
        {
            return SubscriptionEndpoints.NotFound();
        }

        var started = timeProvider.GetTimestamp();
        var result = await AttemptAsync(subscription, cancellationToken).ConfigureAwait(false);
        var took = timeProvider.GetElapsedTime(started);
        return Results.Ok(new SubscriptionTestResponse(
            result.Succeeded, result.Succeeded ? null : result.ErrorCode, (long)took.TotalMilliseconds));
    }

    private async Task<DeliveryAttemptResult> AttemptAsync(Subscription subscription, CancellationToken cancellationToken)
    {
        if (sinks.Find(subscription.Destination.Kind) is not { } sink)
        {
            return DeliveryAttemptResult.Failure(DestinationRouter.NoSinkErrorCode);
        }

        using var timeout = new CancellationTokenSource(options.Value.AttemptTimeout, timeProvider);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        try
        {
            return await sink.SendAsync(Message(subscription), either.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return DeliveryAttemptResult.Failure(Dispatcher.TimeoutErrorCode);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // As in the dispatcher: the code never carries the exception's text, which may hold a body.
            return DeliveryAttemptResult.Failure(Dispatcher.SinkErrorCode);
        }
    }

    private DestinationMessage Message(Subscription subscription)
    {
        var now = timeProvider.GetUtcNow();
        var id = Guid.CreateVersion7(now);
        return new DestinationMessage(
            new CloudEventEnvelope(
                id, subscription.Source, EventType, now, "application/json", Subject: null, new Dictionary<string, string>(), Body),
            subscription.Destination,
            subscription.SigningSecretRefs,
            IdempotencyKey: id.ToString(),
            Attempt: 1);
    }
}
