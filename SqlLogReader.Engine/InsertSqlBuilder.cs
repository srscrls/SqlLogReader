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

        // SQL equality can ignore case, accents and trailing spaces. Compare stored bytes.
        predicates.Add(column.Type is "nvarchar" or "varchar" or "varbinary"
            ? $"DATALENGTH({name}) = {bytes.Length} AND CONVERT(varbinary(max), {name}) = 0x{Convert.ToHexString(bytes)}"
            : $"{name} = {literal}");
    }

    public string? Insert(string? table)
    {
        if (table is null) return null;
        string insert = $"INSERT INTO {table} ({string.Join(", ", names)})\nVALUES ({string.Join(", ", values)});";
        if (!identity) return insert;
        return $"""
            SET IDENTITY_INSERT {table} ON;
            BEGIN TRY
                {insert}
            END TRY
            BEGIN CATCH
                SET IDENTITY_INSERT {table} OFF;
                THROW;
            END CATCH;
            SET IDENTITY_INSERT {table} OFF;
            """;
    }

    public string? Delete(string? table)
    {
        if (table is null) return null;
        string match = string.Join("\n  AND ", predicates);
        return $"""
            -- Undo only when exactly one row matches all original values.
            DELETE TOP (1) FROM {table}
            WHERE {match}
              AND (SELECT COUNT_BIG(*) FROM {table} WITH (UPDLOCK, HOLDLOCK)
                   WHERE {match}) = 1;
            """;
    }
}
