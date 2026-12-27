-- Run once on a fresh SqlLogReaderDemo. Keep the empty table for column metadata.
-- Run VerifyTextLobCommandsAndUndo with SQLLOG_TEXT_LOB set to VSS, Raw or Compressed.
USE SqlLogReaderDemo;
GO
SET XACT_ABORT ON;
SET IMPLICIT_TRANSACTIONS OFF;
IF @@TRANCOUNT <> 0 OR DB_NAME() <> N'SqlLogReaderDemo' OR OBJECT_ID('dbo.LobDmlTestA731') IS NOT NULL
    THROW 50000, 'Use a fresh demo database and a session without an active transaction.', 1;

CREATE TABLE dbo.LobDmlTestA731
(
    Id int NOT NULL PRIMARY KEY CLUSTERED,
    V varchar(max) NOT NULL,
    N nvarchar(max) NOT NULL
);

INSERT dbo.LobDmlTestA731 VALUES
(1, REPLICATE(CAST('initial ''abc'' 0123456789|' AS varchar(max)),600)+'end1',
    REPLICATE(CAST(N'initial ''abc'' '+NCHAR(26481)+NCHAR(20140)+N'|' AS nvarchar(max)),600)+N'end1');

UPDATE dbo.LobDmlTestA731
SET V=REPLICATE(CAST('changed ''xyz'' 9876543210|' AS varchar(max)),700)+'end2',
    N=REPLICATE(CAST(N'changed ''xyz'' '+NCHAR(945)+NCHAR(946)+N'|' AS nvarchar(max)),700)+N'end2'
WHERE Id=1;

DELETE dbo.LobDmlTestA731 WHERE Id=1;

-- Requires FULL recovery with an established backup chain and unused filenames.
DECLARE @folder nvarchar(260) = CONVERT(nvarchar(260), SERVERPROPERTY('InstanceDefaultBackupPath'));
DECLARE @compressed nvarchar(512) = @folder + N'\LobDmlTestA731.trn';
DECLARE @raw nvarchar(512) = @folder + N'\LobDmlTestA731Raw.trn';
BACKUP LOG SqlLogReaderDemo TO DISK=@compressed WITH COPY_ONLY, COMPRESSION, CHECKSUM;
BACKUP LOG SqlLogReaderDemo TO DISK=@raw WITH COPY_ONLY, NO_COMPRESSION, CHECKSUM;
