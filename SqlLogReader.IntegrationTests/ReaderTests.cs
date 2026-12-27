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

    [SqlFact]
    public async Task ReplaysLiveIntegerAndVariableLengthUpdates()
    {
        var settings = new SqlConnectionStringBuilder
        {
            DataSource = Environment.GetEnvironmentVariable("SQLLOG_SERVER"),
            InitialCatalog = Environment.GetEnvironmentVariable("SQLLOG_DATABASE"),
            IntegratedSecurity = true,
            TrustServerCertificate = Environment.GetEnvironmentVariable("SQLLOG_TRUST_CERT") == "1"
        };
        await using var connection = new SqlConnection(settings.ConnectionString);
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
