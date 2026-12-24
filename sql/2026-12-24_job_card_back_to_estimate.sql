-- 2026-12-24: send job cards whose repair bill was ALREADY deleted back to the "Estimate Created" step (the app now does this by itself when a bill is deleted).
-- 1) Put the job card number(s) below.  2) Run it as it is: it only PREVIEWS.  3) If the preview is right, change @Apply to 1 and run again.
-- Only a job card with NO live (not deleted) repair bill is touched, and only if it is currently ahead of Estimate Created.
DECLARE @Apply bit = 0;
DECLARE @Cards TABLE (JobCardNo nvarchar(60) PRIMARY KEY);
INSERT INTO @Cards VALUES (N'PUT-JOB-CARD-NO-HERE');      -- e.g. N'JC/270/26-27/1126' ; add more INSERT lines for more cards

SELECT jc.Id, jc.JobCardNumber, jc.Status, cur.StageKey AS CurrentStage, cur.Seq AS CurrentSeq, est.Id AS EstimateStageId, est.Seq AS EstimateSeq,
       (SELECT COUNT(*) FROM dbo.RepairBillDocs r WHERE r.JobCardId = jc.Id AND r.IsDeleted = 0) AS LiveBills,
       CASE WHEN cur.Seq > est.Seq AND NOT EXISTS (SELECT 1 FROM dbo.RepairBillDocs r WHERE r.JobCardId = jc.Id AND r.IsDeleted = 0) THEN 'WILL MOVE' ELSE 'skip' END AS Action
FROM dbo.JobCards jc
JOIN @Cards c ON c.JobCardNo = jc.JobCardNumber
LEFT JOIN dbo.WorkflowStages cur ON cur.Id = jc.CurrentStageId
OUTER APPLY (SELECT TOP 1 s.Id, s.Seq FROM dbo.WorkflowStages s WHERE s.StageKey = 'estimate_created' AND s.Active = 1 AND (s.DealerId IS NULL OR s.DealerId = jc.DealerId) ORDER BY CASE WHEN s.DealerId IS NULL THEN 1 ELSE 0 END) est;

IF @Apply = 1
BEGIN
    BEGIN TRAN;
    DECLARE @t TABLE (JobCardId uniqueidentifier, EstId uniqueidentifier);
    INSERT INTO @t
    SELECT jc.Id, est.Id
    FROM dbo.JobCards jc
    JOIN @Cards c ON c.JobCardNo = jc.JobCardNumber
    JOIN dbo.WorkflowStages cur ON cur.Id = jc.CurrentStageId
    CROSS APPLY (SELECT TOP 1 s.Id, s.Seq FROM dbo.WorkflowStages s WHERE s.StageKey = 'estimate_created' AND s.Active = 1 AND (s.DealerId IS NULL OR s.DealerId = jc.DealerId) ORDER BY CASE WHEN s.DealerId IS NULL THEN 1 ELSE 0 END) est
    WHERE cur.Seq > est.Seq AND NOT EXISTS (SELECT 1 FROM dbo.RepairBillDocs r WHERE r.JobCardId = jc.Id AND r.IsDeleted = 0);

    UPDATE h SET h.ExitedAt = SYSUTCDATETIME() FROM dbo.JobCardStageHistories h JOIN @t t ON t.JobCardId = h.JobCardId WHERE h.ExitedAt IS NULL;
    INSERT INTO dbo.JobCardStageHistories (Id, JobCardId, StageId, Notes, EnteredAt) SELECT NEWID(), t.JobCardId, t.EstId, N'Moved back: repair bill was deleted (manual fix).', SYSUTCDATETIME() FROM @t t;
    UPDATE jc SET jc.CurrentStageId = t.EstId, jc.UpdatedAt = SYSUTCDATETIME() FROM dbo.JobCards jc JOIN @t t ON t.JobCardId = jc.Id;
    SELECT COUNT(*) AS MovedBack FROM @t;
    COMMIT;
END
