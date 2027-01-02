using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HookR.Core.Delivery;
using HookR.Core.Routing;
using HookR.Core.Storage;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace HookR.AspNetCore.Tests;

/// <summary>Loading subscriptions from a file (card P-18), with a store in memory that counts its writes.</summary>
public sealed class SubscriptionFileTests : IDisposable
{
    private const string Hidden = "do-not-show-2d8c";

    private static readonly DateTimeOffset Now = new(2027, 1, 2, 15, 0, 0, TimeSpan.Zero);

    private static readonly Guid First = Guid.Parse("0193c1d2-0000-7000-8000-000000000001");

    private static readonly Guid Second = Guid.Parse("0193c1d2-0000-7000-8000-000000000002");

    private readonly string _folder = Directory.CreateTempSubdirectory("hookr-subscriptions-").FullName;

    private readonly FakeTimeProvider _clock = new(Now);

    private readonly CountingStore _store = new();

    private readonly FakeValidator _validator = new();

    private readonly CapturingLoggerProvider _logs = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task Without_the_setting_nothing_is_read_or_written(string? file)
    {
        _store.Rows[First] = Stored(First);

        await LoadAsync(file);

        _store.Reads.ShouldBe(0);
        _store.Writes.ShouldBeEmpty();
        _logs.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_first_start_creates_each_entry_with_its_own_id_and_the_APIs_defaults_and_the_second_writes_nothing()
    {
        Write($$$"""
            {"subscriptions": [
              {{{Entry(First)}}},
              {"id": "{{{Second}}}", "source": "stripe", "eventTypePatterns": ["customer.*", "*"], "attributeFilter": {"resourceversion": "3", "datacontenttype": "text/plain"},
               "destination": {"kind": "spy", "settings": {"b": [1, {"c": null}], "a": "x"}}, "signingSecretRefs": ["config:one", "config:two"],
               "maxAttempts": 3, "maxAgeSeconds": 60, "paused": true}
            ]}
            """);

        await LoadAsync();

        _store.Writes.ShouldBe([$"create {First}", $"create {Second}"]);
        var first = _store.Rows[First];
        (first.MaxAttempts, first.MaxAge, first.Paused, first.CreatedAt, first.UpdatedAt).ShouldBe((10, TimeSpan.FromHours(24), false, Now, Now));
        var second = _store.Rows[Second];
        (second.Source, second.MaxAttempts, second.MaxAge, second.Paused).ShouldBe(("stripe", 3, TimeSpan.FromSeconds(60), true));
        second.Destination.Key.ShouldNotBeNull().ShouldStartWith("spy:");
        _logs.Entries.ShouldHaveSingleItem().Text.ShouldStartWith("Subscriptions file loaded: created 2, changed 0, paused 0, deleted 0, left 0 as they were");

        // As PostgreSQL gives the settings back, and with a destination that would be refused now.
        _store.Rows[Second] = second with { Destination = second.Destination with { Settings = Json("""{"a":"x","b":[1,{"c":null}]}""") } };
        _validator.Problem = "the host no longer resolves";
        _clock.Advance(TimeSpan.FromDays(1));
        await LoadAsync();

        _store.Writes.Count.ShouldBe(2);
        _logs.Entries[^1].Text.ShouldStartWith("Subscriptions file loaded: created 0, changed 0, paused 0, deleted 0, left 2 as they were");
    }

    [Theory]
    [InlineData("\"source\": \"stripe\"")]
    [InlineData("\"eventTypePatterns\": [\"pull_request.*\"]")]
    [InlineData("\"attributeFilter\": {\"resourceversion\": \"3\"}")]
    [InlineData("\"destination\": {\"kind\": \"other\", \"settings\": {\"to\": \"here\"}}")]
    [InlineData("\"destination\": {\"kind\": \"spy\", \"settings\": {\"to\": \"there\"}}")]
    [InlineData("\"signingSecretRefs\": [\"config:two\"]")]
    [InlineData("\"maxAttempts\": 4")]
    [InlineData("\"maxAgeSeconds\": 61")]
    [InlineData("\"paused\": true")]
    public async Task An_entry_that_differs_replaces_what_is_stored_and_keeps_when_it_was_created(string field)
    {
        Write($$"""{"subscriptions": [{{Entry(First)}}]}""");
        await LoadAsync();
        _clock.Advance(TimeSpan.FromDays(1));
        Write($$"""{"subscriptions": [{{Entry(First, field)}}]}""");

        await LoadAsync();
        await LoadAsync();

        _store.Writes.ShouldBe([$"create {First}", $"update {First}"]);
        (_store.Rows[First].CreatedAt, _store.Rows[First].UpdatedAt).ShouldBe((Now, Now.AddDays(1)));
    }

    [Theory]
    [InlineData("""{"resourceversion": "3"}""", """{"resourceversion": "4"}""")]
    [InlineData("""{"resourceversion": "3"}""", """{"traceparent": "3"}""")]
    public async Task A_filter_with_as_many_entries_is_still_a_different_one(string before, string after)
    {
        foreach (var filter in new[] { before, after })
        {
            Write($$"""{"subscriptions": [{{Entry(First, "\"attributeFilter\": " + filter)}}]}""");
            await LoadAsync();
        }

        _store.Writes.ShouldBe([$"create {First}", $"update {First}"]);
    }

    [Fact]
    public async Task A_subscription_the_file_does_not_name_is_paused_once_with_a_warning_and_comes_back_when_it_is_named()
    {
        _store.Rows[First] = Stored(First);
        var before = _store.Rows[Second] = Stored(Second);
        Write($$"""{"subscriptions": [{{Entry(First)}}]}""");

        await LoadAsync();
        await LoadAsync();

        _store.Writes.ShouldBe([$"update {Second}"]);
        _store.Rows[Second].ShouldBe(before with { Paused = true, UpdatedAt = Now });
        _logs.Entries.Where(entry => entry.Level == LogLevel.Warning).ShouldHaveSingleItem().Text
            .ShouldStartWith($"Paused subscription {Second}, because the subscriptions file doesn't name it.");

        Write($$"""{"subscriptions": [{{Entry(First)}}, {{Entry(Second)}}]}""");
        await LoadAsync();

        _store.Rows[Second].Paused.ShouldBeFalse();
    }

    [Fact]
    public async Task An_entry_marked_deleted_is_deleted_once_and_its_other_fields_are_not_checked()
    {
        _store.Rows[First] = Stored(First);
        _store.Rows[Second] = Stored(Second);
        Write($$"""{"subscriptions": [{"id": "{{First}}", "source": "gone", "deleted": true}, {{Entry(Second, "\"deleted\": false")}}]}""");

        await LoadAsync();
        await LoadAsync();

        _store.Writes.ShouldBe([$"delete {First}"]);
    }

    [Theory]
    [InlineData("", "it is not valid JSON, or it repeats a property (line 1).")]
    [InlineData("{\n\"subscriptions\": [do-not-show-2d8c]}", "it is not valid JSON, or it repeats a property (line 2).")]
    [InlineData("""{"subscriptions": [], "subscriptions": []}""", "it is not valid JSON, or it repeats a property")]
    [InlineData("[]", "a list of at least one.")]
    [InlineData("{}", "a list of at least one.")]
    [InlineData("""{"subscriptions": {}}""", "a list of at least one.")]
    [InlineData("""{"subscriptions": []}""", "a list of at least one.")]
    [InlineData("""{"subscriptions": [], "version": 2}""", "a list of at least one.")]
    public async Task A_file_that_is_empty_or_is_no_list_stops_the_start_and_writes_nothing(string text, string expected)
    {
        _store.Rows[First] = Stored(First);
        Write(text);

        await ShouldFailAsync(expected);
    }

    [Fact]
    public async Task A_missing_file_stops_the_start_and_is_named()
    {
        _store.Rows[First] = Stored(First);

        await ShouldFailAsync("subscriptions.json");
    }

    [Theory]
    [InlineData("1", "Entry 2: it must be an object with an id, a GUID.")]
    [InlineData("{}", "Entry 2: it must be an object with an id, a GUID.")]
    [InlineData("""{"id": 2}""", "Entry 2: it must be an object with an id, a GUID.")]
    [InlineData("""{"id": "do-not-show-2d8c"}""", "Entry 2: it must be an object with an id, a GUID.")]
    [InlineData("""{"id": "00000000-0000-0000-0000-000000000000"}""", "Entry 2: it must be an object with an id, a GUID.")]
    [InlineData("""{"id": "0193c1d2-0000-7000-8000-000000000001", "deleted": true}""", "Subscription 0193c1d2-0000-7000-8000-000000000001: the file has it twice.")]
    [InlineData("""{"id": "0193c1d2-0000-7000-8000-000000000002"}""", "Subscription 0193c1d2-0000-7000-8000-000000000002, source: source must name a source")]
    [InlineData("""{"id": "0193c1d2-0000-7000-8000-000000000002", "source": "github", "url": "do-not-show-2d8c"}""", "Subscription 0193c1d2-0000-7000-8000-000000000002, url: This is not a field")]
    [InlineData("""{"id": "0193c1d2-0000-7000-8000-000000000002", "deleted": "yes"}""", "Subscription 0193c1d2-0000-7000-8000-000000000002, deleted: deleted must be true or false.")]
    [InlineData("""{"id": "0193c1d2-0000-7000-8000-000000000002", "deleted": null}""", "Subscription 0193c1d2-0000-7000-8000-000000000002, deleted: deleted must be true or false.")]
    public async Task One_bad_entry_stops_the_start_and_the_good_one_beside_it_is_not_written(string entry, string expected)
    {
        Write($$"""{"subscriptions": [{{Entry(First)}}, {{entry}}]}""");

        await ShouldFailAsync(expected);
    }

    [Fact]
    public async Task Problems_in_several_entries_are_all_listed()
    {
        _validator.Problem = "the address is blocked";
        Write($$"""{"subscriptions": [{{Entry(First)}}, {{Entry(Second, "\"maxAttempts\": 0")}}]}""");

        await ShouldFailAsync($"Subscription {First}, destination: the address is blocked Subscription {Second}, maxAttempts: maxAttempts must be at least 1.");
    }

    [Fact]
    public async Task When_another_instance_creates_it_first_the_start_goes_on()
    {
        Write($$"""{"subscriptions": [{{Entry(First)}}, {{Entry(Second)}}]}""");
        _store.BeforeCreate = id => _store.Rows[id] = Stored(id);

        await LoadAsync();

        _store.Rows.Keys.ShouldBe([First, Second], ignoreOrder: true);
    }

    [Fact]
    public async Task An_id_that_was_deleted_before_stops_the_start_before_any_stored_subscription_changes()
    {
        _store.Rows[First] = Stored(First) with { MaxAttempts = 2 };
        _store.BurnedIds.Add(Second);
        Write($$"""{"subscriptions": [{{Entry(First)}}, {{Entry(Second)}}]}""");

        (await Should.ThrowAsync<InvalidOperationException>(() => LoadAsync())).Message
            .ShouldBe($"Subscription {Second} could not be created. If one with this id was deleted before, give it a new id.");

        _store.Rows[First].MaxAttempts.ShouldBe(2);
    }

    private static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);

