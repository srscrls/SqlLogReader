using SqlLogReader.Core.Models;

namespace SqlLogReader.Engine;

// Replay direct MAX roots only. A root version can outlive its pages, so
// retain the bytes we verified when the owning row was first decoded.
internal sealed class TextLobHistory
{
    private record Fragment(long Id, byte[] Data, string? Transaction);
    private readonly Dictionary<(string, string, string), Fragment> pages = new();
    private readonly Dictionary<(string, string), byte[]> versions = new();

    public void Observe(LogRecord row)
    {
        if (row is not { TableName: { } table, Context: "LCX_TEXT_MIX", PageId: { } page,
                SlotId: { } slot, IndexId: 0 or 1 }) return;
        var key = (table, page, slot);
        pages.Remove(key, out var prior);
        if (row.IsCompensation) return;
        if (row.Operation == "LOP_INSERT_ROWS" && row.Image is { Length: >= 14 } image &&
            BitConverter.ToUInt16(image) == 8 && BitConverter.ToUInt16(image, 2) == image.Length &&
            BitConverter.ToUInt16(image, 12) == 3)
        {
            pages[key] = new(BitConverter.ToInt32(image, 6), image[14..], row.TransactionId);
            return;
        }
        if (prior == null || row.Operation != "LOP_MODIFY_ROW" || row.Modification is not { } change) return;
        int pos = change.Offset - 14;
        if (pos < 0 || change.Size != change.OldBytes.Length || pos > prior.Data.Length - change.Size ||
            !prior.Data.AsSpan(pos, change.Size).SequenceEqual(change.OldBytes)) return;
        pages[key] = new(prior.Id, [..prior.Data.AsSpan(0, pos), ..change.NewBytes,
            ..prior.Data.AsSpan(pos + change.Size)], row.TransactionId);
    }

    public byte[] Resolve(LogRecord row, ReadOnlySpan<byte> root, bool historical)
    {
        const string error = "Incomplete MAX value. Include the original INSERT and LOB records and use VSS or a readable backup.";
        if (row.TableName is not { } table || root.Length < 24 || (root.Length - 12) % 12 != 0 ||
            BitConverter.ToUInt16(root) != 4 || root[2] != 0) throw new InvalidDataException(error);
        var key = (table, Convert.ToHexString(root));
        if (versions.TryGetValue(key, out var known)) return known;
        if (historical) throw new InvalidDataException(error);
        using var output = new MemoryStream();
        long id = BitConverter.ToInt32(root[8..]);
        bool changed = false;
        for (int pos = 12; pos < root.Length; pos += 12)
        {
            int end = BitConverter.ToInt32(root[pos..]);
            var page = $"{BitConverter.ToUInt16(root[(pos + 8)..]):x4}:{BitConverter.ToUInt32(root[(pos + 4)..]):x8}";
            var slot = BitConverter.ToUInt16(root[(pos + 10)..]).ToString();
            if (!pages.TryGetValue((table, page, slot), out var fragment) || fragment.Id != id ||
                end != output.Length + fragment.Data.Length) throw new InvalidDataException(error);
            output.Write(fragment.Data);
            changed |= fragment.Transaction == row.TransactionId;
        }
        if (!changed) throw new InvalidDataException(error);
        return versions[key] = output.ToArray();
    }
}
