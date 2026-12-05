using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace SoctechERP.API.Tests;

/// <summary>
/// Holds each stock SELECT until every racer has reached its own stock SELECT,
/// then lets those statements run. The wait happens before the command is sent,
/// so a later row lock or conditional update still executes after the overlap point.
/// A second lookup of the same row, with no lock and no conditional update, still
/// observes the pre-issue quantity.
/// </summary>
internal sealed class StockReadBarrier : DbCommandInterceptor
{
    private readonly string _table;
    private readonly int _parties;
    private int _arrived;
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public StockReadBarrier(string table, int parties)
    {
        _table = table;
        _parties = parties;
    }

    public int Arrived => Volatile.Read(ref _arrived);

    public ConcurrentQueue<string> Commands { get; } = new();

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        Commands.Enqueue(command.CommandText);
        if (IsTargetRead(command.CommandText))
        {
            var n = Interlocked.Increment(ref _arrived);
            if (n == _parties)
                _release.TrySetResult();
            if (n <= _parties)
                await _release.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
        }

        return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    private bool IsTargetRead(string commandText)
    {
        if (!commandText.Contains("SELECT", StringComparison.OrdinalIgnoreCase))
            return false;

        // Quoted identifiers keep Products distinct from ProductStocks.
        return commandText.Contains($"\"{_table}\"", StringComparison.Ordinal)
            || commandText.Contains($" {_table} ", StringComparison.Ordinal)
            || commandText.Contains($"FROM {_table}", StringComparison.OrdinalIgnoreCase);
    }
}
