-- 2026-12-04 Service History page: hand-corrected details of a service-history row. The rows themselves live in DMSBAPLDATA (read-only for this app), so a correction is stored HERE
-- (one row per DMS_ServiceHistory.Id) and laid over the DMSBAPLDATA values every time the page loads - the same idea as dbo.VehicleSaleOverride for Reg No.
-- Run once on JobCardScannerDb (safe to run again). Until it is run, the Service History page works exactly as before and Save shows a clear "run the script" message.
IF OBJECT_ID(N'dbo.ServiceHistoryOverride', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ServiceHistoryOverride (
        Id               uniqueidentifier NOT NULL CONSTRAINT PK_ServiceHistoryOverride PRIMARY KEY,
        ServiceHistoryId int              NOT NULL,
        DealerCode       nvarchar(30)     NULL,
        JobNo            nvarchar(60)     NULL,
        ChassisNo        nvarchar(60)     NULL,
        RegNo            nvarchar(40)     NULL,
        PartyName        nvarchar(200)    NULL,
        MobileNumber     nvarchar(30)     NULL,
        Model            nvarchar(120)    NULL,
        Kms              nvarchar(30)     NULL,
        Technician       nvarchar(120)    NULL,
        Supervisor       nvarchar(120)    NULL,
        ServiceHead      nvarchar(120)    NULL,
        JobType          nvarchar(120)    NULL,
        JobStatus        nvarchar(60)     NULL,
        CreatedAt        datetime2        NOT NULL,
        UpdatedAt        datetime2        NULL,
        UpdatedBy        nvarchar(120)    NULL
    );
    CREATE UNIQUE INDEX UQ_ServiceHistoryOverride_ServiceHistoryId ON dbo.ServiceHistoryOverride (ServiceHistoryId);
END;

-- 2026-12-05: change log of the Service History page - one row per field changed (who, role, when, old value, new value).
IF OBJECT_ID(N'dbo.ServiceHistoryEditLog', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ServiceHistoryEditLog (
        Id               uniqueidentifier NOT NULL CONSTRAINT PK_ServiceHistoryEditLog PRIMARY KEY,
        ServiceHistoryId int              NOT NULL,
        DealerCode       nvarchar(30)     NULL,
        JobNo            nvarchar(60)     NULL,
        ChassisNo        nvarchar(60)     NULL,
        FieldName        nvarchar(40)     NOT NULL,
        OldValue         nvarchar(300)    NULL,
        NewValue         nvarchar(300)    NULL,
        ChangedBy        nvarchar(120)    NULL,
        ChangedByRole    nvarchar(40)     NULL,
        ChangedAt        datetime2        NOT NULL
    );
    CREATE INDEX IX_ServiceHistoryEditLog_Chassis ON dbo.ServiceHistoryEditLog (ChassisNo, ChangedAt DESC);
END;
