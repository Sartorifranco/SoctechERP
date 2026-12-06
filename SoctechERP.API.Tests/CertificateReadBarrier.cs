using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace SoctechERP.API.Tests;

/// <summary>
/// Holds certificate inserts at the database command, before they run, until every
/// expected insert has reached that point. A fix that reads the certified total and
/// then inserts without keeping a lock across that gap lets both inserts proceed
/// and the certified total exceeds the contract. A fix that holds a lock releases
/// only the first insert after the wait times out; the second never reaches the insert.
/// </summary>
public sealed class CertificateReadBarrier : DbCommandInterceptor
{
    private readonly object _gate = new();
    private int _expected;
    private int _arrived;
    private TaskCompletionSource _release = NewSource();
    private int _totalInserts;

    public int TotalInserts => Volatile.Read(ref _totalInserts);

    public void Arm(int expectedArrivals)
    {
        lock (_gate)
        {
            _expected = expectedArrivals;
            _arrived = 0;
            _release = NewSource();
        }
    }

    public void Disarm()
    {
        TaskCompletionSource release;
        lock (_gate)
        {
            _expected = 0;
            release = _release;
        }

        release.TrySetResult();
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
        => HoldInsertAsync(command, result, cancellationToken);

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
        => HoldInsertAsync(command, result, cancellationToken);

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result,
        CancellationToken cancellationToken = default)
        => HoldInsertAsync(command, result, cancellationToken);

    private async ValueTask<InterceptionResult<T>> HoldInsertAsync<T>(
        DbCommand command,
        InterceptionResult<T> result,
        CancellationToken cancellationToken)
    {
        if (!IsCertificateInsert(command))
        {
            return result;
        }

        Interlocked.Increment(ref _totalInserts);

        TaskCompletionSource release;
        var wait = false;
        lock (_gate)
        {
            release = _release;
            if (_expected > 1)
            {
                _arrived++;
                if (_arrived >= _expected)
                {
                    release.TrySetResult();
                }
                else
                {
                    wait = true;
                }
            }
        }

        if (wait)
        {
            await Task.WhenAny(release.Task, Task.Delay(TimeSpan.FromSeconds(3), cancellationToken));
        }

        return result;
    }

    private static bool IsCertificateInsert(DbCommand command)
    {
        var text = command.CommandText;
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var trimmed = text.TrimStart();
        return trimmed.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
            && text.Contains("ProjectCertificates", StringComparison.Ordinal);
    }

    private static TaskCompletionSource NewSource()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