    /// <summary>What <see cref="Entry"/> is once it is stored.</summary>
    private static Subscription Stored(Guid id) => new(
        id, "github", ["push"], new Dictionary<string, string>(), new SubscriptionDestination("spy", Json("""{"to":"here"}""")), [], 10, TimeSpan.FromHours(24), false, Now, Now);

    /// <summary>An entry that is accepted, with one field replaced or added.</summary>
    private static string Entry(Guid id, string? field = null)
    {
        var fields = new List<string>
        {
            "\"source\": \"github\"",
            "\"eventTypePatterns\": [\"push\"]",
            "\"destination\": {\"kind\": \"spy\", \"settings\": {\"to\": \"here\"}}",
        };
        if (field is not null)
        {
            fields.RemoveAll(other => other.Split(':')[0] == field.Split(':')[0]);
            fields.Add(field);
        }

        return $"{{\"id\": \"{id}\", {string.Join(", ", fields)}}}";
    }

    private void Write(string text) => File.WriteAllText(Path.Combine(_folder, "subscriptions.json"), text);

    private async Task ShouldFailAsync(string expected)
    {
        var before = _store.Rows.ToDictionary();

        var error = await Should.ThrowAsync<InvalidOperationException>(() => LoadAsync());

        error.Message.ShouldStartWith("HookR:Subscriptions:File ");
        error.Message.ShouldContain("no subscription was changed");
        error.Message.ShouldContain(expected);
        error.ToString().ShouldNotContain(Hidden);
        _store.Writes.ShouldBeEmpty();
        _store.Rows.ShouldBe(before);
    }

