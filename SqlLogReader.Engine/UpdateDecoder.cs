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
            else if (row.Operation == "LOP_MODIFY_ROW" && found && prior.Allocation == id)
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
        return result;
    }

    private static LogRecord DecodeUpdate(LogRecord row, byte[] before, out byte[] after)
    {
        if (row.Context is not ("LCX_HEAP" or "LCX_CLUSTERED") ||
            row.Modification is not { } patch || row.Columns is not { Count: > 0 } columns ||
            row.QualifiedTable is not { } table)
            throw new InvalidDataException("Missing modification data or unsupported row layout.");

        int offset = patch.Offset;
        Require(offset >= 0 && patch.Size == patch.OldBytes.Length && offset <= before.Length - patch.Size &&
            before.AsSpan(offset, patch.Size).SequenceEqual(patch.OldBytes),
            "Logged old bytes or modification bounds do not match the earlier row.");
        after = [.. before.AsSpan(0, offset), .. patch.NewBytes, .. before.AsSpan(offset + patch.Size)];
        var oldSql = new InsertSqlBuilder();
        var newSql = new InsertSqlBuilder();
        var oldValues = Parse(before, columns, oldSql);
        var newValues = Parse(after, columns, newSql);
        return row with
        {
            DecodeStatus = "Decoded", Details = $"Before\n{oldValues}\nAfter\n{newValues}",
            RedoSql = oldSql.Update(table, newSql), UndoSql = newSql.Update(table, oldSql)
        };
    }
}
