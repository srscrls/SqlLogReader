using SqlLogReader.Core.Models;

namespace SqlLogReader.Engine;

internal sealed class InsertSqlBuilder
{
    private readonly List<string> names = new();
    private readonly List<string> values = new();
    private readonly List<string> predicates = new();
    private bool identity;

    public void Add(ColumnLayout column, string? value, ReadOnlySpan<byte> bytes)
    {
        string name = "[" + column.Name.Replace("]", "]]") + "]";
        names.Add(name);
        identity |= column.IsIdentity;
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

    public string? Insert(string? table)
    {
        if (table is null) return null;
        string insert = $"INSERT INTO {table} ({string.Join(", ", names)})\nVALUES ({string.Join(", ", values)});";
        return identity
            ? $"SET IDENTITY_INSERT {table} ON;\n{insert}\nSET IDENTITY_INSERT {table} OFF;"
            : insert;
    }

    public string? Delete(string? table)
    {
        if (table is null) return null;
        string match = string.Join("\n  AND ", predicates);
        return $"DELETE TOP (1) FROM {table}\nWHERE {match};";
    }
}
