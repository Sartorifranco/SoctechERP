using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace SoctechERP.API.Tests;

/// <summary>
/// Flags a SELECT against Employees that would materialize the table instead of a page.
/// </summary>
public sealed class EmployeeQueryGuard : DbCommandInterceptor
{
    public bool Armed { get; set; }
    public bool SawUnboundedEmployeeRead { get; private set; }
    public string? Offender { get; private set; }

    public void Reset()
    {
        Armed = false;
        SawUnboundedEmployeeRead = false;
        Offender = null;
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result)
    {
        Inspect(command);
        return base.ReaderExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        Inspect(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    private void Inspect(DbCommand command)
    {
        if (!Armed || SawUnboundedEmployeeRead)
        {
            return;
        }

        var sql = command.CommandText;
        if (!sql.Contains("Employees", StringComparison.OrdinalIgnoreCase)
            || !sql.Contains("SELECT", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (sql.Contains("COUNT(", StringComparison.OrdinalIgnoreCase)
            || sql.Contains("LIMIT", StringComparison.OrdinalIgnoreCase)
            || sql.Contains(" IN (", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        SawUnboundedEmployeeRead = true;
        Offender = sql;
    }
}
