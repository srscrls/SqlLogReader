using SqlLogReader.SqlServer.Readers;
using Microsoft.Data.SqlClient;
using SqlLogReader.Engine;
using Xunit;

namespace SqlLogReader.IntegrationTests;

public class ReaderTests
{
    private sealed class SqlFactAttribute : FactAttribute
    {
        public SqlFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SQLLOG_SERVER")) ||
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SQLLOG_DATABASE")))
                Skip = "Set SQLLOG_SERVER and SQLLOG_DATABASE to a test instance and database.";
        }
    }

    private static SqlConnection TestConnection()
    {
        var settings = new SqlConnectionStringBuilder
        {
            DataSource = Environment.GetEnvironmentVariable("SQLLOG_SERVER"),
            InitialCatalog = Environment.GetEnvironmentVariable("SQLLOG_DATABASE"),
            IntegratedSecurity = true,
            TrustServerCertificate = Environment.GetEnvironmentVariable("SQLLOG_TRUST_CERT") == "1"
        };
        return new SqlConnection(settings.ConnectionString);
    }

    [SqlFact]
    public async Task ReplaysSeparatedChangesInBothDirections()
    {
        await VerifySeparatedChanges("LCX_CLUSTERED");
        await VerifySeparatedChanges("LCX_HEAP");
    }

    private static async Task VerifySeparatedChanges(string context)
    {
        await using var connection = TestConnection();
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        string name = "ColumnProbe" + Guid.NewGuid().ToString("N");
        command.CommandText = $"""
            CREATE TABLE dbo.[{name}] (Id int {(context == "LCX_CLUSTERED" ? "PRIMARY KEY" : "NOT NULL")}, A int, B bigint, C bigint, D bigint,
                E bigint, F int, G varchar(100), H varchar(100), I varchar(100));
            INSERT dbo.[{name}] VALUES (1,100,0,0,0,0,200,'Carlos',REPLICATE('x',60),'Fred');
            UPDATE dbo.[{name}] SET A=110,F=210;
            UPDATE dbo.[{name}] SET A=111;
            UPDATE dbo.[{name}] SET G='Hari',I='Frank';
            UPDATE dbo.[{name}] SET A=500,F=700,I='XYZ';
            """;
        await command.ExecuteNonQueryAsync();
        var sample = await TransactionLogReader.ReadSampleAsync(connection, transaction, 1000, false, default);
        var changes = RowDecoder.DecodeSample(sample).Where(r => r.IsUpdate &&
            r.QualifiedTable?.EndsWith($"[{name}]") == true && r.Context == context).ToArray();
        Assert.Equal(4, changes.Length);
        Assert.Equal(3, changes.Count(r => r.Operation == "LOP_MODIFY_COLUMNS"));
        Assert.All(changes, r => Assert.True(r.DecodeStatus == "Decoded", r.Details));
        Assert.Contains("SET [A] = 110, [F] = 210", changes[0].RedoSql);
        Assert.Contains("SET [G] = N'Hari', [I] = N'Frank'", changes[2].RedoSql);
        Assert.Contains("SET [G] = N'Carlos', [I] = N'Fred'", changes[2].UndoSql);
        Assert.Contains("SET [A] = 500, [F] = 700, [I] = N'XYZ'", changes[3].RedoSql);

        var tail = sample.SkipWhile(r => r.Lsn != changes[0].Lsn).ToArray();
        await CurrentRowReader.AttachAsync(connection, transaction, tail, default);
        var reversed = RowDecoder.DecodeSample(tail);
        foreach (var expected in changes)
        {
            var actual = Assert.Single(reversed, r => r.Lsn == expected.Lsn);
            Assert.Contains("Reconstructed from current row", actual.Details);
            Assert.Equal(expected.RedoSql, actual.RedoSql);
            Assert.Equal(expected.UndoSql, actual.UndoSql);
        }
        foreach (var sql in changes.Reverse().Select(r => r.UndoSql).Concat(changes.Select(r => r.RedoSql)))
        {
            command.CommandText = sql;
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        transaction.Rollback();
    }

    [SqlFact]
    public async Task ReplaysLiveIntegerAndVariableLengthUpdates()
    {
        await using var connection = TestConnection();
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        string name = "UpdateProbe" + Guid.NewGuid().ToString("N");
        command.CommandText = $"""
            CREATE TABLE dbo.[{name}] (Id int PRIMARY KEY, Amount int, Name nvarchar(30));
            INSERT dbo.[{name}] VALUES (1, 100, N'Fred');
            UPDATE dbo.[{name}] SET Amount = 110;
            UPDATE dbo.[{name}] SET Name = N'Frank';
            """;
        await command.ExecuteNonQueryAsync();
        var sample = await TransactionLogReader.ReadSampleAsync(connection, transaction, 1000, false, default);
        var changes = RowDecoder.DecodeSample(sample).Where(r => r.Operation == "LOP_MODIFY_ROW" &&
            r.QualifiedTable?.EndsWith($"[{name}]") == true && r.Context == "LCX_CLUSTERED").ToArray();
        Assert.Equal(2, changes.Length);
        Assert.All(changes, r => Assert.True(r.DecodeStatus == "Decoded", r.Details));
        Assert.Contains("SET [Amount] = 110", changes[0].RedoSql);
        Assert.Contains("SET [Name] = N'Frank'", changes[1].RedoSql);

        // Simulate the INSERT falling outside the active log window.
        var tail = sample.SkipWhile(r => r.Lsn != changes[0].Lsn).ToArray();
        await CurrentRowReader.AttachAsync(connection, transaction, tail, default);
        var reversed = RowDecoder.DecodeSample(tail);
        foreach (var expected in changes)
        {
            var actual = Assert.Single(reversed, r => r.Lsn == expected.Lsn);
            Assert.Contains("Reconstructed from current row", actual.Details);
            Assert.Equal(expected.RedoSql, actual.RedoSql);
            Assert.Equal(expected.UndoSql, actual.UndoSql);
        }

        // Execute only these previews for the isolated, generated test table.
        foreach (var change in changes.Reverse())
        {
            command.CommandText = change.UndoSql;
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        foreach (var change in changes)
        {
            command.CommandText = change.RedoSql;
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        transaction.Rollback();
    }

    [SqlFact]
    public async Task ReadsBoundedSample()
    {
        var rows = await new TransactionLogReader().ReadAsync(
            Environment.GetEnvironmentVariable("SQLLOG_SERVER")!,
            Environment.GetEnvironmentVariable("SQLLOG_DATABASE")!, 5,
            Environment.GetEnvironmentVariable("SQLLOG_TRUST_CERT") == "1", CancellationToken.None);
        Assert.InRange(rows.Count, 1, 5);
        Assert.All(rows, row => Assert.False(string.IsNullOrWhiteSpace(row.Lsn)));
    }
}
