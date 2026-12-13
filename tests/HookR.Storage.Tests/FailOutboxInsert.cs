using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace HookR.Storage.Tests;

/// <summary>
/// Fails the outbox insert after the inbox row is written, to prove both commit together or not at all. Each provider
/// passes the text that marks its outbox insert, since PostgreSQL and SQL Server quote table names differently.
/// </summary>
internal sealed class FailOutboxInsert(string outboxInsertMarker) : DbCommandInterceptor
{
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        ThrowIfOutboxInsert(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        ThrowIfOutboxInsert(command);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    private void ThrowIfOutboxInsert(DbCommand command)
    {
        if (command.CommandText.Contains(outboxInsertMarker, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Injected failure after the inbox insert.");
        }
    }
}
