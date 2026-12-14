using System.Net;
using System.Security.Cryptography;
using System.Text;
using Npgsql;
using Shouldly;

namespace HookR.AspNetCore.Tests;

/// <summary>Deduplication through the ingest route (card M3c-02; plan, Request flow, step 3).</summary>
[Trait("Category", "Integration")]
[Collection(HostTests.Name)]
public sealed class DedupIngestTests(IngestFixture fixture) : IClassFixture<IngestFixture>
{
    [Fact]
    public async Task The_same_signed_body_posted_twice_stores_one_row_and_returns_202_both_times()
    {
        var body = StripeEvent("evt_" + Guid.NewGuid().ToString("N"));

        using var first = await PostStripeAsync(body);
        using var second = await PostStripeAsync(body);

        first.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        second.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await RowsWithBodyAsync("stripe", body)).ShouldBe(1);
    }

    // The plan's named test: GitHub signs the body but not X-GitHub-Delivery, so a captured body resent under a new
    // delivery id must not be stored again.
    [Fact]
    public async Task A_signed_GitHub_body_resent_with_a_new_X_GitHub_Delivery_header_is_a_no_op()
    {
        var body = $$"""{"action":"opened","n":"{{Guid.NewGuid():N}}"}""";
        var signature = Signing.GitHub(fixture.GitHub.Secret, body);

        using var original = await PostAsync("/hooks/github", body, ("X-Hub-Signature-256", signature), ("X-GitHub-Delivery", Guid.NewGuid().ToString()));
        using var resent = await PostAsync("/hooks/github", body, ("X-Hub-Signature-256", signature), ("X-GitHub-Delivery", Guid.NewGuid().ToString()));

        original.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        resent.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await RowsWithBodyAsync("github", body)).ShouldBe(1);
    }

    [Fact]
    public async Task A_GitHub_row_keeps_its_delivery_id_and_its_body_hash_as_keys()
    {
        var body = $$"""{"n":"{{Guid.NewGuid():N}}"}""";
        var delivery = Guid.NewGuid().ToString();

        using var response = await PostAsync("/hooks/github", body, ("X-Hub-Signature-256", Signing.GitHub(fixture.GitHub.Secret, body)), ("X-GitHub-Delivery", delivery));

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await KeysOfAsync("github", body)).ShouldBe((delivery, BodyHashKey(body)));
    }

    [Fact]
    public async Task Two_distinct_Stripe_events_with_different_ids_both_store()
    {
        var first = StripeEvent("evt_" + Guid.NewGuid().ToString("N"));
        var second = StripeEvent("evt_" + Guid.NewGuid().ToString("N"));

        using var a = await PostStripeAsync(first);
        using var b = await PostStripeAsync(second);

        a.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        b.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        (await RowsWithBodyAsync("stripe", first)).ShouldBe(1);
        (await RowsWithBodyAsync("stripe", second)).ShouldBe(1);
        (await KeysOfAsync("stripe", first)).Secondary.ShouldBeNull();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string StripeEvent(string id) => $$"""{"id":"{{id}}","object":"event","type":"invoice.paid"}""";

    private static string BodyHashKey(string body) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));

    private Task<HttpResponseMessage> PostStripeAsync(string body)
    {
        var timestamp = IngestFixture.Now.ToUnixTimeSeconds();
        return PostAsync("/hooks/stripe", body, ("Stripe-Signature", Signing.Stripe(fixture.StripeSecret, timestamp, body)));
    }

    private async Task<HttpResponseMessage> PostAsync(string path, string body, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        foreach (var (name, value) in headers)
        {
            request.Headers.Add(name, value);
        }

        return await fixture.Factory.CreateClient().SendAsync(request, Ct);
    }

    private async Task<long> RowsWithBodyAsync(string source, string body)
    {
        await using var connection = new NpgsqlConnection(fixture.Database.MigratorConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM inbox_events WHERE source = @s AND body_sha256 = @h", connection);
        command.Parameters.AddWithValue("s", source);
        command.Parameters.AddWithValue("h", SHA256.HashData(Encoding.UTF8.GetBytes(body)));
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private async Task<(string Primary, string? Secondary)> KeysOfAsync(string source, string body)
    {
        await using var connection = new NpgsqlConnection(fixture.Database.MigratorConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT dedup_key, secondary_dedup_key FROM inbox_events WHERE source = @s AND body_sha256 = @h", connection);
        command.Parameters.AddWithValue("s", source);
        command.Parameters.AddWithValue("h", SHA256.HashData(Encoding.UTF8.GetBytes(body)));
        await using var reader = await command.ExecuteReaderAsync(Ct);
        (await reader.ReadAsync(Ct)).ShouldBeTrue();
        return (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }
}
