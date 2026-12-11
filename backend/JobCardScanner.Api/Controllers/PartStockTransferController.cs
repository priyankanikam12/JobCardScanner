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
/// 2026-12-04 ("in /part-upload add stock transfer from 1 location to another - DealerAdmin, only within the locations they have"): moves parts between two locations of the SAME dealer.
///   POST /api/part-uploads/transfers   DealerAdmin (a dealer login only - an org-wide login has no dealer to transfer within). Body: from / to location, date, remarks, lines (partNo + qty).
///   GET  /api/part-uploads/transfers    any signed-in staff; a dealer login sees its own dealer's transfers that touch a location in its Work Area; org-wide logins may pass dealerId.
/// Rules (all enforced here, not only in the screen):
///   * both locations must be locations of the login's dealer (dbo.DealerLocations) and inside the login's Work Area (an empty Work Area = every location of the dealer);
///   * the DESTINATION must be an active location (the source may be inactive - that is how stock is moved out of a location being closed);
///   * every line must exist in the source location's stock with at least the transferred quantity - one short line refuses the whole transfer, nothing is half-moved;
///   * source BalQty goes down and the destination BalQty goes up in ONE SaveChanges together with the transfer document and the Stock Report history rows;
///   * Bal Amount moves in proportion to the quantity (source Bal Amount / source Bal Qty before the move).
/// Needs sql/2026-12-04_stock_transfer_and_location_lock.sql.
/// </summary>
[ApiController]
[Route("api/part-uploads/transfers")]
public class PartStockTransferController : ControllerBase
{
    private readonly JobCardScannerDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly IAuditLogService _audit;
    private readonly ILogger<PartStockTransferController> _logger;

    public PartStockTransferController(JobCardScannerDbContext db, ICurrentUserService currentUser, IAuditLogService audit, ILogger<PartStockTransferController> logger)
    {
        _db = db;
        _currentUser = currentUser;
        _audit = audit;
        _logger = logger;
    }

    private bool IsOrgWideRole => _currentUser.Role is StaffRole.CorporateAdmin or StaffRole.SystemAdmin;

    public record TransferLine(string PartNo, decimal Qty);
    public record CreateTransferRequest(string FromLocationCode, string ToLocationCode, DateOnly TransferDate, string? Remarks, List<TransferLine> Lines, Guid? DealerId = null);

    private async Task<bool> TablesReadyAsync(CancellationToken ct)
    {
        try
        {
            return await _db.Database
                .SqlQueryRaw<int>("SELECT CASE WHEN OBJECT_ID(N'dbo.PartStockTransfers', N'U') IS NULL OR OBJECT_ID(N'dbo.PartStockTransferItems', N'U') IS NULL THEN 0 ELSE 1 END AS [Value]")
                .SingleAsync(ct) == 1;
        }
        catch { return false; }
    }

