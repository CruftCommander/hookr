using HookR.Core.Delivery;
using HookR.Core.Storage;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace HookR.Core.Tests.Delivery;

public sealed class DispatcherTests
{
    private const int Seed = 20261215;

    private static readonly DispatcherOptions Options = new() { AttemptTimeout = TimeSpan.FromMilliseconds(100) };

    // What the first retry's backoff is with Seed: the dispatcher's first draw from a Random seeded the same way.
    private static TimeSpan FirstBackoff => RetrySchedule.Backoff(Options.Retry, 1, new Random(Seed));

    private static readonly DateTimeOffset Now = new(2026, 12, 15, 2, 0, 0, TimeSpan.Zero);

    // The subscription's limits. They differ from the dispatcher options' defaults, which must not be used (card P-07).
    private const int MaxAttempts = 4;

    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(6);

    private readonly FakeTimeProvider _clock = new(Now);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_successful_attempt_completes_as_Delivered_under_the_claim_token()
    {
        var delivery = Claimed();
        var store = new FakeStore(delivery);

        var summary = await new Dispatcher(store, new Sink(_ => Task.FromResult(DeliveryAttemptResult.Success)), Options, _clock).RunOnceAsync(Ct);

        summary.ShouldBe(new DispatchSummary(1, 1, 0, 0));
        var completed = store.Completed.ShouldHaveSingleItem();
        completed.Id.ShouldBe(delivery.Id);
        completed.Token.ShouldBe(delivery.ClaimToken!.Value);
        completed.Outcome.ShouldBe(new DeliveryOutcome(DeliveryState.Delivered, null, null));
        store.ClaimedWith.ShouldBe((Options.BatchSize, Options.Lease, Options.MaxConcurrencyPerDestination));
    }

    [Fact]
    public async Task A_failure_with_Retry_After_retries_after_that_delay_with_the_sinks_code()
    {
        var store = new FakeStore(Claimed());

        var summary = await new Dispatcher(store, new Sink(_ => Task.FromResult(DeliveryAttemptResult.Failure("http_429", TimeSpan.FromSeconds(120)))), Options, _clock)
            .RunOnceAsync(Ct);

        summary.ShouldBe(new DispatchSummary(1, 0, 1, 0));
        store.Completed.ShouldHaveSingleItem().Outcome.ShouldBe(new DeliveryOutcome(DeliveryState.Retrying, TimeSpan.FromSeconds(120), "http_429"));
    }

    [Fact]
    public async Task A_failure_without_Retry_After_uses_the_jittered_backoff()
    {
        var store = new FakeStore(Claimed());

        await new Dispatcher(store, new Sink(_ => Task.FromResult(DeliveryAttemptResult.Failure("http_503"))), Options, _clock, new Random(Seed))
            .RunOnceAsync(Ct);

        var outcome = store.Completed.ShouldHaveSingleItem().Outcome;
        outcome.ShouldBe(new DeliveryOutcome(DeliveryState.Retrying, FirstBackoff, "http_503"));
        outcome.RetryAfter!.Value.ShouldBeLessThanOrEqualTo(Options.Retry.BaseDelay);
    }

    [Fact]
    public async Task A_failure_with_no_code_records_sink_error()
    {
        var store = new FakeStore(Claimed());

        await new Dispatcher(store, new Sink(_ => Task.FromResult(new DeliveryAttemptResult(false, null, null))), Options, _clock).RunOnceAsync(Ct);

        store.Completed.ShouldHaveSingleItem().Outcome.LastErrorCode.ShouldBe(Dispatcher.SinkErrorCode);
    }

    [Fact]
    public async Task A_sink_that_throws_counts_as_a_failed_attempt_and_never_records_the_exception_text()
    {
        var store = new FakeStore(Claimed());

        await new Dispatcher(store, new Sink(_ => throw new InvalidOperationException("response body text")), Options, _clock, new Random(Seed))
            .RunOnceAsync(Ct);

        store.Completed.ShouldHaveSingleItem().Outcome.ShouldBe(new DeliveryOutcome(DeliveryState.Retrying, FirstBackoff, Dispatcher.SinkErrorCode));
    }

    [Fact]
    public async Task An_attempt_past_the_attempt_timeout_fails_as_timeout()
    {
        var store = new FakeStore(Claimed());
        var sink = new Sink(async token =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return DeliveryAttemptResult.Success;
        });

