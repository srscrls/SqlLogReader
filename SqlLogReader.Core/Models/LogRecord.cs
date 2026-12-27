namespace SqlLogReader.Core.Models;

public sealed record LogRecord(string Lsn, string? TransactionId, string? Operation,
    string? Context, string? AllocationUnit, string? PageId, string? SlotId, string? Length);
