using Microsoft.EntityFrameworkCore;

namespace HookR.Storage.SqlServer;

/// <summary>
/// Sets the tenant in <c>SESSION_CONTEXT</c> at the start of each store transaction, not read-only, so the next unit
/// of work on the same connection can set its own. A pooled connection is reset (<c>sp_reset_connection</c>) before
/// reuse, which clears the session context, so a tenant never carries into another caller's work. SQL Server
/// row-level security (v0.2.0) reads <c>SESSION_CONTEXT(N'hookr.tenant_id')</c>.
/// </summary>
internal static class TenantScope
{
    public const string SettingName = "hookr.tenant_id";

    public static async Task SetAsync(DbContext context, string tenantId, CancellationToken cancellationToken)
    {
        if (context.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("The tenant can only be set inside a transaction.");
        }

        // Parameterized: the interpolation becomes a query parameter, never SQL text.
        await context.Database
            .ExecuteSqlAsync(
                $"EXEC sys.sp_set_session_context @key = {SettingName}, @value = {tenantId}, @read_only = 0",
                cancellationToken)
            .ConfigureAwait(false);
    }
}
