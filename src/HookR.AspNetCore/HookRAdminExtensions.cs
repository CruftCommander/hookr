using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using HookR.Core.Delivery;
using HookR.Core.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HookR.AspNetCore;

/// <summary>The scopes an admin token can carry, in <c>scope</c> or <c>scp</c> (ADR 0010).</summary>
public static class AdminScopes
{
    /// <summary>Read events, deliveries, dead letters, and statistics.</summary>
    public const string EventsRead = "events:read";

    /// <summary>Replay events and requeue dead letters.</summary>
    public const string EventsReplay = "events:replay";

    /// <summary>Read subscriptions.</summary>
    public const string SubscriptionsRead = "subscriptions:read";

    /// <summary>
    /// Create, change, and delete subscriptions. Whoever holds it chooses where events go: to any public HTTPS address, to
    /// the internal ones in <c>HookR:Http</c>, and to any SQS queue or SNS topic that the host's AWS role may send to.
    /// </summary>
    public const string SubscriptionsWrite = "subscriptions:write";

    /// <summary>Erase the stored data of one subject.</summary>
    public const string DataErase = "data:erase";

    /// <summary>Read the audit log.</summary>
    public const string AuditRead = "audit:read";

    /// <summary>Replay with new idempotency keys, for a subscriber that lost its state.</summary>
    public const string EventsRebuild = "events:rebuild";

    internal static readonly string[] All =
        [EventsRead, EventsReplay, SubscriptionsRead, SubscriptionsWrite, DataErase, AuditRead, EventsRebuild];

    /// <summary>The name of the authorization policy that asks for <paramref name="scope"/>.</summary>
    internal static string Policy(string scope) => $"{HookRAdminExtensions.AdminPolicy}:{scope}";

    /// <summary>Whether a token carries the scope: one claim with names between spaces, or a claim for each name.</summary>
    internal static bool Has(ClaimsPrincipal user, string scope) =>
        user.Claims.Any(claim => claim.Type is "scope" or "scp" && claim.Value.Split(' ').Contains(scope, StringComparer.Ordinal));
}

/// <summary>
/// Registers and maps the admin API under <c>/api/v1</c>: replay of one event and bulk requeue of dead letters (card
/// M4-06), subscriptions (card P-15), and the sign-in that guards them (card P-14, ADR 0010). Every route requires a valid
/// token and its own scope.
/// </summary>
public static class HookRAdminExtensions
{
    /// <summary>
    /// The authorization policy of the whole group: a valid token. Each route asks for one of <see cref="AdminScopes"/>
    /// as well.
    /// </summary>
    public const string AdminPolicy = "HookR.Admin";

    /// <summary>The scheme every admin policy names. It forwards to one of the two below.</summary>
    internal const string AdminScheme = "HookR.Admin";

    /// <summary>Checks a bearer token. Used when <c>HookR:Admin</c> is configured.</summary>
    internal const string BearerScheme = "HookR.Admin.Bearer";

    /// <summary>Authenticates no one. Used when <c>HookR:Admin</c> is not configured.</summary>
    internal const string DenyAllScheme = "HookR.Admin.DenyAll";

    /// <summary>
    /// Adds the admin API's services and its sign-in, bound from <c>HookR:Admin:Issuer</c> and
    /// <c>HookR:Admin:Audience</c> and validated at startup. With neither set, every admin route answers <c>401</c>. The
    /// host must also register an <see cref="IDeliveryRecoveryStore"/>, an <see cref="ISubscriptionStore"/>, a
    /// <see cref="DestinationSinkCatalog"/>, and an <see cref="IOutboundSecretProvider"/>. The sources a subscription can
    /// name are the ones <see cref="HookRIngestExtensions.AddHookRIngest"/> reads.
    /// </summary>
    /// <param name="services">The host's services.</param>
    /// <param name="configuration">The host's configuration.</param>
    /// <returns>The same services.</returns>
    public static IServiceCollection AddHookRAdmin(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.TryAddSingleton(TimeProvider.System);
        services.AddProblemDetails();
        services.AddOptions<AdminAuthOptions>().Bind(configuration.GetSection(AdminAuthOptions.SectionName)).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<AdminAuthOptions>, AdminAuthOptionsValidator>());
        services.AddHostedService<AdminSignInNotice>();

        // The setups come after the schemes, so they have the last word on the schemes' options.
        services.AddAuthentication()
            .AddPolicyScheme(AdminScheme, displayName: null, _ => { })
            .AddJwtBearer(BearerScheme, _ => { })
            .AddScheme<AuthenticationSchemeOptions, DenyAllAuthenticationHandler>(DenyAllScheme, displayName: null, configureOptions: null);
        services.AddOptions<PolicySchemeOptions>(AdminScheme).Configure<IOptions<AdminAuthOptions>>(
            (options, admin) => options.ForwardDefault = admin.Value.IsConfigured ? BearerScheme : DenyAllScheme);
        services.AddOptions<JwtBearerOptions>(BearerScheme).Configure<IOptions<AdminAuthOptions>, TimeProvider>(AdminBearer.Configure);

        var authorization = services.AddAuthorizationBuilder()
            .AddPolicy(AdminPolicy, policy => policy.AddAuthenticationSchemes(AdminScheme).RequireAuthenticatedUser());
        foreach (var scope in AdminScopes.All)
        {
            authorization.AddPolicy(AdminScopes.Policy(scope), policy => policy
                .AddAuthenticationSchemes(AdminScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context => AdminScopes.Has(context.User, scope)));
        }

        services.AddSingleton<IAuthorizationMiddlewareResultHandler, AdminCallLog>();
        services.TryAddScoped<AdminEndpoints>();
        services.TryAddScoped<ReplayEndpoints>();

