-- 2026-12-03  Stock Report history ("on which day the stock was updated, and how much was left before and now").
-- Run this on JobCardScannerDb BEFORE (or right after) deploying the API. Safe to run twice. Until it is run the app works as before and simply records no history.
IF OBJECT_ID(N'dbo.PartUploadHistories', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PartUploadHistories
    (
        Id              uniqueidentifier NOT NULL CONSTRAINT PK_PartUploadHistories PRIMARY KEY,
        DealerId        uniqueidentifier NOT NULL,
        LocationCode    nvarchar(30)     NOT NULL,
        PartNo          nvarchar(60)     NOT NULL,
        ChangedAt       datetime2        NOT NULL,
        ChangeType      nvarchar(60)     NOT NULL,
        PreviousBalQty  decimal(14,2)    NULL,
        NewBalQty       decimal(14,2)    NULL,
        ChangedBy       nvarchar(120)    NULL,
        Reference       nvarchar(255)    NULL
    );
    CREATE INDEX IX_PartUploadHistories_Key ON dbo.PartUploadHistories (DealerId, LocationCode, PartNo, ChangedAt);
END
GO
SELECT COUNT(*) AS HistoryRows FROM dbo.PartUploadHistories;
