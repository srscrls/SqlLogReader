using System.Buffers.Binary;
using SqlLogReader.Core.Models;

namespace SqlLogReader.SqlServer.Readers;

internal static class ColumnChangeReader
{
    // SQL Server 2025 ordinary row records. Contents 0 holds offset pairs,
    // contents 1 holds old lengths. Only the raw directory gives both lengths.
    public static RowModification[]? Parse(byte[] record, byte[] offsets, byte[] oldLengths)
    {
        static int Word(byte[] data, int at) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at));
        static int Aligned(int length) => (length + 3) & ~3;

        const int directory = 64;
        int count = offsets.Length / 4;
        int fields = 4 + 2 * count;
        int cursor = directory + 2 * fields;
        if (count == 0 || offsets.Length != count * 4 || oldLengths.Length != count * 2 ||
            cursor > record.Length || Word(record, directory - 2) != fields) return null;

        // Each field is padded independently to a four-byte boundary. Check
        // fn_dblog's decoded arrays before trusting this record header layout.
        var parts = new ArraySegment<byte>[fields];
        for (int i = 0; i < fields; i++)
        {
            int length = Word(record, directory + 2 * i);
            if (length > record.Length - cursor) return null;
            parts[i] = new(record, cursor, length);
            cursor += Aligned(length);
        }
        if (cursor != record.Length || !parts[0].AsSpan().SequenceEqual(offsets) ||
            !parts[1].AsSpan().SequenceEqual(oldLengths)) return null;

        var changes = new RowModification[count];
        for (int i = 0; i < count; i++)
        {
            var old = parts[4 + 2 * i];
            var next = parts[5 + 2 * i];
            if (old.Count != Word(oldLengths, 2 * i) || (old.Count == 0 && next.Count == 0)) return null;
            changes[i] = new(Word(offsets, 4 * i), old.Count, old.ToArray(), next.ToArray(),
                Word(offsets, 4 * i + 2));
        }
        return changes;
    }
}
