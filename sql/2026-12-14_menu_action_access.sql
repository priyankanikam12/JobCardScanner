/* 14.12.2026 - Admin: Menu Access -> "Action access" (View / Edit / Delete / Print / Update per role and page). Run once in JobCardScannerDb. Safe to re-run.
   No row for a role + page = today's behaviour (nothing hidden, nothing blocked). */
IF OBJECT_ID('dbo.MenuActionAccess') IS NULL
CREATE TABLE dbo.MenuActionAccess (
  NavKey       varchar(80)   NOT NULL,       -- sidebar key, e.g. repair-bill-new, part-upload
  Role         varchar(40)   NOT NULL,       -- ServiceAdvisor, DealerAdmin, Captain ...
  Actions      varchar(120)  NOT NULL,       -- comma list of the ALLOWED actions: view,edit,delete,print,update (empty = none)
  UpdatedBy    nvarchar(120) NULL,
  UpdatedAtUtc datetime2     NOT NULL DEFAULT SYSUTCDATETIME(),
  CONSTRAINT PK_MenuActionAccess PRIMARY KEY (NavKey, Role)
);
SELECT 'dbo.MenuActionAccess ready' AS Result;




