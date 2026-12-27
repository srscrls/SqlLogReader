using SqlLogReader.Core.Models;

namespace SqlLogReader.Engine;

internal sealed class InsertSqlBuilder
{
    private readonly List<string> names = new();
    private readonly List<string> values = new();
    private readonly List<string> predicates = new();
    private readonly List<bool> identities = new();
    private readonly SortedDictionary<int, int> key = new();

    public void Add(ColumnLayout column, string? value, ReadOnlySpan<byte> bytes)
    {
        string name = "[" + column.Name.Replace("]", "]]") + "]";
        names.Add(name);
        identities.Add(column.IsIdentity);
        if (column.PrimaryKeyOrdinal > 0) key.Add(column.PrimaryKeyOrdinal, names.Count - 1);
        if (value is null)
        {
            values.Add("NULL");
            predicates.Add(name + " IS NULL");
            return;
        }

        string literal = value;
        if (column.Type is "nvarchar" or "varchar")
        {
            string text = value;
            literal = "N'" + text.Replace("'", "''") + "'";
            // Avoid embedded line breaks, batch separators and NUL in copied scripts.
            if (text.Any(char.IsControl) || text.Contains("$("))
                literal = "0x" + Convert.ToHexString(bytes);
        }
        else if (column.Type == "uniqueidentifier")
            literal = "'" + value + "'";
        values.Add(literal);

        predicates.Add($"{name} = {literal}");
    }

    public string? Insert(string? table, bool restoreIdentity)
    {
        if (table is null) return null;
        var included = Enumerable.Range(0, names.Count).Where(i => restoreIdentity || !identities[i]).ToArray();
        if (included.Length == 0) return $"INSERT INTO {table} DEFAULT VALUES;";
        string columns = string.Join(", ", included.Select(i => names[i]));
        string literals = string.Join(", ", included.Select(i => values[i]));
        string insert = $"INSERT INTO {table} ({columns})\nVALUES ({literals});";
        return restoreIdentity && identities.Contains(true)
            ? $"SET IDENTITY_INSERT {table} ON;\n{insert}\nSET IDENTITY_INSERT {table} OFF;"
            : insert;
    }

    private string Limit => key.Count == 0 ? " TOP (1)" : "";
    private string Match => string.Join("\n  AND ", key.Count == 0 ? predicates : key.Values.Select(i => predicates[i]));

    public string Write(string table, string column, string text, int offset, int length)
    {
        if (key.Count == 0) throw new InvalidDataException("A partial update needs a primary key.");
        string name = "[" + column.Replace("]", "]]") + "]";
        string literal = "N'" + text.Replace("'", "''") + "'";
        return $"UPDATE {table}\nSET {name}.WRITE({literal}, {offset}, {length})\nWHERE {Match};";
    }

    public string Update(string table, InsertSqlBuilder target)
    {
        var assignments = new List<string>();
        for (int i = 0; i < names.Count; i++)
        {
            if (values[i] == target.values[i]) continue;
            if (identities[i]) throw new InvalidDataException("Identity value changed.");
            assignments.Add($"{names[i]} = {target.values[i]}");
        }
        if (assignments.Count == 0) throw new InvalidDataException("No decoded column changed.");
        return $"UPDATE{Limit} {table}\nSET {string.Join(", ", assignments)}\nWHERE {Match};";
    }

    public string? Delete(string? table)
    {
        if (table is null) return null;
        return $"DELETE{Limit} FROM {table}\nWHERE {Match};";
    }
}
