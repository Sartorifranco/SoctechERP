using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace SoctechERP.Tests;

/// <summary>
/// Holds overlapping receipt attempts in the read phase until both have issued a write,
/// so a second unlocked status read still observes the open row. A peer blocked on a
/// row lock is allowed to proceed so a conditional update or SELECT FOR UPDATE can finish.
/// </summary>
public sealed class OverlapGate
{
    private int _armed;
    private int _writers;
    private int _expectedWriters = 2;
    private TaskCompletionSource<bool> _release =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Arm(int expectedWriters = 2)
    {
        _expectedWriters = expectedWriters;
        Interlocked.Exchange(ref _writers, 0);
        _release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _armed, 1);
    }

    public void Disarm() => Volatile.Write(ref _armed, 0);

    public async Task BeforeCommandAsync(DbCommand command, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _armed) == 0)
            return;

        if (IsWrite(command.CommandText))
            await WaitForOverlappingWriteAsync(command, cancellationToken);
        else if (IsRead(command.CommandText))
            await Task.Delay(TimeSpan.FromMilliseconds(350), cancellationToken);
    }

    private async Task WaitForOverlappingWriteAsync(DbCommand command, CancellationToken cancellationToken)
    {
        var arrived = Interlocked.Increment(ref _writers);
        if (arrived >= _expectedWriters)
            _release.TrySetResult(true);

        var completed = await Task.WhenAny(_release.Task, Task.Delay(TimeSpan.FromSeconds(3), cancellationToken));
        if (completed != _release.Task)
        {
            if (command.Connection != null && await PeerIsWaitingOnLockAsync(command.Connection, cancellationToken))
                return;

            _release.TrySetResult(true);
        }

        await _release.Task.WaitAsync(cancellationToken);
    }

    private static async Task<bool> PeerIsWaitingOnLockAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        if (connection.State != ConnectionState.Open)
            return false;

        await using var probe = connection.CreateCommand();
        probe.CommandText = """
            SELECT 1
            FROM pg_stat_activity
            WHERE datname = current_database()
              AND pid <> pg_backend_pid()
              AND wait_event_type = 'Lock'
            LIMIT 1
            """;
        var found = await probe.ExecuteScalarAsync(cancellationToken);
        return found != null && found != DBNull.Value;
    }

    private static bool IsWrite(string sql)
    {
        return ContainsToken(sql, "INSERT") || ContainsToken(sql, "UPDATE") || ContainsToken(sql, "DELETE");
    }

    private static bool IsRead(string sql)
    {
        return ContainsToken(sql, "SELECT")
            && (sql.Contains("GoodsReceipts", StringComparison.OrdinalIgnoreCase)
                || sql.Contains("PurchaseOrders", StringComparison.OrdinalIgnoreCase)
                || sql.Contains("Products", StringComparison.OrdinalIgnoreCase));
    }

    private static bool ContainsToken(string sql, string token)
    {
        return sql.Contains(token, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class OverlapInterceptor : DbCommandInterceptor
{
    private readonly OverlapGate _gate;

    public OverlapInterceptor(OverlapGate gate)
    {
        _gate = gate;
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        _gate.BeforeCommandAsync(command, CancellationToken.None).GetAwaiter().GetResult();
        return base.ReaderExecuting(command, eventData, result);
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        await _gate.BeforeCommandAsync(command, cancellationToken);
        return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        _gate.BeforeCommandAsync(command, CancellationToken.None).GetAwaiter().GetResult();
        return base.NonQueryExecuting(command, eventData, result);
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        await _gate.BeforeCommandAsync(command, cancellationToken);
        return await base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        _gate.BeforeCommandAsync(command, CancellationToken.None).GetAwaiter().GetResult();
        return base.ScalarExecuting(command, eventData, result);
    }

    public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result,
        CancellationToken cancellationToken = default)
    {
        await _gate.BeforeCommandAsync(command, cancellationToken);
        return await base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }
}
