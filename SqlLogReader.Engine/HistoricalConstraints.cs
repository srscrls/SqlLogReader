using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlLogReader.Core.Models;

namespace SqlLogReader.Engine;

internal sealed partial record HistoricalTables
{
    private static string Expression(ILookup<string, byte[]> metadata, byte[] constraint, int? codePage)
    {
        var value = metadata["sysobjvalues"].Single(b => b.Length > 32 && b[4] == 1 &&
            I(b, 5) == I(constraint, 4) && I(b, 9) == 0 && I(b, 13) == 0);
        Check(S(value, 20) == 2 && S(value, 22) == 32 && S(value, 24) == value.Length);
        var text = DdlDecoder.ReadText(value.AsSpan(32), I(value, 28), codePage)
            ?? throw new InvalidDataException("Unsupported expression encoding.");
        // Require one complete scalar or predicate, never a batch or a prefix.
        var parser = new TSql170Parser(true);
        using var reader = new StringReader(text);
        IList<ParseError> errors;
        TSqlFragment fragment = constraint[17] == 'C'
            ? parser.ParseBooleanExpression(reader, out errors)
            : parser.ParseExpression(reader, out errors);
        Check(errors.Count == 0 && fragment != null && fragment.StartOffset == 0 &&
            fragment.FragmentLength == text.Length && text.StartsWith('(') && text.EndsWith(')'));
        return text;
    }

    private static string CheckClause(ILookup<string, byte[]> metadata, byte[] constraint, int? codePage)
    {
        Check(constraint[14] == 0); // Disabled, untrusted and replication-specific states need separate DDL.
        return $"CONSTRAINT {Q(Name(constraint, 52))} CHECK {Expression(metadata, constraint, codePage)}";
    }

    private static string ForeignKey(LogRecord drop, byte[] foreign, Dictionary<int, string> columns,
        ILookup<string?, LogRecord> deletes, LogRecord[] catalog)
    {
        Check((foreign[14] & 15) == 0);
        var refs = deletes[drop.TransactionId].Where(r => r.Catalog == "syssingleobjrefs" &&
            r.Image is [16, 0, 25, 0, ..] and { Length: 28 } b && I(b, 5) == I(foreign, 4)).ToArray();
        var link = refs.Single(r => r.Image![4] == 27 && I(r.Image, 9) == 0);
        int target = I(link.Image!, 13), key = I(link.Image!, 17);
        // Resolve the referenced table from its own DROP, even when it shares
        // the child's transaction. Otherwise use the verified surviving key.
        var parent = catalog.FirstOrDefault(r => r.Catalog == "sysschobjs" && r.Operation == "LOP_DELETE_ROWS" &&
            r.TransactionStatus == "Committed" && IsTable(r.Image!) && I(r.Image!, 4) == target &&
            (r.TransactionId == drop.TransactionId || string.CompareOrdinal(r.Lsn, drop.Lsn) > 0));
        var referenced = parent == null ? link.ReferencedKey : LoggedKey(parent, deletes[parent.TransactionId], target, key);
        if (referenced == null) throw new InvalidDataException("Missing referenced key.");

        // Classes 28 and 29 pair the local and referenced column IDs by constraint ordinal.
        Dictionary<int, int> Mapping(int kind, int owner) => refs.Select(r => r.Image!)
            .Where(b => b[4] == kind && I(b, 13) == owner).ToDictionary(b => I(b, 9), b => I(b, 17));
        var local = Mapping(28, I(drop.Image!, 4));
        var remote = Mapping(29, target);
        Check(local.Count > 0 && local.Count == remote.Count && local.Values.Distinct().Count() == local.Count &&
            remote.Count == referenced.Columns.Count && remote.Values.Distinct().Count() == remote.Count);
        var left = new List<string>();
        var right = new List<string>();
        for (int i = 1; i <= local.Count; i++)
        {
            Check(local.ContainsKey(i) && remote.ContainsKey(i) && columns.ContainsKey(local[i]) &&
                referenced.Columns.ContainsKey(remote[i]));
            left.Add(columns[local[i]]);
            right.Add(Q(referenced.Columns[remote[i]]));
        }
        static string Action(string operation, int code) => (code & 3) switch
        {
            1 => $" ON {operation} CASCADE",
            2 => $" ON {operation} SET NULL",
            3 => $" ON {operation} SET DEFAULT",
            _ => ""
        };
        return $"CONSTRAINT {Q(Name(foreign, 52))} FOREIGN KEY ({string.Join(", ", left)}) " +
            $"REFERENCES {Q(referenced.Schema)}.{Q(referenced.Table)} ({string.Join(", ", right)})" +
            Action("DELETE", foreign[14] >> 6) + Action("UPDATE", foreign[14] >> 4);
    }

    private static ReferencedKey LoggedKey(LogRecord parent, IEnumerable<LogRecord> records, int id, int key)
    {
        var m = records.ToLookup(r => r.Catalog!, r => r.Image!);
        Check(parent.ObjectSchema != null && m["sysidxstats"].Any(b => b.Length >= 43 && I(b, 4) == id &&
            I(b, 8) == key && b[12] is 11 or 43 or 75));
        var ids = m["sysiscols"].Where(b => b.Length >= 32 && I(b, 4) == id && I(b, 8) == key &&
            I(b, 16) is 3 or 7).Select(b => I(b, 20)).ToArray();
        var names = m["syscolpars"].Where(b => b.Length >= 55 && I(b, 4) == id && ids.Contains(I(b, 10)))
            .ToDictionary(b => I(b, 10), b => Name(b, 49));
        Check(names.Count == ids.Length);
        return new(parent.ObjectSchema!, Name(parent.Image!, 52), names);
    }
}
