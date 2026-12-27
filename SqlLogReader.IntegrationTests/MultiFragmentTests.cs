using System.Text;
using SqlLogReader.Engine;
using SqlLogReader.SqlServer.Readers;
using Xunit;

namespace SqlLogReader.IntegrationTests;

public partial class ProcedureTests
{
    private static string MultiDefinition(string name, int version)
    {
        var text = new StringBuilder($"CREATE PROCEDURE {name} AS\nBEGIN\nSET NOCOUNT ON;\n");
        for (int i = 0; text.Length < 51100; i++)
            text.Append($"-- Version {version}, line {i:D5}, sample {version * 100000 + i:D6}\n");
        return text.ToString().PadRight(51140) + $"\nSELECT {version} AS VersionNumber;\nEND;".PadLeft(60);
    }

    [DemoFact("SQLLOG_CREATE_MULTI")]
    public async Task CreateMultiFragmentFixture()
    {
        var prefix = "Multi" + Guid.NewGuid().ToString("N")[..12];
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
        Assert.Matches("^Multi[0-9a-f]{12}$", prefix);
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
        var rows = await new TransactionLogReader().ReadAsync("localhost", "SqlLogReaderDemo", 10000,
            true, default, backupPath: path, filter: new(Operation: "DDL"), useVss: path == null);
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
            Assert.Equal(new[] { 8040, 8040, 8040, 8040, 8040, 8040, 2960 },
                fragments.Select(r => r.Modification!.NewBytes.Length));
        }
        Assert.Equal(new[] { Create(1), Alter(2), Alter(3), drop }, ops.Select(o => o.Sql));
        Assert.Equal(new[] { drop, Alter(1), Alter(2), Create(3) }, ops.Select(o => o.Undo));
        using var transaction = connection.BeginTransaction();
        cmd.Transaction = transaction;
        for (int i = 3; i >= 0; i--)
        {
            cmd.CommandText = ops[i].Undo;
            await cmd.ExecuteNonQueryAsync();
            cmd.CommandText = $"SELECT OBJECT_DEFINITION(OBJECT_ID(N'{name}'))";
            var restored = await cmd.ExecuteScalarAsync();
            if (i == 0) Assert.Equal(DBNull.Value, restored);
            else Assert.Equal(Create(i), restored);
        }
        transaction.Rollback();
    }
}
