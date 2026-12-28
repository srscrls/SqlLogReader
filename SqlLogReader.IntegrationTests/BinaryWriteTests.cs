using SqlLogReader.Engine;
using SqlLogReader.SqlServer.Readers;
using Xunit;

namespace SqlLogReader.IntegrationTests;

public partial class ProcedureTests
{
    [DemoFact("SQLLOG_BINARY_MODE")]
    public async Task BinaryWriteWithoutInsert()
    {
        const string name = "BinaryWriteD427";
        const string table = "[SqlLogReaderDemo].[dbo].[BinaryWriteD427]";
        string? mode = Environment.GetEnvironmentVariable("SQLLOG_BINARY_MODE");
        Assert.Contains(mode, new[] { "Raw", "Compressed", "VSS" });
        var from = SqlLogReader.Core.Models.LogFilter.ParseTime(Environment.GetEnvironmentVariable("SQLLOG_BINARY_FROM")!);
        Assert.NotNull(from);
        using var db = Connect();
        await db.OpenAsync();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT CONVERT(nvarchar(260), SERVERPROPERTY('InstanceDefaultBackupPath'))";
        string folder = (string)(await cmd.ExecuteScalarAsync())!;
        string? path = mode == "VSS" ? null : Path.Combine(folder, name + (mode == "Raw" ? "Raw" : "") + ".trn");
        var rows = await new TransactionLogReader().ReadAsync("localhost", "SqlLogReaderDemo", 1000, true,
            default, backupPath: path, filter: new(Table: name, From: from, TransactionStatus: "Committed"),
            useVss: path == null);
        Assert.DoesNotContain(rows, r => r.Operation == "LOP_INSERT_ROWS" || r.CurrentImage != null);
        Assert.Equal(3, rows.Select(r => r.TransactionId).Distinct().Count());
        var decoded = RowDecoder.DecodeSample(rows);
        foreach (var r in decoded)
            output.WriteLine($"{r.TransactionId} {r.Operation} {r.Context} {r.Modification?.Size} {r.Details?[..Math.Min(120,r.Details.Length)]}");
        var changes = LogCommand.Group(decoded).Select(c => c.Row).ToArray();
        Assert.Equal(3, changes.Length);
        byte[] initial = System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("ABCD", 5000)));
        byte[] first = initial.ToArray();
        Convert.FromHexString("00FF80270D0A").CopyTo(first, 8301);
        byte[] second = first.ToArray();
        Array.Fill(second, (byte)'Z', 0, 8040);
        string Write(byte[] value, int offset, int count) =>
            $"UPDATE {table}\nSET [Payload].WRITE(0x{Convert.ToHexString(value, offset, count)}, {offset}, {count})\nWHERE [Id] = 1;";
        Assert.Equal(Write(first, 8301, 6), changes[0].CommandSql);
        Assert.Equal(Write(initial, 8301, 6), changes[0].UndoSql);
        Assert.Equal(Write(second, 0, 8040), changes[1].CommandSql);
        Assert.Equal(Write(first, 0, 8040), changes[1].UndoSql);
        Assert.Equal($"DELETE FROM {table}\nWHERE [Id] = 1;", changes[2].CommandSql);
        Assert.Null(changes[2].UndoSql);

        using var tx = db.BeginTransaction();
        cmd.Transaction = tx;
        cmd.CommandText = $"INSERT {table} VALUES(1,@data)";
        cmd.Parameters.Add("@data", System.Data.SqlDbType.VarBinary, -1).Value = initial;
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        cmd.Parameters.Clear();
        async Task Verify(string? sql, byte[] expected)
        {
            cmd.CommandText = sql;
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
            cmd.CommandText = $"SELECT Payload FROM {table} WHERE Id=1";
            Assert.Equal(expected, (byte[])(await cmd.ExecuteScalarAsync())!);
        }
        await Verify(changes[0].CommandSql, first);
        await Verify(changes[1].CommandSql, second);
        await Verify(changes[1].UndoSql, first);
        await Verify(changes[0].UndoSql, initial);
        tx.Rollback();
    }
}
