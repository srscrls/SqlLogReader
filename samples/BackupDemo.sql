-- Run after samples/InsertDemo.sql and the initial full backup in a FULL recovery test database.
-- Set SQLLOG_TEST_TRN to the resulting file's absolute path on the SQL Server host.
SET XACT_ABORT ON;
IF DB_ID() <= 4 OR @@TRANCOUNT <> 0 OR EXISTS (SELECT 1 FROM dbo.LogReaderInsertDemo WHERE Id IN (79283,79284))
    THROW 50001, 'Select a test database with the demo table and unused IDs 79283 and 79284.', 1;

BEGIN TRANSACTION;
INSERT dbo.LogReaderInsertDemo (Id, Name, Quantity, Payload) VALUES (79283, N'Carlos', -2, 0xCAFE);
UPDATE dbo.LogReaderInsertDemo SET Name = N'Hari' WHERE Id = 79283;
DELETE dbo.LogReaderInsertDemo WHERE Id = 79283;
INSERT dbo.LogReaderInsertDemo (Id, Name, Quantity, Payload) VALUES (79284, REPLICATE(N'Z',40), 10, 0xCAFE);
UPDATE dbo.LogReaderInsertDemo SET Quantity = 11, Payload = 0xABCD WHERE Id = 79284;
DELETE dbo.LogReaderInsertDemo WHERE Id = 79284;
ROLLBACK TRANSACTION;

DECLARE @file nvarchar(4000) = CONVERT(nvarchar(3700), SERVERPROPERTY('InstanceDefaultBackupPath'))
    + N'\SqlLogReaderDemo_' + CONVERT(nvarchar(36), NEWID()) + N'.trn';
DECLARE @database sysname = DB_NAME();
BACKUP LOG @database TO DISK = @file WITH COPY_ONLY, CHECKSUM;
SELECT @file AS SQLLOG_TEST_TRN;
