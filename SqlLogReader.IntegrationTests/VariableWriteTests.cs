using System.Text;
using SqlLogReader.Engine;
using SqlLogReader.SqlServer.Readers;
using Xunit;

namespace SqlLogReader.IntegrationTests;

public partial class ProcedureTests
{
    [DemoFact("SQLLOG_RESIZE_MODE")]
    public async Task VariableWriteWithoutInsert()
    {
        const string name = "ResizeF429";
        const string table = "[SqlLogReaderDemo].[dbo].[ResizeF429]";
        string? mode = Environment.GetEnvironmentVariable("SQLLOG_RESIZE_MODE");
        Assert.Contains(mode, new[] { "Raw", "Compressed", "VSS" });
        var from = SqlLogReader.Core.Models.LogFilter.ParseTime(Environment.GetEnvironmentVariable("SQLLOG_RESIZE_FROM")!);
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
        Assert.DoesNotContain(rows, r => r.CurrentImage != null ||
            (r.Operation == "LOP_INSERT_ROWS" && r.Context != "LCX_TEXT_MIX"));
        Assert.Equal(7, rows.Select(r => r.TransactionId).Distinct().Count());
        var changes = LogCommand.Group(RowDecoder.DecodeSample(rows)).Select(c => c.Row).ToArray();
        foreach (var r in changes) output.WriteLine($"{r.Operation} {r.Details} {r.CommandSql} {r.UndoSql}");
        Assert.Equal(7, changes.Length);
        foreach (var change in changes.Take(6))
        {
            Assert.Equal("Partial", change.DecodeStatus);
            var fragments = rows.Where(r => r.TransactionId == change.TransactionId &&
                r.Context == "LCX_TEXT_MIX" && (r.IsUpdate || r.Operation is "LOP_INSERT_ROWS" or "LOP_DELETE_ROWS")).ToArray();
            Assert.NotEmpty(fragments);
            foreach (var missing in fragments)
            {
                var incomplete = RowDecoder.DecodeSample(rows.Where(r => r.Lsn != missing.Lsn).ToArray());
                var skipped = Assert.Single(incomplete, r => r.Lsn == change.Lsn);
                Assert.Null(skipped.CommandSql);
                Assert.Null(skipped.UndoSql);
            }
        }
        Assert.Equal($"DELETE FROM {table}\nWHERE [Id] = 1;", changes[6].CommandSql);
        Assert.Null(changes[6].UndoSql);

        static string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text, count));
        string v = Repeat("abcd", 5000), n = Repeat("ABCD", 2500);
        byte[] b = Encoding.ASCII.GetBytes(Repeat("1234", 5000));
        var states = new List<(string V, string N, byte[] B)> { (v, n, b) };
        void Check(string column, int offset, int count, int length, string oldLiteral, string newLiteral)
        {
            var r = changes[states.Count - 1];
            string Sql(string literal, int size) =>
                $"UPDATE {table}\nSET [{column}].WRITE({literal}, {offset}, {size})\nWHERE [Id] = 1;";
            Assert.Equal(Sql(newLiteral, count), r.CommandSql);
            Assert.Equal(Sql(oldLiteral, length), r.UndoSql);
            states.Add((v, n, b));
        }
        void TextChange(string column, int offset, int count, string replacement)
        {
            string source = column == "V" ? v : n;
            string next = source.Remove(offset, count).Insert(offset, replacement);
            if (column == "V") v = next;
            else n = next;
            static string Literal(string text) => "N'" + text.Replace("'", "''") + "'";
            Check(column, offset, count, replacement.Length, Literal(source.Substring(offset, count)), Literal(replacement));
        }
        void BinaryChange(int offset, int count, byte[] replacement)
        {
            string oldLiteral = "0x" + Convert.ToHexString(b, offset, count);
            b = [.. b[..offset], .. replacement, .. b[(offset + count)..]];
            Check("B", offset, count, replacement.Length, oldLiteral, "0x" + Convert.ToHexString(replacement));
        }
        TextChange("V", 8038, 3, "XY'ZY6789");
        TextChange("V", 18002, 10, "QR");
        TextChange("N", 3941, 3, "α東XYZ1234");
        TextChange("N", 4017, 10, "QR");
        BinaryChange(17000, 3, Convert.FromHexString("00FF8023456789"));
        BinaryChange(8036, 10, [0, 255]);

        using var tx = db.BeginTransaction();
        cmd.Transaction = tx;
        cmd.CommandText = $"INSERT {table} VALUES(1,@v,@n,@b)";
        cmd.Parameters.AddWithValue("@v", states[0].V);
        cmd.Parameters.AddWithValue("@n", states[0].N);
        cmd.Parameters.Add("@b", System.Data.SqlDbType.VarBinary, -1).Value = states[0].B;
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        cmd.Parameters.Clear();
        async Task Verify(string? sql, int step)
        {
            cmd.CommandText = sql;
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
            cmd.CommandText = $"SELECT V,N,B FROM {table} WHERE Id=1";
            using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(states[step].V, reader.GetString(0));
            Assert.Equal(states[step].N, reader.GetString(1));
            Assert.Equal(states[step].B, (byte[])reader[2]);
        }
        for (int i = 0; i < 6; i++) await Verify(changes[i].CommandSql, i + 1);
        for (int i = 5; i >= 0; i--) await Verify(changes[i].UndoSql, i);
        tx.Rollback();
    }
}
