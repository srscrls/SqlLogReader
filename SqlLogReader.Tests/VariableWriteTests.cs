using SqlLogReader.Core.Models;
using SqlLogReader.Engine;
using Xunit;

namespace SqlLogReader.Tests;

public class VariableWriteTests
{
    [Theory]
    [InlineData("grow")]
    [InlineData("shrink")]
    [InlineData("insert")]
    [InlineData("remove")]
    [InlineData("missing")]
    [InlineData("wrong slot")]
    [InlineData("wrong size")]
    [InlineData("wrong blob")]
    public void ReplaysOnlyVerifiedLengthChanges(string scenario)
    {
        byte[] old = scenario == "insert" ? [] : scenario == "shrink" ? [1, 2, 3] : [1];
        byte[] next = scenario == "remove" ? [] : scenario == "shrink" ? [9] : [9, 8, 7];
        byte length = (byte)(8 - old.Length + next.Length);
        byte[] image = Convert.FromHexString("300008000100000002000001002780040000CB02000000CB630000080000009902000001000000");
        image[27] = scenario == "wrong size" ? (byte)11 : length;
        var deleted = new LogRecord("3", "delete", "LOP_DELETE_ROWS", "LCX_MARK_AS_GHOST", null, "p", "0", null)
        {
            TableName = "dbo.T", IndexId = 1, AllocationId = 1, QualifiedTable = "[dbo].[T]", Image = image,
            Columns = [new(1, "Id", "int", 4, false, PrimaryKeyOrdinal: 1), new(2, "V", "varbinary", -1, false)]
        };
        var original = image[18..28];
        original[0] = 255;
        original[1] = 1;
        original[9] = 8;
        if (scenario == "wrong blob") original[5]++;
        var update = deleted with
        {
            Lsn = "2", TransactionId = "update", Operation = "LOP_MODIFY_ROW", Context = "LCX_CLUSTERED",
            Image = null, Modification = new(18, 10, original, image[18..28]), LobSequence = scenario == "missing" ? 2 : 1
        };
        var fragment = update with
        {
            Lsn = "1", Context = "LCX_TEXT_MIX", PageId = "0001:00000299", AllocationId = 2,
            SlotId = scenario == "wrong slot" ? "1" : "0", Modification = new(16, old.Length, old, next)
        };
        var result = RowDecoder.DecodeSample([fragment, update, deleted])[1];
        if (scenario is "grow" or "shrink" or "insert" or "remove")
        {
            Assert.Contains($".WRITE(0x{Convert.ToHexString(next)}, 2, {old.Length})", result.CommandSql);
            Assert.Contains($".WRITE(0x{Convert.ToHexString(old)}, 2, {next.Length})", result.UndoSql);
        }
        else
        {
            Assert.Null(result.CommandSql);
            Assert.Null(result.UndoSql);
        }
    }
}
