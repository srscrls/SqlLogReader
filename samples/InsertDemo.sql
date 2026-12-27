-- Run once in a disposable user database. This leaves a small table for metadata lookup.
-- In the viewer select LOP_INSERT_ROWS only and look for dbo.LogReaderInsertDemo.
IF DB_ID() <= 4 OR OBJECT_ID(N'dbo.LogReaderInsertDemo') IS NOT NULL
    THROW 50001, 'Select a user test database without a LogReaderInsertDemo table.', 1;

CREATE TABLE dbo.LogReaderInsertDemo
(
    Id int NOT NULL,
    Name nvarchar(40) NULL,
    Quantity smallint NULL,
    Payload varbinary(16) NULL
) WITH (DATA_COMPRESSION = NONE);

INSERT dbo.LogReaderInsertDemo (Id, Name, Quantity, Payload)
VALUES (101, N'Carlos', -2, 0xCAFE),
       (102, N'', NULL, NULL),
       (103, NULL, 7, NULL);

SELECT * FROM dbo.LogReaderInsertDemo;
-- After checking the viewer, optionally clean up:
-- DROP TABLE dbo.LogReaderInsertDemo;
