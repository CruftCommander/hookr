using Shouldly;

namespace HookR.Core.Tests;

public class HookRInfoTests
{
    [Fact]
    public void Describe_returns_name_and_version_when_version_is_given() =>
        HookRInfo.Describe("0.1.0").ShouldBe("HookR 0.1.0");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Describe_returns_name_alone_when_version_is_null_or_blank(string? version) =>
        HookRInfo.Describe(version).ShouldBe("HookR");
}