        // Here and not beside HandlerSink, which the host adds itself. Without that sink the kind is refused all the same.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDestinationValidator, HandlerDestinationValidator>());
        services.TryAddSingleton<SubscriptionRequestValidator>();
        services.TryAddScoped<SubscriptionEndpoints>();
        services.TryAddScoped<SubscriptionTestEndpoint>();
        return services;
    }

    /// <summary>
    /// Maps the admin routes, all behind <see cref="AdminPolicy"/> and a scope each:
    /// <c>POST /api/v1/events/{id}/replay</c>, <c>POST /api/v1/replays</c>, and <c>POST /api/v1/dead-letters/requeue</c>, and the routes that list, read,
    /// create, change, delete, and test subscriptions under <c>/api/v1/subscriptions</c>.
    /// </summary>
    public static RouteGroupBuilder MapHookRAdmin(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1").RequireAuthorization(AdminPolicy).WithMetadata(new AdminRoute());
        api.MapPost("/events/{id:guid}/replay", (Guid id, AdminEndpoints admin, CancellationToken cancellationToken) =>
            admin.ReplayAsync(id, cancellationToken)).RequireAuthorization(AdminScopes.Policy(AdminScopes.EventsReplay));
        api.MapPost("/replays", (JsonElement body, ReplayEndpoints replays, CancellationToken cancellationToken) =>
            replays.ReplayAsync(body, cancellationToken)).RequireAuthorization(AdminScopes.Policy(AdminScopes.EventsReplay));
        api.MapPost("/dead-letters/requeue", (RequeueRequest? request, AdminEndpoints admin, CancellationToken cancellationToken) =>
            admin.RequeueAsync(request, cancellationToken)).RequireAuthorization(AdminScopes.Policy(AdminScopes.EventsReplay));

        api.MapGet("/subscriptions", (string? source, SubscriptionEndpoints subscriptions, CancellationToken cancellationToken) =>
            subscriptions.ListAsync(source, cancellationToken)).RequireAuthorization(AdminScopes.Policy(AdminScopes.SubscriptionsRead));
        api.MapGet("/subscriptions/{id:guid}", (Guid id, SubscriptionEndpoints subscriptions, CancellationToken cancellationToken) =>
            subscriptions.GetAsync(id, cancellationToken)).RequireAuthorization(AdminScopes.Policy(AdminScopes.SubscriptionsRead));
        api.MapPost("/subscriptions", (JsonElement body, SubscriptionEndpoints subscriptions, CancellationToken cancellationToken) =>
            subscriptions.CreateAsync(body, cancellationToken)).RequireAuthorization(AdminScopes.Policy(AdminScopes.SubscriptionsWrite));
        api.MapPatch("/subscriptions/{id:guid}", (Guid id, JsonElement body, SubscriptionEndpoints subscriptions, CancellationToken cancellationToken) =>
            subscriptions.ChangeAsync(id, body, cancellationToken)).RequireAuthorization(AdminScopes.Policy(AdminScopes.SubscriptionsWrite));
        api.MapDelete("/subscriptions/{id:guid}", (Guid id, SubscriptionEndpoints subscriptions, CancellationToken cancellationToken) =>
            subscriptions.DeleteAsync(id, cancellationToken)).RequireAuthorization(AdminScopes.Policy(AdminScopes.SubscriptionsWrite));
        api.MapPost("/subscriptions/{id:guid}/test", (Guid id, SubscriptionTestEndpoint test, CancellationToken cancellationToken) =>
            test.SendAsync(id, cancellationToken)).RequireAuthorization(AdminScopes.Policy(AdminScopes.SubscriptionsWrite));
        return api;
    }
}

/// <summary>Marks a route of the admin API, so its calls are logged.</summary>
internal sealed class AdminRoute;

/// <summary>
/// Logs each call to an admin route: who, which route, and the answer. ASP.NET Core runs this around the whole endpoint,
/// so it sees a refused call as well as one that ran. Who is the token's <c>sub</c>, and only from a token that passed
/// every check; a refused token could claim to be anyone. The token itself is never logged.
/// </summary>
internal sealed partial class AdminCallLog(ILogger<AdminCallLog> logger) : IAuthorizationMiddlewareResultHandler
{
    private const string NoOne = "(none)";

    private readonly AuthorizationMiddlewareResultHandler _inner = new();

    public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        var endpoint = context.GetEndpoint();
        if (endpoint?.Metadata.GetMetadata<AdminRoute>() is null)
        {
            await _inner.HandleAsync(next, context, policy, authorizeResult).ConfigureAwait(false);
            return;
        }

        // An exception leaves here before anything turns it into an answer, and that answer is a 500.
        var status = StatusCodes.Status500InternalServerError;
        try
        {
            await _inner.HandleAsync(next, context, policy, authorizeResult).ConfigureAwait(false);
            status = context.Response.StatusCode;
        }
        finally
        {
            var subject = authorizeResult.Challenged ? null : context.User.FindFirstValue("sub");
            Called(logger, context.Request.Method, ((RouteEndpoint)endpoint).RoutePattern.RawText, subject ?? NoOne, status);
        }
    }

    [LoggerMessage(EventId = 3002, Level = LogLevel.Information, Message = "Admin call {Method} {Route} by {Subject}: {StatusCode}")]
    private static partial void Called(ILogger logger, string method, string? route, string subject, int statusCode);
}

/// <summary>
/// The handler for a host with no <c>HookR:Admin</c> settings. It authenticates no one, so a policy that requires an
/// authenticated user challenges with <c>401</c>.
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
