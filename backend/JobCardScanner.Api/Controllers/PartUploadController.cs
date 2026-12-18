using JobCardScanner.Api.Auth;
using JobCardScanner.Api.Data;
using JobCardScanner.Api.Dtos;
using JobCardScanner.Api.Models;
using JobCardScanner.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace JobCardScanner.Api.Controllers;

/// <summary>
/// "Part Upload" sidebar tab (2026-09-21: "new tab add Part Upload using this excel create table
/// and functionality to upload using this excel file for upload") - see Models/PartUploads.cs's
/// doc comment for the confirmed source spreadsheet columns and why this writes to
/// JobCardScannerDb rather than DMS/DMSBAPLDATA. Import/Update/Delete are gated to PartsUserUp,
/// matching the existing Parts &amp; Inventory page's own policy (PartsController's GET
/// /api/parts) - a role that already sees the Parts &amp; Inventory nav entry can also use this
/// one to upload/edit/delete. Get() (the read/list) is gated far wider - see its own doc comment
/// below (2026-10-03) for why it was just widened all the way to Policies.Staff.
///
/// 2026-09-29 (SECTION 158, "still parts-upload in that that location data not shown ... no
/// worries to upload from that login if any login uploaded data shown that linked location"):
/// Get() below also scopes by the signed-in user's own Work Area (WorkLocationCodes), the
/// same "empty = unrestricted" convention JobCardsController.List already uses. Confirmed real,
/// not a guess: before this, Get() only ever filtered by DealerId + whatever `locationCode` the
/// page's own dropdown happened to pass - a Supervisor/Technician whose login is meant to be
/// restricted to one workshop location could clear that dropdown (or a caller could omit it) and
/// see every location's uploaded stock for the whole dealer.
///
/// 2026-09-29 (SECTION 161, real 403 reported on Stock Report for a Supervisor login whose
/// Network tab showed GET /api/part-uploads -&gt; 403, JWT decoded and confirmed app_role=
/// "Supervisor", a role PartsReadUp's own role list DOES include): the CLASS-LEVEL
/// [Authorize(Policy = Policies.PartsUserUp)] that used to sit here is REMOVED. ASP.NET Core does
/// NOT let a method-level [Authorize] "override" a class-level one on the same controller - when
/// both are present, the framework combines them and requires the request to satisfy BOTH
/// policies' requirements simultaneously (AuthorizationPolicy.Combine ANDs every [Authorize]
/// attribute in scope, class and method together). PartsUserUp's role list is {PartsUser,
/// WorkshopManager, DealerAdmin, CorporateAdmin, SystemAdmin} - it does NOT include Supervisor or
/// ServiceAdvisor. So even though Get()'s own [Authorize(Policy = Policies.PartsReadUp)] DOES
/// allow Supervisor/ServiceAdvisor, the class-level PartsUserUp gate was ALSO still being enforced
/// underneath it and rejected them anyway - the combined effective policy on Get() was really just
/// PartsUserUp's own (narrower) role list the whole time. Import/Update/Delete below did NOT have
/// their own [Authorize] before this - they relied purely on the (now-removed) class-level gate -
/// so each of them gets its own explicit [Authorize(Policy = Policies.PartsUserUp)] now, to keep
/// their access exactly as it was.
///
/// 2026-10-03 ("in partsupload already uploaded stock for uttamnager but in login of another role
/// not showing on captain page fix this for all role it will show stock"): FACT, confirmed from
/// your screenshot - a "Captain" login got the exact generic fallback text
/// PartUploadPage.tsx's load() shows ONLY when the GET itself errors with no message body
/// ("Could not load uploaded part data.", not the separate "No uploaded parts yet" empty-state
/// text a real zero-row result would show) - that is what a bare 403 from [Authorize] looks like
/// client-side, not a scoping/empty-result case. Root cause: Get() was still gated to
/// Policies.PartsReadUp, whose role list was fixed before Captain/ViceCaptain/Technician existed
/// (those three were added later) - so any login under one of those three roles got silently
/// 403'd here specifically, even though every other page they use works fine. Since the ask is
/// "for all role it will show stock" (not just Captain), Get() is widened all the way to
/// Policies.Staff - this app's own broadest baseline policy, already used as the class-level gate
/// on several other read endpoints (e.g. JobCardsController) - rather than to a hand-maintained
/// role list that would need updating again every time a new role is added. Import/Update/Delete
/// below are UNCHANGED and stay restricted to Policies.PartsUserUp - only the read was widened.
///
/// 2026-10-12 ("Your login isn't linked to a dealer - Part Upload is scoped per dealer ... show
/// this on systemadmin, corporate admin ... all dealer"): CorporateAdmin and SystemAdmin have no
/// dealer of their own, so Get() answered them with that 400. They now READ every dealer's uploaded
/// stock (optionally narrowed to one dealer with `dealerId`), the same org-wide-read convention
/// JobCardsController / RepairBillDocsController / MaterialTransferDocsController use (IsOrgWideRole).
/// Every other role is scoped to its own dealer exactly as before - and a dealer login ignores
/// `dealerId`, so it can never read another dealer's stock. Import / Update / Delete stay per dealer
/// (an upload belongs to a dealer and an org-wide login has none to put it under) - unchanged.
///
/// 2026-12-17 (BG Spare Parts): POST bg-inward now takes an invoice date and a LIST of parts for one
/// invoice + location, and ADDS the received qty to Bal Qty (it used to subtract). All parts are saved
/// in one SaveChanges. The history row also carries BgInvoiceDate.
///
/// 2026-12-18 (BG Spare Parts + Item Master): a part that is in the Item Master (C_ItemMaster, or the internal items) but has no PartUploads row for the chosen
/// Dealer + Location can now be inwarded too. GET bg-part-search suggests it (source = "master"); bg-inward then creates the missing Dealer + Location stock row
/// from the master data (Bal Qty 0) and adds the inward qty to it through the same calculation / history code as any other part. The Item Master itself is never
/// written - it stays the single source of the part; only the Dealer + Location stock row is created.
/// </summary>
[ApiController]
[Route("api/part-uploads")]
public class PartUploadController : ControllerBase
{
    private readonly IPartUploadService _partUploads;
    private readonly ICurrentUserService _currentUser;
    private readonly JobCardScannerDbContext _db;
    private readonly ILogger<PartUploadController> _logger;
    private readonly IWebHostEnvironment _env;
    private readonly ILocalItemMasterService _localItemMaster;

