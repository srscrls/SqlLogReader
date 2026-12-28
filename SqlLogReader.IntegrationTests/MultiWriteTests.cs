using System.Text;
using SqlLogReader.Engine;
using SqlLogReader.SqlServer.Readers;
using Xunit;

namespace SqlLogReader.IntegrationTests;

public partial class ProcedureTests
{
    [DemoFact("SQLLOG_MULTI_MODE")]
    public async Task MultiFragmentWriteWithoutInsert()
    {
        const string name = "MultiWriteE428";
        const string table = "[SqlLogReaderDemo].[dbo].[MultiWriteE428]";
        string? mode = Environment.GetEnvironmentVariable("SQLLOG_MULTI_MODE");
        Assert.Contains(mode, new[] { "Raw", "Compressed", "VSS" });
        var from = SqlLogReader.Core.Models.LogFilter.ParseTime(Environment.GetEnvironmentVariable("SQLLOG_MULTI_FROM")!);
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
        Assert.Equal(4, rows.Select(r => r.TransactionId).Distinct().Count());
        var changes = LogCommand.Group(RowDecoder.DecodeSample(rows)).Select(c => c.Row).ToArray();
        Assert.Equal(4, changes.Length);
        foreach (var change in changes.Take(3))
        {
            output.WriteLine(change.Details!);
            Assert.Equal("Partial", change.DecodeStatus);
            var parts = rows.Where(r => r.TransactionId == change.TransactionId && r.Context == "LCX_TEXT_MIX").ToArray();
            Assert.Equal(3, parts.Select(p => (p.PageId, p.SlotId)).Distinct().Count());
            // A row limit or missing patch must not generate SQL for just the surviving suffix.
            foreach (var part in parts)
            {
                var incomplete = RowDecoder.DecodeSample(rows.Where(r => r != part).ToArray());
                var failed = Assert.Single(incomplete, r => r.Lsn == change.Lsn);
                Assert.Null(failed.CommandSql);
                Assert.Null(failed.UndoSql);
            }
        }

        static string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text, count));
        string v = Repeat("abcd", 5000), n = Repeat("ABCD", 2500);
        byte[] b = Encoding.ASCII.GetBytes(Repeat("1234", 5000));
        string vp = Repeat("Z'XY", 2100), np = Repeat("α東", 2100);
        byte[] bp = [0, 255, 128, .. Encoding.ASCII.GetBytes(new string('Q', 8397))];
        string Write(string column, string literal, int offset, int length) =>
            $"UPDATE {table}\nSET [{column}].WRITE({literal}, {offset}, {length})\nWHERE [Id] = 1;";
        static string Text(string s) => "N'" + s.Replace("'", "''") + "'";
        Assert.Equal(Write("V", Text(vp), 7891, 8400), changes[0].CommandSql);
        Assert.Equal(Write("V", Text(v.Substring(7891, 8400)), 7891, 8400), changes[0].UndoSql);
        Assert.Equal(Write("N", Text(np), 3921, 4200), changes[1].CommandSql);
        Assert.Equal(Write("N", Text(n.Substring(3921, 4200)), 3921, 4200), changes[1].UndoSql);
        Assert.Equal(Write("B", "0x" + Convert.ToHexString(bp), 7801, 8400), changes[2].CommandSql);
        Assert.Equal(Write("B", "0x" + Convert.ToHexString(b, 7801, 8400), 7801, 8400), changes[2].UndoSql);
        Assert.Equal($"DELETE FROM {table}\nWHERE [Id] = 1;", changes[3].CommandSql);
        Assert.Null(changes[3].UndoSql);

        using var tx = db.BeginTransaction();
        cmd.Transaction = tx;
        cmd.CommandText = $"INSERT {table} VALUES(1,@v,@n,@b)";
        cmd.Parameters.AddWithValue("@v", v);
        cmd.Parameters.AddWithValue("@n", n);
        cmd.Parameters.Add("@b", System.Data.SqlDbType.VarBinary, -1).Value = b;
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        cmd.Parameters.Clear();
        string v2 = v.Remove(7891, vp.Length).Insert(7891, vp);
        string n2 = n.Remove(3921, np.Length).Insert(3921, np);
        var b2 = b.ToArray();
        bp.CopyTo(b2, 7801);
        async Task Verify(string? sql, string expectedV, string expectedN, byte[] expectedB)
        {
            cmd.CommandText = sql;
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
            cmd.CommandText = $"SELECT V,N,B FROM {table} WHERE Id=1";
            using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(expectedV, reader.GetString(0));
            Assert.Equal(expectedN, reader.GetString(1));
            Assert.Equal(expectedB, (byte[])reader[2]);
        }
        await Verify(changes[0].CommandSql, v2, n, b);
        await Verify(changes[1].CommandSql, v2, n2, b);
        await Verify(changes[2].CommandSql, v2, n2, b2);
        await Verify(changes[2].UndoSql, v2, n2, b);
        await Verify(changes[1].UndoSql, v2, n, b);
        await Verify(changes[0].UndoSql, v, n, b);
        tx.Rollback();
    }
}
