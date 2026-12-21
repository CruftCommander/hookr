using System.Net;
using System.Text;
using Npgsql;
using Shouldly;

namespace HookR.AspNetCore.Tests;

[Trait("Category", "Integration")]
[Collection(HostTests.Name)]
public sealed class IngestEndpointTests(IngestFixture fixture) : IClassFixture<IngestFixture>
{
    [Fact]
    public async Task The_GitHub_fixture_posted_to_a_GitHub_source_returns_202_and_writes_one_inbox_row()
    {
        var delivery = Guid.NewGuid().ToString();

        using var response = await PostGitHubAsync(fixture.GitHub.Body, fixture.GitHub.Signature, delivery);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await response.Content.ReadAsByteArrayAsync(Ct)).ShouldBeEmpty();
        (await InboxRowsAsync("github", delivery)).ShouldBe(1);
    }

    [Fact]
    public async Task A_repeated_delivery_still_returns_202_and_stores_one_row()
    {
        // A fresh body: the published fixture's body is stored once per run, and its hash is a second dedup key.
        var body = NewBody();
        var delivery = Guid.NewGuid().ToString();

        using var first = await PostGitHubAsync(body, Signing.GitHub(fixture.GitHub.Secret, body), delivery);
        using var second = await PostGitHubAsync(body, Signing.GitHub(fixture.GitHub.Secret, body), delivery);

        first.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        second.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await InboxRowsAsync("github", delivery)).ShouldBe(1);
    }

    [Fact]
    public async Task A_tampered_body_returns_401()
    {
        using var response = await PostGitHubAsync(fixture.GitHub.Body + "!", fixture.GitHub.Signature, Guid.NewGuid().ToString());

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task An_unknown_source_returns_a_401_identical_to_a_failed_verification()
    {
        using var tampered = await PostGitHubAsync(fixture.GitHub.Body + "!", fixture.GitHub.Signature, Guid.NewGuid().ToString());
        using var unknown = await PostAsync("/hooks/no-such-source", fixture.GitHub.Body, ("X-Hub-Signature-256", fixture.GitHub.Signature));

        unknown.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await unknown.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(await tampered.Content.ReadAsByteArrayAsync(Ct));
        Describe(unknown).ShouldBe(Describe(tampered));
    }

    [Fact]
    public async Task A_body_one_byte_over_the_cap_returns_413_without_calling_the_verifier()
    {
        var before = fixture.Spy.Calls;

        using var withLength = await PostAsync("/hooks/spy", new string('x', IngestFixture.SpyCap + 1));
        using var streamed = await PostStreamAsync("/hooks/spy", new string('x', IngestFixture.SpyCap + 1));

        withLength.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        streamed.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        fixture.Spy.Calls.ShouldBe(before);

        // At the cap exactly, the verifier runs (and the spy rejects it).
        using var atCap = await PostStreamAsync("/hooks/spy", new string('x', IngestFixture.SpyCap));
        atCap.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        fixture.Spy.Calls.ShouldBe(before + 1);
    }

    [Fact]
    public async Task A_signed_Slack_url_verification_gets_its_challenge_back()
    {
        var body = """{"token":"t","challenge":"3eZbrw1aBm2rZgRNFdxV2595E9CY3gmdALWMmHkvFXO7tYXAYM8P","type":"url_verification"}""";

        using var response = await PostSlackAsync(body, Signing.Slack(fixture.SlackSecret, Unix, body));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(Ct)).ShouldBe("3eZbrw1aBm2rZgRNFdxV2595E9CY3gmdALWMmHkvFXO7tYXAYM8P");
    }

    [Fact]
    public async Task A_Slack_url_verification_with_a_bad_signature_gets_401()
    {
        var body = """{"challenge":"abc","type":"url_verification"}""";

        using var response = await PostSlackAsync(body, Signing.Slack(Signing.NewSecret(), Unix, body));

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("""{"type":"event_callback","event_id":"Ev1"}""")]   // JSON, not a URL check
    [InlineData("""["url_verification"]""")]                         // JSON, not an object
    [InlineData("""{"type":"url_verification","challenge":7}""")]    // challenge is not a string
    [InlineData("command=%2Fdeploy&text=now")]                        // a form-encoded slash command
    public async Task Other_signed_Slack_requests_are_stored(string body)
    {
        using var response = await PostSlackAsync(body, Signing.Slack(fixture.SlackSecret, Unix, body));

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task No_request_body_or_signature_value_reaches_the_logs()
    {
        var marker = $"body-marker-{UniqueToken.New()}";
        var githubBody = $$"""{"note":"{{marker}}"}""";
        var githubSignature = Signing.GitHub(fixture.GitHub.Secret, githubBody);
        var slackBody = $$"""{"type":"url_verification","challenge":"{{marker}}"}""";
        var slackSignature = Signing.Slack(fixture.SlackSecret, Unix, slackBody);
        var badSignature = Signing.GitHub(Signing.NewSecret(), githubBody);

        (await PostGitHubAsync(githubBody, githubSignature, Guid.NewGuid().ToString())).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await PostGitHubAsync(githubBody, badSignature, Guid.NewGuid().ToString())).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await PostAsync("/hooks/nope", githubBody, ("X-Hub-Signature-256", githubSignature))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await PostAsync("/hooks/spy", marker + marker)).StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        (await PostSlackAsync(slackBody, slackSignature)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var logs = fixture.Logs.Entries.Select(e => e.Text).ToList();
        logs.ShouldContain(text => text.Contains("Webhook rejected", StringComparison.Ordinal));
        foreach (var secretOrBody in new[] { marker, githubSignature, badSignature, slackSignature, fixture.GitHub.Secret, fixture.SlackSecret })
        {
            logs.ShouldNotContain(text => text.Contains(secretOrBody, StringComparison.Ordinal), secretOrBody[..8]);
        }
    }

    [Fact]
    public void A_source_with_replay_protection_off_logs_one_warning_at_startup() =>
        fixture.Logs.Entries.Count(e => e.Text.Contains("Source generic has ReplayProtection = None", StringComparison.Ordinal)).ShouldBe(1);

    [Fact]
    public async Task A_body_with_no_content_type_is_stored_as_octet_stream()
    {
        var delivery = Guid.NewGuid().ToString();
        var body = NewBody();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/hooks/github")
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)),
        };
        request.Headers.Add("X-Hub-Signature-256", Signing.GitHub(fixture.GitHub.Secret, body));
        request.Headers.Add("X-GitHub-Delivery", delivery);

        using var response = await fixture.Factory.CreateClient().SendAsync(request, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await ContentTypeOfAsync(delivery)).ShouldBe("application/octet-stream");
    }

    [Theory]
    [InlineData(null)]   // no delivery header
    [InlineData("")]     // an empty one
    [InlineData("long")] // longer than the 200-character dedup column
    public async Task A_GitHub_delivery_without_a_usable_id_is_keyed_by_its_body_hash(string? delivery)
    {
        delivery = delivery == "long" ? new string('d', 201) : delivery;
        var body = $$"""{"n":"{{UniqueToken.New()}}"}""";
        using var request = new HttpRequestMessage(HttpMethod.Post, "/hooks/github")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Hub-Signature-256", Signing.GitHub(fixture.GitHub.Secret, body));
        if (delivery is not null)
        {
            request.Headers.TryAddWithoutValidation("X-GitHub-Delivery", delivery);
        }

        using var response = await fixture.Factory.CreateClient().SendAsync(request, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var hash = "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(body)));
        (await InboxRowsAsync("github", hash)).ShouldBe(1);
    }

    [Fact]
    public async Task A_media_type_longer_than_its_column_is_stored_as_octet_stream()
    {
        var body = $$"""{"n":"{{UniqueToken.New()}}"}""";
        using var request = new HttpRequestMessage(HttpMethod.Post, "/hooks/github") { Content = new StringContent(body, Encoding.UTF8) };
        request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/" + new string('x', 100));
        request.Headers.Add("X-Hub-Signature-256", Signing.GitHub(fixture.GitHub.Secret, body));
        var delivery = Guid.NewGuid().ToString();
        request.Headers.Add("X-GitHub-Delivery", delivery);

        using var response = await fixture.Factory.CreateClient().SendAsync(request, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await ContentTypeOfAsync(delivery)).ShouldBe("application/octet-stream");
    }

    [Fact]
    public async Task A_long_unknown_source_name_is_cut_to_100_characters_in_the_log()
    {
        var name = new string('q', 150);

        using var response = await PostAsync("/hooks/" + name, "{}");

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        fixture.Logs.Entries.ShouldContain(e => e.Text.Contains("source " + new string('q', 100) + ", reason UnknownSource", StringComparison.Ordinal));
        fixture.Logs.Entries.ShouldNotContain(e => e.Text.Contains(new string('q', 101), StringComparison.Ordinal));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string NewBody() => $$"""{"n":"{{UniqueToken.New()}}"}""";

    private static long Unix => IngestFixture.Now.ToUnixTimeSeconds();

    private Task<HttpResponseMessage> PostGitHubAsync(string body, string signature, string delivery) =>
        PostAsync("/hooks/github", body, ("X-Hub-Signature-256", signature), ("X-GitHub-Delivery", delivery));

    private Task<HttpResponseMessage> PostSlackAsync(string body, string signature) =>
        PostAsync("/hooks/slack", body, ("X-Slack-Signature", signature), ("X-Slack-Request-Timestamp", Unix.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    private async Task<HttpResponseMessage> PostAsync(string path, string body, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        foreach (var (name, value) in headers)
        {
            request.Headers.Add(name, value);
        }

        return await fixture.Factory.CreateClient().SendAsync(request, Ct);
    }

    // No Content-Length: the cap must hold while streaming, too.
    private async Task<HttpResponseMessage> PostStreamAsync(string path, string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(body))) };
        request.Headers.TransferEncodingChunked = true;
        return await fixture.Factory.CreateClient().SendAsync(request, Ct);
    }

    private async Task<long> InboxRowsAsync(string source, string dedupKey)
    {
        await using var connection = new NpgsqlConnection(fixture.Database.MigratorConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM inbox_events WHERE source = @s AND dedup_key = @d", connection);
        command.Parameters.AddWithValue("s", source);
        command.Parameters.AddWithValue("d", dedupKey);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private async Task<object?> ContentTypeOfAsync(string dedupKey)
    {
        await using var connection = new NpgsqlConnection(fixture.Database.MigratorConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT ce_datacontenttype FROM inbox_events WHERE dedup_key = @d", connection);
        command.Parameters.AddWithValue("d", dedupKey);
        return await command.ExecuteScalarAsync(Ct);
    }

    private static string Describe(HttpResponseMessage response) =>
        $"{(int)response.StatusCode} {string.Join(';', response.Content.Headers.Select(h => h.Key + '=' + string.Join(',', h.Value)))} "
        + string.Join(';', response.Headers.Select(h => h.Key));
}
