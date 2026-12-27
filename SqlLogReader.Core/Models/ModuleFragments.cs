namespace SqlLogReader.Core.Models;

// SQL Server 2025 sysobjvalues LOB roots. Each pointer holds the
// cumulative length followed by the page, file and slot of one fragment.
public sealed class ModuleFragments
{
    public static bool IsDefinition(byte[] b) =>
        b.Length >= 32 && BitConverter.ToUInt16(b, 0) == 0x30 && BitConverter.ToUInt16(b, 2) == 17 &&
        b[4] == 1 && BitConverter.ToInt32(b, 9) == 1 && BitConverter.ToInt32(b, 13) == 0 &&
        BitConverter.ToUInt16(b, 17) == 6 && BitConverter.ToUInt16(b, 20) == 2 &&
        BitConverter.ToUInt16(b, 22) == 32 && (BitConverter.ToUInt16(b, 24) & 0x7fff) == b.Length &&
        BitConverter.ToUInt16(b, 26) == 0x138;

    private readonly Dictionary<(string?, string?, string?), byte[]> trees = new();

    // One-level LCX_TEXT_TREE nodes start with a 20-byte header. SQL Server
    // increments the count before appending each new 16-byte child pointer.
    public void Observe(LogRecord row)
    {
        if (row.Catalog != "sysobjvalues" || row.Context != "LCX_TEXT_TREE" || row.IsCompensation) return;
        var key = (row.TransactionId, row.PageId, row.SlotId);
        if (row.Operation == "LOP_INSERT_ROWS" && row.Image is { Length: >= 36 } image &&
            BitConverter.ToUInt16(image) == 8 && BitConverter.ToUInt16(image, 2) == image.Length &&
            BitConverter.ToUInt16(image, 12) == 2 && BitConverter.ToUInt16(image, 18) == 0 &&
            image.Length == 20 + 16 * BitConverter.ToUInt16(image, 16))
        {
            trees[key] = image;
            return;
        }
        if (!trees.Remove(key, out var node) || row.Operation != "LOP_MODIFY_ROW" ||
            row.Modification is not { } change) return;
        int count = BitConverter.ToUInt16(node, 16);
        if (change is { Offset: 16, OldBytes.Length: 2, NewBytes.Length: 2 } &&
            node.Length == 20 + count * 16 && BitConverter.ToUInt16(change.OldBytes) == count &&
            BitConverter.ToUInt16(change.NewBytes) == count + 1 && count < BitConverter.ToUInt16(node, 14))
        {
            var copy = node.ToArray();
            change.NewBytes.CopyTo(copy, 16);
            trees[key] = copy;
        }
        else if (change is { OldBytes.Length: 0, NewBytes.Length: 16 } &&
                 change.Offset == node.Length && node.Length + 16 == 20 + count * 16)
            trees[key] = [..node, ..change.NewBytes];
    }

    private static string Page(byte[] data, int offset) =>
        $"{BitConverter.ToUInt16(data, offset + 4):x4}:{BitConverter.ToInt32(data, offset):x8}";

    public IEnumerable<(string Page, string Slot, long End)> Pointers(byte[] root, string? transaction)
    {
        if (root.Length < 56 || (root.Length - 44) % 12 != 0 ||
            (root[25] & 0x80) == 0 || BitConverter.ToUInt16(root, 32) != 4) yield break;
        // Byte 35 can be 0xff on direct roots. Only byte 34 is the level.
        int level = root[34];
        if (level == 0)
        {
            for (int pos = 44; pos < root.Length; pos += 12)
                yield return (Page(root, pos + 4), BitConverter.ToUInt16(root, pos + 10).ToString(),
                    BitConverter.ToInt32(root, pos));
            yield break;
        }
        if (level != 1 || root.Length != 56 ||
            !trees.TryGetValue((transaction, Page(root, 48), BitConverter.ToUInt16(root, 54).ToString()), out var node) ||
            BitConverter.ToInt32(node, 6) != BitConverter.ToInt32(root, 40) ||
            node.Length != 20 + 16 * BitConverter.ToUInt16(node, 16) ||
            BitConverter.ToInt64(node, node.Length - 16) != BitConverter.ToInt32(root, 44)) yield break;
        for (int pos = 20; pos < node.Length; pos += 16)
            yield return (Page(node, pos + 8), BitConverter.ToUInt16(node, pos + 14).ToString(),
                BitConverter.ToInt64(node, pos));
    }
}
