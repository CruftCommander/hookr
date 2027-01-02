using System.Text.Json;
using System.Text.Json.Nodes;
using HookR.Core.Routing;
using HookR.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HookR.AspNetCore;

/// <summary>Registers subscriptions from a file (card P-18).</summary>
public static class HookRSubscriptionFileExtensions
{
    /// <summary>
    /// When <c>HookR:Subscriptions:File</c> names a file, loads the subscriptions in it at startup, before the dispatcher
    /// and the first request, and makes the admin API refuse to change them. Without that setting, it does nothing. Call
    /// <see cref="HookRAdminExtensions.AddHookRAdmin"/> as well, which brings the checks.
    /// </summary>
    /// <param name="services">The host's services.</param>
    /// <param name="configuration">The host's configuration.</param>
    /// <returns>The same services.</returns>
    public static IServiceCollection AddHookRSubscriptionFile(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<SubscriptionFileOptions>().Bind(configuration.GetSection(SubscriptionFileOptions.SectionName));
        services.AddHostedService<SubscriptionFileLoader>();
        return services;
    }
}

/// <summary>
/// Makes the stored subscriptions match the file. Every entry that is new or different is checked first, as the admin API
/// checks one, and a problem with any of them stops the host from starting with nothing written. An entry that matches
/// what is stored is neither checked nor written, so a subscriber whose host name stopped resolving can't keep HookR from
/// starting again.
/// <para>
/// A stored subscription that the file doesn't name is paused and never deleted, because a delete cancels the deliveries
/// that wait and can't be undone.
/// </para>
/// <para>The store and the checks are resolved only when a file is set, so a host without one starts as it did before.</para>
/// </summary>
internal sealed partial class SubscriptionFileLoader(
    IOptions<SubscriptionFileOptions> options,
    IServiceProvider services,
    IHostEnvironment environment,
    TimeProvider timeProvider,
    ILogger<SubscriptionFileLoader> logger) : IHostedLifecycleService
{
    // A repeated name is refused, because the one that counts would depend on the reader.
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false };

    /// <summary>Runs before any hosted service starts, and so before the dispatcher and the web server.</summary>
    /// <param name="cancellationToken">Fires when startup is cancelled.</param>
    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.IsSet)
        {
            return;
        }

        var validator = services.GetRequiredService<SubscriptionRequestValidator>();
        var store = services.GetRequiredService<ISubscriptionStore>();
        var problems = new List<string>();
        var (wanted, deleted) = Parse(await ReadAsync(cancellationToken).ConfigureAwait(false), problems);
        var stored = (await store.ListAllAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(subscription => subscription.Id);

        var changes = new List<Subscription>();
        foreach (var subscription in wanted.Where(subscription => !stored.TryGetValue(subscription.Id, out var old) || !IsSame(old, subscription)))
        {
            var errors = await validator.ValidateAsync(subscription, change: null, cancellationToken).ConfigureAwait(false);
            problems.AddRange(errors.SelectMany(error => error.Value.Select(message => $"Subscription {subscription.Id}, {error.Key}: {message}")));
            changes.Add(validator.WithDestinationKey(subscription));
        }

        ThrowIfAny(problems);

        // New ones first: an id that can't be used again then stops the host before any stored subscription changes.
        var (created, changed) = (changes.Where(subscription => !stored.ContainsKey(subscription.Id)).ToList(), changes.Where(subscription => stored.ContainsKey(subscription.Id)).ToList());
        foreach (var subscription in created)
        {
            await CreateAsync(store, subscription, cancellationToken).ConfigureAwait(false);
        }

        foreach (var subscription in changed)
        {
            await store.UpdateAsync(subscription with { CreatedAt = stored[subscription.Id].CreatedAt }, cancellationToken).ConfigureAwait(false);
        }

        var removed = deleted.Where(stored.ContainsKey).ToList();
        foreach (var id in removed)
        {
            await store.DeleteAsync(id, cancellationToken).ConfigureAwait(false);
        }

        var named = wanted.Select(subscription => subscription.Id).Concat(deleted).ToHashSet();
        var paused = stored.Values.Where(subscription => !subscription.Paused && !named.Contains(subscription.Id)).ToList();
        foreach (var subscription in paused)
        {
            await store.UpdateAsync(subscription with { Paused = true, UpdatedAt = timeProvider.GetUtcNow() }, cancellationToken).ConfigureAwait(false);
            Paused(logger, subscription.Id);
        }

        Loaded(logger, created.Count, changed.Count, paused.Count, removed.Count, wanted.Count - changes.Count);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static void ThrowIfAny(List<string> problems)
    {
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                $"{SubscriptionFileOptions.SectionName}:{nameof(SubscriptionFileOptions.File)} has problems, and no subscription was changed. {string.Join(" ", problems)}");
        }
    }

    // Everything the file can set, and not the times. The settings are compared as JSON, because PostgreSQL stores them
    // with its own spacing and order.
    private static bool IsSame(Subscription stored, Subscription wanted) =>
        stored.Source == wanted.Source
        && stored.EventTypePatterns.SequenceEqual(wanted.EventTypePatterns)
        && stored.AttributeFilter.Count == wanted.AttributeFilter.Count
        && wanted.AttributeFilter.All(stored.AttributeFilter.Contains)
        && stored.Destination.Kind == wanted.Destination.Kind
        && JsonElement.DeepEquals(stored.Destination.Settings, wanted.Destination.Settings)
        && stored.SigningSecretRefs.SequenceEqual(wanted.SigningSecretRefs)
        && stored.MaxAttempts == wanted.MaxAttempts
        && stored.MaxAge == wanted.MaxAge
        && stored.Paused == wanted.Paused;

    private async Task<JsonElement> ReadAsync(CancellationToken cancellationToken)
    {
        var path = Path.Combine(environment.ContentRootPath, options.Value.File!);
        try
        {
            using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false), Strict);
            return document.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            // Only the place: the exception's own text can hold part of a value.
            throw Unreadable($"it is not valid JSON, or it repeats a property (line {exception.LineNumber + 1}).", inner: null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw Unreadable(exception.Message, exception);
        }

        static InvalidOperationException Unreadable(string why, Exception? inner) => new(
            $"{SubscriptionFileOptions.SectionName}:{nameof(SubscriptionFileOptions.File)} could not be read, and no subscription was changed: {why}", inner);
    }

    private (List<Subscription> Wanted, HashSet<Guid> Deleted) Parse(JsonElement file, List<string> problems)
    {
        var wanted = new List<Subscription>();
        var deleted = new HashSet<Guid>();
        if (file.ValueKind != JsonValueKind.Object
            || file.EnumerateObject().Any(property => property.Name != "subscriptions")
            || !file.TryGetProperty("subscriptions", out var entries)
            || entries.ValueKind != JsonValueKind.Array
            || entries.GetArrayLength() == 0)
        {
            // An empty list is refused too: it would pause every subscription at once.
            problems.Add("The file must be a JSON object with one property, subscriptions, a list of at least one.");
            return (wanted, deleted);
        }

        var ids = new HashSet<Guid>();
        foreach (var (index, entry) in entries.EnumerateArray().Index())
        {
            if (entry.ValueKind != JsonValueKind.Object
                || !entry.TryGetProperty("id", out var idValue)
                || idValue.ValueKind != JsonValueKind.String
                || !idValue.TryGetGuid(out var id)
                || id == Guid.Empty)
            {
                problems.Add($"Entry {index + 1}: it must be an object with an id, a GUID.");
                continue;
            }

            if (!ids.Add(id))
            {
                problems.Add($"Subscription {id}: the file has it twice.");
                continue;
            }

            var fields = JsonObject.Create(entry)!;
            fields.Remove("id");
            var isDeleted = fields.Remove("deleted", out var flag) ? flag?.GetValueKind() : JsonValueKind.False;
            if (isDeleted == JsonValueKind.True)
            {
                // Its other fields don't matter any more, so an entry can be marked without cleaning it up.
                deleted.Add(id);
                continue;
            }

            var (request, errors) = SubscriptionRequestValidator.Read(fields.Deserialize<JsonElement>());
            if (isDeleted != JsonValueKind.False)
            {
                errors["deleted"] = ["deleted must be true or false."];
            }

            problems.AddRange(errors.SelectMany(error => error.Value.Select(message => $"Subscription {id}, {error.Key}: {message}")));
            if (errors.Count == 0)
            {
                wanted.Add(SubscriptionRequestValidator.New(request!, timeProvider.GetUtcNow()) with { Id = id });
            }
        }

        return (wanted, deleted);
    }

    private static async Task CreateAsync(ISubscriptionStore store, Subscription subscription, CancellationToken cancellationToken)
    {
        try
        {
            await store.CreateAsync(subscription, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Another instance that starts with the same file may have been first.
            if (await store.GetAsync(subscription.Id, cancellationToken).ConfigureAwait(false) is null)
            {
                throw new InvalidOperationException(
                    $"Subscription {subscription.Id} could not be created. If one with this id was deleted before, give it a new id.", exception);
            }
        }
    }

    [LoggerMessage(EventId = 3003, Level = LogLevel.Information,
        Message = "Subscriptions file loaded: created {Created}, changed {Changed}, paused {Paused}, deleted {Deleted}, left {Unchanged} as they were")]
    private static partial void Loaded(ILogger logger, int created, int changed, int paused, int deleted, int unchanged);

    [LoggerMessage(EventId = 3004, Level = LogLevel.Warning,
        Message = "Paused subscription {SubscriptionId}, because the subscriptions file doesn't name it. Its deliveries wait. To delete it, add an entry with its id and \"deleted\": true")]
    private static partial void Paused(ILogger logger, Guid subscriptionId);
}
