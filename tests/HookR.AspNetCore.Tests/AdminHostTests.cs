using System.Net;
using System.Text;
using Shouldly;

namespace HookR.AspNetCore.Tests;

/// <summary>
/// The real host, configured as it ships (card M4-06): until M5 brings authentication, the placeholder policy denies
/// every admin route.
/// </summary>
[Trait("Category", "Integration")]
[Collection(HostTests.Name)]
public sealed class AdminHostTests(IngestFixture fixture) : IClassFixture<IngestFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("/api/v1/events/0193c1d2-0000-7000-8000-000000000001/replay", null)]
    [InlineData("/api/v1/dead-letters/requeue", """{"dryRun":true}""")]
    [InlineData("/api/v1/dead-letters/requeue", """{"dryRun":false}""")]
    public async Task Outside_the_test_host_every_admin_route_returns_401(string path, string? body)
    {
        using var client = fixture.Factory.CreateClient();
        using var content = body is null ? null : new StringContent(body, Encoding.UTF8, "application/json");

        using var response = await client.PostAsync(path, content, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }
}
