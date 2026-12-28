using System.Security.Cryptography;
using System.Text;
using SqlLogReader.Engine;
using SqlLogReader.SqlServer.Readers;
using Xunit;

namespace SqlLogReader.IntegrationTests;

public partial class ProcedureTests
{
    [DemoFact("SQLLOG_TREE_MODE")]
    public async Task TreeWriteWithoutInsert()
    {
        const string name = "TreeWriteH431";
        const string table = "[SqlLogReaderDemo].[dbo].[TreeWriteH431]";
        string? mode = Environment.GetEnvironmentVariable("SQLLOG_TREE_MODE");
        Assert.Contains(mode, new[] { "Raw", "Compressed", "VSS" });
        var from = SqlLogReader.Core.Models.LogFilter.ParseTime(Environment.GetEnvironmentVariable("SQLLOG_TREE_FROM")!);
        Assert.NotNull(from);
        using var db = Connect();
        await db.OpenAsync();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT CONVERT(nvarchar(260), SERVERPROPERTY('InstanceDefaultBackupPath'))";
        string folder = (string)(await cmd.ExecuteScalarAsync())!;
        string? path = mode == "VSS" ? null : Path.Combine(folder, name + (mode == "Raw" ? "Raw" : "") + ".trn");
        var rows = await new TransactionLogReader().ReadAsync("localhost", "SqlLogReaderDemo", 20000, true,
            default, backupPath: path, filter: new(Table: name, From: from, TransactionStatus: "Committed"),
            useVss: path == null);
        Assert.DoesNotContain(rows, r => r.CurrentImage != null || r.Operation == "LOP_INSERT_ROWS");
        output.WriteLine($"{rows.Count} entries, including {rows.Count(r => r.Context == "LCX_TEXT_TREE")} tree records");
        Assert.Equal(10, rows.Select(r => r.TransactionId).Distinct().Count());
        var changes = LogCommand.Group(RowDecoder.DecodeSample(rows)).Select(c => c.Row).ToArray();
        foreach (var r in changes) output.WriteLine($"{r.TransactionId} {r.Details} {r.CommandSql} {r.UndoSql}");
        Assert.Equal(10, changes.Length);
        var image = changes[9].Image!;
        // Three 24-byte roots, each pointing two levels down to leaf data.
        foreach (int start in new[] { 19, 43, 67 })
        {
            Assert.Equal(2, image[start + 2]);
            Assert.InRange(BitConverter.ToInt32(image, start + 12), 25999990, 26000000);
        }
        Assert.Equal($"DELETE FROM {table}\nWHERE [Id] = 1;", changes[9].CommandSql);
        Assert.Null(changes[9].UndoSql);
        Assert.All(changes.Take(9), c => Assert.Equal("Partial", c.DecodeStatus));

        // Independently calculate expected literals and full-value hashes.
        var states = new List<byte[]>[3];
        void Check(int index, string field, Encoding? encoding, string seed, int offset, byte[] equal, byte[] shrink, byte[] grow)
        {
            byte[] pattern = (encoding ?? Encoding.ASCII).GetBytes(seed);
            byte[] value = new byte[26000000];
            for (int i = 0; i < value.Length; i += pattern.Length) pattern.CopyTo(value, i);
            states[index] = [SHA256.HashData(value)];
            string Literal(byte[] data) => encoding == null ? "0x" + Convert.ToHexString(data)
                : "N'" + encoding.GetString(data).Replace("'", "''") + "'";
            int unit = field == "N" ? 2 : 1;
            void Patch(int step, int at, int count, byte[] replacement)
            {
                var r = changes[index * 3 + step];
                byte[] old = value.AsSpan(at * unit, count * unit).ToArray();
                string Sql(byte[] data, int size) =>
                    $"UPDATE {table}\nSET [{field}].WRITE({Literal(data)}, {at}, {size})\nWHERE [Id] = 1;";
                Assert.Equal(Sql(replacement, count), r.CommandSql);
                Assert.Equal(Sql(old, replacement.Length / unit), r.UndoSql);
                value = [.. value.AsSpan(0, at * unit), .. replacement, .. value.AsSpan((at + count) * unit)];
                states[index].Add(SHA256.HashData(value));
            }
            Patch(0, offset, 6, equal);
            Patch(1, 100, 10, shrink);
            Patch(2, 200, 3, grow);
        }
        Check(0, "V", Encoding.ASCII, "abcd", 8037, "X'YZQR"u8.ToArray(), "XY"u8.ToArray(), "XYZ123"u8.ToArray());
        Check(1, "N", Encoding.Unicode, "ABCD", 4017, Encoding.Unicode.GetBytes("α東XYZQ"),
            Encoding.Unicode.GetBytes("XY"), Encoding.Unicode.GetBytes("α東X123"));
        Check(2, "B", null, "1234", 8037, [0,255,128,39,1,2], [0,255], [255,128,0,1,2,3]);

        using var tx = db.BeginTransaction();
        cmd.Transaction = tx;
        cmd.CommandText = $"""
            INSERT {table} VALUES(1, REPLICATE(CAST('abcd' AS varchar(max)),6500000),
                REPLICATE(CAST(N'ABCD' AS nvarchar(max)),3250000),
                CONVERT(varbinary(max),REPLICATE(CAST('1234' AS varchar(max)),6500000)))
            """;
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        async Task Verify(string? sql, int step)
        {
            cmd.CommandText = sql;
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
            cmd.CommandText = $"SELECT HASHBYTES('SHA2_256',V),HASHBYTES('SHA2_256',N),HASHBYTES('SHA2_256',B) FROM {table} WHERE Id=1";
            using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            for (int i = 0; i < 3; i++)
                Assert.Equal(states[i][Math.Clamp(step - i * 3, 0, 3)], (byte[])reader[i]);
        }
        for (int i = 0; i < 9; i++) await Verify(changes[i].CommandSql, i + 1);
        for (int i = 8; i >= 0; i--) await Verify(changes[i].UndoSql, i);
        tx.Rollback();
    }
}
