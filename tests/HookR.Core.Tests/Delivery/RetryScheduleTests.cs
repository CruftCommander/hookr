using HookR.Core.Delivery;
using Shouldly;

namespace HookR.Core.Tests.Delivery;

public sealed class RetryScheduleTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 2, 0, 0, TimeSpan.Zero);

    // Default policy (base 10 s, factor 2, cap 30 min), Random seeded with 20261215. Ticks are 100 ns.
    // The ceiling doubles each attempt: 10 s, 20 s, 40 s, ... 1280 s at attempt 8, still under the 30 min cap.
    private static readonly (int Attempt, long Ticks, long Ceiling)[] SeededSchedule =
    [
        (1, 33_847_184, 100_000_000),
        (2, 102_664_068, 200_000_000),
        (3, 290_202_775, 400_000_000),
        (4, 531_986_380, 800_000_000),
        (5, 1_358_167_955, 1_600_000_000),
        (6, 2_905_948_513, 3_200_000_000),
        (7, 6_323_561_200, 6_400_000_000),
        (8, 12_668_896_752, 12_800_000_000),
    ];

    [Fact]
    public void The_seeded_schedule_for_attempts_1_to_8_matches_the_table()
    {
        var random = new Random(20261215);
        var policy = new RetryPolicy();

        foreach (var (attempt, expectedTicks, ceilingTicks) in SeededSchedule)
        {
            var delay = RetrySchedule.Backoff(policy, attempt, random);
            delay.Ticks.ShouldBe(expectedTicks, $"attempt {attempt}");
            delay.Ticks.ShouldBeLessThanOrEqualTo(ceilingTicks);
        }
    }

    [Fact]
    public void Backoff_never_exceeds_the_cap_even_for_a_huge_attempt_number()
    {
        var policy = new RetryPolicy { MaxDelay = TimeSpan.FromMinutes(5) };
        var random = new Random(7);

        for (var attempt = 1; attempt <= 2000; attempt += 97)
        {
            RetrySchedule.Backoff(policy, attempt, random).ShouldBeInRange(TimeSpan.Zero, TimeSpan.FromMinutes(5));
        }

        RetrySchedule.Backoff(policy, int.MaxValue, random).ShouldBeLessThanOrEqualTo(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void Backoff_rejects_bad_arguments()
    {
        Should.Throw<ArgumentNullException>(() => RetrySchedule.Backoff(null!, 1, new Random(1)));
        Should.Throw<ArgumentNullException>(() => RetrySchedule.Backoff(new RetryPolicy(), 1, null!));
        Should.Throw<ArgumentOutOfRangeException>(() => RetrySchedule.Backoff(new RetryPolicy(), 0, new Random(1)));
    }

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    public void Retry_After_of_120_seconds_and_its_HTTP_date_form_both_mean_120_seconds(int status)
    {
        RetrySchedule.ParseRetryAfter(status, "120", Now).ShouldBe(TimeSpan.FromSeconds(120));
        RetrySchedule.ParseRetryAfter(status, Now.AddSeconds(120).ToString("r", System.Globalization.CultureInfo.InvariantCulture), Now)
            .ShouldBe(TimeSpan.FromSeconds(120));
        RetrySchedule.ParseRetryAfter(status, " Tue, 15 Dec 2026 02:02:00 GMT ", Now).ShouldBe(TimeSpan.FromSeconds(120));
    }

    [Theory]
    [InlineData(500, "120")]
    [InlineData(200, "120")]
    [InlineData(429, null)]
    [InlineData(429, "")]
    [InlineData(429, "   ")]
    [InlineData(429, "-5")]
    [InlineData(429, "1.5")]
    [InlineData(429, "soon")]
    [InlineData(429, "99999999999999999999")]
    [InlineData(429, "4294967296")]
    [InlineData(503, "Tue, 15 Dec 2026 01:59:00 GMT")]
    [InlineData(503, "Tue, 15 Dec 2026 02:00:00 GMT")]
    public void Retry_After_is_ignored_for_other_statuses_and_unreadable_or_past_values(int status, string? value) =>
        RetrySchedule.ParseRetryAfter(status, value, Now).ShouldBeNull();

    [Fact]
    public void Cap_holds_a_requested_delay_between_zero_and_the_maximum_delay()
    {
        var policy = new RetryPolicy { MaxDelay = TimeSpan.FromMinutes(10) };

        RetrySchedule.Cap(policy, TimeSpan.FromSeconds(120)).ShouldBe(TimeSpan.FromSeconds(120));
        RetrySchedule.Cap(policy, TimeSpan.FromHours(3)).ShouldBe(TimeSpan.FromMinutes(10));
        RetrySchedule.Cap(policy, TimeSpan.FromSeconds(-1)).ShouldBe(TimeSpan.Zero);
        Should.Throw<ArgumentNullException>(() => RetrySchedule.Cap(null!, TimeSpan.Zero));
    }

    [Fact]
    public void A_row_is_past_maximum_age_one_second_after_it_and_not_one_second_before()
    {
        var policy = new RetryPolicy();
        var created = Now - policy.MaxAge;

        RetrySchedule.IsPastMaxAge(policy, created.AddSeconds(-1), Now).ShouldBeTrue();
        RetrySchedule.IsPastMaxAge(policy, created, Now).ShouldBeFalse();
        RetrySchedule.IsPastMaxAge(policy, created.AddSeconds(1), Now).ShouldBeFalse();
        Should.Throw<ArgumentNullException>(() => RetrySchedule.IsPastMaxAge(null!, Now, Now));
    }

    [Fact]
    public void The_default_policy_is_valid_and_every_bad_setting_is_named()
    {
        new RetryPolicy().Validate("R").ShouldBeEmpty();
        new RetryPolicy
        {
            BaseDelay = TimeSpan.Zero,
            Factor = 0.5,
            MaxDelay = TimeSpan.FromSeconds(-1),
            MaxAttempts = 0,
            MaxAge = TimeSpan.Zero,
        }.Validate("R").ShouldBe(
        [
            "R:BaseDelay must be greater than zero.",
            "R:Factor must be a finite number of at least 1.",
            "R:MaxDelay must be at least BaseDelay.",
            "R:MaxAttempts must be at least 1.",
            "R:MaxAge must be greater than zero.",
        ]);
        new RetryPolicy { Factor = double.NaN }.Validate("R").ShouldHaveSingleItem().ShouldStartWith("R:Factor");
        new RetryPolicy { Factor = double.PositiveInfinity }.Validate("R").ShouldHaveSingleItem().ShouldStartWith("R:Factor");
    }
}
