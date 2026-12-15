using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace HookR.Storage.Tests;

/// <summary>A row lock held by an open transaction; disposing rolls it back and closes the context.</summary>
internal sealed class HeldLock(DbContext context, IDbContextTransaction transaction) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        await transaction.RollbackAsync();
        await transaction.DisposeAsync();
        await context.DisposeAsync();
    }
}
