using HookR.Core.Storage;

namespace HookR.Core.Delivery;

/// <summary>
/// A delivery destination (plan: "destinations are plugins behind IDeliverySink"). The dispatcher calls it once per
/// claim, under the per-attempt timeout, and never retries in process: the retry lives on the outbox row.
/// </summary>
public interface IDeliverySink
{
    /// <summary>Makes one attempt to deliver <paramref name="delivery"/>.</summary>
    /// <param name="delivery">The claimed row, with its idempotency key; send the key with every attempt.</param>
    /// <param name="cancellationToken">Fires when the attempt times out or the dispatcher stops; stop promptly.</param>
    /// <returns>What happened. Throwing counts as a failed attempt with the code <c>sink_error</c>.</returns>
    Task<DeliveryAttemptResult> DeliverAsync(OutboxDelivery delivery, CancellationToken cancellationToken);
}

/// <summary>The result of one attempt.</summary>
/// <param name="Succeeded">The destination accepted the delivery.</param>
/// <param name="ErrorCode">For a failure, a short code such as <c>http_503</c>; never a response body.</param>
/// <param name="RetryAfter">For a failure, a delay the destination asked for (<c>Retry-After</c>), if any.</param>
public sealed record DeliveryAttemptResult(bool Succeeded, string? ErrorCode, TimeSpan? RetryAfter)
{
    /// <summary>The destination accepted the delivery.</summary>
    public static DeliveryAttemptResult Success { get; } = new(true, null, null);

    /// <summary>A failed attempt.</summary>
    /// <param name="errorCode">A short code such as <c>http_503</c>.</param>
    /// <param name="retryAfter">A delay the destination asked for, if any.</param>
    public static DeliveryAttemptResult Failure(string errorCode, TimeSpan? retryAfter = null) => new(false, errorCode, retryAfter);
}
