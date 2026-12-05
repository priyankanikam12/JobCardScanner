using JobCardScanner.Api.Auth;
using JobCardScanner.Api.Data;
using JobCardScanner.Api.Models;
using JobCardScanner.Api.Security;
using JobCardScanner.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace JobCardScanner.Api.Controllers;

/// <summary>
/// 2026-12-04 ("/service-history - also give edit option to update details for CorporateAdmin, SystemAdmin, DealerAdmin"): PUT /api/service-history-overrides saves a correction of one Service History
/// row into JobCardScannerDb (dbo.ServiceHistoryOverride) - never into DMSBAPLDATA, which this app only reads. DmsBaplDataController.ServiceHistory lays the saved values over the DMSBAPLDATA row
/// on every load. Only a value that DIFFERS from the DMSBAPLDATA original is stored; saving a field back to its original value clears that override.
/// DealerAdmin may correct only rows of its OWN dealer (resolved on the server from the login); CorporateAdmin / SystemAdmin may correct any row. Every save is audit-logged with the old and new values.
/// </summary>
[ApiController]
[Route("api/service-history-overrides")]
[Authorize(Policy = Policies.DealerAdminUp)]
public class ServiceHistoryOverridesController : ControllerBase
{
    private readonly JobCardScannerDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly IAuditLogService _audit;
    private readonly IDmsBaplDataService _dmsBaplData;

    public ServiceHistoryOverridesController(JobCardScannerDbContext db, ICurrentUserService currentUser, IAuditLogService audit, IDmsBaplDataService dmsBaplData)
    {
        _db = db;
        _currentUser = currentUser;
        _audit = audit;
        _dmsBaplData = dmsBaplData;
    }

    public record SaveServiceHistoryOverrideRequest(
        int ServiceHistoryId, string ChassisNo, string? RegNo, string? PartyName, string? MobileNumber, string? Model, string? Kms,
        string? Technician, string? Supervisor, string? ServiceHead, string? JobType, string? JobStatus);

    private static string? Clean(string? v, int max) { var t = v?.Trim(); return string.IsNullOrEmpty(t) ? null : (t.Length > max ? t[..max] : t); }
    private static string? Diff(string? edited, string? original) => string.Equals(edited ?? "", original?.Trim() ?? "", StringComparison.Ordinal) ? null : edited;

    /// <summary>GET /api/service-history-overrides/log?chassisNo=... - who changed what on this vehicle's service history (newest first). DealerAdmin sees only its own dealer's entries.</summary>
    [HttpGet("log")]
    public async Task<IActionResult> Log([FromQuery] string chassisNo, [FromQuery] int take = 200)
    {
        var ct = HttpContext.RequestAborted;
        if (string.IsNullOrWhiteSpace(chassisNo)) return Ok(Array.Empty<object>());
        try
        {
            var q = _db.ServiceHistoryEditLogs.AsNoTracking().Where(l => l.ChassisNo == chassisNo.Trim());
            if (_currentUser.Role is not (StaffRole.CorporateAdmin or StaffRole.SystemAdmin))
            {
                var ownCode = _currentUser.DealerId is null ? null
                    : await _db.Dealers.AsNoTracking().Where(d => d.Id == _currentUser.DealerId).Select(d => d.BaplDmsDealerCode).FirstOrDefaultAsync(ct);
                if (string.IsNullOrWhiteSpace(ownCode)) return Ok(Array.Empty<object>());
                q = q.Where(l => l.DealerCode == ownCode);
            }
            var list = await q.OrderByDescending(l => l.ChangedAt).Take(Math.Clamp(take, 1, 500))
                .Select(l => new { l.Id, l.JobNo, l.FieldName, l.OldValue, l.NewValue, l.ChangedBy, l.ChangedByRole, l.ChangedAt }).ToListAsync(ct);
            return Ok(list);
        }
        catch { return Ok(Array.Empty<object>()); }   // log table not created yet
    }

