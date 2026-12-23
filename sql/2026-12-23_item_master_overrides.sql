-- 2026-12-23: manual edits of Item Master parts (Item Master page -> Edit, CorporateAdmin / SystemAdmin).
-- One row per edited part; a column holds a value ONLY for a field that was edited (NULL = not edited = keep following BAPL).
-- "Sync from BAPL" re-applies these values after it copies the catalogue, so an edited field is never overwritten; every other field keeps updating from BAPL.
-- Safe to run more than once.
IF OBJECT_ID(N'dbo.ItemMasterOverrides', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ItemMasterOverrides
    (
        ItemCode    nvarchar(60)   NOT NULL CONSTRAINT PK_ItemMasterOverrides PRIMARY KEY,
        ItemName    nvarchar(300)  NULL,
        DisplayName nvarchar(300)  NULL,
        HsnCode     nvarchar(30)   NULL,
        DlrPrice    decimal(18,4)  NULL,
        Sgst        decimal(18,4)  NULL,
        Cgst        decimal(18,4)  NULL,
        Igst        decimal(18,4)  NULL,
        ItemType    nvarchar(100)  NULL,
        Status      varchar(1)     NULL,
        EditedBy    nvarchar(200)  NULL,
        EditedAt    datetime2      NOT NULL CONSTRAINT DF_ItemMasterOverrides_EditedAt DEFAULT SYSUTCDATETIME()
    );
END
GO
-- Check:  SELECT * FROM dbo.ItemMasterOverrides;
-- Undo one part's manual edit (it follows BAPL again at the next sync):  DELETE FROM dbo.ItemMasterOverrides WHERE ItemCode = 'XXXX';
