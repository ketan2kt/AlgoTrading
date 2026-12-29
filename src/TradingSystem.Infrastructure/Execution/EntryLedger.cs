using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using TradingSystem.Infrastructure.Persistence;

namespace TradingSystem.Infrastructure.Execution;

// Cold entry reads use fixed PostgreSQL statements, not per-shape query
// compilation. No caching: every invocation observes the current DB state.
// The context keeps its connection ownership, transaction and retry policy.
internal static class EntryLedger
{
    // Append only. One statement per existing durability boundary, no
    // conflict suppression. Preserve the DB retry and update error contract.
    internal static async Task AppendAsync(TradingDbContext db, FormattableString insert, CancellationToken token)
    {
        try
        {
            var rows = await db.Database.CreateExecutionStrategy().ExecuteAsync(
                ct => db.Database.ExecuteSqlInterpolatedAsync(insert, ct), token);
            if (rows != 1) throw new DbUpdateException("Expected one new ledger row.");
        }
        catch (NpgsqlException ex) { throw new DbUpdateException("Ledger insert failed.", ex); }
    }

    internal static Task<List<T>> ReadAsync<T>(TradingDbContext db, string sql, Func<NpgsqlDataReader, T> read,
        CancellationToken token, params object[] args) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            await db.Database.OpenConnectionAsync(ct);
            try
            {
                await using var command = ((NpgsqlConnection)db.Database.GetDbConnection()).CreateCommand();
                command.Transaction = (NpgsqlTransaction?)db.Database.CurrentTransaction?.GetDbTransaction();
                command.CommandText = sql;
                if (db.Database.GetCommandTimeout() is { } timeout) command.CommandTimeout = timeout;
                foreach (var arg in args) command.Parameters.Add(new NpgsqlParameter { Value = arg });
                await using var reader = await command.ExecuteReaderAsync(ct);
                var result = new List<T>();
                while (await reader.ReadAsync(ct)) result.Add(read(reader));
                return result;
            }
            finally { await db.Database.CloseConnectionAsync(); }
        }, token);
}
