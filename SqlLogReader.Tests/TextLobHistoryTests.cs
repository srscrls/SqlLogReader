using SqlLogReader.Core.Models;
using SqlLogReader.Engine;
using Xunit;

namespace SqlLogReader.Tests;

public class TextLobHistoryTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("binary")]
    [InlineData("binary resize")]
    [InlineData("binary version only")]
    [InlineData("binary wrong offset")]
    [InlineData("other page")]
    [InlineData("no key")]
    [InlineData("wrong transaction")]
    [InlineData("out of bounds")]
    [InlineData("wrong version")]
    public void PartialWriteRequiresMatchingDirectRootAndKey(string scenario)
    {
        var deleted = new LogRecord("3", "delete", "LOP_DELETE_ROWS", "LCX_MARK_AS_GHOST", null, "p", "0", null)
        {
            TableName = "dbo.T", IndexId = 1, AllocationId = 1, QualifiedTable = "[dbo].[T]",
            Image = Convert.FromHexString("300008000100000002000001002780040000CB02000000CB630000040000009902000001000000"),
            Columns = [new(1, "Id", "int", 4, false, PrimaryKeyOrdinal: scenario == "no key" ? 0 : 1),
                new(2, "V", scenario.StartsWith("binary") ? "varbinary" : "varchar", -1, false, 1252)]
        };
        var update = deleted with
        {
            Lsn = "2", TransactionId = "update", Operation = "LOP_MODIFY_ROW", Context = "LCX_CLUSTERED",
            Image = null, Modification = scenario switch
            {
                "binary version only" => new(19, 1, [1], [2]),
                "binary wrong offset" => new(18, 1, [202], [203]),
                _ => new(18, 2, [255, 1], scenario == "wrong version" ? [201, 2] : [203, 2])
            }
        };
        var fragment = update with
        {
            Lsn = "1", TransactionId = scenario == "wrong transaction" ? "other" : "update",
            Context = "LCX_TEXT_MIX", PageId = scenario == "other page" ? "0001:00000298" : "0001:00000299",
            AllocationId = 2, Modification = scenario.StartsWith("binary")
                ? new(15, 2, [0, 255], scenario == "binary resize" ? [128] : [128, 39])
                : new(scenario == "out of bounds" ? 17 : 15, 2, [65, 66], [67, 68])
        };
        var result = RowDecoder.DecodeSample([fragment, update, deleted]);
        Assert.Null(result[2].UndoSql);
        if (scenario is "binary" or "binary version only")
        {
            Assert.Equal("Partial", result[1].DecodeStatus);
            Assert.Contains("[V].WRITE(0x8027, 1, 2)", result[1].CommandSql);
            Assert.Contains("[V].WRITE(0x00FF, 1, 2)", result[1].UndoSql);
            Assert.Equal(new DecodedValue("V", "varbinary", "0x00FF", "0x8027"), Assert.Single(result[1].Values));
        }
        else if (scenario == "valid")
        {
            Assert.Contains("[V].WRITE(N'CD', 1, 2)", result[1].CommandSql);
            Assert.Contains("[V].WRITE(N'AB', 1, 2)", result[1].UndoSql);
            Assert.Equal("DELETE FROM [dbo].[T]\nWHERE [Id] = 1;", result[2].CommandSql);
        }
        else
        {
            Assert.Null(result[1].CommandSql);
            Assert.Null(result[1].UndoSql);
        }
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("partial")]
    [InlineData("other transaction")]
    [InlineData("missing tail")]
    [InlineData("delete only")]
    public void ReverseReplayRequiresCompleteReplacementAndMatchingDelete(string scenario)
    {
        var deleted = new LogRecord("3", "delete", "LOP_DELETE_ROWS", "LCX_MARK_AS_GHOST", null, "p", "0", null)
        {
            TableName = "dbo.T", IndexId = 1, AllocationId = 1, QualifiedTable = "[dbo].[T]",
            Image = Convert.FromHexString("300008000100000002000001002780040000FF02000000CB630000020000009902000001000000"),
            Columns = [new(1, "Id", "int", 4, false, PrimaryKeyOrdinal: 1), new(2, "V", "varchar", -1, false, 1252)]
        };
        var update = deleted with
        {
            Lsn = "2", TransactionId = "update", Operation = "LOP_MODIFY_ROW", Context = "LCX_CLUSTERED",
            Image = null, Modification = new(19, 1, [1], [2])
        };
        var fragment = update with
        {
            Lsn = "1", TransactionId = scenario == "other transaction" ? "other" : "update",
            PageId = "0001:00000299", AllocationId = 2, Context = "LCX_TEXT_MIX",
            Modification = new(scenario == "partial" ? 15 : 14, 2, [65, 66],
                scenario == "missing tail" ? [67] : [67, 68])
        };
        var results = RowDecoder.DecodeSample(scenario == "delete only" ? [deleted] : [fragment, update, deleted]);
        if (scenario == "complete")
        {
            Assert.Contains("N'CD'", results[1].CommandSql);
            Assert.Contains("N'AB'", results[1].UndoSql);
            Assert.Equal("DELETE FROM [dbo].[T]\nWHERE [Id] = 1;", results[2].CommandSql);
            Assert.Contains("N'CD'", results[2].UndoSql);
        }
        else Assert.All(results, row =>
        {
            Assert.Null(row.CommandSql);
            Assert.Null(row.UndoSql);
        });
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("wrong blob")]
    [InlineData("missing")]
    [InlineData("wrong table")]
    [InlineData("truncated")]
    public void RequiresCompleteMatchingFragment(string scenario)
    {
        var fragment = new LogRecord("1", "tx", "LOP_INSERT_ROWS", "LCX_TEXT_MIX", null, "0001:00000299", "0", null)
        {
            TableName = "dbo.T", IndexId = 1, Image = Convert.FromHexString("08000E000000CB63000000000300")
        };
        if (scenario == "wrong blob") fragment.Image![6]++;
        var patch = fragment with
        {
            Operation = "LOP_MODIFY_ROW", Image = null, Lsn = "2",
            TableName = scenario == "wrong table" ? "dbo.Other" : "dbo.T",
            Modification = new(14, 0, [], scenario == "truncated" ? [65] : [65, 66])
        };
        var row = fragment with
        {
            Lsn = "3", Context = "LCX_CLUSTERED", PageId = "p", QualifiedTable = "[dbo].[T]",
            Image = Convert.FromHexString("300008000100000002000001002780040000FF01000000CB630000020000009902000001000000"),
            Columns = [new(1, "Id", "int", 4, false), new(2, "V", "varchar", -1, false, 1252)]
        };
        var result = RowDecoder.DecodeSample(scenario == "missing" ? [patch, row] : [fragment, patch, row]);
        if (scenario == "valid") Assert.Contains("N'AB'", result[^1].CommandSql);
        else
        {
            Assert.Null(result[^1].CommandSql);
            Assert.Null(result[^1].UndoSql);
        }
    }
}
