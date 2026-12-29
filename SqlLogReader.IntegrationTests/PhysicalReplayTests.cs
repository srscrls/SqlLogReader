using SqlLogReader.Core.Models;
using SqlLogReader.Engine;
using SqlLogReader.SqlServer.Readers;
using Xunit;

namespace SqlLogReader.IntegrationTests;

public class PhysicalReplayTests
{
    // Two SQL Server 2025 AccountTransaction MODIFY_COLUMNS directories and patch
    // ranges. Header, key, lock data, transaction identifiers, padding and unrelated
    // row contents are omitted or replaced. The second patch touches only the
    // rowversion and the 14-byte version trailer. It must not break reverse replay.
    private static LogRecord[] Sample()
    {
        byte[] first = new byte[204], second = new byte[160];
        void Put(byte[] target, int at, string hex) => Convert.FromHexString(hex).CopyTo(target, at);
        Put(first, 62, "0C001000080008001A000200020005000500000007000C000C00");
        Put(first, 88, "5C005C00AB03AB03F403F4031A0421040200050000000C00");
        Put(first, 148, "5FC1000061840000F403F4031A000000FB03FB032100000074657374313233");
        Put(first, 192, "0102030405060708090A0B0C");
        Put(second, 62, "08000800040008001A000100010009000900");
        Put(second, 80, "5E005E002104210401000900");
        Put(second, 128, "EA000000ED000000010203040506070809");
        Put(second, 148, "101112131415161718");

        var image = new byte[1071];
        Put(image, 0, "7000870307000000");
        Put(image, 87, "00000000006184ED");
        image[333] = 1;
        Put(image, 903, "7D00");
        image[905] = 2; // nullable fixed column, with nonzero residual bytes
        image[8] = 99;
        Put(image, 921, "0B00BF03BF03C603F403F403F403F403F403FB03FB032104");
        Array.Fill(image, (byte)'x', 945, 112);
        Put(image, 1012, "74657374313233");
        Put(image, 1057, "1011121314151617180A0B0C0000");

        PhysicalColumn Location(int offset, int bit) => new(offset, bit, 0, 125, 11);
        var row = new LogRecord("1", "first", "LOP_MODIFY_COLUMNS", "LCX_CLUSTERED", null, "0001:00000005", "0", null)
        {
            AllocationId = 1, QualifiedTable = "[dbo].[Sample]", PageSequence = 2, FromDbccPage = true,
            Columns = [
                new(1, "Id", "int", 4, false, PrimaryKeyOrdinal: 1, Storage: Location(4, 1)),
                new(2, "Optional", "int", 4, true, Storage: Location(8, 2)),
                new(13, "LAT", "timestamp", 8, false, Storage: Location(87, 13)),
                new(19, "Narrative", "varchar", -1, true, 1252, Storage: Location(-11, 122)),
                new(52, "OrderActionRef", "tinyint", 1, true, Storage: Location(333, 52)),
                new(96, "Basket", "varchar", 40, true, 1252, Storage: Location(-9, 94))],
            ColumnChanges = ColumnChangeReader.Parse(first, first[88..104], first[104..112])
        };
        return [row, row with { Lsn = "2", TransactionId = "second", PageSequence = 1, CurrentImage = image,
            ColumnChanges = ColumnChangeReader.Parse(second, second[80..88], second[88..92]) }];
    }

    [Fact]
    public void RewindThroughVersionOnlyUpdateAndRecoverEmptyString()
    {
        var changes = RowDecoder.DecodeSample(Sample());
        Assert.True(changes[1].DecodeStatus == "Rowversion only", changes[1].Details);
        Assert.Null(changes[1].CommandSql);
        Assert.Null(changes[1].UndoSql);
        Assert.Equal("LAT", Assert.Single(changes[1].Values, x => x.Changed).Name);
        Assert.Contains(new DecodedValue("OrderActionRef", "tinyint", "1", "1"), changes[1].Values);
        Assert.Contains(new DecodedValue("Optional", "int", "NULL", "NULL"), changes[0].Values);
        Assert.Contains("DBCC PAGE", changes[0].Details);
        Assert.Equal("UPDATE [dbo].[Sample]\nSET [Basket] = N'test123'\nWHERE [Id] = 7;", changes[0].CommandSql);
        Assert.Equal("UPDATE [dbo].[Sample]\nSET [Basket] = N''\nWHERE [Id] = 7;", changes[0].UndoSql);
    }

    [Theory]
    [InlineData(94)]
    [InlineData(903)]
    [InlineData(1057)]
    public void RejectMismatchedImage(int offset)
    {
        var rows = Sample();
        rows[1].CurrentImage![offset] ^= 1;
        Assert.All(RowDecoder.DecodeSample(rows), r =>
        {
            Assert.Null(r.CommandSql);
            Assert.Null(r.UndoSql);
            Assert.Equal("Skipped", r.DecodeStatus);
        });
    }

    [Fact]
    public void PersistedComputedValuesAreVisibleButNeverAssigned()
    {
        var row = new LogRecord("1", "tx", "LOP_MODIFY_ROW", "LCX_CLUSTERED", null, "p", "0", null)
        {
            QualifiedTable = "[dbo].[Sample]", AllocationId = 1,
            Columns = [
                new(1, "Id", "int", 4, false, PrimaryKeyOrdinal: 1, Storage: new(4, 1, 0, 3, 0)),
                new(3, "Quantity", "tinyint", 1, false, Storage: new(8, 2, 0, 3, 0)),
                new(4, "Doubled", "tinyint", 1, false, Storage: new(9, 3, 0, 3, 0), IsComputed: true)],
            Modification = new(8, 2, [1, 2], [3, 6]),
            CurrentImage = Convert.FromHexString("10000A00070000000306030000")
        };
        var result = Assert.Single(RowDecoder.DecodeSample([row]));
        Assert.Contains(new DecodedValue("Doubled", "tinyint", "2", "6"), result.Values);
        Assert.Equal("UPDATE [dbo].[Sample]\nSET [Quantity] = 3\nWHERE [Id] = 7;", result.CommandSql);
        Assert.Equal("UPDATE [dbo].[Sample]\nSET [Quantity] = 1\nWHERE [Id] = 7;", result.UndoSql);
    }

    [Fact]
    public void SlotDumpRequiresCompleteOrderedPrimaryRecord()
    {
        var dump = new DbccPageReader.SlotDump { Size = 23 };
        dump.Append("0000000000000000:   00010203 04050607 08090a0b 0c0d0e0f 10111213  text");
        Assert.Null(dump.Image());
        Assert.Throws<InvalidDataException>(() => dump.Append("0000000000000015:   141516"));
        dump.Append("0000000000000014:   141516   abc");
        Assert.Null(dump.Image());
        dump.Primary = true;
        Assert.Equal(Enumerable.Range(0, 23).Select(i => (byte)i), dump.Image());
    }
}
