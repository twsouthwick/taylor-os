using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace TayOs.Tests.Infrastructure;

/// <summary>Throws a transient PostgreSQL failure for the next matching commands, like a dropped connection.</summary>
internal sealed class FaultInterceptor : DbCommandInterceptor
{
    private Func<string, bool>? _match;
    private int _remaining;

    public void Arm(Func<string, bool> match, int times = 1) => (_match, _remaining) = (match, times);

    private void ThrowIfArmed(DbCommand command)
    {
        if (_match is { } match && _remaining > 0 && match(command.CommandText) && Interlocked.Decrement(ref _remaining) >= 0)
        {
            throw new NpgsqlException("Simulated transient failure.", new TimeoutException());
        }
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        ThrowIfArmed(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        ThrowIfArmed(command);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }
}
