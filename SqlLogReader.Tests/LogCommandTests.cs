using SqlLogReader.Core.Models;
using SqlLogReader.Engine;
using Xunit;

namespace SqlLogReader.Tests;

public class LogCommandTests
{
    [Fact]
    public void CompactSqlShortensOnlyTheTargetAndLeavesTheFormattedCommandIntact()
    {
        const string table = "[A]]B].[dbo].[Orders]";
        const string literal = "N'[A]]B].[dbo].[Orders]   AND X'";
        string sql = $"UPDATE {table}\nSET [Note] = {literal}\nWHERE [Id] = 5\n  AND [Tenant] = 2;";
        var row = new LogRecord("1", "tx", "LOP_MODIFY_ROW", null, null, null, null, null)
            { QualifiedTable = table, CommandSql = sql };
        var command = new LogCommand(row, [row]);
        Assert.Equal($"UPDATE [dbo].[Orders] SET [Note] = {literal} WHERE [Id] = 5 AND [Tenant] = 2;", command.CompactSql);
        Assert.Equal(sql, command.Row.CommandSql);
    }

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
