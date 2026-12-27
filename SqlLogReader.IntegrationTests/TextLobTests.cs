using SqlLogReader.Engine;
using SqlLogReader.SqlServer.Readers;
using Xunit;

namespace SqlLogReader.IntegrationTests;

public partial class ProcedureTests
{
    [DemoFact("SQLLOG_TEXT_LOB")]
    public Task VerifyTextLobCommandsAndUndo() => VerifyTextLobAsync(null);

    [DemoFact("SQLLOG_LOB_UPDATE_FROM")]
    public Task VerifyTextLobWithoutInsert() =>
        VerifyTextLobAsync(SqlLogReader.Core.Models.LogFilter.ParseTime(
            Environment.GetEnvironmentVariable("SQLLOG_LOB_UPDATE_FROM")!));

    private async Task VerifyTextLobAsync(DateTime? from)
    {
        const string name = "LobDmlTestA731";
        const string table = "[SqlLogReaderDemo].[dbo].[LobDmlTestA731]";
        string? mode = Environment.GetEnvironmentVariable("SQLLOG_TEXT_LOB");
        Assert.Contains(mode, new[] { "VSS", "Raw", "Compressed" });
        using var connection = Connect();
        await connection.OpenAsync();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT CONVERT(nvarchar(260), SERVERPROPERTY('InstanceDefaultBackupPath'))";
        var folder = (string)(await cmd.ExecuteScalarAsync())!;
        var path = mode == "VSS" ? null : Path.Combine(folder, name + (mode == "Raw" ? "Raw" : "") + ".trn");
        var rows = await new TransactionLogReader().ReadAsync("localhost", "SqlLogReaderDemo", 1000, true,
            default, backupPath: path, filter: new(Table: name, From: from, TransactionStatus: "Committed"), useVss: path == null);
        if (from.HasValue)
        {
            Assert.Equal(2, rows.Select(r => r.TransactionId).Distinct().Count());
            Assert.DoesNotContain(rows, r => r.Operation == "LOP_INSERT_ROWS" && r.Context == "LCX_CLUSTERED");
            Assert.All(rows, r => Assert.Null(r.CurrentImage));
        }
        var decoded = RowDecoder.DecodeSample(rows);
        var changes = decoded.Where(r => r.TableName == "dbo." + name &&
            r.Context is "LCX_CLUSTERED" or "LCX_MARK_AS_GHOST" &&
            (r.IsUpdate || r.Operation is "LOP_INSERT_ROWS" or "LOP_DELETE_ROWS") &&
            r.TransactionStatus == "Committed").ToArray();
        foreach (var row in changes)
            output.WriteLine($"{row.TransactionId} {row.Operation}: {row.DecodeStatus} {row.CommandSql?.Length} {row.UndoSql?.Length} {row.Details?[..Math.Min(120, row.Details.Length)]}");
        int skip = from.HasValue ? 1 : 0;
        Assert.Equal(3 - skip, changes.Length);
        Assert.Equal(3 - skip, changes.Select(c => c.TransactionId).Distinct().Count());
        static string Repeat(string s, int n) => string.Concat(Enumerable.Repeat(s, n));
        string[] v = [Repeat("initial 'abc' 0123456789|", 600) + "end1", Repeat("changed 'xyz' 9876543210|", 700) + "end2"];
        string[] n = [Repeat("initial 'abc' 東京|", 600) + "end1", Repeat("changed 'xyz' αβ|", 700) + "end2"];
        static string Literal(string s) => "N'" + s.Replace("'", "''") + "'";
        string Insert(int i) => $"INSERT INTO {table} ([Id], [V], [N])\nVALUES (1, {Literal(v[i])}, {Literal(n[i])});";
        string Update(int i) => $"UPDATE {table}\nSET [V] = {Literal(v[i])}, [N] = {Literal(n[i])}\nWHERE [Id] = 1;";
        const string delete = $"DELETE FROM {table}\nWHERE [Id] = 1;";
        Assert.Equal(new[] { Insert(0), Update(1), delete }.Skip(skip), changes.Select(c => c.CommandSql));
        Assert.Equal(new[] { delete, Update(0), Insert(1) }.Skip(skip), changes.Select(c => c.UndoSql));
        using var tx = connection.BeginTransaction();
        cmd.Transaction = tx;
        // Seed only after exact SQL comparison. The seed is never visible to the decoder.
        var steps = changes.Select(c => c.CommandSql).Zip(new[] { 0, 1, -1 }.Skip(skip))
            .Concat(changes.Reverse().Select(c => c.UndoSql).Zip(new[] { 1, 0, -1 }));
        if (from.HasValue) steps = steps.Prepend((Insert(0), 0));
        foreach (var (sql, state) in steps)
        {
            cmd.CommandText = sql;
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
            cmd.CommandText = $"SELECT V,N,DATALENGTH(V),DATALENGTH(N) FROM {table} WHERE Id=1";
            using var reader = await cmd.ExecuteReaderAsync();
            Assert.Equal(state >= 0, await reader.ReadAsync());
            if (state < 0) continue;
            Assert.Equal(v[state], reader.GetString(0));
            Assert.Equal(n[state], reader.GetString(1));
            Assert.Equal(v[state].Length, reader.GetInt64(2));
            Assert.Equal(n[state].Length * 2, reader.GetInt64(3));
        }
        tx.Rollback();
    }
}
