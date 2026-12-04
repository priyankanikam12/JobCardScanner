-- 2026-12-04 Part Upload page: Stock Transfer between locations of one dealer + manual Activate / Deactivate of a location.
-- Run once on JobCardScannerDb (safe to run again). Run it BEFORE using the new Stock Transfer / Location buttons; the rest of the app does not depend on it.

IF OBJECT_ID(N'dbo.PartStockTransfers', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PartStockTransfers (
        Id               uniqueidentifier NOT NULL CONSTRAINT PK_PartStockTransfers PRIMARY KEY,
        DealerId         uniqueidentifier NOT NULL,
        TransferNo       nvarchar(40)     NOT NULL,
        FromLocationCode nvarchar(30)     NOT NULL,
        ToLocationCode   nvarchar(30)     NOT NULL,
        TransferDate     date             NOT NULL,
        Remarks          nvarchar(300)    NULL,
        TotalLines       int              NOT NULL,
        TotalQty         decimal(14,2)    NOT NULL,
        CreatedBy        nvarchar(120)    NULL,
        CreatedAt        datetime2        NOT NULL
    );
    CREATE INDEX IX_PartStockTransfers_Dealer_Date ON dbo.PartStockTransfers (DealerId, TransferDate DESC);
    CREATE INDEX IX_PartStockTransfers_TransferNo ON dbo.PartStockTransfers (TransferNo);
END;

IF OBJECT_ID(N'dbo.PartStockTransferItems', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.PartStockTransferItems (
        Id            uniqueidentifier NOT NULL CONSTRAINT PK_PartStockTransferItems PRIMARY KEY,
        TransferId    uniqueidentifier NOT NULL CONSTRAINT FK_PartStockTransferItems_Transfer REFERENCES dbo.PartStockTransfers(Id) ON DELETE CASCADE,
        PartNo        nvarchar(60)     NOT NULL,
        Description   nvarchar(300)    NULL,
        Qty           decimal(14,2)    NOT NULL,
        FromQtyBefore decimal(14,2)    NULL,
        FromQtyAfter  decimal(14,2)    NULL,
        ToQtyBefore   decimal(14,2)    NULL,
        ToQtyAfter    decimal(14,2)    NULL
    );
    CREATE INDEX IX_PartStockTransferItems_TransferId ON dbo.PartStockTransferItems (TransferId);
END;

-- A location a DealerAdmin switched off by hand. The hourly ERP sync keeps such a location inactive (it would otherwise switch it back on from the ERP).
IF OBJECT_ID(N'dbo.DealerLocationLocks', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.DealerLocationLocks (
        LocationCode  nvarchar(30)  NOT NULL CONSTRAINT PK_DealerLocationLocks PRIMARY KEY,
        Reason        nvarchar(300) NULL,
        LockedBy      nvarchar(120) NULL,
        LockedAt      datetime2     NOT NULL
    );
END;
