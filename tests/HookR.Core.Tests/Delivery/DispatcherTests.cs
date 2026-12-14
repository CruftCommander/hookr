using HookR.Core.Delivery;
using HookR.Core.Storage;
using Shouldly;

namespace HookR.Core.Tests.Delivery;

public sealed class DispatcherTests
{
    private static readonly DispatcherOptions Options = new() { AttemptTimeout = TimeSpan.FromMilliseconds(100), RetryDelay = TimeSpan.FromSeconds(45) };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_successful_attempt_completes_as_Delivered_under_the_claim_token()
    {
        var delivery = Claimed();
        var store = new FakeStore(delivery);

        var summary = await new Dispatcher(store, new Sink(_ => Task.FromResult(DeliveryAttemptResult.Success)), Options, TimeProvider.System).RunOnceAsync(Ct);

        summary.ShouldBe(new DispatchSummary(1, 1, 0, 0));
        var completed = store.Completed.ShouldHaveSingleItem();
        completed.Id.ShouldBe(delivery.Id);
        completed.Token.ShouldBe(delivery.ClaimToken!.Value);
        completed.Outcome.ShouldBe(new DeliveryOutcome(DeliveryState.Delivered, null, null));
        store.ClaimedWith.ShouldBe((Options.BatchSize, Options.Lease));
    }

    [Fact]
    public async Task A_failure_with_Retry_After_retries_after_that_delay_with_the_sinks_code()
    {
        var store = new FakeStore(Claimed());

        var summary = await new Dispatcher(store, new Sink(_ => Task.FromResult(DeliveryAttemptResult.Failure("http_429", TimeSpan.FromSeconds(120)))), Options, TimeProvider.System)
            .RunOnceAsync(Ct);

        summary.ShouldBe(new DispatchSummary(1, 0, 1, 0));
        store.Completed.ShouldHaveSingleItem().Outcome.ShouldBe(new DeliveryOutcome(DeliveryState.Retrying, TimeSpan.FromSeconds(120), "http_429"));
    }

    [Fact]
    public async Task A_failure_without_Retry_After_uses_the_retry_delay()
    {
        var store = new FakeStore(Claimed());

        await new Dispatcher(store, new Sink(_ => Task.FromResult(DeliveryAttemptResult.Failure("http_503"))), Options, TimeProvider.System).RunOnceAsync(Ct);

        store.Completed.ShouldHaveSingleItem().Outcome.ShouldBe(new DeliveryOutcome(DeliveryState.Retrying, TimeSpan.FromSeconds(45), "http_503"));
    }

    [Fact]
    public async Task A_failure_with_no_code_records_sink_error()
    {
        var store = new FakeStore(Claimed());

        await new Dispatcher(store, new Sink(_ => Task.FromResult(new DeliveryAttemptResult(false, null, null))), Options, TimeProvider.System).RunOnceAsync(Ct);

        store.Completed.ShouldHaveSingleItem().Outcome.LastErrorCode.ShouldBe(Dispatcher.SinkErrorCode);
    }

    [Fact]
    public async Task A_sink_that_throws_counts_as_a_failed_attempt_and_never_records_the_exception_text()
    {
        var store = new FakeStore(Claimed());

        await new Dispatcher(store, new Sink(_ => throw new InvalidOperationException("response body text")), Options, TimeProvider.System).RunOnceAsync(Ct);

        store.Completed.ShouldHaveSingleItem().Outcome.ShouldBe(new DeliveryOutcome(DeliveryState.Retrying, TimeSpan.FromSeconds(45), Dispatcher.SinkErrorCode));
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

        await new Dispatcher(store, sink, Options, TimeProvider.System).RunOnceAsync(Ct);

        store.Completed.ShouldHaveSingleItem().Outcome.LastErrorCode.ShouldBe(Dispatcher.TimeoutErrorCode);
    }

    [Fact]
    public async Task A_lost_lease_drops_the_result_and_is_counted()
    {
        var store = new FakeStore(Claimed(), Claimed()) { CompleteResult = false };

        var summary = await new Dispatcher(store, new Sink(_ => Task.FromResult(DeliveryAttemptResult.Success)), Options, TimeProvider.System).RunOnceAsync(Ct);

        summary.ShouldBe(new DispatchSummary(2, 0, 0, 2));
    }

    [Fact]
    public async Task An_empty_claim_attempts_nothing()
    {
        var store = new FakeStore();

        (await new Dispatcher(store, new Sink(_ => throw new InvalidOperationException()), Options, TimeProvider.System).RunOnceAsync(Ct))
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
            () => new Dispatcher(store, sink, new DispatcherOptions(), TimeProvider.System).RunOnceAsync(stopping.Token));
        store.Completed.ShouldBeEmpty();
    }

    [Fact]
    public void The_constructor_rejects_missing_dependencies_and_invalid_options()
    {
        var store = new FakeStore();
        var sink = new Sink(_ => Task.FromResult(DeliveryAttemptResult.Success));

        Should.Throw<ArgumentNullException>(() => new Dispatcher(null!, sink, Options, TimeProvider.System));
        Should.Throw<ArgumentNullException>(() => new Dispatcher(store, null!, Options, TimeProvider.System));
        Should.Throw<ArgumentNullException>(() => new Dispatcher(store, sink, null!, TimeProvider.System));
        Should.Throw<ArgumentNullException>(() => new Dispatcher(store, sink, Options, null!));
        Should.Throw<ArgumentException>(() => new Dispatcher(store, sink, new DispatcherOptions { Lease = TimeSpan.FromSeconds(30) }, TimeProvider.System))
            .Message.ShouldContain("Lease");
    }

    [Fact]
    public void Failure_and_Success_build_the_expected_results()
    {
        DeliveryAttemptResult.Success.ShouldBe(new DeliveryAttemptResult(true, null, null));
        DeliveryAttemptResult.Failure("http_500").ShouldBe(new DeliveryAttemptResult(false, "http_500", null));
    }

    private static OutboxDelivery Claimed() => new(
        Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), DeliveryState.Leased, 1,
        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(2), Guid.NewGuid(), "key", null, DateTimeOffset.UnixEpoch, null);

    private sealed class Sink(Func<CancellationToken, Task<DeliveryAttemptResult>> attempt) : IDeliverySink
    {
        public Task<DeliveryAttemptResult> DeliverAsync(OutboxDelivery delivery, CancellationToken cancellationToken) => attempt(cancellationToken);
    }

    private sealed class FakeStore(params OutboxDelivery[] claimable) : IOutboxStore
    {
        public bool CompleteResult { get; init; } = true;

        public (int MaxCount, TimeSpan Lease)? ClaimedWith { get; private set; }

        public List<(Guid Id, Guid Token, DeliveryOutcome Outcome)> Completed { get; } = [];

        public Task<IReadOnlyList<OutboxDelivery>> ClaimAsync(int maxCount, TimeSpan lease, CancellationToken cancellationToken)
        {
            ClaimedWith = (maxCount, lease);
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
    }
}