    public PartUploadController(IPartUploadService partUploads, ICurrentUserService currentUser, JobCardScannerDbContext db, ILogger<PartUploadController> logger, IWebHostEnvironment env, ILocalItemMasterService localItemMaster)
    {
        _partUploads = partUploads;
        _currentUser = currentUser;
        _db = db;
        _logger = logger;
        _env = env;
        _localItemMaster = localItemMaster;
    }

    /// <summary>2026-10-12: CorporateAdmin / SystemAdmin have no dealer of their own and read EVERY dealer's stock - see this controller's doc comment.</summary>
    private bool IsOrgWideRole => _currentUser.Role is StaffRole.CorporateAdmin or StaffRole.SystemAdmin;

    /// <summary>2026-09-21 ("why stock not shown in material and repair bill page from
    /// part-upload"): a plain ServiceAdvisor can open Repair Bill/Material Transfer
    /// (ServiceAdvisorUp) and needs to read this list for the Item Code picker's merge-in. See
    /// Policies.PartsReadUp's doc comment (historical - this action no longer uses that policy,
    /// see the 2026-10-03 note below and the class's own doc comment for the full history).
    ///
    /// 2026-09-29 (SECTION 158) - see this controller's own class doc comment above for the full
    /// fix: `allowedLocations` (this login's own WorkLocationCodes) is passed into GetAsync
    /// alongside the existing `locationCode` dropdown filter, so a Work Area-restricted login
    /// can no longer see another location's uploaded stock, on top of (not instead of) the
    /// existing DealerId scope.
    ///
    /// 2026-10-03 ("in part upload also add date filter"): optional `dateFrom`/`dateTo`, filtering
    /// on PartUpload.ReportDate (the "as of" date picked on the upload form - see Models/
    /// PartUpload.cs's doc comment) - this grid had NO date filter of any kind before this; the
    /// only Date field on the page was the required upload-form Date, a separate concept. Named
    /// arguments used for the same reason the existing allowedLocations call already does - see
    /// GetAsync's own doc comment for the CS1503 this avoided once before.
    ///
    /// 2026-10-03 ("fix this for all role it will show stock") - WIDENED from
    /// Policies.PartsReadUp to Policies.Staff: see the class's own doc comment above for the full
    /// diagnosis (a Captain login was getting a silent 403 here because PartsReadUp's role list
    /// predates the Captain/ViceCaptain/Technician roles). Staff is this app's own broadest
    /// authenticated-user policy - viewing stock figures isn't a sensitive action the way
    /// uploading/editing/deleting them is (those three stay on PartsUserUp below, unchanged), so
    /// there's no real access-control reason to keep this narrower than "any signed-in staff
    /// member at this dealer" - and widening it here means a FUTURE new role never needs this same
    /// fix repeated.
    ///
    /// 2026-10-12: `dealerId` (optional) is only honoured for CorporateAdmin / SystemAdmin - it narrows their all-dealers read to one dealer; with it omitted they get every dealer's
    /// rows. For every other role it is ignored and the signed-in dealer's own rows come back, as before.</summary>
    [HttpGet]
    [Authorize(Policy = Policies.Staff)]
    public async Task<IActionResult> Get(
        [FromQuery] string? search, [FromQuery] string? locationCode,
        [FromQuery] DateOnly? dateFrom = null, [FromQuery] DateOnly? dateTo = null, [FromQuery] Guid? dealerId = null)
    {
        try
        {
            // 2026-09-29 CORRECTED: named argument for allowedLocations (rather than relying on
            // position) after the parameter order changed - see PartUploadService.GetAsync's own
            // doc comment for why (a real CS1503 compile error in a different, pre-existing caller
            // in JobCardsController.cs, caused by inserting this parameter in the wrong place the
            // first time). Named here so a future signature change can't silently miswire this
            // call the same way again.
            var allowedLocations = _currentUser.WorkLocationCodes;

            if (_currentUser.DealerId is { } ownDealerId)
                return Ok(await _partUploads.GetAsync(ownDealerId, locationCode, search, HttpContext.RequestAborted, allowedLocations: allowedLocations, dateFrom: dateFrom, dateTo: dateTo));

            if (!IsOrgWideRole)
                return BadRequest(new { message = "Your login isn't linked to a dealer - Part Upload is scoped per dealer." });

            // CorporateAdmin / SystemAdmin: one dealer when asked for, otherwise every dealer. The service is per dealer, so it is called once for each and the rows are joined.
            var dealerIds = dealerId is { } one
                ? new List<Guid> { one }
                : await _db.Dealers.AsNoTracking().Select(d => d.Id).ToListAsync(HttpContext.RequestAborted);

            var all = new List<object>();
            foreach (var id in dealerIds)
            {
                var rows = await _partUploads.GetAsync(id, locationCode, search, HttpContext.RequestAborted, allowedLocations: allowedLocations, dateFrom: dateFrom, dateTo: dateTo);
                all.AddRange(rows.Cast<object>());
            }
            return Ok(all);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "PartUploads.Get failed");
            return StatusCode(502, new { message = ex.Message });
        }
    }

    /// <summary>2026-09-21 correction: Location and Date are now REQUIRED form fields, checked
    /// BEFORE the file is even opened - "before that 4 feild need to select Date, Location ...
    /// otherwise dont take the file need to select this feild then upload", matching Labour
    /// Master's own required Effective Date convention (LabourMasterController.Import).
    ///
    /// 2026-09-29 (SECTION 161): explicit [Authorize] added here - this used to rely solely on the
    /// class-level [Authorize(Policy = Policies.PartsUserUp)], which was removed (see the class's
    /// own doc comment for why). Same policy as before, just declared on the action directly now
    /// so this endpoint's access is unchanged by the 2026-10-03 Get()-only widening above.</summary>
    [HttpPost("import")]
    [RequestSizeLimit(50_000_000)]
    [Authorize(Policy = Policies.PartsUserUp)]
    public async Task<IActionResult> Import([FromForm] PartUploadImportForm form)
    {
        if (string.IsNullOrWhiteSpace(form.LocationCode))
            return BadRequest(new { message = "Location is required - pick it before uploading." });
        if (form.ReportDate is null)
            return BadRequest(new { message = "Date is required - pick it before uploading." });
        if (form.File is null || form.File.Length == 0)
            return BadRequest(new { message = "An Excel file is required." });

        // 2026-12-03 ("SystemAdmin / CorporateAdmin also have access to upload the report"): a dealer-side login always uploads for ITS OWN dealer (the form's DealerId is ignored for it). A
        // CorporateAdmin / SystemAdmin has no dealer, so it must name one - and the location has to be one of THAT dealer's (DealerLocations), so a report can never land on the wrong dealer.
        Guid dealerId;
        if (_currentUser.DealerId is { } ownDealerId)
        {
            dealerId = ownDealerId;
        }
        else if (IsOrgWideRole)
        {
            if (form.DealerId is not { } chosenDealerId)
                return BadRequest(new { message = "Pick the dealer this stock report belongs to." });
            dealerId = chosenDealerId;
            if (!await _db.Dealers.AsNoTracking().AnyAsync(d => d.Id == dealerId, HttpContext.RequestAborted))
                return BadRequest(new { message = "That dealer does not exist." });
            var locationCode = form.LocationCode!.Trim();
            var locationBelongs = await _db.DealerLocations.AsNoTracking().AnyAsync(l => l.DealerId == dealerId && l.LocationCode == locationCode, HttpContext.RequestAborted);
            if (!locationBelongs)
                return BadRequest(new { message = "That location does not belong to the chosen dealer." });
        }
        else
        {
            return BadRequest(new { message = "Your login isn't linked to a dealer - Part Upload is scoped per dealer." });
        }

        try
        {
            await using var stream = form.File.OpenReadStream();
            var result = await _partUploads.ImportAsync(stream, dealerId, form.LocationCode, form.ReportDate.Value, form.File.FileName, _currentUser.UserName, HttpContext.RequestAborted, newPartsOnly: string.Equals(form.Mode, "newOnly", StringComparison.OrdinalIgnoreCase), addToStock: string.Equals(form.Mode, "add", StringComparison.OrdinalIgnoreCase), dryRun: string.Equals(form.Mode, "preview", StringComparison.OrdinalIgnoreCase));
            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogError(ex, "PartUploads.Import failed");
            return StatusCode(502, new { message = ex.Message });
        }
        catch (Exception ex) when (ex.GetType().Name.Contains("ClosedXML") || ex is IOException or InvalidDataException)
        {
            return BadRequest(new { message = $"Could not read that file - make sure it's a valid .xlsx export. ({ex.Message})" });
        }
    }

    /// <summary>2026-12-11: the dealer an Edit / Delete applies to - the caller's own dealer, or (CorporateAdmin / SystemAdmin, who have none) the dealer that owns the row.</summary>
    private async Task<Guid?> RowDealerAsync(Guid rowId)
    {
        if (_currentUser.DealerId is { } own) return own;
        if (!IsOrgWideRole) return null;
        return await _db.PartUploads.AsNoTracking().Where(p => p.Id == rowId).Select(p => (Guid?)p.DealerId).FirstOrDefaultAsync(HttpContext.RequestAborted);
    }

    /// <summary>The grid's own Edit button (2026-09-21: "...and this below grid...edit button").
    /// Part No/Location/Report Date/upload metadata are not editable - see PartUploadUpdateRequest's
    /// doc comment.
    ///
    /// 2026-09-29 (SECTION 161): explicit [Authorize] added - see Import's own note above for why
    /// (class-level gate removed, access unchanged by the 2026-10-03 Get()-only widening above).</summary>
    [HttpPut("{id:guid}")]
    [Authorize(Policy = Policies.PartsUserUp)]
    public async Task<IActionResult> Update(Guid id, [FromBody] PartUploadUpdateRequest request)
    {
        var dealerOrNull = await RowDealerAsync(id);
        if (dealerOrNull is not { } dealerId)
            return IsOrgWideRole ? NotFound(new { message = "That row no longer exists." }) : BadRequest(new { message = "Your login isn't linked to a dealer - Part Upload is scoped per dealer." });

        var update = new PartUploadUpdate(
            request.Description, request.BalQty, request.BalAmnt, request.BillPrice,
            request.QtyReqd, request.MinOrder, request.HsnSacCode, request.GroupName, request.ItemType);
        var row = await _partUploads.UpdateAsync(id, dealerId, update, HttpContext.RequestAborted, _currentUser.UserName);
        return row is null ? NotFound(new { message = "That row no longer exists." }) : Ok(row);
    }

    /// <summary>2026-09-29 (SECTION 161): explicit [Authorize] added - see Import's own note above
    /// for why (class-level gate removed, access unchanged by the 2026-10-03 Get()-only widening
    /// above).</summary>
    [HttpDelete("{id:guid}")]
    [Authorize(Policy = Policies.PartsUserUp)]
    public async Task<IActionResult> Delete(Guid id)
    {
        var dealerOrNull = await RowDealerAsync(id);
        if (dealerOrNull is not { } dealerId)
            return IsOrgWideRole ? NotFound(new { message = "That row no longer exists." }) : BadRequest(new { message = "Your login isn't linked to a dealer - Part Upload is scoped per dealer." });

        var deleted = await _partUploads.DeleteAsync(id, dealerId, HttpContext.RequestAborted, _currentUser.UserName);
        return deleted ? NoContent() : NotFound(new { message = "That row no longer exists." });
    }

    /// <summary>
    /// 2026-12-03 ("keep a history of the stock: on which day it was updated, how much was left before and now"): GET /api/part-uploads/{id}/history - every recorded change of this part's Bal Qty at
    /// its location, newest first (the last 500). Same visibility as the Stock Report list: a dealer-side login sees its own dealer's rows, limited to its Work Area when it has one;
    /// CorporateAdmin / SystemAdmin see any. History is recorded from the day sql/2026-12-03_part_upload_history.sql was run and this was deployed. Read-only.
    /// </summary>
    [HttpGet("{id:guid}/history")]
    [Authorize(Policy = Policies.Staff)]
    public async Task<IActionResult> History(Guid id)
    {
        var ct = HttpContext.RequestAborted;
        var part = await _db.PartUploads.AsNoTracking().Where(p => p.Id == id)
            .Select(p => new { p.DealerId, p.LocationCode, p.PartNo, p.BalQty, p.UploadedAt, p.UpdatedAt, p.UploadedBy, p.SourceFileName }).FirstOrDefaultAsync(ct);
        if (part is null) return NotFound(new { message = "That row no longer exists." });
        if (!IsOrgWideRole)
        {
            if (_currentUser.DealerId != part.DealerId) return NotFound(new { message = "That row no longer exists." });
            var allowed = _currentUser.WorkLocationCodes;
            if (allowed is { Count: > 0 } && !allowed.Contains(part.LocationCode, StringComparer.OrdinalIgnoreCase))
                return NotFound(new { message = "That row no longer exists." });
        }

        if (!await PartStockHistory.IsReadyAsync(_db, ct))
            return Ok(new { available = false, currentBalQty = part.BalQty, rows = Array.Empty<object>() });

        var list = await _db.PartUploadHistories.AsNoTracking()
            .Where(h => h.DealerId == part.DealerId && h.LocationCode == part.LocationCode && h.PartNo == part.PartNo)
            .OrderByDescending(h => h.ChangedAt).Take(500).ToListAsync(ct);
        var rows = list.Select(h => new
        {
            h.Id,
            changedAt = DateTime.SpecifyKind(h.ChangedAt, DateTimeKind.Utc),   // stored in UTC: the "Z" lets the browser show it in local (IST) time
            h.ChangeType, h.PreviousBalQty, h.NewBalQty, h.ChangedBy, h.Reference,
            bgInvoiceNo = h.BgInvoiceNo,
            bgInvoiceDate = h.BgInvoiceDate,
            partNo = h.PartNo,
            inwardedAt = h.InwardedAt.HasValue ? DateTime.SpecifyKind(h.InwardedAt.Value, DateTimeKind.Utc) : (DateTime?)null,
            proofFileName = h.BgInvoiceProofFileName,
            proofUrl = h.BgInvoiceProofUrl
        }).ToList();
        // 2026-12-05: uploads made before history existed (or before this fix) left no history row. Fall back to the part's own last-upload stamp so the popup still shows when / by whom / which file it was last updated.
        if (rows.Count == 0)
            rows.Add(new
            {
                Id = Guid.Empty,
                changedAt = DateTime.SpecifyKind(part.UpdatedAt ?? part.UploadedAt, DateTimeKind.Utc),
                ChangeType = "Last upload (earlier history not recorded)",
                PreviousBalQty = (decimal?)null, NewBalQty = (decimal?)part.BalQty, ChangedBy = part.UploadedBy, Reference = part.SourceFileName,
                bgInvoiceNo = (string?)null,
                bgInvoiceDate = (DateOnly?)null,
                partNo = part.PartNo,
                inwardedAt = (DateTime?)null,
                proofFileName = (string?)null,
                proofUrl = (string?)null
            });
        return Ok(new { available = true, currentBalQty = part.BalQty, rows });
    }


    /// <summary>
    /// 2026-12-18: GET /api/part-uploads/bg-part-search?q=...&amp;locationCode=...[&amp;dealerId=...] - Part No. suggestions for the BG Spare Parts inward form.
    /// Returns the parts already in the Stock Report of this Dealer + Location (source "stock") first, then parts that are only in the Item Master (C_ItemMaster /
    /// internal items, active ones) and have no stock row here yet (source "master"). Capped at 30. A master part is never listed twice.
    /// </summary>
    [HttpGet("bg-part-search")]
    [Authorize(Policy = Policies.PartsUserUp)]
    public async Task<IActionResult> BgPartSearch([FromQuery] string? q, [FromQuery] string? locationCode, [FromQuery] Guid? dealerId)
    {
        var ct = HttpContext.RequestAborted;
        Guid ownerDealer;
        if (_currentUser.DealerId is { } own) ownerDealer = own;
        else if (IsOrgWideRole && dealerId is { } chosen) ownerDealer = chosen;
        else return BadRequest(new { message = "A dealer could not be resolved." });
        var location = (locationCode ?? "").Trim();
        if (location.Length == 0) return BadRequest(new { message = "Location is required." });
        var term = (q ?? "").Trim();
        if (term.Length == 0) return Ok(Array.Empty<object>());

        var stock = await _db.PartUploads.AsNoTracking()
            .Where(p => p.DealerId == ownerDealer && p.LocationCode == location
                        && (p.PartNo.Contains(term) || (p.Description != null && p.Description.Contains(term))))
            .OrderBy(p => p.PartNo).Take(20)
            .Select(p => new { p.PartNo, p.Description, p.HsnSacCode, p.ItemType, p.BalQty, p.BillPrice })
            .ToListAsync(ct);

        var result = new List<object>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in stock)
        {
            seen.Add(p.PartNo.Trim());
            result.Add(new { partNo = p.PartNo, description = p.Description, source = "stock", hsnCode = p.HsnSacCode, itemType = p.ItemType, balQty = p.BalQty, dlrPrice = p.BillPrice });
        }

        // Parts that exist in the Item Master but not (yet) in this Dealer + Location's stock.
        try
        {
            var master = await _localItemMaster.SearchAsync(term, 40, ct, activeOnly: true);
            foreach (var m in master)
            {
                if (result.Count >= 30) break;
                var code = (m.ItemCode ?? "").Trim();
                if (code.Length == 0 || !seen.Add(code)) continue;
                result.Add(new
                {
                    partNo = code, description = m.ItemName ?? m.DisplayName, source = "master", hsnCode = m.HsnCode, itemType = m.ItemType,
                    balQty = (decimal?)null, dlrPrice = (decimal?)m.DlrPrice, sgst = (decimal?)m.Sgst, cgst = (decimal?)m.Cgst, igst = (decimal?)m.Igst,
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Item Master search failed for BG part search (q: {Q}) - stock rows only.", term);
        }

        // Internal items added from the Item Master page (kept in their own table, independent of the BAPL sync).
        if (result.Count < 30)
        {
            var internals = await _db.InternalItemMasters.AsNoTracking()
                .Where(x => x.Status != "N" && (x.ItemCode.Contains(term) || x.ItemName.Contains(term)))
                .OrderBy(x => x.ItemCode).Take(20).ToListAsync(ct);
            foreach (var m in internals)
            {
                if (result.Count >= 30) break;
                var code = (m.ItemCode ?? "").Trim();
                if (code.Length == 0 || !seen.Add(code)) continue;
                result.Add(new
                {
                    partNo = code, description = (string?)(m.ItemName ?? m.DisplayName), source = "master", hsnCode = m.HsnCode, itemType = m.ItemType,
                    balQty = (decimal?)null, dlrPrice = (decimal?)m.DlrPrice, sgst = (decimal?)m.Sgst, cgst = (decimal?)m.Cgst, igst = (decimal?)m.Igst,
                });
            }
        }
        return Ok(result);
    }

    /// <summary>
    /// 2026-12-17: POST /api/part-uploads/bg-inward (multipart form) - records a BG Spare Parts inward: one invoice (number + date + optional PDF proof)
    /// with one or more parts for ONE dealer location. The received qty is ADDED to each part's Bal Qty (and Bal Amount is recomputed from the bill price).
    /// Parts come as a JSON array in "Lines" ([{ "partNo": "...", "qty": 5 }]); the old single PartNo/Qty fields still work. A part that is not yet in the Stock Report
    /// of that dealer + location but is in the Item Master (C_ItemMaster / internal items) gets its stock row created from the master data first (2026-12-18).
    /// A part found in neither place is refused. All parts are saved in one SaveChanges - either all are updated or none is.
    /// </summary>
    [HttpPost("bg-inward")]
    [RequestSizeLimit(25_000_000)]
    [Authorize(Policy = Policies.PartsUserUp)]
    public async Task<IActionResult> BgInward([FromForm] BgInwardRequest request)
    {
        var ct = HttpContext.RequestAborted;

        if (string.IsNullOrWhiteSpace(request.BgInvoiceNo))
            return BadRequest(new { message = "BG Invoice No. is required." });
        if (request.InvoiceDate is null)
            return BadRequest(new { message = "Invoice Date is required." });
        if (request.InvoiceDate.Value > DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1)))
            return BadRequest(new { message = "Invoice Date cannot be in the future." });
        if (string.IsNullOrWhiteSpace(request.LocationCode))
            return BadRequest(new { message = "Location is required." });

        // Part lines: sent as a JSON array in "Lines"; a single PartNo/Qty is still accepted.
        List<BgInwardLine> lines;
        try
        {
            lines = string.IsNullOrWhiteSpace(request.Lines)
                ? new List<BgInwardLine>()
                : JsonSerializer.Deserialize<List<BgInwardLine>>(request.Lines, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new List<BgInwardLine>();
        }
        catch (JsonException)
        {
            return BadRequest(new { message = "The part list could not be read." });
        }
        if (lines.Count == 0 && !string.IsNullOrWhiteSpace(request.PartNo))
            lines.Add(new BgInwardLine { PartNo = request.PartNo, Qty = request.Qty });
        if (lines.Count == 0)
            return BadRequest(new { message = "Add at least one part." });

        foreach (var l in lines) l.PartNo = (l.PartNo ?? "").Trim();
        if (lines.Any(l => l.PartNo.Length == 0))
            return BadRequest(new { message = "Every line needs a Part No." });
        if (lines.Any(l => l.Qty <= 0))
            return BadRequest(new { message = "Qty must be greater than zero for every part." });
        var dup = lines.GroupBy(l => l.PartNo, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (dup is not null)
            return BadRequest(new { message = $"Part No. {dup.Key} is listed more than once." });

        Guid dealerId;
        if (_currentUser.DealerId is { } own) dealerId = own;
        else if (IsOrgWideRole && request.DealerId is { } chosen) dealerId = chosen;
        else return BadRequest(new { message = "A dealer could not be resolved for this inward." });

        var location = request.LocationCode.Trim();
        var partNos = lines.Select(l => l.PartNo).ToList();
        var parts = await _db.PartUploads
            .Where(p => p.DealerId == dealerId && p.LocationCode == location && partNos.Contains(p.PartNo))
            .ToListAsync(ct);
        var byPartNo = parts.ToDictionary(p => p.PartNo.Trim(), StringComparer.OrdinalIgnoreCase);
        var missing = lines.Where(l => !byPartNo.ContainsKey(l.PartNo)).Select(l => l.PartNo).ToList();

        // 2026-12-18: parts with no stock row for this Dealer + Location are created from the Item Master (C_ItemMaster, then the internal items).
        // The master record is only read - the new row is this Dealer + Location's own stock row, starting at Bal Qty 0 (the inward below adds the qty).
        var newPartNos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (missing.Count > 0)
        {
            var masterByCode = new Dictionary<string, (string Code, string? Name, string? Hsn, string? Type, decimal Price, string? Status)>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var local = await _localItemMaster.GetByCodesAsync(missing, ct);
                if (local is not null)
                    foreach (var m in local.Values)
                        if (!string.IsNullOrWhiteSpace(m.ItemCode))
                            masterByCode[m.ItemCode.Trim()] = (m.ItemCode.Trim(), m.ItemName ?? m.DisplayName, m.HsnCode, m.ItemType, (decimal?)m.DlrPrice ?? 0m, m.Status);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not read the local Item Master for BG inward - checking internal items only.");
            }
            var stillMissing = missing.Where(c => !masterByCode.ContainsKey(c)).ToList();
            if (stillMissing.Count > 0)
            {
                var internals = await _db.InternalItemMasters.AsNoTracking().Where(x => stillMissing.Contains(x.ItemCode)).ToListAsync(ct);
                foreach (var m in internals)
                    masterByCode[m.ItemCode.Trim()] = (m.ItemCode.Trim(), m.ItemName ?? m.DisplayName, m.HsnCode, m.ItemType, (decimal?)m.DlrPrice ?? 0m, m.Status);
            }

            var notFound = missing.Where(c => !masterByCode.ContainsKey(c)).ToList();
            if (notFound.Count > 0)
                return NotFound(new { message = $"Part No. not found in the Stock Report or the Item Master: {string.Join(", ", notFound)}" });
            var inactive = missing.Where(c => string.Equals(masterByCode[c].Status?.Trim(), "N", StringComparison.OrdinalIgnoreCase)).ToList();
            if (inactive.Count > 0)
                return BadRequest(new { message = $"Inactive in the Item Master, cannot be inwarded: {string.Join(", ", inactive)}" });

            static string? Cut(string? v, int max) => string.IsNullOrWhiteSpace(v) ? null : (v.Trim().Length > max ? v.Trim()[..max] : v.Trim());
            foreach (var code in missing)
            {
                var m = masterByCode[code];
                var row = new PartUpload
                {
                    DealerId = dealerId,
                    LocationCode = location,
                    ReportDate = request.InvoiceDate!.Value,
                    PartNo = Cut(m.Code, 60)!,
                    Description = Cut(m.Name, 300),
                    BillPrice = m.Price,
                    HsnSacCode = Cut(m.Hsn, 20),
                    ItemType = Cut(m.Type, 40),
                    BalQty = 0m,
                    BalAmnt = 0m,
                    SourceFileName = Cut($"BG inward {request.BgInvoiceNo.Trim()} (new from Item Master)", 255),
                    UploadedBy = _currentUser.UserName,
                    UploadedAt = DateTime.UtcNow,
                };
                _db.PartUploads.Add(row);
                byPartNo[code] = row;
                newPartNos.Add(code);
            }
        }

        // Proof (optional PDF) - validated first, saved once and shared by every part row of this invoice.
        string? proofName = null, proofUrl = null;
        if (request.Proof is not null)
        {
            if (request.Proof.Length == 0 || request.Proof.Length > 20_000_000)
                return BadRequest(new { message = "Invoice proof must be a PDF smaller than 20 MB." });
            await using (var proofStream = request.Proof.OpenReadStream())
            {
                var header = new byte[5];
                var read = await proofStream.ReadAsync(header.AsMemory(0, 5), ct);
                if (read < 5 || header[0] != (byte)'%' || header[1] != (byte)'P' || header[2] != (byte)'D' || header[3] != (byte)'F' || header[4] != (byte)'-')
                    return BadRequest(new { message = "Invoice proof must be a valid PDF file." });
            }

            var webRoot = _env.WebRootPath ?? Path.Combine(_env.ContentRootPath, "wwwroot");
            var relativeDir = Path.Combine("uploads", "bg-spare-parts", dealerId.ToString("N"));
            var absoluteDir = Path.Combine(webRoot, relativeDir);
            Directory.CreateDirectory(absoluteDir);
            var fileName = $"{Guid.NewGuid():N}.pdf";
            await using (var output = System.IO.File.Create(Path.Combine(absoluteDir, fileName)))
            {
                await request.Proof.CopyToAsync(output, ct);
            }
            proofName = string.IsNullOrWhiteSpace(request.Proof.FileName) ? fileName : Path.GetFileName(request.Proof.FileName);
            proofUrl = "/" + relativeDir.Replace(Path.DirectorySeparatorChar, '/') + "/" + fileName;
        }

        // BG inward ADDS the received quantity to the stock.
        var invoiceNo = request.BgInvoiceNo.Trim();
        var inwardedAt = DateTime.UtcNow;
        var result = new List<object>();
        foreach (var line in lines)
        {
            var part = byPartNo[line.PartNo];
            var existingBal = part.BalQty ?? 0m;
            var newBal = existingBal + line.Qty;
            part.BalQty = newBal;
            part.BalAmnt = newBal * (part.BillPrice ?? 0m);
            part.UpdatedAt = inwardedAt;

            _db.PartUploadHistories.Add(new PartUploadHistory
            {
                DealerId = dealerId,
                LocationCode = part.LocationCode,
                PartNo = part.PartNo,
                ChangedAt = inwardedAt,
                ChangeType = newPartNos.Contains(line.PartNo) ? "BG Spare Parts inward (new part)" : "BG Spare Parts inward",
                PreviousBalQty = existingBal,
                NewBalQty = newBal,
                ChangedBy = _currentUser.UserName,
                Reference = invoiceNo,
                BgInvoiceNo = invoiceNo,
                BgInvoiceDate = request.InvoiceDate,
                InwardedAt = inwardedAt,
                BgInvoiceProofFileName = proofName,
                BgInvoiceProofUrl = proofUrl,
            });
            result.Add(new { part.Id, part.PartNo, balQty = part.BalQty, balAmount = part.BalAmnt, isNew = newPartNos.Contains(line.PartNo) });
        }

        // One SaveChanges: either every part is updated or none is.
        await _db.SaveChangesAsync(ct);

        return Ok(new { invoiceNo, inwardedAt, newParts = newPartNos.Count, parts = result });
    }
}

/// <summary>Body (multipart form) of POST /api/part-uploads/bg-inward.</summary>
public sealed class BgInwardRequest
{
    public Guid? DealerId { get; set; }
    public string LocationCode { get; set; } = "";
    public string PartNo { get; set; } = "";      // legacy single-part form
    public decimal Qty { get; set; }               // legacy single-part form
    public string? Lines { get; set; }             // JSON: [{ "partNo": "...", "qty": 5 }, ...]
    public string BgInvoiceNo { get; set; } = "";
    public DateOnly? InvoiceDate { get; set; }
    public IFormFile? Proof { get; set; }
}

/// <summary>One part on a BG inward invoice.</summary>
public sealed class BgInwardLine
{
    public string PartNo { get; set; } = "";
    public decimal Qty { get; set; }
}