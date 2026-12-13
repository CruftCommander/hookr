using HookR.Core.Storage;

namespace HookR.Storage.SqlServer;

/// <summary>
/// v0.1.0's resolver: one deployment, one tenant, one database. Every unit of work gets the same answer.
/// </summary>
/// <param name="tenant">The deployment's tenant and its database connection name.</param>
public sealed class SingleTenantDatabaseResolver(TenantDatabase tenant) : ITenantDatabaseResolver
{
    private readonly TenantDatabase _tenant = tenant ?? throw new ArgumentNullException(nameof(tenant));

    /// <inheritdoc />
    public ValueTask<TenantDatabase> ResolveAsync(CancellationToken cancellationToken) => ValueTask.FromResult(_tenant);
}
