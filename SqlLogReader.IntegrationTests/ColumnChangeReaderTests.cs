using SqlLogReader.SqlServer.Readers;
using Xunit;

namespace SqlLogReader.IntegrationTests;

public class ColumnChangeReaderTests
{
    // Heap record captured on SQL Server 2025, with the unrelated header omitted.
    private static byte[] Record() => [.. new byte[62], .. Convert.FromHexString(
        "08000800040000000C000100010001000100080008002C002C0001000100" +
        "0201000C0100950000000001640000006E000000C8000000D2000000")];

    [Fact]
    public void SplitsAlignedFieldsAndRejectsTruncation()
    {
        byte[] offsets = [8,0,8,0,44,0,44,0];
        byte[] lengths = [1,0,1,0];
        var record = Record();
        var changes = ColumnChangeReader.Parse(record, offsets, lengths);
        Assert.NotNull(changes);
        Assert.Equal(2, changes.Length);
        Assert.Equal(200, Assert.Single(changes[1].OldBytes));
        Assert.Equal(210, Assert.Single(changes[1].NewBytes));
        for (int i = 0; i < record.Length; i++)
            Assert.Null(ColumnChangeReader.Parse(record[..i], offsets, lengths));
        record[72] = 2;
        Assert.Null(ColumnChangeReader.Parse(record, offsets, lengths));
    }
}
