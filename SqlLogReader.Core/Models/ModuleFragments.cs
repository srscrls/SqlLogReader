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

    // LCX_TEXT_TREE nodes start with a 20-byte header. SQL Server
    // increments the count before appending each new 16-byte child pointer.
    public void Observe(LogRecord row)
    {
        if (row.Catalog != "sysobjvalues" || row.Context != "LCX_TEXT_TREE" || row.IsCompensation) return;
        var key = (row.TransactionId, row.PageId, row.SlotId);
        if (row.Operation == "LOP_INSERT_ROWS" && row.Image is { Length: >= 36 } image &&
            BitConverter.ToUInt16(image) == 8 && BitConverter.ToUInt16(image, 2) == image.Length &&
            BitConverter.ToUInt16(image, 12) == 2 && BitConverter.ToUInt16(image, 18) <= 1 &&
            image.Length == 20 + 16 * BitConverter.ToUInt16(image, 16))
        {
            trees[key] = image.ToArray();
            return;
        }
        if (!trees.Remove(key, out var node) || row.Operation != "LOP_MODIFY_ROW" ||
            row.Modification is not { } change) return;
        int count = BitConverter.ToUInt16(node, 16);
        if (change is { Offset: 16, OldBytes.Length: 2, NewBytes.Length: 2 } &&
            node.Length == 20 + count * 16 && BitConverter.ToUInt16(change.OldBytes) == count &&
            Math.Abs(BitConverter.ToUInt16(change.NewBytes) - count) == 1)
        {
            // A split moves the final child to a sibling. Its old bytes
            // remain on the page but no longer belong to this node.
            int next = BitConverter.ToUInt16(change.NewBytes);
            if (next == 0 || next > BitConverter.ToUInt16(node, 14)) return;
            var copy = node[..Math.Min(node.Length, 20 + next * 16)];
            change.NewBytes.CopyTo(copy, 16);
            trees[key] = copy;
        }
        else if (change is { OldBytes.Length: 16, NewBytes.Length: 16 } &&
                 change.Offset >= 20 && (change.Offset - 20) % 16 == 0 && change.Offset <= node.Length - 16 &&
                 node.AsSpan(change.Offset, 16).SequenceEqual(change.OldBytes))
        {
            change.NewBytes.CopyTo(node, change.Offset);
            trees[key] = node;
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
        if (level > 2) yield break;
        var leaves = new List<(string Page, string Slot, long End)>();
        int id = BitConverter.ToInt32(root, 40);
        var visited = new HashSet<(string, string)>();
        bool Walk(byte[] parent, int address, int depth, long start, long end)
        {
            var page = Page(parent, address);
            var slot = BitConverter.ToUInt16(parent, address + 6).ToString();
            if (end <= start || end > int.MaxValue || !visited.Add((page, slot))) return false;
            if (depth == 0)
            {
                leaves.Add((page, slot, end));
                return true;
            }
            if (!trees.TryGetValue((transaction, page, slot), out var node) ||
                BitConverter.ToInt32(node, 6) != id || BitConverter.ToUInt16(node, 18) != depth - 1 ||
                node.Length != 20 + 16 * BitConverter.ToUInt16(node, 16)) return false;
            long previous = start;
            for (int pos = 20; pos < node.Length; pos += 16)
            {
                // Each node's cumulative byte counts are relative to its own start.
                long length = BitConverter.ToInt64(node, pos);
                if (length <= 0 || length > end - start ||
                    !Walk(node, pos + 8, depth - 1, previous, start + length)) return false;
                previous = start + length;
            }
            return previous == end;
        }

        long previous = 0;
        for (int pos = 44; pos < root.Length; pos += 12)
        {
            int end = BitConverter.ToInt32(root, pos);
            if (!Walk(root, pos + 4, level, previous, end)) yield break;
            previous = end;
        }
        foreach (var leaf in leaves) yield return leaf;
    }
}
