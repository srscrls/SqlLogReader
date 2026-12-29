namespace SqlLogReader.Core.Models;

public sealed record ReferencedKey(string Schema, string Table, IReadOnlyDictionary<int, string> Columns);

public sealed record LogRecord(string Lsn, string? TransactionId, string? Operation,
    string? Context, string? AllocationUnit, string? PageId, string? SlotId, string? Length)
{
    public long? AllocationId { get; init; }
    public DateTime? BeginTime { get; init; }
    public string TransactionStatus { get; init; } = "Unknown";
    public string? Username { get; init; }
    public string? TableName { get; init; }
    public int? IndexId { get; init; }
    public string? IndexName { get; init; }
    public ReferencedKey? ReferencedKey { get; init; }
    public bool FilteredHistory { get; init; }
    public string? Catalog { get; init; }
    public string? ObjectSchema { get; init; }
    public int? DatabaseCodePage { get; init; }
    public bool IsCompensation { get; init; }
    // Cumulative LOB data and tree changes in this transaction before filtering.
    public long? LobSequence { get; init; }
    public long? ChangeSequence { get; init; }
    // Newest first within the physical page, numbered before SQL filtering.
    public long? PageSequence { get; init; }
    public byte[]? Image { get; init; }
    public RowModification? Modification { get; init; }
    public IReadOnlyList<RowModification>? ColumnChanges { get; init; }
    public bool IsUpdate => Operation is "LOP_MODIFY_ROW" or "LOP_MODIFY_COLUMNS";
    public bool HasChanges => Operation switch
    {
        "LOP_MODIFY_ROW" => Modification != null,
        "LOP_MODIFY_COLUMNS" => ColumnChanges is { Count: > 0 },
        _ => false
    };
    public string? CurrentImageError { get; init; }
    public bool FromDbccPage { get; init; }
    public byte[]? CurrentImage { get; init; }
    public IReadOnlyList<ColumnLayout>? Columns { get; init; }
    public string? DecodeStatus { get; init; }
    public string? QualifiedTable { get; init; }
    public string? CommandSql { get; init; }
    public string? UndoSql { get; init; }
    public string? Details { get; init; }
    public IReadOnlyList<DecodedValue> Values { get; init; } = [];
}

// A missing side of an INSERT/DELETE is null. A database null is displayed as "NULL".
public sealed record DecodedValue(string Name, string Type, string? Before, string? After)
{
    public bool Changed => Before != After;
}

public sealed record RowModification(int Offset, int Size, byte[] OldBytes, byte[] NewBytes, int? NewOffset = null);

public sealed record ColumnLayout(int Ordinal, string Name, string Type, int Size, bool Nullable,
    int? CodePage = null, bool IsIdentity = false, int PrimaryKeyOrdinal = 0, int Precision = 0, int Scale = 0,
    PhysicalColumn? Storage = null, bool IsComputed = false);

// SQL Server numbers null bits and variable slots from 1. Negative offsets
// identify variable slots. Counts include dropped and persisted columns.
public sealed record PhysicalColumn(int Offset, int NullBit, int BitPosition, int ColumnCount, int VariableCount);
