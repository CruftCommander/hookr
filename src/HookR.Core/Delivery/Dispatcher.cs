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

    private readonly IOutboxStore _store;
    private readonly IDeliverySink _sink;
    private readonly DispatcherOptions _options;
    private readonly ResiliencePipeline _attemptTimeout;

    /// <summary>Creates a dispatcher. The options must already be valid (startup validation).</summary>
    public Dispatcher(IOutboxStore store, IDeliverySink sink, DispatcherOptions options, TimeProvider timeProvider)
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
        var claimed = await _store.ClaimAsync(_options.BatchSize, _options.Lease, cancellationToken).ConfigureAwait(false);
        var outcomes = await Task.WhenAll(claimed.Select(delivery => AttemptAsync(delivery, cancellationToken))).ConfigureAwait(false);
        return new DispatchSummary(
            claimed.Count,
            outcomes.Count(o => o is { Recorded: true, State: DeliveryState.Delivered }),
            outcomes.Count(o => o is { Recorded: true, State: DeliveryState.Retrying }),
            outcomes.Count(o => !o.Recorded));
    }

    private async Task<(bool Recorded, DeliveryState State)> AttemptAsync(OutboxDelivery delivery, CancellationToken cancellationToken)
    {
        DeliveryAttemptResult result;
        try
        {
            result = await _attemptTimeout.ExecuteAsync(
                static async (state, token) => await state.Sink.DeliverAsync(state.Delivery, token).ConfigureAwait(false),
                (Sink: _sink, Delivery: delivery),
                cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutRejectedException)
        {
            result = DeliveryAttemptResult.Failure(TimeoutErrorCode);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Any sink failure is a failed attempt; the code never carries the exception text, which may hold a body.
            result = DeliveryAttemptResult.Failure(SinkErrorCode);
        }

        var outcome = result.Succeeded
            ? new DeliveryOutcome(DeliveryState.Delivered, null, null)
            : new DeliveryOutcome(DeliveryState.Retrying, result.RetryAfter ?? _options.RetryDelay, result.ErrorCode ?? SinkErrorCode);

        // Fenced: false means the lease was lost (expired, reclaimed, cancelled, or erased), and the result is dropped.
        var recorded = await _store.CompleteAsync(delivery.Id, delivery.ClaimToken!.Value, outcome, cancellationToken).ConfigureAwait(false);
        return (recorded, outcome.State);
    }
}

/// <summary>What one claim-and-attempt pass did.</summary>
/// <param name="Claimed">Rows claimed.</param>
/// <param name="Delivered">Rows recorded as delivered.</param>
/// <param name="Retrying">Rows recorded as retrying.</param>
/// <param name="LeasesLost">Rows whose result was dropped because the claim token no longer matched.</param>
public sealed record DispatchSummary(int Claimed, int Delivered, int Retrying, int LeasesLost);
