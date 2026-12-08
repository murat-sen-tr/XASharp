-- Run against the original business database before upgrading coordinator instances.
-- Quiesce XA writers for this schema change. Existing registrations and markers are retained.
SET XACT_ABORT ON;
BEGIN TRANSACTION;

DECLARE @nullable int = COLUMNPROPERTY(OBJECT_ID(N'dbo.XaBranchRegistration'), N'SqlTransactionId', 'AllowsNull');
IF @nullable IS NULL
    THROW 51004, 'Expected dbo.XaBranchRegistration.SqlTransactionId in the participant database.', 1;

IF @nullable = 0
BEGIN
    DROP INDEX IX_XaBranchRegistration_SqlTransactionId ON dbo.XaBranchRegistration;
    ALTER TABLE dbo.XaBranchRegistration ALTER COLUMN SqlTransactionId bigint NULL;
    CREATE INDEX IX_XaBranchRegistration_SqlTransactionId ON dbo.XaBranchRegistration (SqlTransactionId);
END;

COMMIT;
