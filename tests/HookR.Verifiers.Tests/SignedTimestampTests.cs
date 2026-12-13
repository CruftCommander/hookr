using HookR.Core.Verification;
using Shouldly;

namespace HookR.Verifiers.Tests;

public class SignedTimestampTests
{
    private static readonly DateTimeOffset SignedAt = DateTimeOffset.FromUnixTimeSeconds(1614265330);
    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(300);

    [Fact]
    public void DefaultTolerance_is_300_seconds() => SignedTimestamp.DefaultTolerance.ShouldBe(TimeSpan.FromSeconds(300));

    [Theory]
    [InlineData("0", 0L)]
    [InlineData("1614265330", 1614265330L)]
    [InlineData("253402300799", 253402300799L)] // the last second DateTimeOffset can hold
    public void TryParseUnixSeconds_parses_whole_seconds(string text, long expected)
    {
        SignedTimestamp.TryParseUnixSeconds(text, out var signedAt).ShouldBeTrue();

        signedAt.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(expected));
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("-1")]
    [InlineData("+1")]
    [InlineData("1.5")]
    [InlineData(" 1")]
    [InlineData("1,000")]
    [InlineData("253402300800")] // one second past the last representable date
    [InlineData("99999999999999999999")] // overflows long
    public void TryParseUnixSeconds_rejects_anything_but_plain_digits_in_range(string text)
    {
        SignedTimestamp.TryParseUnixSeconds(text, out var signedAt).ShouldBeFalse();

        signedAt.ShouldBe(DateTimeOffset.MinValue);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(300)]
    [InlineData(-300)]
    public void ApplyTolerance_keeps_a_valid_result_within_tolerance(int offsetSeconds)
    {
        var result = VerificationResult.Valid(2, SignedAt);

        SignedTimestamp.ApplyTolerance(result, SignedAt.AddSeconds(offsetSeconds), Tolerance).ShouldBe(result);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(-301)]
    public void ApplyTolerance_returns_TimestampOutsideTolerance_beyond_tolerance(int offsetSeconds) =>
        SignedTimestamp.ApplyTolerance(VerificationResult.Valid(0, SignedAt), SignedAt.AddSeconds(offsetSeconds), Tolerance)
            .ShouldBe(VerificationResult.Failed(VerificationFailure.TimestampOutsideTolerance, SignedAt));

    [Fact]
    public void ApplyTolerance_passes_a_failure_through_unchanged_however_old()
    {
        var failure = VerificationResult.Failed(VerificationFailure.SignatureMismatch, SignedAt);

        SignedTimestamp.ApplyTolerance(failure, SignedAt.AddDays(1), Tolerance).ShouldBe(failure);
    }

    [Fact]
    public void ApplyTolerance_throws_when_a_valid_result_has_no_signed_time() =>
        Should.Throw<ArgumentException>(() => SignedTimestamp.ApplyTolerance(VerificationResult.Valid(0), SignedAt, Tolerance));

    [Fact]
    public void ApplyTolerance_rejects_a_null_result() =>
        Should.Throw<ArgumentNullException>(() => SignedTimestamp.ApplyTolerance(null!, SignedAt, Tolerance));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ThrowIfNotPositive_throws_for_zero_or_negative(int seconds) =>
        Should.Throw<ArgumentOutOfRangeException>(() => SignedTimestamp.ThrowIfNotPositive(TimeSpan.FromSeconds(seconds), "options"))
            .ParamName.ShouldBe("options");

    [Fact]
    public void ThrowIfNotPositive_accepts_a_positive_tolerance() =>
        Should.NotThrow(() => SignedTimestamp.ThrowIfNotPositive(TimeSpan.FromTicks(1), "options"));
}
