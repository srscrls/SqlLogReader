using SqlLogReader.Core.Models;

namespace SqlLogReader.Engine;

public static partial class RowDecoder
{
    // Keep directory images only within one uninterrupted reverse row history.
    // An equal-length WRITE normally logs no directory at all.
    private sealed class TreeHistory
    {
        private readonly Dictionary<(int Blob, LobSlot Node), byte[]> nodes = new();

        public (List<LobPart> Old, List<LobPart> New, int Offset) Resolve(
            LogRecord row, byte[] before, byte[] after, List<LogRecord> records)
        {
            int blob = BitConverter.ToInt32(before, 8);
            var changes = new Dictionary<LobSlot, RowModification>();
            var counts = new Dictionary<LobSlot, (int Old, int New)>();
            foreach (var r in records.Where(r => r.Context == "LCX_TEXT_TREE"))
            {
                if (r is not { Operation: "LOP_MODIFY_ROW", PageId: { } page, SlotId: { } slot,
                        Modification: { } patch, IsCompensation: false } || r.TableName != row.TableName ||
                    r.IndexId != row.IndexId || patch.OldBytes.Length != patch.Size)
                    throw new InvalidDataException("Unsupported LOB tree change.");
                var key = new LobSlot(page, slot);
                if (patch is { Offset: 16, Size: 2, NewBytes.Length: 2 })
                {
                    Require(counts.TryAdd(key, (BitConverter.ToUInt16(patch.OldBytes),
                        BitConverter.ToUInt16(patch.NewBytes))), "Duplicate LOB tree count.");
                    continue;
                }
                Require(patch.Offset >= 20 && patch.Offset <= 8020 && (patch.Offset - 20) % 16 == 0 &&
                    patch.Size % 16 == 0 && patch.NewBytes.Length % 16 == 0 &&
                    changes.TryAdd(key, patch), "Invalid LOB tree directory patch.");
            }

            // Entries are cumulative offsets relative to this node. A logged
            // suffix alone cannot establish the first changed child's start.
            var next = new Dictionary<LobSlot, byte[]>();
            var prior = new Dictionary<LobSlot, byte[]>();
            foreach (var (key, patch) in changes)
            {
                int skip = patch.Offset - 20;
                nodes.TryGetValue((blob, key), out var known);
                if (known == null && skip != 0)
                    throw new InvalidDataException("Missing earlier pointers in LOB tree directory.");
                byte[] data = known ?? patch.NewBytes;
                Require(skip <= data.Length - patch.NewBytes.Length &&
                    data.AsSpan(skip, patch.NewBytes.Length).SequenceEqual(patch.NewBytes), "LOB tree does not match later changes.");
                byte[] old = [.. data.AsSpan(0, skip), .. patch.OldBytes, .. data.AsSpan(skip + patch.NewBytes.Length)];
                Require(data.Length is > 0 and <= 8000 && old.Length is > 0 and <= 8000, "Invalid LOB tree size.");
                if (old.Length != data.Length || counts.ContainsKey(key))
                    Require(counts.Remove(key, out var count) && count.Old == old.Length / 16 &&
                        count.New == data.Length / 16, "Missing or incorrect LOB pointer count.");
                next.Add(key, data);
                prior.Add(key, old);
            }
            Require(counts.Count == 0, "Incomplete LOB tree change.");
            var touched = records.Where(r => r.Context == "LCX_TEXT_MIX" && r.PageId != null && r.SlotId != null)
                .Select(r => new LobSlot(r.PageId!, r.SlotId!)).ToHashSet();

            (List<LobPart> Parts, int Start, int Tail) Window(byte[] root, Dictionary<LobSlot, byte[]> directories)
            {
                var visited = new HashSet<LobSlot>();
                var parts = new List<LobPart>();
                int first = -1, last = -1;
                void Walk(byte[] data, int pos, int width, int level, int start, int end)
                {
                    int previous = start;
                    for (; pos < data.Length; pos += width)
                    {
                        long length = width == 12 ? BitConverter.ToInt32(data, pos) : BitConverter.ToInt64(data, pos);
                        Require(length > previous - start && length <= end - start, "Invalid LOB subtree length.");
                        int limit = start + (int)length;
                        int at = pos + width - 8;
                        var key = new LobSlot($"{BitConverter.ToUInt16(data, at + 4):x4}:{BitConverter.ToUInt32(data, at):x8}",
                            BitConverter.ToUInt16(data, at + 6).ToString());
                        Require(visited.Add(key), "Duplicate LOB tree pointer.");
                        if (level == 0)
                        {
                            Require(limit - previous <= 8040, "Invalid LOB leaf length.");
                            if (touched.Contains(key))
                            {
                                if (first < 0) first = previous;
                                else Require(last == previous, "Discontinuous LOB patch.");
                                parts.Add(new(key, limit - previous));
                                last = limit;
                            }
                        }
                        else if (directories.TryGetValue(key, out var child) || nodes.TryGetValue((blob, key), out child))
                            Walk(child, 0, 16, level - 1, previous, limit);
                        previous = limit;
                    }
                    Require(previous == end, "Incomplete LOB directory.");
                }
                int size = BitConverter.ToInt32(root, root.Length - 12);
                Walk(root, 12, 12, root[2], 0, size);
                Require(first >= 0 && directories.Keys.All(visited.Contains),
                    "No verified path from the MAX root to the changed leaf. Include log records with tree pointers.");
                return (parts, first, size - last);
            }

            var left = Window(before, prior);
            var right = Window(after, next);
            Require(left.Start == right.Start && left.Tail == right.Tail, "LOB changes outside the verified range.");
            foreach (var (key, data) in prior) nodes[(blob, key)] = data;
            return (left.Parts, right.Parts, left.Start);
        }
    }
}
