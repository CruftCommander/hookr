using HookR.Core.Storage;
using Polly;
using Polly.Timeout;

namespace HookR.Core.Delivery;

/// <summary>
/// Claims due outbox rows and makes one attempt for each (plan Request flow step 5). Every attempt runs under a Polly
/// per-attempt timeout and no in-process retries; its outcome is written back under the claim token, so a dispatcher
/// whose lease expired cannot mark the row done. Delivery is at least once: a crash or an expired lease can redeliver,
/// which the idempotency key covers.
/// </summary>
public sealed class Dispatcher
{
    /// <summary>The code recorded when an attempt runs past <see cref="DispatcherOptions.AttemptTimeout"/>.</summary>
    public const string TimeoutErrorCode = "timeout";

    /// <summary>The code recorded when the sink throws instead of returning a result.</summary>
    public const string SinkErrorCode = "sink_error";

    /// <summary>The code recorded when a row is past its maximum age at its next check, before any attempt.</summary>
    public const string MaxAgeErrorCode = "max_age";

    private readonly IOutboxStore _store;
    private readonly IDeliverySink _sink;
    private readonly DispatcherOptions _options;
    private readonly ResiliencePipeline _attemptTimeout;
    private readonly TimeProvider _timeProvider;
    private readonly Random _random;

    /// <summary>Creates a dispatcher. The options must already be valid (startup validation).</summary>
    /// <param name="store">The outbox.</param>
    /// <param name="sink">Where deliveries go.</param>
    /// <param name="options">Batch, lease, timeout, and retry settings.</param>
    /// <param name="timeProvider">The clock for the attempt timeout and the maximum-age check.</param>
    /// <param name="random">The jitter source; <see cref="Random.Shared"/> when null. Tests pass a seeded one.</param>
    public Dispatcher(IOutboxStore store, IDeliverySink sink, DispatcherOptions options, TimeProvider timeProvider, Random? random = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        var errors = options.Validate();
        if (errors.Count > 0)
        {
            throw new ArgumentException(string.Join(" ", errors), nameof(options));
        }

        _store = store;
        _sink = sink;
        _options = options;
        _timeProvider = timeProvider;
        _random = random ?? Random.Shared;
        _attemptTimeout = new ResiliencePipelineBuilder { TimeProvider = timeProvider }
            .AddTimeout(options.AttemptTimeout)
            .Build();
    }

    /// <summary>
    /// Claims one batch and attempts every row in it concurrently, so each attempt, bounded by the timeout, ends inside
    /// its lease. Stopping (<paramref name="cancellationToken"/>) abandons unfinished attempts without completing
    /// them; their leases expire and another claim redelivers them.
    /// </summary>
    public async Task<DispatchSummary> RunOnceAsync(CancellationToken cancellationToken)
    {
        var claimed = await _store.ClaimAsync(_options.BatchSize, _options.Lease, _options.MaxConcurrencyPerDestination, cancellationToken).ConfigureAwait(false);
        var outcomes = await Task.WhenAll(claimed.Select(delivery => AttemptAsync(delivery, cancellationToken))).ConfigureAwait(false);
        return new DispatchSummary(
            claimed.Count,
            outcomes.Count(o => o is { Recorded: true, State: DeliveryState.Delivered }),
            outcomes.Count(o => o is { Recorded: true, State: DeliveryState.Retrying }),
            outcomes.Count(o => !o.Recorded));
    }

    private async Task<(bool Recorded, DeliveryState State)> AttemptAsync(OutboxDelivery delivery, CancellationToken cancellationToken)
    {
        var policy = PolicyFor(delivery);
        var pastMaxAge = RetrySchedule.IsPastMaxAge(policy, delivery.AgeFrom, _timeProvider.GetUtcNow());
        var outcome = pastMaxAge
            ? new DeliveryOutcome(DeliveryState.DeadLettered, null, MaxAgeErrorCode)
            : OutcomeOf(await AttemptOnceAsync(delivery, cancellationToken).ConfigureAwait(false), delivery.AttemptCount, policy);

        // Fenced: false means the lease was lost (expired, reclaimed, cancelled, or erased), and the result is dropped.
        var recorded = await _store.CompleteAsync(delivery.Id, delivery.ClaimToken!.Value, outcome, cancellationToken).ConfigureAwait(false);

        // Only a recorded attempt counts toward the circuit; a max-age dead letter made no attempt.
        if (recorded && !pastMaxAge)
        {
            var report = new CircuitReport(delivery.SubscriptionId, delivery.CircuitGeneration, outcome.State == DeliveryState.Delivered);
            await _store.ReportOutcomeAsync(report, _options.Circuit, _random, cancellationToken).ConfigureAwait(false);
        }

        return (recorded, outcome.State);
    }

    private async Task<DeliveryAttemptResult> AttemptOnceAsync(OutboxDelivery delivery, CancellationToken cancellationToken)
    {
        try
        {
            return await _attemptTimeout.ExecuteAsync(
                static async (state, token) => await state.Sink.DeliverAsync(state.Delivery, token).ConfigureAwait(false),
                (Sink: _sink, Delivery: delivery),
                cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutRejectedException)
        {
            return DeliveryAttemptResult.Failure(TimeoutErrorCode);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Any sink failure is a failed attempt; the code never carries the exception text, which may hold a body.
            return DeliveryAttemptResult.Failure(SinkErrorCode);
        }
    }

    // The subscription sets how many attempts and how long (card P-07); the delays between attempts are the same for all.
    private RetryPolicy PolicyFor(OutboxDelivery delivery) => new()
    {
        BaseDelay = _options.Retry.BaseDelay,
        Factor = _options.Retry.Factor,
        MaxDelay = _options.Retry.MaxDelay,
        MaxAttempts = delivery.MaxAttempts,
        MaxAge = delivery.MaxAge,
    };

    // attemptCount already includes this attempt: the claim adds one before the attempt runs.
    private DeliveryOutcome OutcomeOf(DeliveryAttemptResult result, int attemptCount, RetryPolicy policy)
    {
        if (result.Succeeded)
        {
            return new DeliveryOutcome(DeliveryState.Delivered, null, null);
        }

        var errorCode = result.ErrorCode ?? SinkErrorCode;
        if (attemptCount >= policy.MaxAttempts)
        {
            return new DeliveryOutcome(DeliveryState.DeadLettered, null, errorCode);
        }

        var delay = result.RetryAfter is { } requested
            ? RetrySchedule.Cap(policy, requested)
            : RetrySchedule.Backoff(policy, attemptCount, _random);
        return new DeliveryOutcome(DeliveryState.Retrying, delay, errorCode);
    }
}

/// <summary>What one claim-and-attempt pass did.</summary>
/// <param name="Claimed">Rows claimed.</param>
/// <param name="Delivered">Rows recorded as delivered.</param>
/// <param name="Retrying">Rows recorded as retrying.</param>
/// <param name="LeasesLost">Rows whose result was dropped because the claim token no longer matched.</param>
public sealed record DispatchSummary(int Claimed, int Delivered, int Retrying, int LeasesLost);
