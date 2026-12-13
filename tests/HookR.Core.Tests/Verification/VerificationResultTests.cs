using HookR.Core.Verification;
using Shouldly;

namespace HookR.Core.Tests.Verification;

public class VerificationResultTests
{
    private static readonly DateTimeOffset SignedAt = DateTimeOffset.FromUnixTimeSeconds(1531420618);

    [Fact]
    public void Valid_records_the_matched_secret_and_the_signed_time()
    {
        var result = VerificationResult.Valid(1, SignedAt);

        result.ShouldBe(new VerificationResult(true, null, 1, SignedAt));
    }

    [Fact]
    public void Valid_without_a_signed_time_leaves_SignedAt_null() =>
        VerificationResult.Valid(0).SignedAt.ShouldBeNull();

    [Fact]
    public void Failed_records_the_failure_and_no_matched_secret()
    {
        var result = VerificationResult.Failed(VerificationFailure.TimestampOutsideTolerance, SignedAt);

        result.ShouldBe(new VerificationResult(false, VerificationFailure.TimestampOutsideTolerance, null, SignedAt));
    }

    [Fact]
    public void Failed_without_a_signed_time_leaves_SignedAt_null() =>
        VerificationResult.Failed(VerificationFailure.NoUsableSecret).SignedAt.ShouldBeNull();
}
