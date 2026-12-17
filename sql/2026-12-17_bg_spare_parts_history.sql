IF COL_LENGTH(N'dbo.PartUploadHistories', N'BgInvoiceNo') IS NULL
    ALTER TABLE [dbo].[PartUploadHistories] ADD [BgInvoiceNo] nvarchar(60) NULL;
GO

IF COL_LENGTH(N'dbo.PartUploadHistories', N'InwardedAt') IS NULL
    ALTER TABLE [dbo].[PartUploadHistories] ADD [InwardedAt] datetime2 NULL;
GO

IF COL_LENGTH(N'dbo.PartUploadHistories', N'BgInvoiceProofFileName') IS NULL
    ALTER TABLE [dbo].[PartUploadHistories] ADD [BgInvoiceProofFileName] nvarchar(255) NULL;
GO

IF COL_LENGTH(N'dbo.PartUploadHistories', N'BgInvoiceProofUrl') IS NULL
    ALTER TABLE [dbo].[PartUploadHistories] ADD [BgInvoiceProofUrl] nvarchar(500) NULL;
GO
