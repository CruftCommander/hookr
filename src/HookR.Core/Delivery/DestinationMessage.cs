using HookR.Core.Envelope;
using HookR.Core.Routing;

namespace HookR.Core.Delivery;

/// <summary>Everything a sink needs for one attempt (ADR 0008, decision 4).</summary>
/// <param name="Envelope">The event, as it was stored.</param>
/// <param name="Destination">Where to send it, read for this attempt.</param>
/// <param name="IdempotencyKey">The delivery's idempotency key; send it with every attempt.</param>
/// <param name="Attempt">Which attempt this is, counting from 1; a requeue starts the count again.</param>
public sealed record DestinationMessage(
    CloudEventEnvelope Envelope,
    SubscriptionDestination Destination,
    string IdempotencyKey,
    int Attempt);
