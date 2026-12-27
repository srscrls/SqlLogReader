using SqlLogReader.Core.Models;
using SqlLogReader.Engine;
using Xunit;

namespace SqlLogReader.Tests;

public class TextLobHistoryTests
{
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
