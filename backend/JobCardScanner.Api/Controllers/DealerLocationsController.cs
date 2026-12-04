using System.Text.RegularExpressions;
using JobCardScanner.Api.Auth;
using JobCardScanner.Api.Data;
using JobCardScanner.Api.Models;
using JobCardScanner.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace JobCardScanner.Api.Controllers;

/// <summary>
/// 2026-11-25: the dealer workshop locations synced from the ERP (see Services/DealerLocationSyncService.cs).
/// GET  /api/dealer-locations?dealerId=&amp;includeInactive=  any signed-in staff. A dealer login always gets its OWN dealer's locations (dealerId is ignored);
///                                                          Corporate / System Admin may pass a dealerId, or none for every dealer. Answers locCode / locName so it can replace
///                                                          /api/bapl-dms/workshops wherever a workshop list is needed.
/// POST /api/dealer-locations/sync                          Corporate / System Admin: run the ERP sync now.
/// </summary>
[ApiController]
[Route("api/dealer-locations")]
[Authorize(Policy = Policies.Staff)]
public class DealerLocationsController : ControllerBase
{
    private readonly JobCardScannerDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly IDealerLocationSyncService _sync;
    private readonly IAuditLogService _audit;

    public DealerLocationsController(JobCardScannerDbContext db, ICurrentUserService currentUser, IDealerLocationSyncService sync, IAuditLogService audit)
    {
        _db = db;
        _currentUser = currentUser;
        _sync = sync;
        _audit = audit;
    }

    private bool IsCorporateOrSystem => _currentUser.Role is StaffRole.CorporateAdmin or StaffRole.SystemAdmin;

