-- Run once, then use SQLLOG_BINARY_FROM below and SQLLOG_BINARY_MODE=Raw or Compressed.
USE SqlLogReaderDemo;
GO
SET XACT_ABORT ON;
SET IMPLICIT_TRANSACTIONS OFF;
IF @@TRANCOUNT <> 0 OR DB_NAME() <> N'SqlLogReaderDemo' OR OBJECT_ID('dbo.BinaryWriteD427') IS NOT NULL
    THROW 50000, 'Use an unused fixture and no enclosing transaction.', 1;

CREATE TABLE dbo.BinaryWriteD427(Id int PRIMARY KEY CLUSTERED, Payload varbinary(max) NOT NULL);
INSERT dbo.BinaryWriteD427 VALUES(1, CONVERT(varbinary(max), REPLICATE(CAST('ABCD' AS varchar(max)), 5000)));
WAITFOR DELAY '00:00:01';
SELECT CONVERT(varchar(23), DATEADD(millisecond,-100,GETDATE()),121) AS SQLLOG_BINARY_FROM;
UPDATE dbo.BinaryWriteD427 SET Payload.WRITE(0x00FF80270D0A, 8301, 6) WHERE Id=1;
DECLARE @patch varbinary(max) = CONVERT(varbinary(max), REPLICATE(CAST('Z' AS varchar(max)),8040));
UPDATE dbo.BinaryWriteD427 SET Payload.WRITE(@patch, 0, 8040) WHERE Id=1;
DELETE dbo.BinaryWriteD427 WHERE Id=1;

DECLARE @folder nvarchar(260) = CONVERT(nvarchar(260), SERVERPROPERTY('InstanceDefaultBackupPath'));
DECLARE @compressed nvarchar(512) = @folder + N'\BinaryWriteD427.trn';
DECLARE @raw nvarchar(512) = @folder + N'\BinaryWriteD427Raw.trn';
BACKUP LOG SqlLogReaderDemo TO DISK=@compressed WITH COPY_ONLY, COMPRESSION, CHECKSUM;
BACKUP LOG SqlLogReaderDemo TO DISK=@raw WITH COPY_ONLY, NO_COMPRESSION, CHECKSUM;
