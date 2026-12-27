using SqlLogReader.Core.Models;
using SqlLogReader.Engine;
using Xunit;

namespace SqlLogReader.Tests;

public class LogCommandTests
{
    [Fact]
    public void OnlyAssociatesAdjacentIndexChangesWithinTheSameTableAndTransaction()
    {
        var row = new LogRecord("1", "tx", "LOP_INSERT_ROWS", "LCX_CLUSTERED", null, null, null, null)
            { IndexId = 1, TableName = "dbo.Test", ChangeSequence = 1 };
        var leaf = row with { Lsn = "2", IndexId = 2, ChangeSequence = 2, Context = "LCX_INDEX_LEAF" };
        Assert.Equal(2, Assert.Single(LogCommand.Group([row, leaf])).Entries.Count);
        foreach (var other in new[]
        {
            leaf with { ChangeSequence = 3 },
            leaf with { TableName = "dbo.Other" },
            leaf with { TransactionId = "other" },
            leaf with { IsCompensation = true }
        })
            Assert.Single(Assert.Single(LogCommand.Group([row, other])).Entries);
        Assert.Empty(LogCommand.Group([leaf, row with { IsCompensation = true }]));
    }
}
