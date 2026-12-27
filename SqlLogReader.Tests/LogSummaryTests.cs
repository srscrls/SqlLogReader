using SqlLogReader.Core.Models;
using SqlLogReader.Engine;
using Xunit;

namespace SqlLogReader.Tests;

public class LogSummaryTests
{
    [Fact]
    public void CountsDistinctNonZeroIds()
    {
        static LogRecord Row(string? id) => new("lsn", id, null, null, null, null, null, null);
        var rows = new[] { Row(null), Row("0000:00000000"), Row("a"), Row("A"), Row("b") };
        Assert.Equal(2, LogSummary.CountTransactionIds(rows));
    }
}
