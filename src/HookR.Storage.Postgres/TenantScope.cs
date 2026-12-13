using Microsoft.EntityFrameworkCore;

namespace HookR.Storage.Postgres;

/// <summary>
/// Sets the tenant on the current transaction with <c>set_config(..., true)</c>, the function form of
/// <c>SET LOCAL</c>: it ends with the transaction, so a pooled connection never carries a tenant into the next unit
/// of work. The row-level security policies (card M3b-02) read <c>hookr.tenant_id</c>.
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
            .ExecuteSqlAsync($"SELECT set_config({SettingName}, {tenantId}, true)", cancellationToken)
            .ConfigureAwait(false);
    }
}