        var pass = new Dispatcher(store, sink, Options, _clock).RunOnceAsync(Ct);
        while (!pass.IsCompleted)
        {
            _clock.Advance(Options.AttemptTimeout); // the timeout fires on the fake clock, never the wall clock
            await Task.Delay(1, Ct);
        }

        await pass;
        store.Completed.ShouldHaveSingleItem().Outcome.LastErrorCode.ShouldBe(Dispatcher.TimeoutErrorCode);
    }

    [Fact]
    public async Task A_lost_lease_drops_the_result_and_is_counted()
    {
        var store = new FakeStore(Claimed(), Claimed()) { CompleteResult = false };

        var summary = await new Dispatcher(store, new Sink(_ => Task.FromResult(DeliveryAttemptResult.Success)), Options, _clock).RunOnceAsync(Ct);

        summary.ShouldBe(new DispatchSummary(2, 0, 0, 2));
    }

    [Fact]
    public async Task An_empty_claim_attempts_nothing()
    {
        var store = new FakeStore();

        (await new Dispatcher(store, new Sink(_ => throw new InvalidOperationException()), Options, _clock).RunOnceAsync(Ct))
            .ShouldBe(new DispatchSummary(0, 0, 0, 0));
        store.Completed.ShouldBeEmpty();
    }

    [Fact]
    public async Task Stopping_abandons_the_attempt_without_completing_it()
    {
        using var stopping = new CancellationTokenSource();
        var store = new FakeStore(Claimed());
        var sink = new Sink(async token =>
        {
            await stopping.CancelAsync();
            token.ThrowIfCancellationRequested();
            return DeliveryAttemptResult.Success;
        });

        await Should.ThrowAsync<OperationCanceledException>(
            () => new Dispatcher(store, sink, new DispatcherOptions(), _clock).RunOnceAsync(stopping.Token));
        store.Completed.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_Retry_After_longer_than_the_maximum_delay_is_capped()
    {
        var store = new FakeStore(Claimed());

        await new Dispatcher(store, new Sink(_ => Task.FromResult(DeliveryAttemptResult.Failure("http_503", TimeSpan.FromHours(5)))), Options, _clock)
            .RunOnceAsync(Ct);

        store.Completed.ShouldHaveSingleItem().Outcome.RetryAfter.ShouldBe(Options.Retry.MaxDelay);
    }

    [Fact]
    public async Task After_the_subscriptions_attempts_the_row_dead_letters_with_its_last_error()
    {
        var store = new FakeStore(Claimed(attemptCount: MaxAttempts));

        var summary = await new Dispatcher(store, new Sink(_ => Task.FromResult(DeliveryAttemptResult.Failure("http_500"))), Options, _clock)
            .RunOnceAsync(Ct);

        store.Completed.ShouldHaveSingleItem().Outcome.ShouldBe(new DeliveryOutcome(DeliveryState.DeadLettered, null, "http_500"));
        summary.ShouldBe(new DispatchSummary(1, 0, 0, 0));
    }

    [Fact]
    public async Task One_attempt_before_the_limit_still_retries()
    {
        var store = new FakeStore(Claimed(attemptCount: MaxAttempts - 1));

        await new Dispatcher(store, new Sink(_ => Task.FromResult(DeliveryAttemptResult.Failure("http_500"))), Options, _clock).RunOnceAsync(Ct);

        store.Completed.ShouldHaveSingleItem().Outcome.State.ShouldBe(DeliveryState.Retrying);
    }

    [Fact]
    public async Task A_row_at_maximum_age_plus_one_second_dead_letters_without_an_attempt()
    {
        var store = new FakeStore(Claimed(createdAt: Now - MaxAge - TimeSpan.FromSeconds(1)));
        var sink = new Sink(_ => throw new InvalidOperationException("must not be called"));

        await new Dispatcher(store, sink, Options, _clock).RunOnceAsync(Ct);

        store.Completed.ShouldHaveSingleItem().Outcome.ShouldBe(new DeliveryOutcome(DeliveryState.DeadLettered, null, Dispatcher.MaxAgeErrorCode));
    }

    [Fact]
    public async Task A_row_at_maximum_age_minus_one_second_is_attempted_and_retries()
    {
        var store = new FakeStore(Claimed(createdAt: Now - MaxAge + TimeSpan.FromSeconds(1)));

        await new Dispatcher(store, new Sink(_ => Task.FromResult(DeliveryAttemptResult.Failure("http_503"))), Options, _clock).RunOnceAsync(Ct);

        store.Completed.ShouldHaveSingleItem().Outcome.State.ShouldBe(DeliveryState.Retrying);
    }

    [Fact]
    public async Task Each_row_in_a_batch_is_held_to_its_own_subscriptions_limits()
    {
        var lastAttempt = Claimed(attemptCount: 2) with { MaxAttempts = 2 };
        var moreAttempts = Claimed(attemptCount: 2) with { MaxAttempts = 3 };
        var tooOld = Claimed(createdAt: Now.AddHours(-2)) with { MaxAge = TimeSpan.FromHours(1) };
        var youngEnough = Claimed(createdAt: Now.AddHours(-2)) with { MaxAge = TimeSpan.FromDays(7) };
        var store = new FakeStore(lastAttempt, moreAttempts, tooOld, youngEnough);

        await new Dispatcher(store, new Sink(_ => Task.FromResult(DeliveryAttemptResult.Failure("http_500"))), Options, _clock).RunOnceAsync(Ct);

        OutcomeOf(lastAttempt).ShouldBe(new DeliveryOutcome(DeliveryState.DeadLettered, null, "http_500"));
        OutcomeOf(moreAttempts).State.ShouldBe(DeliveryState.Retrying);
        OutcomeOf(tooOld).ShouldBe(new DeliveryOutcome(DeliveryState.DeadLettered, null, Dispatcher.MaxAgeErrorCode));
        OutcomeOf(youngEnough).State.ShouldBe(DeliveryState.Retrying);

        DeliveryOutcome OutcomeOf(OutboxDelivery delivery) => store.Completed.Single(c => c.Id == delivery.Id).Outcome;
    }

    [Fact]
    public async Task A_requeued_row_counts_its_maximum_age_from_the_requeue_not_its_creation()
    {
        var fresh = Claimed(createdAt: Now.AddDays(-3)) with { RequeuedAt = Now - MaxAge + TimeSpan.FromSeconds(1) };
        var stale = Claimed(createdAt: Now.AddDays(-3)) with { RequeuedAt = Now - MaxAge - TimeSpan.FromSeconds(1) };
        var store = new FakeStore(fresh, stale);

        await new Dispatcher(store, new Sink(_ => Task.FromResult(DeliveryAttemptResult.Failure("http_503"))), Options, _clock).RunOnceAsync(Ct);

        store.Completed.Single(c => c.Id == fresh.Id).Outcome.State.ShouldBe(DeliveryState.Retrying);
        store.Completed.Single(c => c.Id == stale.Id).Outcome.LastErrorCode.ShouldBe(Dispatcher.MaxAgeErrorCode);
        fresh.AgeFrom.ShouldBe(fresh.RequeuedAt!.Value);
        Claimed(createdAt: Now.AddDays(-1)).AgeFrom.ShouldBe(Now.AddDays(-1), "a row never requeued ages from its creation");
    }

    [Fact]
    public void The_constructor_rejects_missing_dependencies_and_invalid_options()
    {
        var store = new FakeStore();
        var sink = new Sink(_ => Task.FromResult(DeliveryAttemptResult.Success));

        Should.Throw<ArgumentNullException>(() => new Dispatcher(null!, sink, Options, _clock));
        Should.Throw<ArgumentNullException>(() => new Dispatcher(store, null!, Options, _clock));
        Should.Throw<ArgumentNullException>(() => new Dispatcher(store, sink, null!, _clock));
        Should.Throw<ArgumentNullException>(() => new Dispatcher(store, sink, Options, null!));
        Should.Throw<ArgumentException>(() => new Dispatcher(store, sink, new DispatcherOptions { Lease = TimeSpan.FromSeconds(30) }, _clock))
            .Message.ShouldContain("Lease");
    }

    [Fact]
    public async Task A_recorded_attempt_reports_its_outcome_and_claim_generation_to_the_circuit()
    {
        var first = Claimed() with { CircuitGeneration = 7 };
        var second = Claimed() with { CircuitGeneration = 3 };
        var store = new FakeStore(first, second);
        var random = new Random(Seed);

        await new Dispatcher(
            store,
            new Sink(_ => Task.FromResult(DeliveryAttemptResult.Success)),
            Options,
            _clock,
            random).RunOnceAsync(Ct);
        var failingStore = new FakeStore(second);
        await new Dispatcher(failingStore, new Sink(_ => Task.FromResult(DeliveryAttemptResult.Failure("http_503"))), Options, _clock, random)
            .RunOnceAsync(Ct);

        store.Reports.Select(r => r.Report).OrderBy(r => r.Generation).ShouldBe(
            [new CircuitReport(second.SubscriptionId, 3, true), new CircuitReport(first.SubscriptionId, 7, true)]);
        store.Reports.ShouldAllBe(r => r.Options == Options.Circuit && r.Random == random);
        failingStore.Reports.ShouldHaveSingleItem().Report.ShouldBe(new CircuitReport(second.SubscriptionId, 3, false));
    }

    [Fact]
    public async Task A_lost_lease_or_a_max_age_dead_letter_reports_nothing_to_the_circuit()
    {
        var lost = new FakeStore(Claimed()) { CompleteResult = false };
        await new Dispatcher(lost, new Sink(_ => Task.FromResult(DeliveryAttemptResult.Failure("http_503"))), Options, _clock).RunOnceAsync(Ct);

        var expired = new FakeStore(Claimed(createdAt: Now - MaxAge - TimeSpan.FromSeconds(1)));
        await new Dispatcher(expired, new Sink(_ => Task.FromResult(DeliveryAttemptResult.Success)), Options, _clock).RunOnceAsync(Ct);

        lost.Reports.ShouldBeEmpty();
        expired.Completed.ShouldHaveSingleItem().Outcome.LastErrorCode.ShouldBe(Dispatcher.MaxAgeErrorCode);
        expired.Reports.ShouldBeEmpty();
    }

    [Fact]
    public void Failure_and_Success_build_the_expected_results()
    {
        DeliveryAttemptResult.Success.ShouldBe(new DeliveryAttemptResult(true, null, null));
        DeliveryAttemptResult.Failure("http_500").ShouldBe(new DeliveryAttemptResult(false, "http_500", null));
    }

    private static OutboxDelivery Claimed(int attemptCount = 1, DateTimeOffset? createdAt = null) => new(
        Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), DeliveryState.Leased, attemptCount,
        Now, Now.AddMinutes(2), Guid.NewGuid(), "key", null, createdAt ?? Now, null)
    {
        MaxAttempts = MaxAttempts,
        MaxAge = MaxAge,
    };

    private sealed class Sink(Func<CancellationToken, Task<DeliveryAttemptResult>> attempt) : IDeliverySink
    {
        public Task<DeliveryAttemptResult> DeliverAsync(OutboxDelivery delivery, CancellationToken cancellationToken) => attempt(cancellationToken);
    }

    private sealed class FakeStore(params OutboxDelivery[] claimable) : IOutboxStore
    {
        public bool CompleteResult { get; init; } = true;

        public (int MaxCount, TimeSpan Lease, int DefaultMaxConcurrency)? ClaimedWith { get; private set; }

        public List<(Guid Id, Guid Token, DeliveryOutcome Outcome)> Completed { get; } = [];

        public Task<IReadOnlyList<OutboxDelivery>> ClaimAsync(int maxCount, TimeSpan lease, int defaultMaxConcurrency, CancellationToken cancellationToken)
        {
            ClaimedWith = (maxCount, lease, defaultMaxConcurrency);
            return Task.FromResult<IReadOnlyList<OutboxDelivery>>(claimable);
        }

        public Task<bool> CompleteAsync(Guid deliveryId, Guid claimToken, DeliveryOutcome outcome, CancellationToken cancellationToken)
        {
            lock (Completed)
            {
                Completed.Add((deliveryId, claimToken, outcome));
            }

            return Task.FromResult(CompleteResult);
        }

        public List<(CircuitReport Report, CircuitOptions Options, Random Random)> Reports { get; } = [];

        public Task<DestinationHealth> ReportOutcomeAsync(CircuitReport report, CircuitOptions options, Random random, CancellationToken cancellationToken)
        {
            lock (Reports)
            {
                Reports.Add((report, options, random));
            }

            return Task.FromResult(DestinationHealth.New(DestinationCircuit.KeyFor(report.SubscriptionId), Now));
        }
    }
}
