using SqlLogReader.Engine;
using SqlLogReader.SqlServer.Readers;
using Xunit;

namespace SqlLogReader.IntegrationTests;

public partial class ProcedureTests
{
    [DemoFact("SQLLOG_WRITE_MODE")]
    public async Task PartialWriteWithoutInsert()
    {
        bool large = Environment.GetEnvironmentVariable("SQLLOG_WRITE_LARGE") == "1";
        string name = large ? "LobWriteDemoC426" : "LobWriteDemoB425";
        string table = $"[SqlLogReaderDemo].[dbo].[{name}]";
        var mode = Environment.GetEnvironmentVariable("SQLLOG_WRITE_MODE");
        Assert.Contains(mode, new[] { "VSS", "Compressed", "Raw" });
        using var connection = Connect();
        await connection.OpenAsync();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT CONVERT(nvarchar(260), SERVERPROPERTY('InstanceDefaultBackupPath'))";
        var folder = (string)(await cmd.ExecuteScalarAsync())!;
        var path = mode == "VSS" ? null : Path.Combine(folder, name + (mode == "Raw" ? "Raw" : "") + ".trn");
        var from = SqlLogReader.Core.Models.LogFilter.ParseTime(Environment.GetEnvironmentVariable("SQLLOG_WRITE_FROM")!);
        Assert.NotNull(from);
        var rows = await new TransactionLogReader().ReadAsync("localhost", "SqlLogReaderDemo", 1000, true,
            default, backupPath: path, filter: new(Table: name, From: from, TransactionStatus: "Committed"),
            useVss: path == null);
        Assert.Equal(2, rows.Select(r => r.TransactionId).Distinct().Count());
        Assert.DoesNotContain(rows, r => r.Operation == "LOP_INSERT_ROWS" || r.CurrentImage != null);
        var changes = LogCommand.Group(RowDecoder.DecodeSample(rows)).Select(c => c.Row).ToArray();
        foreach (var r in changes) output.WriteLine($"{r.TransactionId} SQL={r.CommandSql?.Length} undo={r.UndoSql?.Length} {r.Details}");
        Assert.Equal(3, changes.Length);
        string v = string.Concat(Enumerable.Repeat("initial 'abc' 0123456789|", 600)) + "end1";
        string n = string.Concat(Enumerable.Repeat("initial 'abc' 東京|", 600)) + "end1";
        int vo = large ? 0 : 125, no = large ? 4020 : 4250;
        string vp = large ? new string('Z', 8040) : "Patch'42";
        string np = large ? new string('α', 4020) : "αβXY";
        string Write(string column, string value, int offset) =>
            $"UPDATE {table}\nSET [{column}].WRITE(N'{value.Replace("'", "''")}', {offset}, {value.Length})\nWHERE [Id] = 1;";
        Assert.Equal(Write("V", vp, vo), changes[0].CommandSql);
        Assert.Equal(Write("V", v.Substring(vo, vp.Length), vo), changes[0].UndoSql);
        Assert.Equal(Write("N", np, no), changes[1].CommandSql);
        Assert.Equal(Write("N", n.Substring(no, np.Length), no), changes[1].UndoSql);
        Assert.Equal($"DELETE FROM {table}\nWHERE [Id] = 1;", changes[2].CommandSql);
        Assert.Null(changes[2].UndoSql);

        // No data is supplied to the decoder. Seed the verification row only
        // after comparing the complete SQL against these fixed expectations.
        using var tx = connection.BeginTransaction();
        cmd.Transaction = tx;
        string v2 = v.Remove(vo, vp.Length).Insert(vo, vp);
        string n2 = n.Remove(no, np.Length).Insert(no, np);
        cmd.CommandText = $"INSERT INTO {table} VALUES(1,@v,@n)";
        cmd.Parameters.AddWithValue("@v", v);
        cmd.Parameters.AddWithValue("@n", n);
        await cmd.ExecuteNonQueryAsync();
        cmd.Parameters.Clear();
        async Task Verify(string? sql, string expectedV, string expectedN)
        {
            cmd.CommandText = sql;
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
            cmd.CommandText = $"SELECT V,N FROM {table} WHERE Id=1";
            using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(expectedV, reader.GetString(0));
            Assert.Equal(expectedN, reader.GetString(1));
        }
        await Verify(changes[0].CommandSql, v2, n);
        await Verify(changes[1].CommandSql, v2, n2);
        await Verify(changes[1].UndoSql, v2, n);
        await Verify(changes[0].UndoSql, v, n);
        await Verify(changes[0].CommandSql, v2, n);
        await Verify(changes[1].CommandSql, v2, n2);
        cmd.CommandText = changes[2].CommandSql;
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        cmd.CommandText = $"SELECT COUNT(*) FROM {table} WHERE Id=1";
        Assert.Equal(0, await cmd.ExecuteScalarAsync());
        tx.Rollback();
    }
}
