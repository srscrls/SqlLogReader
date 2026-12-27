using System.Text;
using SqlLogReader.Engine;
using SqlLogReader.SqlServer.Readers;
using Xunit;

namespace SqlLogReader.IntegrationTests;

public partial class ProcedureTests
{
    private static string MultiDefinition(string name, int version)
    {
        int size = name.Contains("[Deep", StringComparison.Ordinal) ? 21 * 1024 * 1024 : 51200;
        var text = new StringBuilder($"CREATE PROCEDURE {name} AS\nBEGIN\nSET NOCOUNT ON;\n");
        for (int i = 0; text.Length < size - 100; i++)
            text.Append($"-- Version {version}, line {i:D5}, sample {version * 100000 + i:D6}\n");
        return text.ToString().PadRight(size - 60) + $"\nSELECT {version} AS VersionNumber;\nEND;".PadLeft(60);
    }

    [DemoFact("SQLLOG_CREATE_MULTI")]
    public async Task CreateMultiFragmentFixture()
    {
        var kind = Environment.GetEnvironmentVariable("SQLLOG_CREATE_MULTI") == "Deep" ? "Deep" : "Multi";
        var prefix = kind + Guid.NewGuid().ToString("N")[..12];
        string name = Name(prefix, "Proc");
        using var connection = Connect();
        await connection.OpenAsync();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = MultiDefinition(name, 1);
        await cmd.ExecuteNonQueryAsync();
        try
        {
            for (int i = 2; i <= 3; i++)
            {
                cmd.CommandText = "ALTER" + MultiDefinition(name, i)[6..];
                await cmd.ExecuteNonQueryAsync();
            }
        }
        finally
        {
            cmd.CommandText = $"DROP PROCEDURE {name};";
            await cmd.ExecuteNonQueryAsync();
        }
        cmd.CommandText = "SELECT CONVERT(nvarchar(260), SERVERPROPERTY('InstanceDefaultBackupPath'))";
        string folder = (string)(await cmd.ExecuteScalarAsync())!;
        foreach (var mode in new[] { "COMPRESSION", "NO_COMPRESSION" })
        {
            cmd.CommandText = $"BACKUP LOG SqlLogReaderDemo TO DISK=@path WITH COPY_ONLY, CHECKSUM, {mode}";
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("@path", Path.Combine(folder, $"{prefix}_{mode}.trn"));
            await cmd.ExecuteNonQueryAsync();
        }
        output.WriteLine(prefix);
    }

    [DemoFact("SQLLOG_MULTI")]
    public async Task VerifyMultiFragmentProcedure()
    {
        var prefix = Environment.GetEnvironmentVariable("SQLLOG_MULTI")!;
        Assert.Matches("^(Multi|Deep)[0-9a-f]{12}$", prefix);
        string name = Name(prefix, "Proc");
        string Create(int v) => MultiDefinition(name, v);
        string Alter(int v) => "ALTER" + Create(v)[6..];
        string drop = $"DROP PROCEDURE {name};";
        using var connection = Connect();
        await connection.OpenAsync();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT CONVERT(nvarchar(260), SERVERPROPERTY('InstanceDefaultBackupPath'))";
        string folder = (string)(await cmd.ExecuteScalarAsync())!;
        var mode = Environment.GetEnvironmentVariable("SQLLOG_MULTI_MODE") ?? "COMPRESSION";
        Assert.Contains(mode, new[] { "VSS", "COMPRESSION", "NO_COMPRESSION" });
        string? path = mode == "VSS" ? null : Path.Combine(folder, $"{prefix}_{mode}.trn");
        bool deep = prefix.StartsWith("Deep", StringComparison.Ordinal);
        var from = deep ? SqlLogReader.Core.Models.LogFilter.ParseTime(
            Environment.GetEnvironmentVariable("SQLLOG_MULTI_FROM") ?? "") : null;
        var rows = await new TransactionLogReader().ReadAsync("localhost", "SqlLogReaderDemo", deep ? 100000 : 10000,
            true, default, backupPath: path, filter: new(Operation: "DDL", From: from, Until: from?.AddMinutes(1)), useVss: path == null);
        var ops = DdlDecoder.Decode(rows).Where(o => o.ObjectName == name).ToArray();
        foreach (var op in ops)
            output.WriteLine($"{op.Row.TransactionId} {op.Action} {op.Recovery} SQL={op.Sql?.Length} undo={op.Undo?.Length}");
        Assert.Equal(4, ops.Select(o => o.Row.TransactionId).Distinct().Count());
        Assert.All(ops, op => Assert.Equal("Committed", op.Row.TransactionStatus));
        foreach (var op in ops.Take(3))
        {
            var fragments = rows.Where(r => r.TransactionId == op.Row.TransactionId &&
                r.Context == "LCX_TEXT_MIX" && r.Catalog == "sysobjvalues" &&
                r.Modification is { Offset: 14, NewBytes.Length: > 0 });
            output.WriteLine($"Fragment sizes: {string.Join(", ", fragments.GroupBy(r => r.Modification!.NewBytes.Length).Select(g => $"{g.Key} x {g.Count()}"))}");
            if (deep)
            {
                var root = Assert.Single(rows, r => r.TransactionId == op.Row.TransactionId &&
                    r.Operation == "LOP_INSERT_ROWS" && r.Catalog == "sysobjvalues" &&
                    r.Image is { } image && SqlLogReader.Core.Models.ModuleFragments.IsDefinition(image));
                Assert.Equal(2, root.Image![34]);
            }
            int bytes = Create(1).Length;
            Assert.Equal(Enumerable.Repeat(8040, bytes / 8040).Append(bytes % 8040),
                fragments.Select(r => r.Modification!.NewBytes.Length));
        }
        Assert.Equal(new[] { Create(1), Alter(2), Alter(3), drop }, ops.Select(o => o.Sql));
        Assert.Equal(new[] { drop, Alter(1), Alter(2), Create(3) }, ops.Select(o => o.Undo));
        using var transaction = connection.BeginTransaction();
        cmd.Transaction = transaction;
        cmd.CommandTimeout = 180;
        for (int i = 3; i >= 0; i--)
        {
            cmd.CommandText = ops[i].Undo;
            await cmd.ExecuteNonQueryAsync();
            cmd.CommandText = $"SELECT OBJECT_DEFINITION(OBJECT_ID(N'{name}'))";
            // Avoid repeated asynchronous buffering of a multi-megabyte nvarchar(max).
            var restored = cmd.ExecuteScalar();
            if (i == 0) Assert.Equal(DBNull.Value, restored);
            else Assert.Equal(Create(i), restored);
        }
        transaction.Rollback();
    }
}
