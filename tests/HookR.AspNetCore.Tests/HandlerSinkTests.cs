using System.Text.Json;
using HookR.Core.Delivery;
using HookR.Core.Envelope;
using HookR.Core.Routing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace HookR.AspNetCore.Tests;

/// <summary>The sink for in-process handlers, and how they are registered (card P-09).</summary>
public sealed class HandlerSinkTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_attempt_runs_the_named_handler_in_its_own_scope_and_disposes_it()
    {
        var calls = new Calls();
        await using var provider = new ServiceCollection()
            .AddSingleton(calls)
            .AddScoped<ScopedThing>()
            .AddHookRHandler<FirstHandler>("first")
            .AddHookRHandler<SecondHandler>("second")
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var sink = Sink(provider);
        var message = Message("""{"name":"first"}""");

        (await sink.SendAsync(message, Ct)).ShouldBe(DeliveryAttemptResult.Success);
        (await sink.SendAsync(message, Ct)).ShouldBe(DeliveryAttemptResult.Success);

        calls.All.Select(call => call.Handler).ShouldBe(["first", "first"]);
        calls.All.ShouldAllBe(call => ReferenceEquals(call.Message, message));
        calls.All[0].Scoped.ShouldNotBeSameAs(calls.All[1].Scoped);
        calls.All.ShouldAllBe(call => call.Scoped.Disposed);
        sink.Kind.ShouldBe("handler");
    }

    [Theory]
    [InlineData("""{"name":"nobody"}""")]
    [InlineData("""{"name":"First"}""")]
    [InlineData("""{"name":1}""")]
    [InlineData("""{"name":null}""")]
    [InlineData("{}")]
    [InlineData("[]")]
    public async Task A_destination_that_names_no_registered_handler_fails_with_no_sink(string settings)
    {
        var calls = new Calls();
        await using var provider = new ServiceCollection()
            .AddSingleton(calls)
            .AddScoped<ScopedThing>()
            .AddHookRHandler<FirstHandler>("first")
            .BuildServiceProvider();

        (await Sink(provider).SendAsync(Message(settings), Ct)).ShouldBe(DeliveryAttemptResult.Failure("no_sink"));

        calls.All.ShouldBeEmpty();
    }

    [Fact]
    public void A_handler_name_must_be_given_and_is_used_once()
    {
        var services = new ServiceCollection().AddHookRHandler<FirstHandler>("first");

        Should.Throw<ArgumentException>(() => services.AddHookRHandler<SecondHandler>("first")).Message.ShouldContain("A handler named 'first' is already registered.");
        Should.Throw<ArgumentException>(() => services.AddHookRHandler<SecondHandler>(" "));
        Should.NotThrow(() => services.AddHookRHandler<FirstHandler>("another"));
    }

    [Theory]
    [InlineData("""{"name":"first"}""", null)]
    [InlineData("""{"name":"do-not-show-5d2f"}""", "name is not a handler that this host's code registers.")]
    [InlineData("""{"name":"First"}""", "name is not a handler that this host's code registers.")]
    [InlineData("""{"name":""}""", "name is not a handler that this host's code registers.")]
    [InlineData("""{"name":1}""", "name is required, as text.")]
    [InlineData("{}", "name is required, as text.")]
    [InlineData("[]", "name is required, as text.")]
    [InlineData("""{"name":"first","token":"do-not-show-5d2f"}""", "name is the only setting a handler destination has.")]
    public async Task A_destination_is_valid_when_its_one_setting_names_a_registered_handler_and_otherwise_shows_nothing(string settings, string? problem)
    {
        await using var provider = new ServiceCollection().AddHookRHandler<FirstHandler>("first").BuildServiceProvider();
        var validator = new HandlerDestinationValidator(provider.GetRequiredService<IServiceProviderIsKeyedService>());
        var destination = Message(settings).Destination;
        var subscription = new Subscription(
            Guid.CreateVersion7(), "github", ["*"], new Dictionary<string, string>(), destination, [], 10, TimeSpan.FromHours(24), false, IngestFixture.Now, IngestFixture.Now);

        (await validator.ValidateAsync(subscription, Ct)).ShouldBe(problem is null ? [] : [problem]);

        var shown = validator.Mask(destination);
        shown.Kind.ShouldBe("handler");
        shown.Settings.GetRawText().ShouldBe(problem is null ? settings : """{"name":"***"}""");
        validator.KeyFor(destination).ShouldBe(problem is null ? "handler:first" : null);
    }

    private static HandlerSink Sink(ServiceProvider provider) => new(provider.GetRequiredService<IServiceScopeFactory>());

    private static DestinationMessage Message(string settings)
    {
        using var document = JsonDocument.Parse(settings);
        return new DestinationMessage(
            new CloudEventEnvelope(
                Guid.CreateVersion7(), "github", "github.push", IngestFixture.Now, "application/json", null, new Dictionary<string, string>(), "{}"u8.ToArray()),
            new SubscriptionDestination(HandlerSink.DestinationKind, document.RootElement.Clone()),
            [],
            "key-1",
            Attempt: 1);
    }

    private sealed class Calls
    {
        public List<(string Handler, DestinationMessage Message, ScopedThing Scoped)> All { get; } = [];
    }

    private sealed class ScopedThing : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    private sealed class FirstHandler(Calls calls, ScopedThing scoped) : IWebhookHandler
    {
        public Task HandleAsync(DestinationMessage message, CancellationToken cancellationToken)
        {
            calls.All.Add(("first", message, scoped));
            return Task.CompletedTask;
        }
    }

    private sealed class SecondHandler(Calls calls, ScopedThing scoped) : IWebhookHandler
    {
        public Task HandleAsync(DestinationMessage message, CancellationToken cancellationToken)
        {
            calls.All.Add(("second", message, scoped));
            return Task.CompletedTask;
        }
    }
}
