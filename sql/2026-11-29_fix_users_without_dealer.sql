-- 2026-11-29  "Access not set up yet" - logins with NO dealer.
-- Cause: TenantIsolationFilter refuses every request (even /api/auth/me) of a non-CorporateAdmin/SystemAdmin login whose DealerId is NULL.
-- Role values are stored as the enum NAME or number depending on your mapping - Part A shows what is in your table first.

-- PART A: who is affected (read-only)
SELECT u.Id, u.Email, u.Name, u.Role, u.Designation, u.Active, u.WorkLocationCodes
FROM dbo.Users u
WHERE u.DealerId IS NULL
  AND CAST(u.Role AS nvarchar(30)) NOT IN (N'CorporateAdmin', N'SystemAdmin')
ORDER BY u.Email;
-- (If Role is stored as a number, replace the NOT IN list with the numbers of CorporateAdmin / SystemAdmin.)

-- PART B: proposed dealer for each, from the first Work Area location (read-only preview)
SELECT u.Email, u.WorkLocationCodes, dl.LocationCode, dl.DealerCode, d.Id AS ProposedDealerId, d.Name AS ProposedDealerName
FROM dbo.Users u
CROSS APPLY OPENJSON(u.WorkLocationCodes) j
JOIN dbo.DealerLocations dl ON dl.LocationCode = j.[value]
LEFT JOIN dbo.Dealers d ON d.Id = dl.DealerId
WHERE u.DealerId IS NULL AND ISJSON(u.WorkLocationCodes) = 1
  AND CAST(u.Role AS nvarchar(30)) NOT IN (N'CorporateAdmin', N'SystemAdmin');

-- PART C: apply - ONLY users whose Work Area locations all belong to exactly ONE dealer. Run Part A/B first and check.
BEGIN TRAN;
;WITH one AS (
    SELECT u.Id AS UserId, MIN(dl.DealerId) AS DealerId
    FROM dbo.Users u
    CROSS APPLY OPENJSON(u.WorkLocationCodes) j
    JOIN dbo.DealerLocations dl ON dl.LocationCode = j.[value] AND dl.DealerId IS NOT NULL
    WHERE u.DealerId IS NULL AND ISJSON(u.WorkLocationCodes) = 1
      AND CAST(u.Role AS nvarchar(30)) NOT IN (N'CorporateAdmin', N'SystemAdmin')
    GROUP BY u.Id
    HAVING COUNT(DISTINCT dl.DealerId) = 1
)
UPDATE u SET u.DealerId = one.DealerId
FROM dbo.Users u JOIN one ON one.UserId = u.Id;
SELECT @@ROWCOUNT AS UsersFixed;
-- Check with Part A again, then COMMIT (or ROLLBACK).
-- COMMIT;
-- ROLLBACK;
-- Users still listed by Part A had no Work Area (or locations of several dealers): set their Dealer on Employees page by hand.
-- After the fix the person must sign out and sign in again (the token carries the dealer).
