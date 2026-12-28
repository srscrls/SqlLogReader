using SqlLogReader.Core.Models;
using SqlLogReader.Engine;
using Xunit;

namespace SqlLogReader.Tests;

public class TreeWriteTests
{
    [Fact]
    public void LargeDmlSamplesNeedTableAndStartTime()
    {
        Assert.Equal(10000, new LogFilter().MaxRows);
        Assert.Equal(10000, new LogFilter(Table: "dbo.T").MaxRows);
        Assert.Equal(10000, new LogFilter(From: DateTime.UnixEpoch).MaxRows);
        Assert.Equal(100000, new LogFilter(Table: "dbo.T", From: DateTime.UnixEpoch).MaxRows);
    }

    [Theory]
    [InlineData("one level")]
    [InlineData("two levels")]
    [InlineData("unmapped equal write")]
    [InlineData("missing parent")]
    [InlineData("wrong total")]
    [InlineData("wrong leaf")]
    [InlineData("cycle")]
    [InlineData("incomplete directory")]
    [InlineData("truncated sample")]
    public void RequiresVerifiedPathToLeaf(string scenario)
    {
        bool single = scenario == "one level";
        byte[] image = Convert.FromHexString("300008000100000002000001002780040002CB02000000CB6300000A0000009902000001000000");
        if (single) image[17] = 1;
        var deleted = new LogRecord("5", "delete", "LOP_DELETE_ROWS", "LCX_MARK_AS_GHOST", null, "p", "0", null)
        {
            TableName = "dbo.T", IndexId = 1, AllocationId = 1, QualifiedTable = "[dbo].[T]", Image = image,
            Columns = [new(1, "Id", "int", 4, false, PrimaryKeyOrdinal: 1), new(2, "V", "varbinary", -1, false)]
        };
        var original = image[18..28];
        original[1] = 1;
        original[9] = 8;
        var update = deleted with
        {
            Lsn = "4", TransactionId = "update", Operation = "LOP_MODIFY_ROW", Context = "LCX_CLUSTERED",
            Image = null, Modification = new(18, 10, original, image[18..28]),
            LobSequence = single || scenario == "missing parent" ? 2 : scenario == "truncated sample" ? 4 : 3
        };
        var leaf = update with
        {
            Lsn = "1", Context = "LCX_TEXT_MIX", PageId = "0001:0000029b", AllocationId = 2,
            Modification = new(16, 1, [65], [66, 67, 68])
        };
        LogRecord Node(string lsn, string page, byte child)
        {
            byte[] Pointer(byte length) => [length, 0, 0, 0, 0, 0, 0, 0, child, 2, 0, 0, 1, 0, 0, 0];
            var next = Pointer(scenario == "wrong total" ? (byte)9 : (byte)10);
            return leaf with
            {
                Lsn = lsn, PageId = "0001:000002" + page, Context = "LCX_TEXT_TREE",
                Modification = new(20, 16, Pointer(8), scenario == "incomplete directory" ? next[..15] : next)
            };
        }
        var bottom = Node("2", single ? "99" : "9a", scenario == "wrong leaf" ? (byte)0x9c : (byte)0x9b);
        var parent = Node("3", "99", scenario == "cycle" ? (byte)0x99 : (byte)0x9a);
        LogRecord[] sample = single || scenario == "missing parent" ? [leaf, bottom, update, deleted]
            : [leaf, bottom, parent, update, deleted];
        if (scenario == "unmapped equal write")
        {
            var equal = update with { Modification = new(19, 1, [1], [2]), LobSequence = 1 };
            sample = [leaf with { Modification = new(16, 1, [65], [66]) }, equal, deleted];
        }
        var result = RowDecoder.DecodeSample(sample)[^2];
        if (scenario is "one level" or "two levels")
        {
            Assert.Contains(".WRITE(0x424344, 2, 1)", result.CommandSql);
            Assert.Contains(".WRITE(0x41, 2, 3)", result.UndoSql);
        }
        else
        {
            Assert.Null(result.CommandSql);
            Assert.Null(result.UndoSql);
        }
    }
}
