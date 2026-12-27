using Microsoft.Data.SqlClient;
using SqlLogReader.Engine;
using SqlLogReader.SqlServer.Readers;
using Xunit;
using Xunit.Abstractions;

namespace SqlLogReader.IntegrationTests;

public partial class ProcedureTests(ITestOutputHelper output)
{
    private static readonly string[] Cases = ["Basic", "Unicode", "Logic", "Upsert", "OtherSchema", "Large", "Encrypted"];
    private static SqlConnection Connect() => new(new SqlConnectionStringBuilder
    {
        DataSource = "localhost", InitialCatalog = "SqlLogReaderDemo", IntegratedSecurity = true,
        TrustServerCertificate = true
    }.ConnectionString);

    private static string Name(string prefix, string kind) =>
        $"[{(kind == "OtherSchema" ? prefix : "dbo")}].[{prefix}_{kind}]";

    private static string Definition(string prefix, string kind, int version)
    {
        string verb = kind == "Upsert" ? "CREATE OR ALTER" : version == 1 ? "CREATE" : "ALTER";
        var start = $"{verb} PROCEDURE {Name(prefix, kind)}";
        return kind switch
        {
            "Unicode" => $"{start}\nAS\n-- Καλημέρα\nSELECT N'東京 🌍 {version}' AS Greeting;",
            "Logic" => $"{start} @n int = 4, @total int = NULL OUTPUT\nAS\nBEGIN\n" +
                $"  /* version {version} */\n  SET NOCOUNT ON;\n  ;WITH x AS (SELECT @n AS n UNION ALL SELECT 3)\n" +
                $"  SELECT @total = SUM(CASE WHEN n > 2 THEN n * {version} ELSE 0 END) FROM x;\n  SELECT @total AS Result;\nEND;",
            "Large" => $"{start} AS SELECT {version} AS Code; /*{new string((char)('A' + version), 11500)}*/",
            "Encrypted" => $"{start} WITH ENCRYPTION AS SELECT {version} AS Code;",
            _ => $"{start} AS SELECT {version} AS Code;"
        };
    }