    private async Task LoadAsync(string? file = "subscriptions.json")
    {
        var sources = new HookROptions();
        sources.Sources["github"] = new SourceOptions();
        sources.Sources["stripe"] = new SourceOptions();
        var validator = new SubscriptionRequestValidator(
            Options.Create(sources), new DestinationSinkCatalog([new NoSink("spy"), new NoSink("other")]), [_validator, new FakeValidator { Kind = "other" }], new AnySecret());
        using var logs = new LoggerFactory([_logs]);
        using var services = new ServiceCollection().AddSingleton(validator).AddSingleton<ISubscriptionStore>(_store).BuildServiceProvider();
        await new SubscriptionFileLoader(
            Options.Create(new SubscriptionFileOptions { File = file }), services, new ContentRoot(_folder), _clock, logs.CreateLogger<SubscriptionFileLoader>())
            .StartingAsync(Ct);
    }

    private sealed class FakeValidator : IDestinationValidator
    {
        public string? Problem { get; set; }

        public string Kind { get; init; } = "spy";

        public Task<IReadOnlyList<string>> ValidateAsync(Subscription subscription, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>(Problem is null ? [] : [Problem]);

        public SubscriptionDestination Mask(SubscriptionDestination destination) => throw new NotSupportedException();

        public string? KeyFor(SubscriptionDestination destination) => "spy:" + destination.Settings.GetRawText().Length;
    }

