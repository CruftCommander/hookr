using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace HookR.Storage.SqlServer;

/// <summary>
/// Lets <c>dotnet ef migrations add</c> build the model without a running host. It never opens a connection, so the
/// placeholder below is not a credential.
/// </summary>
internal sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<HookRDbContext>
{
    public HookRDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<HookRDbContext>().UseSqlServer("Server=design-time-only").Options);
}
