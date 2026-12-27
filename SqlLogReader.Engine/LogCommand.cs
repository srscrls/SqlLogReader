using SqlLogReader.Core.Models;

namespace SqlLogReader.Engine;

// One physical base-row change, not necessarily one original SQL statement.
public sealed record LogCommand(LogRecord Row, IReadOnlyList<LogRecord> Entries)
{
    public string CompactSql
    {
        get
        {
            var text = Row.CommandSql ?? Row.Details ?? "Unavailable";
            // Shorten only the target identifier. Quoted data can itself contain a table name.
            if (Row.CommandSql != null && Row.QualifiedTable is { } table)
            {
                var match = System.Text.RegularExpressions.Regex.Match(table, @"^\[(?:[^\]]|\]\])+\]\.(?=\[(?:[^\]]|\]\])+\]\.\[)");
                int start = text.IndexOf(table, StringComparison.Ordinal);
                if (match.Success && start >= 0) text = text.Remove(start, match.Length);
            }
            return text.Replace("\n  AND ", " AND ", StringComparison.Ordinal).ReplaceLineEndings(" ");
        }
    }

    public string Name => Row.Operation switch
    {
        "LOP_INSERT_ROWS" => "INSERT",
        "LOP_DELETE_ROWS" => "DELETE",
        _ => "UPDATE"
    };

    public static LogCommand[] Group(IReadOnlyList<LogRecord> rows)
    {
        var commands = new List<LogCommand>();
        var changes = rows.Where(r => !r.IsCompensation && r.IndexId != null &&
            r.Context is "LCX_HEAP" or "LCX_CLUSTERED" or "LCX_MARK_AS_GHOST" or "LCX_INDEX_LEAF" &&
            (r.IsUpdate || r.Operation is "LOP_INSERT_ROWS" or "LOP_DELETE_ROWS"));
        foreach (var transaction in changes.GroupBy(r => r.TransactionId))
        {
            var stream = transaction.ToArray();
            for (int i = 0; i < stream.Length; i++)
            {
                var row = stream[i];
                if (row.IndexId > 1 || row.Context == "LCX_INDEX_LEAF") continue;
                var entries = new List<LogRecord> { row };
                commands.Add(new(row, entries));
                if (row.TransactionId is null or "0000:00000000" || row.ChangeSequence == null) continue;

                // SQL Server can remove secondary keys before a base DELETE.
                // INSERT and in-place UPDATE normally maintain the index afterwards.
                // Never cross a filtered change or assume a lone index delete is an update.
                int step = row.Operation == "LOP_DELETE_ROWS" ? -1 : 1;
                bool Related(int j) => j >= 0 && j < stream.Length && stream[j].IndexId > 1 &&
                    stream[j].TableName == row.TableName && stream[j].ChangeSequence == row.ChangeSequence + j - i;
                var seen = new HashSet<int>();
                for (int j = i + step; Related(j); j += step)
                {
                    var index = stream[j];
                    if (!seen.Add(index.IndexId!.Value)) break;
                    if (row.IsUpdate && index.Operation == "LOP_DELETE_ROWS" && Related(j + 1) &&
                        stream[j + 1].IndexId == index.IndexId && stream[j + 1].Operation == "LOP_INSERT_ROWS")
                    {
                        entries.Add(index);
                        entries.Add(stream[++j]);
                    }
                    else if (row.IsUpdate ? index.IsUpdate : index.Operation == row.Operation)
                        entries.Add(index);
                    else break;
                }
                if (step < 0) entries.Reverse();
            }
        }
        return commands.OrderBy(c => c.Row.Lsn, StringComparer.Ordinal).ToArray();
    }
}