    private sealed class NoSink(string kind) : IDestinationSink
    {
        public string Kind => kind;

        public Task<DeliveryAttemptResult> SendAsync(DestinationMessage message, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class AnySecret : IOutboundSecretProvider
    {
        public ValueTask<IReadOnlyList<ReadOnlyMemory<byte>>?> ResolveAsync(IReadOnlyList<string> references, CancellationToken cancellationToken) =>
            new([.. references.Select(_ => new ReadOnlyMemory<byte>([1]))]);
    }

    private sealed class ContentRoot(string path) : IHostEnvironment
    {
        public string ContentRootPath { get; set; } = path;

        public string EnvironmentName { get; set; } = "Testing";

        public string ApplicationName { get; set; } = "HookR";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class CountingStore : ISubscriptionStore
    {
        public Dictionary<Guid, Subscription> Rows { get; } = [];

        /// <summary>Ids of deleted subscriptions: gone from every read, and never free again.</summary>
        public HashSet<Guid> BurnedIds { get; } = [];

        public List<string> Writes { get; } = [];

        public int Reads { get; private set; }

        public Action<Guid>? BeforeCreate { get; set; }

        public Task<IReadOnlyList<Subscription>> ListAsync(string source, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<Subscription>> ListAllAsync(CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult<IReadOnlyList<Subscription>>([.. Rows.Values]);
        }

        public Task<Subscription?> GetAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(Rows.GetValueOrDefault(id));

        public Task CreateAsync(Subscription subscription, CancellationToken cancellationToken)
        {
            BeforeCreate?.Invoke(subscription.Id);
            if (BurnedIds.Contains(subscription.Id) || !Rows.TryAdd(subscription.Id, subscription))
            {
                throw new ArgumentException("duplicate key");
            }

            Writes.Add($"create {subscription.Id}");
            return Task.CompletedTask;
        }

        public Task<bool> UpdateAsync(Subscription subscription, CancellationToken cancellationToken)
        {
            Writes.Add($"update {subscription.Id}");
            Rows[subscription.Id] = subscription;
            return Task.FromResult(true);
        }

        public Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken)
        {
            Writes.Add($"delete {id}");
            return Task.FromResult(Rows.Remove(id));
        }
    }
}

/// <summary>A subscriptions file in the real host (card P-18), on a real PostgreSQL.</summary>
[Trait("Category", "Integration")]
[Collection(HostTests.Name)]
public sealed class SubscriptionFileHostTests(IngestFixture fixture) : IClassFixture<IngestFixture>, IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"hookr-{Guid.NewGuid()}.json");

    private readonly TestIssuer _issuer = new(DateTimeOffset.UtcNow);

    private readonly string _eventType = "t_" + UniqueToken.New();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _issuer.Dispose();
        File.Delete(_path);
    }

    [Fact]
    public async Task The_subscriptions_are_there_before_the_dispatcher_runs_and_the_API_reads_them_but_refuses_to_change_them()
    {
        var id = Guid.CreateVersion7();
        Write(Entry(id));
        var received = new Received();
        await using var host = Host(received);
        using var admin = host.CreateClient();
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _issuer.Token(c => c["scope"] = "subscriptions:read subscriptions:write"));

        await PostAsync(admin, _eventType);
        (await received.Next.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Envelope.Type.ShouldBe("github." + _eventType);

        var stored = (await fixture.Subscriptions.GetAsync(id, Ct)).ShouldNotBeNull();
        using var read = await admin.GetAsync($"/api/v1/subscriptions/{id}", Ct);
        read.StatusCode.ShouldBe(HttpStatusCode.OK);
        foreach (var (method, path, body) in new[]
        {
            (HttpMethod.Post, "/api/v1/subscriptions", "{}"),
            (HttpMethod.Patch, $"/api/v1/subscriptions/{id}", """{"paused": true}"""),
            (HttpMethod.Delete, $"/api/v1/subscriptions/{id}", null),
        })
        {
            using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : new StringContent(body, Encoding.UTF8, "application/json") };
            using var response = await admin.SendAsync(request, Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        }

        (await fixture.Subscriptions.GetAsync(id, Ct))!.UpdatedAt.ShouldBe(stored.UpdatedAt);

        // Another start with the same file, as a second instance or a restart.
        await using var again = Host(new Received());
        _ = again.Server;
        (await fixture.Subscriptions.GetAsync(id, Ct))!.UpdatedAt.ShouldBe(stored.UpdatedAt);
    }

