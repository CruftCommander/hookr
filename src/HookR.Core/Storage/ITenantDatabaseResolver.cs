namespace HookR.Core.Storage;

/// <summary>
/// The one way into the database: every store asks it which tenant the work belongs to and which configured database
/// holds that tenant, then sets the tenant on the transaction so row-level security applies. v0.1.0 has one tenant and
/// one database; the port keeps multi-tenancy possible without reworking the schema.
/// </summary>
public interface ITenantDatabaseResolver
{
    /// <summary>Resolves the tenant for the current unit of work.</summary>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    ValueTask<TenantDatabase> ResolveAsync(CancellationToken cancellationToken);
}

/// <summary>A tenant and the database that holds its rows.</summary>
/// <param name="TenantId">
/// The tenant id written on every row and set on every transaction (<c>SET LOCAL</c> on PostgreSQL,
/// <c>SESSION_CONTEXT</c> on SQL Server). At most 64 characters.
/// </param>
/// <param name="DatabaseName">
/// The name of a configured database connection, never a connection string, so no secret passes through this port.
/// </param>
public sealed record TenantDatabase(string TenantId, string DatabaseName);
