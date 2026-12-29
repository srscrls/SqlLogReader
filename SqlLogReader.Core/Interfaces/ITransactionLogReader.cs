using SqlLogReader.Core.Models;

namespace SqlLogReader.Core.Interfaces;

public interface ITransactionLogReader
{
    Task<IReadOnlyList<LogRecord>> ReadAsync(string server, string database,
        int limit, bool trustServerCertificate, CancellationToken cancellationToken, bool insertsOnly = false,
        string? backupPath = null, LogFilter? filter = null, bool useVss = false, bool useBackupPages = false,
        IReadOnlyList<string>? backupPaths = null);
}
