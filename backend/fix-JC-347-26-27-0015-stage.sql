-- 24.12.2026  JobCardScanner DB - one-off fix for JC/347/26-27/0015
-- Its Material Transfer and Repair Bill were deleted BEFORE the API rule "deleted last bill -> back to Estimate Created"
-- was in place, so the job card stayed at "Ready for Delivery". This puts it back to "Estimate Created" exactly as the
-- API now does on delete: closes the open stage row, adds an "Estimate Created" history row, reopens the job card
-- if it is Closed. It does NOTHING if the job card still has a live (not deleted, not Cancelled) repair bill.
-- Run STEP 1 first and check the output; then run STEP 2.

DECLARE @no nvarchar(50) = N'JC/347/26-27/0015';
DECLARE @jc uniqueidentifier, @dealer uniqueidentifier;
SELECT @jc = Id, @dealer = DealerId FROM dbo.JobCards WHERE JobCardNumber = @no;

-- STEP 1: current state (expect: 1 job card, live_bills = 0, stage = ready_for_delivery)
SELECT j.JobCardNumber, j.Status, s.StageKey, s.Label, j.ClosedAt, j.ActualDeliveryAt,
       (SELECT COUNT(*) FROM dbo.RepairBillDocs r WHERE r.JobCardId = j.Id AND ISNULL(r.IsDeleted,0) = 0 AND r.Status <> 'Cancelled') AS live_bills,
       (SELECT COUNT(*) FROM dbo.MaterialTransferDocs m WHERE m.JobCardId = j.Id AND ISNULL(m.Status,'') <> 'Cancelled') AS live_mts
FROM dbo.JobCards j LEFT JOIN dbo.WorkflowStages s ON s.Id = j.CurrentStageId
WHERE j.Id = @jc;

-- STEP 2: move back to Estimate Created
BEGIN TRAN;
DECLARE @est uniqueidentifier, @estSeq int, @curSeq int;
SELECT TOP 1 @est = Id, @estSeq = Seq FROM dbo.WorkflowStages
 WHERE StageKey = 'estimate_created' AND Active = 1 AND (DealerId IS NULL OR DealerId = @dealer)
 ORDER BY CASE WHEN DealerId IS NULL THEN 1 ELSE 0 END;
SELECT @curSeq = s.Seq FROM dbo.JobCards j JOIN dbo.WorkflowStages s ON s.Id = j.CurrentStageId WHERE j.Id = @jc;

IF @jc IS NOT NULL AND @est IS NOT NULL AND ISNULL(@curSeq, -1) > @estSeq
   AND NOT EXISTS (SELECT 1 FROM dbo.RepairBillDocs r WHERE r.JobCardId = @jc AND ISNULL(r.IsDeleted,0) = 0 AND r.Status <> 'Cancelled')
BEGIN
    UPDATE dbo.JobCardStageHistories SET ExitedAt = SYSUTCDATETIME() WHERE JobCardId = @jc AND ExitedAt IS NULL;
    INSERT dbo.JobCardStageHistories (Id, JobCardId, StageId, EnteredAt, ExitedAt, ChangedById, Notes)
    VALUES (NEWID(), @jc, @est, SYSUTCDATETIME(), NULL, NULL, N'Moved back: Material Transfer and Repair Bill were deleted (data fix 24.12.2026).');
    UPDATE dbo.JobCards
       SET CurrentStageId = @est,
           Status = CASE WHEN Status = 'Closed' THEN 'InProgress' ELSE Status END,
           ActualDeliveryAt = CASE WHEN Status = 'Closed' AND ActualDeliveryAt IS NOT NULL AND ClosedAt IS NOT NULL
                                    AND ABS(DATEDIFF(SECOND, ActualDeliveryAt, ClosedAt)) < 60 THEN NULL ELSE ActualDeliveryAt END,
           ClosedAt = CASE WHEN Status = 'Closed' THEN NULL ELSE ClosedAt END,
           UpdatedAt = SYSUTCDATETIME()
     WHERE Id = @jc;
    PRINT 'Moved back to Estimate Created.';
END
ELSE PRINT 'Nothing changed (job card not found, already at/before Estimate Created, or it still has a live repair bill).';

-- check, then COMMIT (or ROLLBACK to undo)
SELECT j.JobCardNumber, j.Status, s.Label FROM dbo.JobCards j LEFT JOIN dbo.WorkflowStages s ON s.Id = j.CurrentStageId WHERE j.Id = @jc;
-- COMMIT;
-- ROLLBACK;
