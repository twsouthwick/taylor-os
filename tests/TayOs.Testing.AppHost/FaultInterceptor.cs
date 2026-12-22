using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace TayOs.Tests.Infrastructure;

/// <summary>Throws a transient PostgreSQL failure for the next matching commands, like a dropped connection.</summary>
internal sealed class FaultInterceptor : DbCommandInterceptor
{
    private readonly object _gate = new();
    private Func<string, bool>? _match;
    private int _remaining;
    private Func<string, bool>? _beforeMatch;
    private Func<Task>? _before;

    public void Arm(Func<string, bool> match, int times = 1) => (_match, _remaining) = (match, times);

    public void ArmBefore(Func<string, bool> match, Func<Task> callback)
    {
        lock (_gate)
        {
            _beforeMatch = match;
            _before = callback;
        }
    }

    private async Task RunBeforeAsync(DbCommand command)
    {
        Func<Task>? callback = null;
        lock (_gate)
        {
            if (_before is not null && _beforeMatch!(command.CommandText))
            {
                callback = _before;
                _before = null;
                _beforeMatch = null;
            }
        }
        if (callback is not null)
        {
            await callback();
        }
    }

    private void ThrowIfArmed(DbCommand command)
    {
        if (_match is { } match && _remaining > 0 && match(command.CommandText) && Interlocked.Decrement(ref _remaining) >= 0)
        {
            throw new NpgsqlException("Simulated transient failure.", new TimeoutException());
        }
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        await RunBeforeAsync(command);
        ThrowIfArmed(command);
        return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await RunBeforeAsync(command);
        ThrowIfArmed(command);
        return await base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }
}
