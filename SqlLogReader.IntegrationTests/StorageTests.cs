using SqlLogReader.Storage;
using Xunit;

namespace SqlLogReader.IntegrationTests;

public class StorageTests
{
    [Fact]
    public void SharedReaderRestoresSectorBytesAndRejectsWrongAddresses()
    {
        byte[] block = new byte[8704];
        void Word(int pos, ushort value) => BitConverter.GetBytes(value).CopyTo(block, pos);
        Word(0, 0x50);
        Word(2, 1);
        Word(4, 8190);
        Word(6, 8704);
        Word(12, 47);
        Word(16, 64);
        Word(8188, 72);
        for (int i = 1; i < 17; i++)
        {
            block[i * 512] = 0x40;
            block[block.Length - 1 - i] = (byte)i;
        }
        var restored = LogBlock.Restore(block, 47, 64);
        Assert.NotNull(restored);
        var record = restored.Record(1, 8116);
        Assert.Equal(8116, record.Length);
        Assert.Equal(1, record[512 - 72]);
        Assert.Equal(15, record[15 * 512 - 72]);
        Assert.Equal(0x40, block[512]);
        Assert.True(restored.Record(0, 8116).IsEmpty);
        Assert.True(restored.Record(2, 8116).IsEmpty);
        Assert.True(restored.Record(1, 16156).IsEmpty);
        Assert.Null(LogBlock.Restore(block, 48, 64));
        Assert.Null(LogBlock.Restore(block, 47, 65));
        Assert.Null(LogBlock.Restore(block.AsSpan(0, 8500), 47, 64));
    }

    [Theory]
    [InlineData(8116, 512, 128, true)]
    [InlineData(16184, 512, 128, true)]
    [InlineData(8116, 513, 128, false)]
    [InlineData(8116, 512, 127, false)]
    [InlineData(65536, 512, 128, false)]
    public void SnapshotProtocolChecksRecordShape(int length, long offset, int prefixLength, bool valid)
    {
        byte[] prefix = new byte[prefixLength];
        BitConverter.GetBytes((ushort)8040).CopyTo(prefix, 66);
        var address = LogAddress.Parse("0000002F:00000040:0001");
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        new SnapshotRequest(address, offset, length, prefix).Write(writer);
        buffer.Position = 0;
        using var reader = new BinaryReader(buffer);
        if (!valid)
        {
            Assert.Throws<InvalidDataException>(() => SnapshotRequest.Read(reader));
            return;
        }
        var request = SnapshotRequest.Read(reader);
        Assert.Equal(address, request.Address);
        Assert.Equal(length, request.Length);
        Assert.Equal(prefix, request.Prefix);
    }

    [Fact]
    public void SnapshotFileReaderMatchesOnlyRequestedRecords()
    {
        byte[] block = new byte[8704];
        void Word(int pos, ushort value) => BitConverter.GetBytes(value).CopyTo(block, pos);
        Word(0, 0x50);
        Word(2, 1);
        Word(4, 8190);
        Word(6, 8704);
        Word(12, 47);
        Word(16, 64);
        Word(8188, 72);
        Word(72 + 66, 8040);
        var request = new SnapshotRequest(new(47, 64, 1), 0, 8116, block[72..200]);
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, block);
            var records = SnapshotLogReader.ReadRecords(path,
                [request, request with { Prefix = new byte[128] }, request with { Offset = 512 }]);
            Assert.Equal(block[72..8188], records[0]);
            Assert.Empty(records[1]);
            Assert.Empty(records[2]);
        }
        finally { File.Delete(path); }
    }
}
