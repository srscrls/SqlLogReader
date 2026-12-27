using SqlLogReader.Engine;
using SqlLogReader.SqlServer.Readers;
using Xunit;

namespace SqlLogReader.IntegrationTests;

public partial class ProcedureTests
{
    [DemoFact("SQLLOG_LOB_COPY")]
    public Task RecoverLargeProcedureFromUncompressedBackup() =>
        VerifyLargeAsync(Path.GetFileNameWithoutExtension(Environment.GetEnvironmentVariable("SQLLOG_DDL_TRN"))!,
            Environment.GetEnvironmentVariable("SQLLOG_LOB_COPY"));

    // Explicit opt-in: requests UAC and creates a temporary volume snapshot.
    [DemoFact("SQLLOG_VSS_PREFIX")]
    public Task RecoverLargeProcedureUsingVss() =>
        VerifyLargeAsync(Environment.GetEnvironmentVariable("SQLLOG_VSS_PREFIX")!, null);

    private async Task VerifyLargeAsync(string prefix, string? source)
    {
        Assert.Matches("^DdlTest[0-9a-f]{12}$", prefix);
        string name = Name(prefix, "Large");
        string Create(int v) => Definition(prefix, "Large", v).Replace("ALTER PROCEDURE", "CREATE PROCEDURE");
        string Alter(int v) => "ALTER" + Create(v)[6..];
        string drop = $"DROP PROCEDURE {name};";
        using var connection = Connect();
        await connection.OpenAsync();
        var rows = (await new TransactionLogReader().ReadAsync("localhost", "SqlLogReaderDemo",
            10000, true, default, backupPath: source, filter: new(Operation: "DDL"), useVss: source == null)).ToArray();
        using var query = connection.CreateCommand();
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
        output.WriteLine($"{source ?? "Live + VSS"}: all versions matched and all four undo steps verified.");
    }
}
