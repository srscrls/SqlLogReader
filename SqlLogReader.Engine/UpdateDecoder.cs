using System.Text;
using SqlLogReader.Core.Models;

namespace SqlLogReader.Engine;

public static partial class RowDecoder
{
    private static LogRecord SkipUpdate(LogRecord row, string reason) => row with
    {
        DecodeStatus = "Skipped", Details = reason, RedoSql = null, UndoSql = null
    };

    // Input must be a contiguous sample in ascending LSN order. Physical row
    // history spans transactions, but must never carry over between reads.
    public static LogRecord[] DecodeSample(IReadOnlyList<LogRecord> rows, CancellationToken token = default)
    {
        var pages = new Dictionary<string, Dictionary<string, (long Allocation, byte[] Image)>>();
        var result = new LogRecord[rows.Count];
        for (int i = 0; i < rows.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = rows[i];
            result[i] = Decode(row);
            if (row.PageId is not { Length: > 0 } page) continue;
            if (row.SlotId is not { Length: > 0 } slot || slot == "-1" ||
                row.Operation is "LOP_FORMAT_PAGE" or "LOP_DELETE_SPLIT" or "LOP_EXPUNGE_ROWS")
            {
                pages.Remove(page);
                continue;
            }
            if (!pages.TryGetValue(page, out var slots))
                pages[page] = slots = new();

            // Consume the baseline even on failure. A delete, unsupported change
            // or mismatched patch makes subsequent deltas unsafe to replay.
            bool found = slots.Remove(slot, out var prior);
            if (row.AllocationId is not long id) continue;
            if (row.Operation == "LOP_INSERT_ROWS" && result[i].DecodeStatus == "Decoded")
                slots[slot] = (id, row.Image!);
            else if (row.IsUpdate && found && prior.Allocation == id)
            {
                try
                {
                    result[i] = DecodeUpdate(row, prior.Image, out var after);
                    slots[slot] = (id, after);
                }
                catch (InvalidDataException ex) { result[i] = SkipUpdate(row, ex.Message); }
                catch (DecoderFallbackException) { result[i] = SkipUpdate(row, "Invalid text for the column encoding."); }
            }
        }
        foreach (var run in UpdateHistory.MissingInserts(rows))
        {
            if (rows[run[0]].CurrentImage is not { } image) continue;
            foreach (int i in run)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    result[i] = DecodeUpdate(rows[i], image, out var previous, reverse: true);
                    image = previous;
                }
                catch (InvalidDataException ex) { result[i] = SkipUpdate(rows[i], ex.Message); break; }
                catch (DecoderFallbackException) { result[i] = SkipUpdate(rows[i], "Invalid text for the column encoding."); break; }
            }
        }
        return result;
    }

    private static LogRecord DecodeUpdate(LogRecord row, byte[] source, out byte[] target, bool reverse = false)
    {
        if (row.Context is not ("LCX_HEAP" or "LCX_CLUSTERED") ||
            !row.HasChanges || row.Columns is not { Count: > 0 } columns ||
            row.QualifiedTable is not { } table)
            throw new InvalidDataException("Missing modification data or unsupported row layout.");

        IReadOnlyList<RowModification> changes = row.Operation == "LOP_MODIFY_COLUMNS"
            ? row.ColumnChanges! : [row.Modification!];
        Require(!reverse || changes.Any(c => c.NewBytes.Length > 0),
            "No logged new bytes to verify against the current row.");
        using var output = new MemoryStream();
        int cursor = 0;
        foreach (var patch in changes)
        {
            int newOffset = patch.NewOffset ?? patch.Offset;
            int offset = reverse ? newOffset : patch.Offset;
            int destination = reverse ? patch.Offset : newOffset;
            var expected = reverse ? patch.NewBytes : patch.OldBytes;
            var replacement = reverse ? patch.OldBytes : patch.NewBytes;
            Require(offset >= cursor && patch.Size == patch.OldBytes.Length && offset <= source.Length - expected.Length &&
                source.AsSpan(offset, expected.Length).SequenceEqual(expected),
                reverse ? "Logged new bytes or bounds do not match the reconstructed row."
                        : "Logged old bytes or modification bounds do not match the earlier row.");
            output.Write(source.AsSpan(cursor, offset - cursor));
            Require(output.Length == destination, "Inconsistent modification offsets.");
            output.Write(replacement);
            cursor = offset + expected.Length;
        }
        output.Write(source.AsSpan(cursor));
        target = output.ToArray();
        var (before, after) = reverse ? (target, source) : (source, target);
        var oldSql = new InsertSqlBuilder();
        var newSql = new InsertSqlBuilder();
        var oldValues = Parse(before, columns, oldSql);
        var newValues = Parse(after, columns, newSql);
        return row with
        {
            DecodeStatus = "Decoded", Details = (reverse ? "Reconstructed from current row\n" : "") +
                $"Before\n{oldValues}\nAfter\n{newValues}",
            RedoSql = oldSql.Update(table, newSql), UndoSql = newSql.Update(table, oldSql)
        };
    }
}
