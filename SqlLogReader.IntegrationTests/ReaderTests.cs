using SqlLogReader.SqlServer.Readers;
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
