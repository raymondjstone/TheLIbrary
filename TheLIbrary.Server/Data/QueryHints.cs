using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace TheLibrary.Server.Data;

// EF Core has no first-class query hints. A query opts in with
// .TagWith(QueryHints.Recompile); the interceptor (SQL Server only) appends
// OPTION (RECOMPILE) to that command.
//
// Used where one parameterised query serves wildly different data sizes: the
// author-detail books query covers authors with 50 books and with 60,000. SQL
// Server caches the plan compiled for whichever author came first; once that
// was a giant one (a scan), every small author reused the scan — 118k reads
// and ~240 ms instead of ~320 reads and ~3 ms. Recompiling costs a few ms.
public static class QueryHints
{
    public const string Recompile = "query-hint:recompile";
}

public sealed class RecompileHintInterceptor : DbCommandInterceptor
{
    private static readonly string Marker = "-- " + QueryHints.Recompile;

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Apply(command);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        Apply(command);
        return ValueTask.FromResult(result);
    }

    internal static void Apply(DbCommand command)
    {
        if (command.CommandText.Contains(Marker, StringComparison.Ordinal)
            && !command.CommandText.EndsWith("OPTION (RECOMPILE)", StringComparison.Ordinal))
            command.CommandText = command.CommandText.TrimEnd().TrimEnd(';') + Environment.NewLine + "OPTION (RECOMPILE)";
    }
}
