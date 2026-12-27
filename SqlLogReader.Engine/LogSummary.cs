using SqlLogReader.Core.Models;

namespace SqlLogReader.Engine;

public static class LogSummary
{
    public static int CountTransactionIds(IEnumerable<LogRecord> rows) =>
        rows.Select(r => r.TransactionId)
            .Where(id => !string.IsNullOrWhiteSpace(id) && id != "0000:00000000")
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();
}
