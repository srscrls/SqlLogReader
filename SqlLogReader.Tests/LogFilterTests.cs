using SqlLogReader.Core.Models;
using Xunit;

namespace SqlLogReader.Tests;

public class LogFilterTests
{
    [Fact]
    public void UsernameMatchesLiteralLoginFragmentsAndExcludesUnresolvedLogins()
    {
        var row = new LogRecord("1", "tx", "LOP_INSERT_ROWS", null, null, null, null, null)
            { Username = @"DOMAIN\Test_User", TransactionStatus = "Committed" };
        var filter = new LogFilter(Username: @"main\TEST_", TransactionStatus: "Committed");
        Assert.True(filter.Matches(row));
        Assert.False(filter.Matches(row with { Username = null }));
        Assert.False(filter.Matches(row with { TransactionStatus = "Open" }));
        Assert.False(new LogFilter(Username: "%").Matches(row));
        Assert.True(new LogFilter().Matches(row with { Username = null }));
    }

    [Theory]
    [InlineData("Open")]
    [InlineData("Committed")]
    [InlineData("Rolled back")]
    [InlineData("Unknown")]
    public void GridCombinesTransactionStatusWithOtherCriteria(string status)
    {
        var row = new LogRecord("1", "ab", "LOP_INSERT_ROWS", null, null, null, null, null)
            { TransactionStatus = status };
        var filter = new LogFilter(TransactionId: "ab", TransactionStatus: status);
        Assert.True(filter.Matches(row));
        Assert.False(filter.Matches(row with { TransactionId = "cd" }));
        Assert.False(filter.Matches(row with { TransactionStatus = status == "Open" ? "Committed" : "Open" }));
        Assert.True(new LogFilter().Matches(row));
    }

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