    [HttpPost]
    [Authorize(Policy = Policies.DealerAdminUp)]
    public async Task<IActionResult> Create([FromBody] CreateTransferRequest req)
    {
        var ct = HttpContext.RequestAborted;
        // 2026-12-11: CorporateAdmin / SystemAdmin transfer stock inside the dealer they pick (req.DealerId); every other login uses its own dealer.
        var dealerOrNull = _currentUser.DealerId ?? (IsOrgWideRole ? req?.DealerId : null);
        if (dealerOrNull is not { } dealerId)
            return BadRequest(new { message = IsOrgWideRole ? "Select the dealer first." : "Stock transfer is done from a dealer login - your login is not linked to a dealer." });
        if (req is null || req.Lines is null || req.Lines.Count == 0)
            return BadRequest(new { message = "Add at least one part to transfer." });
        if (req.Lines.Count > 500) return BadRequest(new { message = "A transfer can carry at most 500 parts - split it into two transfers." });

        var from = (req.FromLocationCode ?? "").Trim();
        var to = (req.ToLocationCode ?? "").Trim();
        if (from.Length == 0 || to.Length == 0) return BadRequest(new { message = "Pick both the From and the To location." });
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) return BadRequest(new { message = "From and To location must be different." });

        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5));
        if (req.TransferDate > today.AddDays(1) || req.TransferDate < today.AddYears(-1))
            return BadRequest(new { message = "Transfer date must be within the last year and not in the future." });

        if (!await TablesReadyAsync(ct))
            return StatusCode(503, new { message = "Stock transfer is not switched on yet - run the database script 2026-12-04_stock_transfer_and_location_lock.sql first." });

        var allowed = _currentUser.WorkLocationCodes.ToList();
        if (!IsOrgWideRole && (!WorkArea.Allows(allowed, from) || !WorkArea.Allows(allowed, to)))
            return StatusCode(403, new { message = "You can only transfer stock between locations in your own Work Area." });

        var locs = await _db.DealerLocations.AsNoTracking()
            .Where(l => l.DealerId == dealerId && (l.LocationCode == from || l.LocationCode == to))
            .Select(l => new { l.LocationCode, l.LocationName, l.IsActive })
            .ToListAsync(ct);
        var fromLoc = locs.FirstOrDefault(l => string.Equals(l.LocationCode, from, StringComparison.OrdinalIgnoreCase));
        var toLoc = locs.FirstOrDefault(l => string.Equals(l.LocationCode, to, StringComparison.OrdinalIgnoreCase));
        if (fromLoc is null || toLoc is null) return BadRequest(new { message = "Both locations must belong to your dealer." });
        if (!toLoc.IsActive) return BadRequest(new { message = $"{toLoc.LocationName ?? toLoc.LocationCode} is inactive - stock can only be transferred INTO an active location." });
        from = fromLoc.LocationCode; to = toLoc.LocationCode;

        // merge repeated part numbers, validate quantities
        var wanted = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in req.Lines)
        {
            var pn = (l.PartNo ?? "").Trim();
            if (pn.Length == 0) return BadRequest(new { message = "A line has no Part No." });
            if (l.Qty <= 0) return BadRequest(new { message = $"Part {pn}: quantity must be greater than zero." });
            if (decimal.Round(l.Qty, 2) != l.Qty) return BadRequest(new { message = $"Part {pn}: quantity can have at most 2 decimals." });
            wanted[pn] = wanted.TryGetValue(pn, out var q) ? q + l.Qty : l.Qty;
        }

        var partNos = wanted.Keys.ToList();
        var srcRows = await _db.PartUploads.Where(p => p.DealerId == dealerId && p.LocationCode == from && partNos.Contains(p.PartNo)).ToListAsync(ct);
        var dstRows = await _db.PartUploads.Where(p => p.DealerId == dealerId && p.LocationCode == to && partNos.Contains(p.PartNo)).ToListAsync(ct);
        var srcBy = srcRows.ToDictionary(p => p.PartNo, StringComparer.OrdinalIgnoreCase);
        var dstBy = dstRows.ToDictionary(p => p.PartNo, StringComparer.OrdinalIgnoreCase);

        var problems = new List<string>();
        foreach (var (pn, qty) in wanted)
        {
            if (!srcBy.TryGetValue(pn, out var s)) problems.Add($"{pn}: not in the stock of {fromLoc.LocationName ?? from}.");
            else if ((s.BalQty ?? 0) < qty) problems.Add($"{pn}: only {(s.BalQty ?? 0):0.##} in stock at {fromLoc.LocationName ?? from}, you asked for {qty:0.##}.");
        }
        if (problems.Count > 0)
            return BadRequest(new { message = "Nothing was transferred. " + string.Join(" ", problems.Take(10)) + (problems.Count > 10 ? $" (+{problems.Count - 10} more)" : "") });

        var dealerCode = await _db.Dealers.AsNoTracking().Where(d => d.Id == dealerId).Select(d => d.Code).FirstOrDefaultAsync(ct) ?? "DLR";
        var yearStart = new DateOnly(req.TransferDate.Year, 1, 1);
        var seq = await _db.PartStockTransfers.AsNoTracking().CountAsync(t => t.DealerId == dealerId && t.TransferDate >= yearStart && t.TransferDate < yearStart.AddYears(1), ct) + 1;
        var doc = new PartStockTransfer
        {
            DealerId = dealerId,
            TransferNo = $"ST-{dealerCode}-{req.TransferDate.Year}-{seq:D5}",
            FromLocationCode = from,
            ToLocationCode = to,
            TransferDate = req.TransferDate,
            Remarks = string.IsNullOrWhiteSpace(req.Remarks) ? null : (req.Remarks.Trim().Length > 300 ? req.Remarks.Trim()[..300] : req.Remarks.Trim()),
            CreatedBy = _currentUser.UserName,
        };

        foreach (var (pn, qty) in wanted)
        {
            var s = srcBy[pn];
            var srcBefore = s.BalQty ?? 0;
            var unitAmount = srcBefore > 0 && s.BalAmnt.HasValue ? s.BalAmnt.Value / srcBefore : (decimal?)null;
            // moving the whole balance moves the whole amount (no rounding residue left behind); a part-quantity moves qty x average unit amount
            var movedAmount = qty >= srcBefore && s.BalAmnt.HasValue ? s.BalAmnt.Value : unitAmount.HasValue ? decimal.Round(unitAmount.Value * qty, 2) : (decimal?)null;

            s.BalQty = srcBefore - qty;
            if (movedAmount.HasValue) s.BalAmnt = (s.BalAmnt ?? 0) - movedAmount.Value;
            s.UpdatedAt = DateTime.UtcNow;

            decimal dstBefore = 0;
            PartUpload d;
            if (dstBy.TryGetValue(pn, out var existing))
            {
                d = existing;
                dstBefore = d.BalQty ?? 0;
                d.BalQty = dstBefore + qty;
                if (movedAmount.HasValue) d.BalAmnt = (d.BalAmnt ?? 0) + movedAmount.Value;
                d.UpdatedAt = DateTime.UtcNow;
            }
            else
            {
                d = new PartUpload
                {
                    DealerId = dealerId, LocationCode = to, ReportDate = req.TransferDate, PartNo = s.PartNo, Description = s.Description,
                    BalQty = qty, BalAmnt = movedAmount, BillPrice = s.BillPrice, HsnSacCode = s.HsnSacCode, GroupName = s.GroupName, ItemType = s.ItemType,
                    SourceFileName = $"Stock transfer {doc.TransferNo}", UploadedBy = _currentUser.UserName, UploadedAt = DateTime.UtcNow,
                };
                _db.PartUploads.Add(d);
            }

            await PartStockHistory.RecordAsync(_db, dealerId, from, s.PartNo, srcBefore, s.BalQty, "Stock transfer out", _currentUser.UserName, $"{doc.TransferNo} to {to}", ct);
            await PartStockHistory.RecordAsync(_db, dealerId, to, s.PartNo, dstBefore, d.BalQty, "Stock transfer in", _currentUser.UserName, $"{doc.TransferNo} from {from}", ct);

            doc.Items.Add(new PartStockTransferItem
            {
                PartNo = s.PartNo, Description = s.Description, Qty = qty,
                FromQtyBefore = srcBefore, FromQtyAfter = s.BalQty, ToQtyBefore = dstBefore, ToQtyAfter = d.BalQty,
            });
        }
        doc.TotalLines = doc.Items.Count;
        doc.TotalQty = doc.Items.Sum(i => i.Qty);
        _db.PartStockTransfers.Add(doc);

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogError(ex, "Stock transfer {No} could not be saved.", doc.TransferNo);
            return StatusCode(500, new { message = "The transfer could not be saved - nothing was moved. " + ex.GetBaseException().Message });
        }

        try { await _audit.LogAsync("PartStockTransfer.Create", "PartStockTransfer", doc.Id.ToString(), new { doc.TransferNo, from, to, doc.TotalLines, doc.TotalQty, doc.Remarks }); }
        catch (Exception ex) { _logger.LogWarning(ex, "Audit entry for PartStockTransfer.Create could not be written."); }

        return Ok(new { doc.Id, doc.TransferNo, doc.TotalLines, doc.TotalQty });
    }

    [HttpGet]
    [Authorize(Policy = Policies.Staff)]
    public async Task<IActionResult> List([FromQuery] DateOnly? dateFrom, [FromQuery] DateOnly? dateTo, [FromQuery] string? locationCode, [FromQuery] Guid? dealerId)
    {
        var ct = HttpContext.RequestAborted;
        if (!await TablesReadyAsync(ct)) return Ok(new { available = false, rows = Array.Empty<object>() });

        var q = _db.PartStockTransfers.AsNoTracking().Include(t => t.Items).AsQueryable();
        if (IsOrgWideRole)
        {
            if (dealerId.HasValue) q = q.Where(t => t.DealerId == dealerId);
        }
        else
        {
            var own = _currentUser.DealerId;
            if (own is null) return Ok(new { available = true, rows = Array.Empty<object>() });
            q = q.Where(t => t.DealerId == own);
            var allowed = _currentUser.WorkLocationCodes.ToList();
            if (allowed.Count > 0) q = q.Where(t => allowed.Contains(t.FromLocationCode) || allowed.Contains(t.ToLocationCode));
        }
        if (dateFrom.HasValue) q = q.Where(t => t.TransferDate >= dateFrom.Value);
        if (dateTo.HasValue) q = q.Where(t => t.TransferDate <= dateTo.Value);
        if (!string.IsNullOrWhiteSpace(locationCode)) { var lc = locationCode.Trim(); q = q.Where(t => t.FromLocationCode == lc || t.ToLocationCode == lc); }

        var rows = await q.OrderByDescending(t => t.TransferDate).ThenByDescending(t => t.CreatedAt).Take(500).ToListAsync(ct);
        return Ok(new
        {
            available = true,
            rows = rows.Select(t => new
            {
                t.Id, t.TransferNo, t.FromLocationCode, t.ToLocationCode, transferDate = t.TransferDate.ToString("yyyy-MM-dd"),
                t.Remarks, t.TotalLines, t.TotalQty, t.CreatedBy, t.CreatedAt,
                items = t.Items.OrderBy(i => i.PartNo).Select(i => new { i.PartNo, i.Description, i.Qty, i.FromQtyBefore, i.FromQtyAfter, i.ToQtyBefore, i.ToQtyAfter }),
            }),
        });
    }
}
