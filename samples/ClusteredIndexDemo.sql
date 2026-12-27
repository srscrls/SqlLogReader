-- Run in SqlLogReaderDemo. The SELECT runs before rollback so index names are available.
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF DB_ID() <= 4 OR @@TRANCOUNT <> 0 OR OBJECT_ID(N'dbo.LogReaderIndexDemo') IS NOT NULL
    THROW 50001, 'Use a test database without dbo.LogReaderIndexDemo and no active transaction.', 1;

BEGIN TRANSACTION;
CREATE TABLE dbo.LogReaderIndexDemo
(
    Id int NOT NULL PRIMARY KEY CLUSTERED,
    Code int NOT NULL,
    Quantity int NOT NULL,
    Note nvarchar(30) NOT NULL
);
CREATE NONCLUSTERED INDEX IX_Code ON dbo.LogReaderIndexDemo(Code) INCLUDE (Quantity);

INSERT dbo.LogReaderIndexDemo VALUES (1, 10, 5, N'Alpha');
UPDATE dbo.LogReaderIndexDemo SET Note = N'Bravo' WHERE Id = 1;
UPDATE dbo.LogReaderIndexDemo SET Quantity = 6 WHERE Id = 1;
UPDATE dbo.LogReaderIndexDemo SET Code = 20 WHERE Id = 1;
DELETE dbo.LogReaderIndexDemo WHERE Id = 1;

-- A ghost record can belong to either index. Use the allocation ID to identify it.
SELECT l.[Current LSN], i.type_desc, i.name, l.Operation, l.Context,
       l.[Page ID], l.[Slot ID], l.[Offset in Row], l.[RowLog Contents 0], l.[RowLog Contents 1]
FROM sys.fn_dblog(NULL, NULL) l
JOIN sys.allocation_units a ON a.allocation_unit_id = l.AllocUnitId AND a.type = 1
JOIN sys.partitions p ON p.hobt_id = a.container_id
JOIN sys.indexes i ON i.object_id = p.object_id AND i.index_id = p.index_id
WHERE p.object_id = OBJECT_ID(N'dbo.LogReaderIndexDemo')
  AND l.Operation IN ('LOP_INSERT_ROWS','LOP_MODIFY_ROW','LOP_MODIFY_COLUMNS','LOP_DELETE_ROWS')
  AND l.Context IN ('LCX_CLUSTERED','LCX_INDEX_LEAF','LCX_MARK_AS_GHOST')
ORDER BY l.[Current LSN];
ROLLBACK TRANSACTION;
