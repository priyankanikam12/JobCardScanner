/* 14.12.2026 - DMS -> Zoho Books location push: outcome table. Run once in JobCardScannerDb. Safe to re-run. Changes nothing else. */
IF OBJECT_ID('dbo.ZohoLocationSync') IS NULL
CREATE TABLE dbo.ZohoLocationSync (
  LocationCode   varchar(40)    NOT NULL PRIMARY KEY,          -- DMS location code, e.g. CUS0288W11
  DealerCode     varchar(30)    NULL,
  ZohoName       nvarchar(120)  NULL,                          -- location_name sent to / found in Zoho
  ZohoLocationId varchar(40)    NULL,                          -- location_id returned by Zoho
  Status         varchar(20)    NOT NULL,                      -- Created / Matched / Failed / Blocked
  LastMessage    nvarchar(500)  NULL,
  Attempts       int            NOT NULL DEFAULT 0,
  CreatedAt      datetime2      NOT NULL DEFAULT SYSUTCDATETIME(),
  UpdatedAt      datetime2      NOT NULL DEFAULT SYSUTCDATETIME(),
  PushedAt       datetime2      NULL
);
SELECT 'dbo.ZohoLocationSync ready' AS Result;
