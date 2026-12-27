using System.Globalization;

namespace SqlLogReader.Core.Models;

public sealed record LogFilter(string Operation = "", string Table = "", string TransactionId = "",
    DateTime? From = null, DateTime? Until = null, string TransactionStatus = "", string Username = "",
    bool HideZero = false, bool HideSystem = false)
{
    public static DateTime? ParseTime(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateTime.TryParseExact(value.Trim(), ["yyyy-MM-dd", "yyyy-MM-dd HH:mm",
            "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFF"], CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var time)) return time;
        throw new FormatException("Use yyyy-MM-dd with optional HH:mm:ss.fff for transaction start times.");
    }

    public bool Matches(LogRecord row)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        return (!HideZero || row.TransactionId != "0000:00000000") &&
            (!HideSystem || !row.IsSystemTransaction) &&
            (Operation.Length == 0 || (Operation == "UPDATE" ? row.IsUpdate :
                string.Equals(row.Operation, Operation, comparison))) &&
            (TransactionId.Length == 0 || string.Equals(row.TransactionId, TransactionId, comparison)) &&
            (TransactionStatus.Length == 0 || string.Equals(row.TransactionStatus, TransactionStatus, comparison)) &&
            (Username.Length == 0 || row.Username?.Contains(Username, comparison) == true) &&
            (Table.Length == 0 || row.AllocationUnit?.Contains(Table, comparison) == true ||
                row.TableName?.Contains(Table, comparison) == true) &&
            (From == null || row.BeginTime >= From) && (Until == null || row.BeginTime < Until);
    }
}
