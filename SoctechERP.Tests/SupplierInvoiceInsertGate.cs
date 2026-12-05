using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace SoctechERP.Tests;

/// <summary>
/// Holds the first supplier-invoice INSERT so a second request can pass any
/// in-memory existence check before that INSERT is sent. A fix that only
/// looks the bill up again still commits both rows; a unique index does not.
/// </summary>
public sealed class SupplierInvoiceInsertGate : DbCommandInterceptor
{
    private int _armed;
    private int _delayClaimed;
    public int DelayedInserts { get; private set; }
    public List<string> ObservedCommands { get; } = new();

    public void Arm()
    {
        DelayedInserts = 0;
        ObservedCommands.Clear();
        Interlocked.Exchange(ref _delayClaimed, 0);
        Volatile.Write(ref _armed, 1);
    }

    public void Disarm()
    {
        Volatile.Write(ref _armed, 0);
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        await MaybeDelayAsync(command, cancellationToken);
        return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        await MaybeDelayAsync(command, cancellationToken);
        return await base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    private async Task MaybeDelayAsync(DbCommand command, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _armed) == 0)
            return;

        lock (ObservedCommands)
            ObservedCommands.Add(command.CommandText ?? string.Empty);

        if (!IsSupplierInvoiceHeaderInsert(command))
            return;

        if (Interlocked.CompareExchange(ref _delayClaimed, 1, 0) != 0)
            return;

        DelayedInserts++;
        await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
    }

    private static bool IsSupplierInvoiceHeaderInsert(DbCommand command)
    {
        var text = command.CommandText;
        if (string.IsNullOrEmpty(text))
            return false;

        return text.Contains("INSERT", StringComparison.OrdinalIgnoreCase)
            && text.Contains("\"SupplierInvoices\"", StringComparison.Ordinal);
    }
}
