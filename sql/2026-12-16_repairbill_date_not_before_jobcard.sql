/* ============================================================================================================
   2026-12-16  Repair Bill date earlier than its Job Card created date  ->  set BillDate = Job Card created date (IST)
   WHY: until now the Repair Bill screen and the API took "today" from UTC. Before 05:30 IST the UTC date is still
        YESTERDAY, so a bill made early in the morning got yesterday's date - earlier than its own job card.
   RULE (now also enforced by the API): BillDate  >=  IST date of JobCards.CreatedAt.
   SAFE BY DESIGN: preview first, backup table, only bills whose date is EARLIER than the job card date are touched,
        bills already pushed to Zoho (dbo.ZohoInvoicePush) are SKIPPED and listed (their Zoho invoice date is already set),
        batched, no long transaction.  Run STEP 1 first and read it.  Database: JobCardScannerDb.
   ============================================================================================================ */

/* ---------- STEP 1 : PREVIEW (changes nothing) ---------- */
SELECT  CASE WHEN zp.BillId IS NULL THEN 'Will be fixed' ELSE 'Already pushed to Zoho - skipped' END AS Action,
        r.Status, COUNT(*) AS Bills
FROM    dbo.RepairBillDocs r
JOIN    dbo.JobCards j ON j.Id = r.JobCardId
LEFT JOIN dbo.ZohoInvoicePush zp ON zp.BillId = r.Id AND zp.Status IN ('Sent','Created')
WHERE   r.IsDeleted = 0
  AND   r.BillDate < CAST(DATEADD(MINUTE, 330, j.CreatedAt) AS date)
GROUP BY CASE WHEN zp.BillId IS NULL THEN 'Will be fixed' ELSE 'Already pushed to Zoho - skipped' END, r.Status
ORDER BY 1, 2;

/* the rows themselves (first 200) */
SELECT TOP (200) r.BillNumber, r.Status, r.BillDate AS CurrentBillDate,
       CAST(DATEADD(MINUTE, 330, j.CreatedAt) AS date) AS JobCardDateIST, j.JobCardNumber,
       CASE WHEN zp.BillId IS NULL THEN 'fix' ELSE 'pushed - skip' END AS Action
FROM   dbo.RepairBillDocs r
JOIN   dbo.JobCards j ON j.Id = r.JobCardId
LEFT JOIN dbo.ZohoInvoicePush zp ON zp.BillId = r.Id AND zp.Status IN ('Sent','Created')
WHERE  r.IsDeleted = 0 AND r.BillDate < CAST(DATEADD(MINUTE, 330, j.CreatedAt) AS date)
ORDER BY r.BillDate DESC;

/* ---------- STEP 2 : BACKUP + FIX (run after checking STEP 1) ---------- */
IF OBJECT_ID('dbo.RepairBillDocs_BillDate_Backup_20261216') IS NULL
BEGIN
    SELECT r.Id, r.BillNumber, r.BillDate AS OldBillDate, CAST(DATEADD(MINUTE, 330, j.CreatedAt) AS date) AS NewBillDate, SYSUTCDATETIME() AS BackedUpAtUtc
    INTO   dbo.RepairBillDocs_BillDate_Backup_20261216
    FROM   dbo.RepairBillDocs r
    JOIN   dbo.JobCards j ON j.Id = r.JobCardId
    WHERE  r.IsDeleted = 0
      AND  r.BillDate < CAST(DATEADD(MINUTE, 330, j.CreatedAt) AS date)
      AND  NOT EXISTS (SELECT 1 FROM dbo.ZohoInvoicePush zp WHERE zp.BillId = r.Id AND zp.Status IN ('Sent','Created'));
END

DECLARE @n int = 1, @total int = 0;
WHILE @n > 0
BEGIN
    UPDATE TOP (1000) r
       SET r.BillDate = CAST(DATEADD(MINUTE, 330, j.CreatedAt) AS date)
    FROM   dbo.RepairBillDocs r
    JOIN   dbo.JobCards j ON j.Id = r.JobCardId
    WHERE  r.IsDeleted = 0
      AND  r.BillDate < CAST(DATEADD(MINUTE, 330, j.CreatedAt) AS date)
      AND  NOT EXISTS (SELECT 1 FROM dbo.ZohoInvoicePush zp WHERE zp.BillId = r.Id AND zp.Status IN ('Sent','Created'));
    SET @n = @@ROWCOUNT;
    SET @total += @n;
END
SELECT @total AS BillsFixed;

/* ---------- STEP 3 : CHECK ---------- */
SELECT COUNT(*) AS StillEarlierThanJobCard_NotPushed
FROM   dbo.RepairBillDocs r
JOIN   dbo.JobCards j ON j.Id = r.JobCardId
WHERE  r.IsDeleted = 0
  AND  r.BillDate < CAST(DATEADD(MINUTE, 330, j.CreatedAt) AS date)
  AND  NOT EXISTS (SELECT 1 FROM dbo.ZohoInvoicePush zp WHERE zp.BillId = r.Id AND zp.Status IN ('Sent','Created'));   -- expect 0

/* ROLLBACK (only if ever needed):
UPDATE r SET r.BillDate = b.OldBillDate
FROM dbo.RepairBillDocs r JOIN dbo.RepairBillDocs_BillDate_Backup_20261216 b ON b.Id = r.Id;
*/