    [Fact]
    public async Task Instances_that_load_one_file_at_once_all_finish_with_the_same_rows()
    {
        var ids = Enumerable.Range(0, 10).Select(_ => Guid.CreateVersion7()).ToList();
        Write([.. ids.Select(Entry)]);
        await using var host = Host(new Received(), file: false);
        var services = host.Services;
        var loaders = Enumerable.Range(0, 4).Select(_ => new SubscriptionFileLoader(
            Options.Create(new SubscriptionFileOptions { File = _path }),
            services,
            services.GetRequiredService<IHostEnvironment>(),
            TimeProvider.System,
            services.GetRequiredService<ILogger<SubscriptionFileLoader>>())).ToList();

        await Task.WhenAll(loaders.Select(loader => Task.Run(() => loader.StartingAsync(Ct), Ct)));

        var stored = (await fixture.Subscriptions.ListAllAsync(Ct)).Where(subscription => !subscription.Paused).ToList();
        stored.Select(subscription => subscription.Id).ShouldBe(ids, ignoreOrder: true);
    }

    [Fact]
    public async Task An_entry_taken_out_pauses_its_subscription_and_its_deliveries_wait()
    {
        var (kept, removed) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        Write(Entry(kept), Entry(removed));
        await using (var first = Host(new Received(), runDispatcher: false))
        {
            await PostAsync(first.CreateClient(), _eventType);
        }

        Write(Entry(kept));
        var received = new Received();
        await using (var second = Host(received))
        {
            _ = second.Server;
            await received.Next.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        }

        (await fixture.Subscriptions.GetAsync(removed, Ct))!.Paused.ShouldBeTrue();
        received.Count.ShouldBe(1);

        Write(Entry(kept), Entry(removed));
        var resumed = new Received();
        await using var third = Host(resumed);
        _ = third.Server;
        await resumed.Next.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
    }

    private string Entry(Guid id) => $$$$"""
        {"id": "{{{{id}}}}", "source": "github", "eventTypePatterns": ["{{{{_eventType}}}}"], "destination": {"kind": "handler", "settings": {"name": "audit"}}}
        """;

    private void Write(params string[] entries) => File.WriteAllText(_path, $$"""{"subscriptions": [{{string.Join(", ", entries)}}]}""");

    private WebApplicationFactory<Program> Host(Received received, bool runDispatcher = true, bool file = true) => fixture.Create(
        new Dictionary<string, string?>
        {
            ["ConnectionStrings:HookR"] = fixture.Database.ConnectionString,
            ["HookR:Subscriptions:File"] = file ? _path : null,
            ["HookR:Admin:Issuer"] = TestIssuer.Issuer,
            ["HookR:Admin:Audience"] = TestIssuer.Audience,
            ["HookR:Sources:github:Scheme"] = "github",
            ["HookR:Sources:github:Secrets:0:Value"] = fixture.GitHub.Secret,
            ["HookR:Dispatcher:PollInterval"] = "00:00:00.020",
        },
        services =>
        {
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton(received);
            services.AddHookRHandler<AuditHandler>("audit");
            services.Configure<JwtBearerOptions>(HookRAdminExtensions.BearerScheme, options => options.BackchannelHttpHandler = _issuer);
        },
        runDispatcher: runDispatcher);

    private async Task PostAsync(HttpClient client, string eventType)
    {
        var body = $$"""{"n":"{{UniqueToken.New()}}"}""";
        using var request = new HttpRequestMessage(HttpMethod.Post, "/hooks/github") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Hub-Signature-256", Signing.GitHub(fixture.GitHub.Secret, body));
        request.Headers.Add("X-GitHub-Delivery", Guid.NewGuid().ToString());
        request.Headers.Add("X-GitHub-Event", eventType);
        using var response = await client.SendAsync(request, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
    }

    private sealed class Received
    {
        private int _count;

        public TaskCompletionSource<DestinationMessage> Next { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Count => Volatile.Read(ref _count);

        public void Add(DestinationMessage message)
        {
            Interlocked.Increment(ref _count);
            Next.TrySetResult(message);
        }
    }

    private sealed class AuditHandler(Received received) : IWebhookHandler
    {
        public Task HandleAsync(DestinationMessage message, CancellationToken cancellationToken)
        {
            received.Add(message);
            return Task.CompletedTask;
        }
    }
}
