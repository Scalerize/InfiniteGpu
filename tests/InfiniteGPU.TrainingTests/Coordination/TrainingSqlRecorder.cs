using System.Collections.Concurrent;
using System.Data.Common;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace InfiniteGPU.Training.SqlTests;

internal sealed class TrainingSqlRecorder : DbCommandInterceptor
{
    private readonly ConcurrentDictionary<string, SqlParameter[]> _shapes = new();
    private int _selectCount;
    internal int SelectCount => Volatile.Read(ref _selectCount);

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        if (command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) &&
            command.CommandText.Contains("[Subtasks]", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _selectCount);
            _shapes[command.CommandText] = command.Parameters.Cast<SqlParameter>()
                .Select(p => (SqlParameter)((ICloneable)p).Clone()).ToArray();
        }
        return ValueTask.FromResult(result);
    }

    internal async Task ExplainAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var setup = connection.CreateCommand())
        {
            setup.CommandText = "SET STATISTICS XML ON";
            await setup.ExecuteNonQueryAsync();
        }
        foreach (var (query, parameters) in _shapes)
        {
            await using var replay = connection.CreateCommand();
            replay.CommandText = query;
            replay.Parameters.AddRange(parameters);
            await using var reader = await replay.ExecuteReaderAsync();
            while (await reader.ReadAsync()) { }
            if (!await reader.NextResultAsync() || !await reader.ReadAsync())
                throw new InvalidOperationException("Expected a query plan from SQL Server.");
            var document = XDocument.Parse(reader.GetString(0));
            XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
            var projections = document.Descendants(ns + "Object")
                .Where(e => e.Attribute("Index") is not null)
                .Select(e => (string?)e.Attribute("Index")).Distinct();
            var operators = document.Descendants(ns + "RelOp")
                .Select(e => (string?)e.Attribute("PhysicalOp")).Distinct();
            Console.WriteLine($"SQL plan {Shape(query)} | {string.Join(", ", projections)} | {string.Join(", ", operators)}");
        }
    }

    private static string Shape(string sql) =>
        sql.Contains("INNER JOIN [Tasks]", StringComparison.Ordinal) ? "FindCompletion" :
        sql.Contains("[ClientRequestId]", StringComparison.Ordinal) ? "HasSuccessor" :
        sql.Contains("EXISTS", StringComparison.Ordinal) ? "BarrierNotReady" :
        sql.Contains("[RowVersion]", StringComparison.Ordinal) ? "Readback (tests)" :
        sql.Contains("[Params]", StringComparison.Ordinal) ? "FindDataset" :
        "CompletedWorkers";
}
