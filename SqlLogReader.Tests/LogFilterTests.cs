using SqlLogReader.Core.Models;
using Xunit;

namespace SqlLogReader.Tests;

public class LogFilterTests
{
    [Fact]
    public void CombinesGridCriteriaAndUsesHalfOpenTimeRange()
    {
        var start = LogFilter.ParseTime("2026-12-27 11:38:55.570");
        var filter = new LogFilter("UPDATE", "demo", "AB", start, LogFilter.ParseTime("2026-12-28"));
        var row = new LogRecord("1", "ab", "LOP_MODIFY_COLUMNS", null, null, null, null, null)
            { BeginTime = start, TableName = "dbo.Demo" };
        Assert.True(filter.Matches(row));
        Assert.True(filter.Matches(row with { Operation = "LOP_MODIFY_ROW" }));
        Assert.False(filter.Matches(row with { Operation = "LOP_INSERT_ROWS" }));
        Assert.False(filter.Matches(row with { TransactionId = "abc" }));
        Assert.False(filter.Matches(row with { TableName = "dbo.Sample" }));
        Assert.False(filter.Matches(row with { BeginTime = null }));
        Assert.False(filter.Matches(row with { BeginTime = filter.Until }));
        Assert.True(new LogFilter().Matches(row with { BeginTime = null }));
        Assert.Throws<FormatException>(() => LogFilter.ParseTime("2026-02-30"));
    }
}