    private sealed class DemoFactAttribute : FactAttribute
    {
        public DemoFactAttribute(string variable)
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable)))
                Skip = $"Opt-in localhost SqlLogReaderDemo test. Set {variable}.";
        }
    }

    [DemoFact("SQLLOG_DDL_TRN")]
    public async Task RecoverProceduresFromLiveLogAndBackup()
    {
        var path = Environment.GetEnvironmentVariable("SQLLOG_DDL_TRN")!;
        var prefix = Path.GetFileNameWithoutExtension(path);
        Assert.Matches("^DdlTest[0-9a-f]{12}$", prefix);
        foreach (string? source in new string?[] { null, path })
        {
            var rows = await new TransactionLogReader().ReadAsync("localhost", "SqlLogReaderDemo", 10000,
                true, default, backupPath: source, filter: new(Operation: "DDL"));
            var ddl = DdlDecoder.Decode(rows);
            output.WriteLine($"{source ?? "Live"}: {rows.Count} catalog records, {ddl.Length} DDL operations");
            using var connection = Connect();
            await connection.OpenAsync();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"CREATE SCHEMA [{prefix}]";
            await command.ExecuteNonQueryAsync();
            foreach (var kind in Cases)
            {
                var name = Name(prefix, kind);
                var operations = ddl.Where(o => o.ObjectName == name).ToArray();
                output.WriteLine($"{kind}: {string.Join(", ", operations.Select(o => o.Action + " " + o.Recovery))}");
                Assert.Equal(new[] { "CREATE", "ALTER", "ALTER", "DROP" }, operations.Select(o => o.Action));
                Assert.Equal(4, operations.Select(o => o.Row.TransactionId).Distinct().Count());
                Assert.All(operations, o => Assert.Equal("Committed", o.Row.TransactionStatus));
                var isolated = Assert.Single(DdlDecoder.Decode(rows.Where(r =>
                    r.TransactionId == operations[3].Row.TransactionId)));
                Assert.Equal("DROP", isolated.Action);
                if (kind == "Encrypted" || (kind == "Large" && source == null))
                {
                    Assert.All(operations, o => Assert.Equal(kind == "Large" ? "Incomplete LOB" : "Encrypted or unsupported", o.Recovery));
                    if (kind == "Large")
                    {
                        // Check the limit on each source rather than inferring it from a parser failure.
                        var first = operations[0].Row;
                        Assert.Equal(8040, System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(first.Image!.AsSpan(44)));
                        Assert.Contains(rows, r => r.TransactionId == first.TransactionId &&
                            r.Context == "LCX_TEXT_MIX" && r.Modification?.NewBytes.Length == 8000);
                    }
                    Assert.Null(isolated.Undo);
                    Assert.Null(operations[0].Sql);
                    Assert.Equal($"DROP PROCEDURE {name};", operations[0].Undo);
                    Assert.Equal($"DROP PROCEDURE {name};", isolated.Sql);
                    Assert.All(operations.Skip(1).Take(2), o => { Assert.Null(o.Sql); Assert.Null(o.Undo); });
                    continue;
                }
                string Create(int version) => Definition(prefix, kind, version)
                    .Replace("CREATE OR ALTER", "CREATE  ").Replace("ALTER PROCEDURE", "CREATE PROCEDURE");
                string Alter(int version) => "ALTER" + Create(version)[6..];
                string drop = $"DROP PROCEDURE {name};";
                Assert.Equal(new[] { Create(1), Alter(2), Alter(3), drop }, operations.Select(o => o.Sql));
                Assert.Equal(new[] { drop, Alter(1), Alter(2), Create(3) }, operations.Select(o => o.Undo));
                if (kind == "Large") Assert.Null(isolated.Undo);
                else Assert.Equal(Create(3), isolated.Undo);

                // Execute only after exact comparison against these generated test definitions.
                for (int i = 3; i >= 0; i--)
                {
                    command.CommandText = operations[i].Undo;
                    await command.ExecuteNonQueryAsync();
                    command.CommandText = $"SELECT OBJECT_DEFINITION(OBJECT_ID(N'{name}'))";
                    var restored = await command.ExecuteScalarAsync();
                    if (i > 0) Assert.Equal(Create(i), restored);
                    else Assert.Equal(DBNull.Value, restored);
                }
            }
            transaction.Rollback();
        }
    }

    // Opt in once to create a reusable copy-only backup. Each DDL command autocommits.
    [DemoFact("SQLLOG_CREATE_DDL_FIXTURE")]
    public async Task CreateProcedureBackup()
    {
        Assert.Equal("1", Environment.GetEnvironmentVariable("SQLLOG_CREATE_DDL_FIXTURE"));
        using var connection = Connect();
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        var prefix = "DdlTest" + Guid.NewGuid().ToString("N")[..12];
        command.CommandText = $"CREATE SCHEMA [{prefix}]";
        await command.ExecuteNonQueryAsync();
        try
        {
            foreach (var kind in Cases)
            {
                command.CommandText = Definition(prefix, kind, 1);
                await command.ExecuteNonQueryAsync();
                try
                {
                    for (int version = 2; version <= 3; version++)
                    {
                        command.CommandText = Definition(prefix, kind, version);
                        await command.ExecuteNonQueryAsync();
                    }
                }
                finally
                {
                    command.CommandText = $"DROP PROCEDURE {Name(prefix, kind)}";
                    await command.ExecuteNonQueryAsync();
                }
            }
        }
        finally
        {
            command.CommandText = $"DROP SCHEMA [{prefix}]";
            await command.ExecuteNonQueryAsync();
        }
        command.CommandText = "SELECT CONVERT(nvarchar(260), SERVERPROPERTY('InstanceDefaultBackupPath'))";
        var path = Path.Combine((string)(await command.ExecuteScalarAsync())!, prefix + ".trn");
        command.CommandText = "BACKUP LOG SqlLogReaderDemo TO DISK=@path WITH COPY_ONLY, CHECKSUM, COMPRESSION";
        command.Parameters.AddWithValue("@path", path);
        await command.ExecuteNonQueryAsync();
        output.WriteLine($"SQLLOG_DDL_TRN={path}");
    }
}
