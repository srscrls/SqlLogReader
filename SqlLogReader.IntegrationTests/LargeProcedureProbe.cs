using System.Runtime.InteropServices;
using SqlLogReader.Engine;
using SqlLogReader.SqlServer.Readers;
using Xunit;

namespace SqlLogReader.IntegrationTests;

public partial class ProcedureTests
{
    // Diagnostic only for our small, trusted SQL Server 2025 fixtures. This is
    // not a media parser. Never execute extracted text without exact comparison.
    [DemoFact("SQLLOG_LOB_COPY")]
    public async Task RecoverLargeProcedureUsingMatchingMedia()
    {
        var compressed = Environment.GetEnvironmentVariable("SQLLOG_DDL_TRN")!;
        var copy = Environment.GetEnvironmentVariable("SQLLOG_LOB_COPY")!;
        var prefix = Path.GetFileNameWithoutExtension(compressed);
        await VerifyLargeAsync(prefix, null, copy);
        await VerifyLargeAsync(prefix, copy, copy);
        await VerifyLargeAsync(prefix, compressed, compressed, expand: true);
    }

    // Input is the three 8116-byte records extracted from the demo VSS
    // snapshot in LSN order. No snapshot or administrator access needed here.
    [DemoFact("SQLLOG_VSS_RECORDS")]
    public async Task RecoverLargeProcedureUsingSnapshotRecords()
    {
        var path = Environment.GetEnvironmentVariable("SQLLOG_VSS_RECORDS")!;
        Assert.Equal(3 * 8116, new FileInfo(path).Length);
        await VerifyLargeAsync("DdlTest717810b3f872", null, path, liveLabel: "Live + VSS");
    }

    private async Task VerifyLargeAsync(string prefix, string? source, string mediaPath,
        bool expand = false, string liveLabel = "Live + copy")
    {
        Assert.Matches("^DdlTest[0-9a-f]{12}$", prefix);
        string name = Name(prefix, "Large");
        string Create(int v) => Definition(prefix, "Large", v).Replace("ALTER PROCEDURE", "CREATE PROCEDURE");
        string Alter(int v) => "ALTER" + Create(v)[6..];
        string drop = $"DROP PROCEDURE {name};";
        using var connection = Connect();
        await connection.OpenAsync();
        var rows = (await new TransactionLogReader().ReadAsync("localhost", "SqlLogReaderDemo",
            10000, true, default, backupPath: source, filter: new(Operation: "DDL"))).ToArray();
        var original = DdlDecoder.Decode(rows).Where(o => o.ObjectName == name).ToArray();
        Assert.Equal(4, original.Length);
        Assert.All(original, o => Assert.Equal("Incomplete LOB", o.Recovery));
        byte[] media = File.ReadAllBytes(mediaPath);
        if (expand) media = ExpandFixture(media);
        using var query = connection.CreateCommand();
        string function = source == null ? "sys.fn_dblog(NULL,NULL)" :
            "sys.fn_dump_dblog(NULL,NULL,N'DISK',1,@path," + string.Join(",", Enumerable.Repeat("DEFAULT", 63)) + ")";
        if (source != null) query.Parameters.AddWithValue("@path", source);
        query.CommandText = $"SELECT [Current LSN],[Log Record] FROM {function} " +
            "WHERE [Context]='LCX_TEXT_MIX' AND [Log Record Length]=8116 AND DATALENGTH([RowLog Contents 1])=8000";
        query.CommandTimeout = 180;
        var headers = new Dictionary<string, byte[]>();
        using (var reader = await query.ExecuteReaderAsync())
            while (await reader.ReadAsync()) headers.Add(reader.GetString(0), (byte[])reader[1]);

        foreach (var op in original.Take(3))
        {
            var row = Assert.Single(rows, r => r.TransactionId == op.Row.TransactionId &&
                r.Catalog == "sysobjvalues" && r.Modification?.NewBytes.Length == 8000);
            var header = headers[row.Lsn];
            Assert.Equal(8000, header.Length);
            // Sector markers replace a byte every 512 bytes on this media.
            // Use SQL Server's restored prefix and reject tails with a marker.
            var key = header[..128];
            int start = media.AsSpan().IndexOf(key);
            Assert.True(start >= 0);
            var differences = Enumerable.Range(0, header.Length)
                .Where(j => header[j] != media[start + j]).ToArray();
            Assert.NotEmpty(differences);
            int phase = differences[0];
            Assert.InRange(phase, 0, 511);
            Assert.All(differences, j => Assert.Equal(phase, j % 512));
            Assert.DoesNotContain(Enumerable.Range(8076, 40), j => j % 512 == phase);
            Assert.Equal(row.Modification!.NewBytes[..7924], header[76..]);
            Assert.All(Enumerable.Range(8000, 76), j => Assert.Equal(row.Modification.NewBytes[j - 76], media[start + j]));
            byte[] payload = [..row.Modification.NewBytes, ..media.AsSpan(start + 8076, 40)];
            rows[Array.IndexOf(rows, row)] = row with { Modification = row.Modification with { NewBytes = payload } };
        }
        var recovered = DdlDecoder.Decode(rows).Where(o => o.ObjectName == name).ToArray();
        Assert.Equal(new[] { Create(1), Alter(2), Alter(3), drop }, recovered.Select(o => o.Sql));
        Assert.Equal(new[] { drop, Alter(1), Alter(2), Create(3) }, recovered.Select(o => o.Undo));
        using var transaction = connection.BeginTransaction();
        query.Transaction = transaction;
        query.Parameters.Clear();
        for (int i = 3; i >= 0; i--)
        {
            query.CommandText = recovered[i].Undo;
            await query.ExecuteNonQueryAsync();
            query.CommandText = $"SELECT OBJECT_DEFINITION(OBJECT_ID(N'{name}'))";
            var restored = await query.ExecuteScalarAsync();
            if (i == 0) Assert.Equal(DBNull.Value, restored);
            else Assert.Equal(Create(i), restored);
        }
        transaction.Rollback();
        output.WriteLine($"{source ?? liveLabel}: all versions matched and all four undo steps verified.");
    }

    [DllImport("ntdll.dll")]
    private static extern int RtlDecompressBufferEx(ushort format, byte[] destination, int capacity,
        byte[] source, int size, out int written, byte[] workspace);

    // Locate individual XPRESS Huffman blocks. For these fixtures, verify
    // the resulting text against the complete original before use.
    private static byte[] ExpandFixture(byte[] file)
    {
        using var result = new MemoryStream();
        byte[] buffer = new byte[65536], workspace = new byte[1048576];
        for (int i = 0; i <= file.Length - 28; i++)
        {
            if (file[i] != 0x21 || file[i + 1] != 0x80) continue;
            int size = BitConverter.ToUInt16(file, i + 2);
            if (size < 256 || size > file.Length - i - 28) continue;
            var block = file.AsSpan(i + 28, size).ToArray();
            if (RtlDecompressBufferEx(4, buffer, buffer.Length, block, size, out int written, workspace) != 0)
                continue;
            result.Write(buffer, 0, written);
            i += size + 27;
        }
        return result.ToArray();
    }
}
