namespace SqlLogReader.Core.Models;

public static class UpdateHistory
{
    // Return only uninterrupted runs reaching the end of the sample, newest first.
    // A base INSERT belongs to forward replay. Never seed a stale slot after reuse.
    public static IEnumerable<List<int>> MissingInserts(IReadOnlyList<LogRecord> rows)
    {
        var closedPages = new HashSet<string>();
        var sequences = new Dictionary<string, long>();
        var closedSlots = new HashSet<(string, string)>();
        var runs = new Dictionary<(string, string), List<int>>();
        for (int i = rows.Count - 1; i >= 0; i--)
        {
            var row = rows[i];
            if (row.PageId is not { Length: > 0 } page || closedPages.Contains(page)) continue;
            // A filtered-out later change could make the current row unsafe.
            if (row.PageSequence is long sequence)
            {
                if (sequence != sequences.GetValueOrDefault(page) + 1)
                {
                    closedPages.Add(page);
                    continue;
                }
                sequences[page] = sequence;
            }
            if (row.SlotId is not { Length: > 0 } slot || slot == "-1" ||
                row.Operation is "LOP_FORMAT_PAGE" or "LOP_DELETE_SPLIT" or "LOP_EXPUNGE_ROWS")
            {
                closedPages.Add(page);
                continue;
            }
            var key = (page, slot);
            if (closedSlots.Contains(key)) continue;
            runs.TryGetValue(key, out var run);
            if (!row.HasChanges || row.Context is not ("LCX_HEAP" or "LCX_CLUSTERED") ||
                row.AllocationId == null ||
                (run != null && rows[run[0]].AllocationId != row.AllocationId))
            {
                if (row.Operation == "LOP_INSERT_ROWS") runs.Remove(key);
                closedSlots.Add(key);
                continue;
            }
            if (run == null) runs[key] = run = new();
            run.Add(i);
        }
        return runs.Values;
    }
}
