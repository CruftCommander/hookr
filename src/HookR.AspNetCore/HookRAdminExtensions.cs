using System.Text.Encodings.Web;
using HookR.Core.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HookR.AspNetCore;

/// <summary>
/// Registers and maps the admin API's recovery routes under <c>/api/v1</c> (card M4-06): replay of one event and bulk
/// requeue of dead letters. Every route requires <see cref="AdminPolicy"/>.
/// </summary>
public static class HookRAdminExtensions
{
    /// <summary>
    /// The authorization policy every admin route requires. TODO(M5): replace the placeholder with the OIDC bearer
    /// policy and per-route scopes. Until then it requires an authenticated user from <see cref="PlaceholderScheme"/>,
    /// which never authenticates anyone, so every admin route answers <c>401</c>. Only a test host replaces it.
    /// </summary>
    public const string AdminPolicy = "HookR.Admin";

    /// <summary>The placeholder authentication scheme behind <see cref="AdminPolicy"/>. TODO(M5): remove.</summary>
    public const string PlaceholderScheme = "HookR.Placeholder";

    /// <summary>
    /// Adds the admin API's services and its placeholder deny-all authorization. The host must also register an
    /// <see cref="IDeliveryRecoveryStore"/>.
    /// </summary>
    public static IServiceCollection AddHookRAdmin(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddProblemDetails();
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, DenyAllAuthenticationHandler>(PlaceholderScheme, displayName: null, configureOptions: null);
        services.AddAuthorizationBuilder()
            .AddPolicy(AdminPolicy, policy => policy.AddAuthenticationSchemes(PlaceholderScheme).RequireAuthenticatedUser());
        services.TryAddScoped<AdminEndpoints>();
        return services;
    }

    /// <summary>
    /// Maps <c>POST /api/v1/events/{id}/replay</c> and <c>POST /api/v1/dead-letters/requeue</c>, both behind
    /// <see cref="AdminPolicy"/>.
    /// </summary>
    public static RouteGroupBuilder MapHookRAdmin(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1").RequireAuthorization(AdminPolicy);
        api.MapPost("/events/{id:guid}/replay", (Guid id, AdminEndpoints admin, CancellationToken cancellationToken) =>
            admin.ReplayAsync(id, cancellationToken));
        api.MapPost("/dead-letters/requeue", (RequeueRequest? request, AdminEndpoints admin, CancellationToken cancellationToken) =>
            admin.RequeueAsync(request, cancellationToken));
        return api;
    }
}

/// <summary>
/// The placeholder scheme (TODO(M5): remove). It authenticates no one, so a policy that requires an authenticated user
/// challenges with <c>401</c>, and a forbid answers <c>403</c>.
/// </summary>
internal sealed class DenyAllAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.NoResult());
}

/// <summary>
/// The body of <c>POST /api/v1/dead-letters/requeue</c>. <see cref="DryRun"/> is required: <c>true</c> counts the
/// matching dead letters and changes nothing; <c>false</c> requeues them. The other properties filter, and an absent
/// one matches everything; the time range is over the event's received time, from inclusive and to exclusive.
/// </summary>
public sealed record RequeueRequest(
    bool? DryRun,
    Guid? SubscriptionId = null,
    string? Source = null,
    string? Type = null,
    DateTimeOffset? ReceivedFrom = null,
    DateTimeOffset? ReceivedTo = null);

/// <summary>The answer to a requeue: whether it was a dry run, and how many dead letters matched or moved.</summary>
public sealed record RequeueResponse(bool DryRun, int Count);

/// <summary>The answer to a replay: the replay's id and how many deliveries it queued.</summary>
public sealed record ReplayResponse(Guid ReplayId, int DeliveryCount);

/// <summary>The admin recovery routes' handlers.</summary>
internal sealed class AdminEndpoints(IDeliveryRecoveryStore store, TimeProvider timeProvider)
{
    // The column widths of inbox_events.source and ce_type; a longer value could never match, and SQL Server would
    // truncate the parameter rather than fail.
    internal const int MaxSourceLength = 100;
    internal const int MaxTypeLength = 200;

    public async Task<IResult> ReplayAsync(Guid id, CancellationToken cancellationToken)
    {
        var replayId = Guid.CreateVersion7(timeProvider.GetUtcNow());
        var result = await store.ReplayAsync(id, replayId, cancellationToken).ConfigureAwait(false);
        return result.Status switch
        {
            ReplayStatus.Replayed => Results.Accepted(value: new ReplayResponse(replayId, result.DeliveryCount)),
            ReplayStatus.NotFound => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Event not found."),
            _ => Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Nothing to replay.",
                detail: "The event has no subscription left to deliver to, or it was erased."),
        };
    }

    public async Task<IResult> RequeueAsync(RequeueRequest? request, CancellationToken cancellationToken)
    {
        var errors = Validate(request);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var filter = new DeadLetterFilter(request!.SubscriptionId, request.Source, request.Type, request.ReceivedFrom, request.ReceivedTo);
        var count = request.DryRun!.Value
            ? await store.CountDeadLettersAsync(filter, cancellationToken).ConfigureAwait(false)
            : await store.RequeueAsync(filter, cancellationToken).ConfigureAwait(false);
        return Results.Ok(new RequeueResponse(request.DryRun.Value, count));
    }

    private static Dictionary<string, string[]> Validate(RequeueRequest? request)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (request?.DryRun is null)
        {
            errors["dryRun"] = ["dryRun is required: true returns the count and changes nothing, false requeues."];
            return errors;
        }

        if (request.Source?.Length > MaxSourceLength)
        {
            errors["source"] = [$"source is at most {MaxSourceLength} characters."];
        }

        if (request.Type?.Length > MaxTypeLength)
        {
            errors["type"] = [$"type is at most {MaxTypeLength} characters."];
        }

        if (request.ReceivedFrom >= request.ReceivedTo)
        {
            errors["receivedTo"] = ["receivedTo must be after receivedFrom."];
        }

        return errors;
    }
}