    [HttpPut]
    public async Task<IActionResult> Save([FromBody] SaveServiceHistoryOverrideRequest req)
    {
        var ct = HttpContext.RequestAborted;
        if (req is null || req.ServiceHistoryId <= 0 || string.IsNullOrWhiteSpace(req.ChassisNo))
            return BadRequest(new { message = "Service history row and Chassis No. are required." });

        var mobile = Clean(req.MobileNumber, 30);
        if (mobile is not null && !System.Text.RegularExpressions.Regex.IsMatch(mobile, @"^[0-9+\-\s]{6,30}$"))
            return BadRequest(new { message = "Mobile number can only contain digits (and + - spaces)." });
        var kms = Clean(req.Kms, 30);
        if (kms is not null && !System.Text.RegularExpressions.Regex.IsMatch(kms, @"^[0-9.]{1,30}$"))
            return BadRequest(new { message = "KMS must be a number." });

        try
        {
            if (await _db.Database.SqlQueryRaw<int>("SELECT CASE WHEN OBJECT_ID(N'dbo.ServiceHistoryOverride', N'U') IS NULL THEN 0 ELSE 1 END AS [Value]").SingleAsync(ct) != 1)
                return StatusCode(503, new { message = "Editing is not switched on yet - run the database script 2026-12-04_service_history_override.sql first." });
        }
        catch { return StatusCode(503, new { message = "Editing is not switched on yet - run the database script 2026-12-04_service_history_override.sql first." }); }

        IReadOnlyList<DmsBaplDataServiceHistoryRow> rows;
        try { rows = await _dmsBaplData.GetServiceHistoryAsync(req.ChassisNo.Trim(), ct); }
        catch (InvalidOperationException ex) { return StatusCode(502, new { message = ex.Message }); }
        var original = rows.FirstOrDefault(r => r.Id == req.ServiceHistoryId);
        if (original is null) return NotFound(new { message = "That service history row was not found." });

        if (_currentUser.Role is not (StaffRole.CorporateAdmin or StaffRole.SystemAdmin))
        {
            var ownCode = _currentUser.DealerId is null ? null
                : await _db.Dealers.AsNoTracking().Where(d => d.Id == _currentUser.DealerId).Select(d => d.BaplDmsDealerCode).FirstOrDefaultAsync(ct);
            if (string.IsNullOrWhiteSpace(ownCode) || !string.Equals(ownCode, original.DealerCode, StringComparison.OrdinalIgnoreCase))
                return StatusCode(403, new { message = "You can only correct service history of your own dealer." });
        }

        var row = await _db.ServiceHistoryOverrides.FirstOrDefaultAsync(o => o.ServiceHistoryId == original.Id, ct);
        var isNew = row is null;
        row ??= new ServiceHistoryOverride { ServiceHistoryId = original.Id, DealerCode = original.DealerCode, JobNo = original.JobNo, ChassisNo = original.ChassisNo };

        var eff = (string? o, string? orig) => o ?? orig?.Trim();
        var oldVals = new Dictionary<string, string?>
        {
            ["Reg No"] = eff(row.RegNo, original.RegNo), ["Party Name"] = eff(row.PartyName, original.PartyName), ["Mobile"] = eff(row.MobileNumber, original.MobileNumber),
            ["Model"] = eff(row.Model, original.Model), ["KMS"] = eff(row.Kms, original.Kms), ["Mechanic"] = eff(row.Technician, original.Technician),
            ["Supervisor"] = eff(row.Supervisor, original.Supervisor), ["Job Head"] = eff(row.ServiceHead, original.ServiceHead), ["Job Type"] = eff(row.JobType, original.JobType),
            ["Status"] = eff(row.JobStatus, original.JobStatus),
        };
        var before = new { row.RegNo, row.PartyName, row.MobileNumber, row.Model, row.Kms, row.Technician, row.Supervisor, row.ServiceHead, row.JobType, row.JobStatus };
        row.RegNo = Diff(Clean(req.RegNo, 40), original.RegNo);
        row.PartyName = Diff(Clean(req.PartyName, 200), original.PartyName);
        row.MobileNumber = Diff(mobile, original.MobileNumber);
        row.Model = Diff(Clean(req.Model, 120), original.Model);
        row.Kms = Diff(kms, original.Kms);
        row.Technician = Diff(Clean(req.Technician, 120), original.Technician);
        row.Supervisor = Diff(Clean(req.Supervisor, 120), original.Supervisor);
        row.ServiceHead = Diff(Clean(req.ServiceHead, 120), original.ServiceHead);
        row.JobType = Diff(Clean(req.JobType, 120), original.JobType);
        row.JobStatus = Diff(Clean(req.JobStatus, 60), original.JobStatus);
        row.UpdatedAt = DateTime.UtcNow;
        row.UpdatedBy = _currentUser.UserName;

        var anyOverride = row.RegNo is not null || row.PartyName is not null || row.MobileNumber is not null || row.Model is not null || row.Kms is not null
            || row.Technician is not null || row.Supervisor is not null || row.ServiceHead is not null || row.JobType is not null || row.JobStatus is not null;
        if (isNew && anyOverride) _db.ServiceHistoryOverrides.Add(row);
        else if (!isNew && !anyOverride) _db.ServiceHistoryOverrides.Remove(row);   // everything is back to the original: drop the correction
        else if (isNew) return Ok(new { saved = false });                          // nothing changed on a row that never had a correction
        await _db.SaveChangesAsync(ct);

        // 2026-12-05: field-level change log (who / role / when / old -> new) shown on the Service History page. Best effort: a missing log table never blocks the correction.
        try
        {
            var newVals = new Dictionary<string, string?>
            {
                ["Reg No"] = eff(row.RegNo, original.RegNo), ["Party Name"] = eff(row.PartyName, original.PartyName), ["Mobile"] = eff(row.MobileNumber, original.MobileNumber),
                ["Model"] = eff(row.Model, original.Model), ["KMS"] = eff(row.Kms, original.Kms), ["Mechanic"] = eff(row.Technician, original.Technician),
                ["Supervisor"] = eff(row.Supervisor, original.Supervisor), ["Job Head"] = eff(row.ServiceHead, original.ServiceHead), ["Job Type"] = eff(row.JobType, original.JobType),
                ["Status"] = eff(row.JobStatus, original.JobStatus),
            };
            var now = DateTime.UtcNow;
            foreach (var (field, nv) in newVals)
            {
                if (string.Equals(oldVals[field] ?? "", nv ?? "", StringComparison.Ordinal)) continue;
                _db.ServiceHistoryEditLogs.Add(new ServiceHistoryEditLog
                {
                    ServiceHistoryId = original.Id, DealerCode = original.DealerCode, JobNo = original.JobNo, ChassisNo = original.ChassisNo, FieldName = field,
                    OldValue = oldVals[field], NewValue = nv, ChangedBy = _currentUser.UserName, ChangedByRole = _currentUser.Role.ToString(), ChangedAt = now,
                });
            }
            await _db.SaveChangesAsync(ct);
        }
        catch { /* log table not created yet */ }

        try { await _audit.LogAsync("ServiceHistory.Edit", "ServiceHistory", original.Id.ToString(), new
        {
            original.JobNo, original.ChassisNo, Before = before,
            After = new { row.RegNo, row.PartyName, row.MobileNumber, row.Model, row.Kms, row.Technician, row.Supervisor, row.ServiceHead, row.JobType, row.JobStatus },
        }); } catch { /* audit is best effort */ }
        return Ok(new { saved = true, cleared = !anyOverride });
    }
}
