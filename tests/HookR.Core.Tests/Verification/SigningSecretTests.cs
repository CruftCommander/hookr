using HookR.Core.Verification;
using Shouldly;

namespace HookR.Core.Tests.Verification;

public class SigningSecretTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void IsUsableAt_is_true_when_the_secret_has_no_expiry() =>
        new SigningSecret(new byte[] { 1 }, ExpiresAt: null).IsUsableAt(Now).ShouldBeTrue();

    [Fact]
    public void IsUsableAt_is_true_when_the_secret_expires_after_now() =>
        new SigningSecret(new byte[] { 1 }, Now.AddTicks(1)).IsUsableAt(Now).ShouldBeTrue();

    [Fact]
    public void IsUsableAt_is_false_when_the_secret_expires_exactly_now() =>
        new SigningSecret(new byte[] { 1 }, Now).IsUsableAt(Now).ShouldBeFalse();

    [Fact]
    public void IsUsableAt_is_false_when_the_secret_has_expired() =>
        new SigningSecret(new byte[] { 1 }, Now.AddSeconds(-1)).IsUsableAt(Now).ShouldBeFalse();
}
