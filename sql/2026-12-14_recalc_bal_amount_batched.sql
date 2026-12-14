/* 14.12.2026 - Bal Amount = Bal Qty x Bill Price for every part that has a Bill Price.
   WHY AGAIN: the earlier single big UPDATE was cut off by the connection (Msg 4083) and rolled back - the check query still showed ~700 wrong rows.
   THIS VERSION: small batches (1000 rows each, each batch saved on its own), so a dropped connection loses at most one batch; just run it again - it continues where it stopped.
   Rows with a NEGATIVE Bal Qty are left alone (listed at the end for a person to correct the quantity first). Safe to re-run. */
SET NOCOUNT ON;

-- 1) backup of the rows that will change (made once)
IF OBJECT_ID('dbo.PartUploads_BalAmnt_Backup3_20261214') IS NULL
    SELECT *, SYSUTCDATETIME() AS BackedUpAtUtc
    INTO dbo.PartUploads_BalAmnt_Backup3_20261214
    FROM dbo.PartUploads
    WHERE BillPrice > 0 AND BalQty >= 0 AND ABS(ISNULL(BalAmnt, 0) - ROUND(BalQty * BillPrice, 2)) > 0.01;

-- 2) batched fix
DECLARE @n int = 1, @total int = 0;
WHILE @n > 0
BEGIN
    UPDATE TOP (1000) dbo.PartUploads
       SET BalAmnt = ROUND(BalQty * BillPrice, 2)
     WHERE BillPrice > 0 AND BalQty >= 0 AND ABS(ISNULL(BalAmnt, 0) - ROUND(BalQty * BillPrice, 2)) > 0.01;
    SET @n = @@ROWCOUNT;
    SET @total += @n;
END
SELECT @total AS RowsFixed;

-- 3) must be 0
SELECT COUNT(*) AS StillWrong FROM dbo.PartUploads
WHERE BillPrice > 0 AND BalQty >= 0 AND ABS(ISNULL(BalAmnt, 0) - ROUND(BalQty * BillPrice, 2)) > 0.01;

-- 4) rows needing a person: negative quantity
SELECT PartNo, LocationCode, BalQty, BillPrice, BalAmnt FROM dbo.PartUploads WHERE BalQty < 0;
