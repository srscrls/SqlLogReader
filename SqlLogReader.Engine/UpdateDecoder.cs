using System.Text;
using SqlLogReader.Core.Models;

namespace SqlLogReader.Engine;

public static partial class RowDecoder
{
    private static LogRecord SkipUpdate(LogRecord row, string reason) => row with
    {
        DecodeStatus = "Skipped", Details = reason, CommandSql = null, UndoSql = null
    };

    // Input must be in ascending LSN order. Physical row
    // history spans transactions, but must never carry over between reads.
    public static LogRecord[] DecodeSample(IReadOnlyList<LogRecord> rows, CancellationToken token = default)
    {
        rows = HistoricalTables.Resolve(rows).Rows;
        var result = new LogRecord[rows.Count];
        ReplayImages(rows, result, false, token);
        ReplayImages(rows, result, true, token);
        return result;
    }

    private static void ReplayImages(IReadOnlyList<LogRecord> rows, LogRecord[] result, bool reverse, CancellationToken token)
    {
        var history = reverse ? null : new TextLobHistory();
        var pages = new Dictionary<string, Dictionary<string, (long Allocation, byte[] Image, bool Deleted, int? PendingDelete)>>();
        ILookup<string?, LogRecord>? transactions = null;
        var treeHistory = new Dictionary<int, TreeHistory>();
        var sequences = new Dictionary<string, long>();
        var current = reverse ? UpdateHistory.MissingInserts(rows).Select(run => run[0]).ToHashSet() : null;
        string baseline = reverse ? "LOP_DELETE_ROWS" : "LOP_INSERT_ROWS";
        for (int step = 0; step < rows.Count; step++)
        {
            int i = reverse ? rows.Count - 1 - step : step;
            token.ThrowIfCancellationRequested();
            var row = rows[i];
            history?.Observe(row);
            if (!reverse) result[i] = Decode(row, history);
            if (row.PageId is not { Length: > 0 } page) continue;
            if (row.PageSequence is long sequence)
            {
                if (sequences.TryGetValue(page, out long previous) && sequence != previous + (reverse ? 1 : -1))
                    pages.Remove(page);
                sequences[page] = sequence;
            }
            if (row.SlotId is not { Length: > 0 } slot || slot == "-1" ||
                row.Operation is "LOP_FORMAT_PAGE" or "LOP_DELETE_SPLIT" or "LOP_EXPUNGE_ROWS")
            {
                pages.Remove(page);
                continue;
            }
            if (!pages.TryGetValue(page, out var slots))
                pages[page] = slots = new();

            // Consume the baseline even on failure. Unsupported changes and
            // mismatched patches break the chain in either direction.
            bool found = slots.Remove(slot, out var prior);
            if (row.AllocationId is not long id) continue;
            bool needsLob = reverse && row.Operation == "LOP_DELETE_ROWS" && !row.IsCompensation &&
                row.Context is "LCX_HEAP" or "LCX_MARK_AS_GHOST" or "LCX_CLUSTERED" &&
                row.Image != null && result[i].DecodeStatus != "Decoded" &&
                row.Columns?.Any(c => c.Size == -1 && c.Variable()) == true;
            if (row.Operation == baseline && (result[i].DecodeStatus == "Decoded" || needsLob))
            {
                slots[slot] = (id, row.Image!, reverse, needsLob ? i : null);
                continue;
            }
            if (!row.IsUpdate || result[i].DecodeStatus == "Decoded") continue;
            if (row.CurrentImage is { } image && current?.Contains(i) == true)
            {
                prior = (id, image, false, null);
                found = true;
            }
            if (!found || prior.Allocation != id) continue;
            try
            {
                var lob = history;
                if (prior.PendingDelete != null && row.TransactionId != null && !row.IsCompensation)
                {
                    transactions ??= rows.ToLookup(r => r.TransactionId);
                    var transaction = transactions[row.TransactionId];
                    int deleted = prior.PendingDelete.Value;
                    if (!treeHistory.TryGetValue(deleted, out var trees)) treeHistory[deleted] = trees = new();
                    if (TryPartialWrite(row, transaction, prior.Image, trees, out var write, out var earlier, out var delete))
                    {
                        result[i] = write;
                        result[deleted] = rows[deleted] with
                        {
                            CommandSql = delete, UndoSql = null, DecodeStatus = "Partial",
                            Details = "DELETE by primary key. Undo unavailable because unchanged MAX data is missing."
                        };
                        slots[slot] = (id, earlier, true, deleted);
                        continue;
                    }
                    lob = TextLobHistory.FromUpdate(row, transaction);
                }
                result[i] = DecodeUpdate(row, prior.Image, out var next, reverse, prior.Deleted, lob);
                if (prior.PendingDelete is int index && result[index].DecodeStatus != "Partial")
                    result[index] = Decode(rows[index], lob);
                slots[slot] = (id, next, prior.Deleted, null);
            }
            catch (InvalidDataException ex) { result[i] = SkipUpdate(row, ex.Message); }
            catch (DecoderFallbackException) { result[i] = SkipUpdate(row, "Invalid text for the column encoding."); }
        }
    }

    private static LogRecord DecodeUpdate(LogRecord row, byte[] source, out byte[] target, bool reverse, bool deleted, TextLobHistory? history)
    {
        if (row.Context is not ("LCX_HEAP" or "LCX_CLUSTERED") ||
            !row.HasChanges || row.Columns is not { Count: > 0 } columns ||
            row.QualifiedTable is not { } table)
            throw new InvalidDataException("Missing modification data or unsupported row layout.");

        target = ApplyChanges(row, source, reverse);
        var (before, after) = reverse ? (target, source) : (source, target);
        var oldSql = new InsertSqlBuilder();
        var newSql = new InsertSqlBuilder();
        var oldValues = Parse(before, columns, oldSql, out var previous, row, history, true);
        history?.ApplyReplacements();
        var newValues = Parse(after, columns, newSql, out var current, row, history, false);
        var values = Compare(columns, previous, current);
        // Keep the earlier physical image even when this statement has no
        // writable change. Earlier transactions may depend on its version bytes.
        var changed = columns.Where((_, i) => values[i].Changed).ToArray();
        if (changed.Any(c => c.Generated()) && changed.All(c => c.Generated() || c.IsComputed))
            return row with
            {
                DecodeStatus = "Rowversion only", Values = values, CommandSql = null, UndoSql = null,
                Details = "Only the rowversion changed. No writable value changed. The assigned column cannot be inferred."
            };
        return row with
        {
            DecodeStatus = "Decoded", Details = (deleted ? "Reconstructed from later DELETE\n" :
                reverse ? "Reconstructed from current row" + (row.FromDbccPage ? " (DBCC PAGE)\n" : "\n") : "") +
                $"Before\n{oldValues}\nAfter\n{newValues}",
            Values = values,
            CommandSql = oldSql.Update(table, newSql), UndoSql = newSql.Update(table, oldSql)
        };
    }

    internal static byte[] ApplyChanges(LogRecord row, byte[] source, bool reverse)
    {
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
        return output.ToArray();
    }
}
