-- Run once with unused table and backup names. Use SQLLOG_RESIZE_FROM below
-- with SQLLOG_RESIZE_MODE=Raw or Compressed for VariableWriteWithoutInsert.
USE SqlLogReaderDemo;
GO
SET XACT_ABORT ON;
SET IMPLICIT_TRANSACTIONS OFF;
IF @@TRANCOUNT <> 0 OR DB_NAME() <> N'SqlLogReaderDemo' OR OBJECT_ID('dbo.ResizeF429') IS NOT NULL
    THROW 50000, 'Use an unused fixture and no enclosing transaction.', 1;
CREATE TABLE dbo.ResizeF429(Id int PRIMARY KEY CLUSTERED, V varchar(max), N nvarchar(max), B varbinary(max));
INSERT dbo.ResizeF429 VALUES(1, REPLICATE(CAST('abcd' AS varchar(max)),5000),
    REPLICATE(CAST(N'ABCD' AS nvarchar(max)),2500),
    CONVERT(varbinary(max),REPLICATE(CAST('1234' AS varchar(max)),5000)));
WAITFOR DELAY '00:00:01';
SELECT CONVERT(varchar(23),DATEADD(millisecond,-100,GETDATE()),121) AS SQLLOG_RESIZE_FROM;
UPDATE dbo.ResizeF429 SET V.WRITE('XY''ZY6789',8038,3) WHERE Id=1;
UPDATE dbo.ResizeF429 SET V.WRITE('QR',18002,10) WHERE Id=1;
UPDATE dbo.ResizeF429 SET N.WRITE(NCHAR(945)+NCHAR(26481)+N'XYZ1234',3941,3) WHERE Id=1;
UPDATE dbo.ResizeF429 SET N.WRITE(N'QR',4017,10) WHERE Id=1;
UPDATE dbo.ResizeF429 SET B.WRITE(0x00ff8023456789,17000,3) WHERE Id=1;
UPDATE dbo.ResizeF429 SET B.WRITE(0x00ff,8036,10) WHERE Id=1;
DELETE dbo.ResizeF429 WHERE Id=1;
DECLARE @folder nvarchar(260) = CONVERT(nvarchar(260), SERVERPROPERTY('InstanceDefaultBackupPath'));
DECLARE @compressed nvarchar(512) = @folder + N'\ResizeF429.trn';
DECLARE @raw nvarchar(512) = @folder + N'\ResizeF429Raw.trn';
BACKUP LOG SqlLogReaderDemo TO DISK=@compressed WITH COPY_ONLY, COMPRESSION, CHECKSUM;
BACKUP LOG SqlLogReaderDemo TO DISK=@raw WITH COPY_ONLY, NO_COMPRESSION, CHECKSUM;