    private static int WorkshopNumber(string code)
    {
        var m = Regex.Match(code, @"W(\d+)$", RegexOptions.IgnoreCase);
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : int.MaxValue;
    }

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] Guid? dealerId, [FromQuery] bool includeInactive = false)
    {
        var q = _db.DealerLocations.AsNoTracking().AsQueryable();
        if (!IsCorporateOrSystem)
        {
            var own = _currentUser.DealerId;
            if (own is null) return Ok(Array.Empty<object>());
            q = q.Where(l => l.DealerId == own);
        }
        else if (dealerId.HasValue)
        {
            q = q.Where(l => l.DealerId == dealerId);
        }
        if (!includeInactive) q = q.Where(l => l.IsActive);

        var rows = await q.ToListAsync();
        // 2026-12-04: which inactive locations were switched off by hand (and why) - the Part Upload page's Locations card shows it and offers Activate only for those.
        var locks = includeInactive ? await DealerLocationLocks.LockedAsync(_db, HttpContext.RequestAborted) : new Dictionary<string, DealerLocationLock>(StringComparer.OrdinalIgnoreCase);
        return Ok(rows
            .OrderBy(l => l.DealerCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(l => WorkshopNumber(l.LocationCode))
            .ThenBy(l => l.LocationCode, StringComparer.OrdinalIgnoreCase)
            .Select(l => new
            {
                locCode = l.LocationCode,
                locName = l.LocationName ?? l.LocationCode,
                dealerId = l.DealerId,
                dealerCode = l.DealerCode,
                address = l.Address,
                city = l.City,
                state = l.State,
                pincode = l.Pincode,
                isActive = l.IsActive,
                manuallyDeactivated = locks.ContainsKey(l.LocationCode),
                deactivatedReason = locks.TryGetValue(l.LocationCode, out var lk) ? lk.Reason : null,
                deactivatedBy = locks.TryGetValue(l.LocationCode, out var lk2) ? lk2.LockedBy : null,
            }));
    }

    public record SetLocationActiveRequest(bool IsActive, string? Reason);

    /// <summary>PUT /api/dealer-locations/{locationCode}/active - 2026-12-04 ("active deactive location functionality"): DealerAdmin (own dealer's locations) or Corporate / System Admin switches a location off or on.
    /// A switched-off location disappears from every Location dropdown, cannot be given to an employee's Work Area and cannot receive a stock transfer; its history stays and its stock can still be moved OUT.
    /// The hourly ERP sync keeps it off (dbo.DealerLocationLocks). Only a location switched off by hand can be switched on again here - one the ERP itself marks inactive has to be activated in the ERP.
    /// Deactivating needs a reason (min 5 characters) and warns when the location still holds stock (confirm=true to go ahead).</summary>
    [HttpPut("{locationCode}/active")]
    [Authorize(Policy = Policies.DealerAdminUp)]
    public async Task<IActionResult> SetActive(string locationCode, [FromBody] SetLocationActiveRequest req, [FromQuery] bool confirm = false)
    {
        var ct = HttpContext.RequestAborted;
        var code = (locationCode ?? "").Trim();
        var loc = await _db.DealerLocations.FirstOrDefaultAsync(l => l.LocationCode == code, ct);
        if (loc is null) return NotFound(new { message = "That location does not exist." });
        if (!IsCorporateOrSystem && (_currentUser.DealerId is null || loc.DealerId != _currentUser.DealerId))
            return StatusCode(403, new { message = "You can only switch your own dealer's locations on or off." });
        if (!await DealerLocationLocks.IsReadyAsync(_db, ct))
            return StatusCode(503, new { message = "Activate / Deactivate is not switched on yet - run the database script 2026-12-04_stock_transfer_and_location_lock.sql first." });

        var existingLock = await _db.DealerLocationLocks.FirstOrDefaultAsync(l => l.LocationCode == code, ct);
        if (req.IsActive)
        {
            if (loc.IsActive) return Ok(new { loc.LocationCode, isActive = true });
            if (existingLock is null)
                return BadRequest(new { message = "This location is inactive in the ERP - it has to be activated there, the sync will then switch it on here." });
            _db.DealerLocationLocks.Remove(existingLock);
            loc.IsActive = true;
        }
        else
        {
            var reason = (req.Reason ?? "").Trim();
            if (reason.Length < 5) return BadRequest(new { message = "Give a reason (at least 5 characters) for deactivating the location." });
            if (!loc.IsActive) return Ok(new { loc.LocationCode, isActive = false });
            var stockParts = await _db.PartUploads.AsNoTracking().CountAsync(p => p.LocationCode == code && p.BalQty > 0, ct);
            if (stockParts > 0 && !confirm)
                return Conflict(new { code = "LOCATION_HAS_STOCK", message = $"{loc.LocationName ?? code} still holds stock of {stockParts} part(s). Transfer it to another location first, or confirm to deactivate anyway (the stock stays recorded here and can still be transferred out).", stockParts });
            if (existingLock is null) _db.DealerLocationLocks.Add(new DealerLocationLock { LocationCode = code, Reason = reason.Length > 300 ? reason[..300] : reason, LockedBy = _currentUser.UserName, LockedAt = DateTime.UtcNow });
            else { existingLock.Reason = reason.Length > 300 ? reason[..300] : reason; existingLock.LockedBy = _currentUser.UserName; existingLock.LockedAt = DateTime.UtcNow; }
            loc.IsActive = false;
        }
        await _db.SaveChangesAsync(ct);
        await _audit.LogAsync(req.IsActive ? "DealerLocation.Activate" : "DealerLocation.Deactivate", "DealerLocation", code, new { code, req.IsActive, req.Reason });
        return Ok(new { loc.LocationCode, isActive = loc.IsActive });
    }

    [HttpPost("sync")]
    [Authorize(Policy = Policies.CorporateAdminUp)]
    public async Task<IActionResult> Sync()
    {
        try
        {
            var result = await _sync.SyncAsync(HttpContext.RequestAborted);
            await _audit.LogAsync("DealerLocation.Sync", "DealerLocation", "all",
                new { result.SourceRows, result.Added, result.Updated, result.Reactivated, result.Deactivated, result.UnmatchedLocations, result.DealerAdminsUpdated });
            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return StatusCode(502, new { message = ex.Message });
        }
    }
}