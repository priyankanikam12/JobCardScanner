using JobCardScanner.Api.Auth;
using JobCardScanner.Api.Data;
using JobCardScanner.Api.Models;
using JobCardScanner.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace JobCardScanner.Api.Controllers;

public record ResolveBaplDealerRequest(string DealerCode);

/// <summary>
/// Job Card Wizard support for BAPL's own Dealer Management System (DMS) - a separate database
/// (BAPLDMSvadConnection) from both JobCardScannerDb and the BAPL ERP warehouse that
/// AdminDealerImportController/BaplDealerService already read from. Backs three things the wizard
/// needs: searching BAPL's live dealer/workshop list, turning a picked BAPL dealer into a usable
/// local <see cref="Dealer"/> row WITH a DealerAdmin login (find-or-create, same shared default
/// password as the bulk ERP import - see ResolveDealer below), and auto-filling customer/vehicle/
/// battery/warranty details by chassis, registration number, or mobile number (see
/// IBaplDmsService.LookupVehicleAsync, ported from DMS's own JobCardRepo).
/// </summary>
[ApiController]
[Route("api/bapl-dms")]
[Authorize(Policy = Policies.ServiceAdvisorUp)]
public class BaplDmsController : ControllerBase
{
    private readonly IBaplDmsService _baplDms;
    private readonly JobCardScannerDbContext _db;
    private readonly ILogger<BaplDmsController> _logger;
    private readonly IConfiguration _config;
    private readonly ICurrentUserService _currentUser;
    private readonly IInvoicePdfService _invoicePdf;

    public BaplDmsController(IBaplDmsService baplDms, JobCardScannerDbContext db, ILogger<BaplDmsController> logger, IConfiguration config, ICurrentUserService currentUser, IInvoicePdfService invoicePdf)
    {
        _baplDms = baplDms;
        _db = db;
        _logger = logger;
        _config = config;
        _currentUser = currentUser;
        _invoicePdf = invoicePdf;
    }

    /// <summary>Same shared default password as the bulk BAPL ERP import (AdminDealerImportController -
    /// BaplImport:DefaultDealerPassword in appsettings.json, "Dealer@123" unless overridden) -
    /// hashed with the app's existing PasswordHasher (PBKDF2, same as every other local login),
    /// never stored in plain text. MustChangePassword forces it to be replaced on first sign-in,
    /// same as the bulk import. The plain value is only ever handed back once, in the API response
    /// below, so whoever resolved this dealer can pass it on.</summary>
    private string DefaultDealerPassword => _config["BaplImport:DefaultDealerPassword"] ?? "Dealer@123";

    /// <summary>GET /api/bapl-dms/dealers?q=... - live search, min 2 chars.</summary>
    [HttpGet("dealers")]
    public async Task<IActionResult> SearchDealers([FromQuery] string q)
    {
        try
        {
            var rows = await _baplDms.SearchDealersAsync(q, HttpContext.RequestAborted);
            return Ok(rows);
        }
        catch (InvalidOperationException ex)
        {
            return StatusCode(502, new { message = ex.Message });
        }
    }

    /// <summary>
    /// POST /api/bapl-dms/dealers/resolve - given a DMS dealer code (from the search above),
    /// finds-or-creates the matching local <see cref="Dealer"/> row AND ensures it has a
    /// DealerAdmin login, same as AdminDealerImportController's bulk ERP import: shared default
    /// password (BaplImport:DefaultDealerPassword, "Dealer@123" unless you've changed it),
    /// PBKDF2-hashed (never stored in plain text - see DefaultDealerPassword's doc comment above),
    /// MustChangePassword forces it to be replaced on first sign-in. Returns the dealer plus
    /// loginEmail/defaultPassword/loginCreated so the caller can hand the credentials to the dealer
    /// - that's the one and only place the plain password is ever exposed.
    /// </summary>
    [HttpPost("dealers/resolve")]
    public async Task<IActionResult> ResolveDealer(ResolveBaplDealerRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.DealerCode)) return BadRequest(new { message = "dealerCode is required." });
        var code = req.DealerCode.Trim();

        // Already known locally, however it originally got here (BaplImport from ERP, manual, or a
        // previous resolve like this one) - match on either code field, since a dealer imported
        // from the ERP side may happen to share the same code DMS uses.
        var existing = await _db.Dealers.FirstOrDefaultAsync(d => d.Code == code || d.BaplDmsDealerCode == code);
        if (existing is not null)
        {
            if (existing.BaplDmsDealerCode != code)
            {
                existing.BaplDmsDealerCode = code;
                await _db.SaveChangesAsync();
            }
            // Backfill a login for a dealer that already exists here (e.g. imported from the ERP
            // side, or resolved before this login step was added) but has none yet.
            var hasLogin = await _db.Users.AnyAsync(u => u.DealerId == existing.Id);
            if (hasLogin) return Ok(new { existing.Id, existing.Name, existing.Code, existing.City, existing.BaplDmsDealerCode, loginCreated = false });

            IReadOnlyList<BaplDmsDealerRow> existingMatches;
            try { existingMatches = await _baplDms.SearchDealersAsync(code, HttpContext.RequestAborted); }
            catch (InvalidOperationException) { existingMatches = Array.Empty<BaplDmsDealerRow>(); } // dealer row still returned below even if DMS is unreachable right now
            var existingRow = existingMatches.FirstOrDefault(m => string.Equals(m.DealerCode, code, StringComparison.OrdinalIgnoreCase));
            var (loginEmail, defaultPassword) = await CreateDealerLoginAsync(existing, existingRow);
            return Ok(new { existing.Id, existing.Name, existing.Code, existing.City, existing.BaplDmsDealerCode, loginCreated = loginEmail is not null, loginEmail, defaultPassword });
        }

        IReadOnlyList<BaplDmsDealerRow> matches;
        try { matches = await _baplDms.SearchDealersAsync(code, HttpContext.RequestAborted); }
        catch (InvalidOperationException ex) { return StatusCode(502, new { message = ex.Message }); }

        var row = matches.FirstOrDefault(m => string.Equals(m.DealerCode, code, StringComparison.OrdinalIgnoreCase));
        if (row is null) return NotFound(new { message = $"'{code}' was not found in DMS's dealer master." });

        var dealer = new Dealer
        {
            Name = row.DealerName,
            Code = row.DealerCode,
            BaplDmsDealerCode = row.DealerCode,
            City = string.IsNullOrWhiteSpace(row.City) ? null : row.City,
            State = string.IsNullOrWhiteSpace(row.State) ? null : row.State,
            Phone = string.IsNullOrWhiteSpace(row.Mobile) ? null : row.Mobile,
            Email = string.IsNullOrWhiteSpace(row.Email) || !row.Email.Contains('@') ? null : row.Email.Trim(),
            Source = DealerSource.BaplImport,
        };
        _db.Dealers.Add(dealer);
        await _db.SaveChangesAsync(); // need dealer.Id before creating its login
        _logger.LogInformation("Created Dealer {DealerId} from DMS dealer {DealerCode} via wizard resolve", dealer.Id, code);

        var (createdEmail, createdPassword) = await CreateDealerLoginAsync(dealer, row);
        return Ok(new { dealer.Id, dealer.Name, dealer.Code, dealer.City, dealer.BaplDmsDealerCode, loginCreated = createdEmail is not null, loginEmail = createdEmail, defaultPassword = createdPassword });
    }

    /// <summary>Creates the DealerAdmin login for a resolved dealer (see ResolveDealer above).
    /// Returns (null, null) if a login already exists for this email (extremely unlikely for a
    /// brand-new dealer, but the same defensive de-dup AdminDealerImportController uses) so the
    /// caller can still report the dealer without pretending a login was (re)created.</summary>
    private async Task<(string? Email, string? Password)> CreateDealerLoginAsync(Dealer dealer, BaplDmsDealerRow? row)
    {
        var email = row is not null && !string.IsNullOrWhiteSpace(row.Email) && row.Email.Contains('@') ? row.Email.Trim().ToLower()
            : row is not null && !string.IsNullOrWhiteSpace(row.Mobile) ? $"{row.Mobile.Trim()}@dealer.bgauss.local"
            : !string.IsNullOrWhiteSpace(dealer.Email) ? dealer.Email!.Trim().ToLower()
            : $"{dealer.Code.Trim().ToLower()}@dealer.bgauss.local";
        if (await _db.Users.AnyAsync(u => u.Email.ToLower() == email))
            email = $"{dealer.Code.Trim().ToLower()}@dealer.bgauss.local";
        if (await _db.Users.AnyAsync(u => u.Email.ToLower() == email))
        {
            _logger.LogWarning("Could not create a DMS dealer login for {DealerId} - {Email} already in use", dealer.Id, email);
            return (null, null);
        }

        var password = DefaultDealerPassword;
        _db.Users.Add(new User
        {
            Name = row is not null && !string.IsNullOrWhiteSpace(row.ContactPerson) ? row.ContactPerson : dealer.Name,
            Email = email,
            Mobile = row is not null && !string.IsNullOrWhiteSpace(row.Mobile) ? row.Mobile : dealer.Phone,
            Role = StaffRole.DealerAdmin,
            DealerId = dealer.Id,
            AuthType = UserAuthType.Local,
            PasswordHash = PasswordHasher.Hash(password),
            MustChangePassword = true,
        });
        await _db.SaveChangesAsync();
        return (email, password);
    }

    /// <summary>
    /// GET /api/bapl-dms/vehicle-lookup?value=...&amp;dealerCode=... - the "auto fetch everything"
    /// endpoint for a chassis number, registration number, or customer mobile number entered in the
    /// Job Card Wizard. dealerCode is optional (see IBaplDmsService.LookupVehicleAsync doc comment
    /// on why an unscoped search is safe here). Returns 404 for a genuine "searched, nothing found"
    /// (expected for a brand new/manually-entered vehicle) and 502 with the real error message for
    /// an actual DMS problem (bad connection/schema mismatch/etc.) - these used to both look
    /// like a 404 from the frontend, which made a real integration bug indistinguishable from
    /// "this vehicle just isn't in DMS".
    /// </summary>
    [HttpGet("vehicle-lookup")]
    public async Task<IActionResult> VehicleLookup([FromQuery] string value, [FromQuery] string? dealerCode)
    {
        if (string.IsNullOrWhiteSpace(value)) return BadRequest(new { message = "value (chassis no., registration no., or mobile number) is required." });
        try
        {
            var hit = await _baplDms.LookupVehicleAsync(value, dealerCode, HttpContext.RequestAborted);
            if (hit is null) return NotFound(new { message = $"'{value}' was not found in DMS." });

            hit = await AttachOpenJobCardAsync(hit, dealerCode);
            return Ok(hit);
        }
        catch (InvalidOperationException ex)
        {
            return StatusCode(502, new { message = ex.Message });
        }
    }

    /// <summary>Fills in BaplDmsVehicleRow.OpenJobCardNumber/Source/Status (see that record's doc
    /// comment) so the Job Card Wizard can warn the moment a chassis with an already-open job card
    /// is selected, instead of only at final submit (JobCardsController.Create's own duplicate
    /// check, which this repeats). Checks JobCardScanner's own JobCards first (scoped to the calling
    /// user's own dealer - a dealer-scoped user has no business knowing about another dealer's open
    /// job cards), then falls back to DMS's own job card history via
    /// GetOpenJobCardForChassisAsync (best-effort - a DMS hiccup here must never block the
    /// lookup that already succeeded).</summary>
    private async Task<BaplDmsVehicleRow> AttachOpenJobCardAsync(BaplDmsVehicleRow hit, string? dealerCode)
    {
        if (_currentUser.DealerId is Guid localDealerId)
        {
            var localOpenJobCardNumber = await _db.JobCards.AsNoTracking()
                .Where(j => j.DealerId == localDealerId && j.Status != JobCardStatus.Closed)
                .Where(j => j.Vehicle != null && j.Vehicle.Vin == hit.ChassisNo)
                .Select(j => j.JobCardNumber)
                .FirstOrDefaultAsync();
            if (localOpenJobCardNumber is not null)
                return hit with { OpenJobCardNumber = localOpenJobCardNumber, OpenJobCardSource = "local", OpenJobCardStatus = "Open" };
        }

        try
        {
            var dmsOpen = await _baplDms.GetOpenJobCardForChassisAsync(hit.ChassisNo, dealerCode ?? hit.DealerCode, HttpContext.RequestAborted);
            if (dmsOpen is not null)
            {
                var dmsJobNumber = $"{dmsOpen.JobPrefix}{dmsOpen.JobNo}";
                return hit with { OpenJobCardNumber = dmsJobNumber, OpenJobCardSource = "bapl-dms", OpenJobCardStatus = dmsOpen.JobStatus };
            }
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Could not check DMS for an open job card on chassis {ChassisNo} - proceeding without this check", hit.ChassisNo);
        }

        return hit;
    }

    /// <summary>
    /// GET /api/bapl-dms/vehicle-suggestions?q=...&amp;dealerCode=... - live search-as-you-type
    /// suggestions for the Job Card Wizard's chassis/registration-no. box (e.g. typing "P6" lists
    /// matching, already-sold ChassisDetails rows so the user can pick one, instead of only
    /// supporting a single exact-match lookup). Picking a suggestion still goes through the existing
    /// vehicle-lookup endpoint above to fetch the full auto-fill payload. Empty array for a query
    /// under 2 characters (same convention as /dealers) rather than a full-table scan.
    /// Was hardcoded to a TOP 20 (2026-09-03: raised to 100, and made overridable via ?take=) - a
    /// dealer whose stock is all one item code/batch (e.g. 80 chassis all "P6DSVFMSPBH01xxxx",
    /// confirmed against a real ChassisDetails count) shares almost the same prefix on every row, so
    /// ORDER BY ChassisNo only ever surfaced the alphabetically-first 20 of them for a short/broad
    /// query - anything past that looked "not found" even though it was sitting in the table,
    /// because there was no way to see further down the list or ask for more. See
    /// SearchVehiclesAsync's own doc comment on the new upper ceiling this respects.
    /// 2026-09-05: SearchVehiclesAsync briefly excluded unsold stock entirely (SaleDate IS NULL) to
    /// stop a batch of unsold inventory sharing a chassis prefix (the "P6DSVFMSPBH01xxxx" case
    /// above) from burying the handful of real, usable matches. 2026-09-07: reverted - that hid
    /// legitimate unsold-vehicle chassis from dealers entirely. Sold vehicles still rank first
    /// (most-recently-sold), unsold ones now follow instead of being excluded. See
    /// SearchVehiclesAsync's own doc comment.
    /// </summary>
    [HttpGet("vehicle-suggestions")]
    public async Task<IActionResult> VehicleSuggestions([FromQuery] string q, [FromQuery] string? dealerCode, [FromQuery] int? take)
    {
        try
        {
            var rows = await _baplDms.SearchVehiclesAsync(q, dealerCode, take ?? 100, HttpContext.RequestAborted);
            return Ok(rows);
        }
        catch (InvalidOperationException ex)
        {
            return StatusCode(502, new { message = ex.Message });
        }
    }

    /// <summary>
    /// GET /api/bapl-dms/service-history?chassisNo=...&amp;dealerCode=... - this chassis's past job
    /// cards straight from DMS's own JobCardHeader/JobCardCustomer/JobCardComplaint tables, for
    /// the "Service History" section on JobCardScanner's own Job Card Detail page. Always returns 200
    /// with an (possibly empty) array on a genuine "nothing found" - only a real DMS problem
    /// (bad connection/schema mismatch/etc.) returns 502 with the real error message.
    /// </summary>
    [HttpGet("service-history")]
    public async Task<IActionResult> ServiceHistory([FromQuery] string chassisNo, [FromQuery] string? dealerCode)
    {
        if (string.IsNullOrWhiteSpace(chassisNo)) return BadRequest(new { message = "chassisNo is required." });
        try
        {
            var rows = await _baplDms.GetServiceHistoryAsync(chassisNo, dealerCode, HttpContext.RequestAborted);
            return Ok(rows);
        }
        catch (InvalidOperationException ex)
        {
            return StatusCode(502, new { message = ex.Message });
        }
    }

    /// <summary>
    /// GET /api/bapl-dms/job-cards/{jobCardHeaderId} - full read-only detail for one DMS job
    /// card. This is what a DMS row on the /jobcards list links to (see JobCardsListPage.tsx),
    /// since a BaplDms-sourced row has no JobCardScanner record to open instead.
    /// </summary>
    [HttpGet("job-cards/{jobCardHeaderId:int}")]
    public async Task<IActionResult> GetJobCard(int jobCardHeaderId)
    {
        try
        {
            var row = await _baplDms.GetJobCardByIdAsync(jobCardHeaderId, HttpContext.RequestAborted);
            return row is null ? NotFound(new { message = $"DMS job card {jobCardHeaderId} was not found." }) : Ok(row);
        }
        catch (InvalidOperationException ex)
        {
            return StatusCode(502, new { message = ex.Message });
        }
    }

    /// <summary>
    /// GET /api/bapl-dms/job-cards/{jobCardHeaderId}/line-items - 2026-09-07 ("this also show like
    /// whole data in our jobcard flow"): the Part Details/Labour Details breakdown + Grand Total
    /// for this DMS job card's own repair bill, for BaplJobCardDetailPage.tsx to render inline -
    /// the DMS-only equivalent of what JobCardDetailPage's Estimates Amount card already shows for
    /// a JobCardScanner-native job card. 404 covers both "no such job card" and "no repair bill
    /// raised for it yet" (a job card still Open in DMS normally has none) - both are everyday
    /// states, not errors.
    /// </summary>
    [HttpGet("job-cards/{jobCardHeaderId:int}/line-items")]
    public async Task<IActionResult> GetJobCardLineItems(int jobCardHeaderId)
    {
        BaplDmsInvoiceLineItemsResult? result;
        try
        {
            result = await _invoicePdf.GetLineItemsAsync(jobCardHeaderId, HttpContext.RequestAborted);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Could not build the DMS line-items breakdown for job card header {JobCardHeaderId}", jobCardHeaderId);
            return StatusCode(502, new { message = ex.Message });
        }
        return result is null ? NotFound() : Ok(result);
    }

    /// <summary>
    /// GET /api/bapl-dms/job-cards/{jobCardHeaderId}/invoice-pdf - "Download Invoice from DMS" for
    /// a DMS job card JobCardScanner never created locally (no JobCard.Id to key off, unlike
    /// JobCardsController.InvoicePdf). Same null/error conventions as that endpoint: 404 covers
    /// both "no such job card" and "no repair bill raised for it yet" (both normal, not errors); a
    /// real DMS problem is a 502 with the underlying message.
    /// </summary>
    [HttpGet("job-cards/{jobCardHeaderId:int}/invoice-pdf")]
    public async Task<IActionResult> GetJobCardInvoicePdf(int jobCardHeaderId)
    {
        byte[]? bytes;
        try
        {
            bytes = await _invoicePdf.BuildInvoicePdfFromDmsAsync(jobCardHeaderId, HttpContext.RequestAborted);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Could not build the DMS invoice PDF for job card header {JobCardHeaderId}", jobCardHeaderId);
            return StatusCode(502, new { message = ex.Message });
        }
        if (bytes is null) return NotFound();
        return File(bytes, "application/pdf", $"invoice-dms-{jobCardHeaderId}.pdf");
    }

    /// <summary>
    /// GET /api/bapl-dms/workshops?dealerId=&amp;q= - active "W" series workshop locations from BAPL
    /// DMS's own LocationMaster, for the wizard's Dealer/Workshop and Service Location pickers.
    /// dealerId is a LOCAL JobCardScanner Dealer id (not a raw DMS dealer code) - this resolves
    /// it to the dealer's BaplDmsDealerCode itself so the frontend never has to know or carry that
    /// code around. Omit dealerId to search every dealer's workshops by name/code (q).
    /// </summary>
    [HttpGet("workshops")]
    public async Task<IActionResult> Workshops([FromQuery] Guid? dealerId, [FromQuery] string? q)
    {
        // 2026-10-13 ("remove the location dependency on BAPLDMSvadConnection ... fetch from our master table"): the list now comes from JobCardScannerDb's own
        // WorkshopLocations table first, so a blocked / unreachable DMS no longer empties the Employees Work Area list or leaves a new job card's BaplServiceLocation /
        // BaplServiceLocationCode NULL. Live DMS is only asked when the table holds nothing for this request (a dealer not loaded yet); what DMS returns is then
        // saved into the table so the next call needs no DMS at all. Same JSON field names as before (locCode, locName) plus dealerCode / dealerName.
        try
        {
            var local = await WorkshopLocationStore.GetAsync(_db, dealerId, q, HttpContext.RequestAborted);

            // 2026-11-26 ("why 3 location after having all location shown in jc"): the Employees Work Area list reads dbo.DealerLocations (hourly ERP sync, has W1-W4) but this list read only
            // the older dbo.WorkshopLocations (W1-W3), so the job card dropdown missed CUS0260W4. Both are now merged by location code (the ERP-synced name wins) so every page agrees.
            var merged = new Dictionary<string, (string LocCode, string LocName, string? DealerCode, string? DealerName)>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in local)
                merged[r.LocCode.Trim()] = (r.LocCode, r.LocName, r.DealerCode, r.DealerName);
            try
            {
                var dl = _db.DealerLocations.AsNoTracking().Where(l => l.IsActive);
                if (dealerId.HasValue) dl = dl.Where(l => l.DealerId == dealerId);
                if (!string.IsNullOrWhiteSpace(q))
                {
                    var qq = q.Trim();
                    dl = dl.Where(l => l.LocationCode.Contains(qq) || (l.LocationName != null && l.LocationName.Contains(qq)));
                }
                var synced = await dl.ToListAsync(HttpContext.RequestAborted);
                var dealerNames = await _db.Dealers.AsNoTracking().Select(d => new { d.Id, d.Name }).ToDictionaryAsync(d => d.Id, d => d.Name, HttpContext.RequestAborted);
                foreach (var l in synced)
                {
                    string? dn = null;
                    if (l.DealerId.HasValue) dealerNames.TryGetValue(l.DealerId.Value, out dn);
                    merged[l.LocationCode.Trim()] = (l.LocationCode, string.IsNullOrWhiteSpace(l.LocationName) ? l.LocationCode : l.LocationName!, l.DealerCode, dn);
                }
                // 2026-12-04 (inactive locations): a location switched off (by hand on the Part Upload page, or inactive in the ERP) must vanish from EVERY location dropdown - including the older
                // WorkshopLocations rows merged in above, which know nothing about it.
                var inactiveQ = _db.DealerLocations.AsNoTracking().Where(l => !l.IsActive);
                if (dealerId.HasValue) inactiveQ = inactiveQ.Where(l => l.DealerId == dealerId);
                foreach (var code in await inactiveQ.Select(l => l.LocationCode).ToListAsync(HttpContext.RequestAborted))
                    merged.Remove(code.Trim());
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "DealerLocations could not be merged into the workshop list - using WorkshopLocations only.");
            }
            if (merged.Count > 0)
            {
                static int Wn(string c) { var m = System.Text.RegularExpressions.Regex.Match(c ?? "", @"W(\d+)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase); return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : int.MaxValue; }
                return Ok(merged.Values
                    .OrderBy(r => r.DealerName, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(r => Wn(r.LocCode))
                    .ThenBy(r => r.LocCode, StringComparer.OrdinalIgnoreCase)
                    .Select(r => new { locCode = r.LocCode, locName = r.LocName, dealerCode = r.DealerCode, dealerName = r.DealerName }));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "WorkshopLocations could not be read - falling back to live DMS.");
        }

        string? baplDealerCode = null;
        if (dealerId.HasValue)
        {
            baplDealerCode = await _db.Dealers.AsNoTracking().Where(d => d.Id == dealerId).Select(d => d.BaplDmsDealerCode).FirstOrDefaultAsync();
            if (string.IsNullOrWhiteSpace(baplDealerCode))
                return Ok(Array.Empty<BaplDmsWorkshopRow>()); // dealer not linked to DMS yet - nothing to show, not an error
        }
        try
        {
            var rows = await _baplDms.GetWorkshopsAsync(baplDealerCode, q, HttpContext.RequestAborted);
            // remember this dealer's full list (only when it was a whole-dealer request, not a search) so DMS is not needed next time
            if (dealerId.HasValue && string.IsNullOrWhiteSpace(q) && rows.Count > 0)
            {
                try { await WorkshopLocationStore.UpsertAsync(_db, dealerId.Value, rows.Select(w => (w.LocCode, w.LocName)), "DMS", HttpContext.RequestAborted); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning(ex, "Could not save the DMS workshop list into WorkshopLocations."); }
            }
            return Ok(rows);
        }
        catch (InvalidOperationException ex)
        {
            return StatusCode(502, new { message = ex.Message });
        }
    }

    /// <summary>GET /api/bapl-dms/job-types - DMS's JobType master (Job Type dropdown).</summary>
    [HttpGet("job-types")]
    public async Task<IActionResult> JobTypes()
    {
        try { return Ok(await _baplDms.GetJobTypesAsync(HttpContext.RequestAborted)); }
        catch (InvalidOperationException ex) { return StatusCode(502, new { message = ex.Message }); }
    }

    /// <summary>GET /api/bapl-dms/service-heads/{jobTypeId} - Service Head dropdown, dependent on
    /// the Job Type picked.</summary>
    [HttpGet("service-heads/{jobTypeId:int}")]
    public async Task<IActionResult> ServiceHeads(int jobTypeId)
    {
        try { return Ok(await _baplDms.GetServiceHeadsAsync(jobTypeId, HttpContext.RequestAborted)); }
        catch (InvalidOperationException ex) { return StatusCode(502, new { message = ex.Message }); }
    }

    /// <summary>GET /api/bapl-dms/service-types/{serviceHeadId} - Service Type dropdown, dependent
    /// on the Service Head picked.</summary>
    [HttpGet("service-types/{serviceHeadId:int}")]
    public async Task<IActionResult> ServiceTypes(int serviceHeadId)
    {
        try { return Ok(await _baplDms.GetServiceTypesAsync(serviceHeadId, HttpContext.RequestAborted)); }
        catch (InvalidOperationException ex) { return StatusCode(502, new { message = ex.Message }); }
    }

    /// <summary>GET /api/bapl-dms/complaints - DMS's active ComplaintMaster rows, for the
    /// "Customer complaints / concerns" dropdown.</summary>
    [HttpGet("complaints")]
    public async Task<IActionResult> Complaints()
    {
        try { return Ok(await _baplDms.GetComplaintsAsync(HttpContext.RequestAborted)); }
        catch (InvalidOperationException ex) { return StatusCode(502, new { message = ex.Message }); }
    }

    /// <summary>GET /api/bapl-dms/job-sources - DMS's JobSource master (Walk In/RSA/Mega
    /// Camp/...), for the wizard's "Source" dropdown.</summary>
    [HttpGet("job-sources")]
    public async Task<IActionResult> JobSources()
    {
        try { return Ok(await _baplDms.GetJobSourcesAsync(HttpContext.RequestAborted)); }
        catch (InvalidOperationException ex) { return StatusCode(502, new { message = ex.Message }); }
    }

    /// <summary>GET /api/bapl-dms/repair-bills/{jobCardHeaderId} - repair bill(s) DMS has for
    /// one job card, for the Job Card Detail page's "Download Invoice from DMS" panel. Empty array
    /// is normal (no bill raised for this job yet).</summary>
    [HttpGet("repair-bills/{jobCardHeaderId:int}")]
    public async Task<IActionResult> RepairBills(int jobCardHeaderId)
    {
        try { return Ok(await _baplDms.GetRepairBillsForJobAsync(jobCardHeaderId, HttpContext.RequestAborted)); }
        catch (InvalidOperationException ex) { return StatusCode(502, new { message = ex.Message }); }
    }

    /// <summary>GET /api/bapl-dms/parts?locationCode=... - available stock per item at one workshop
    /// location (DMS's own PartsInventory), for the Job Card Detail page's "Part Suggestion"
    /// panel. See BaplDmsPartStockRow's doc comment for the (best-effort, unconfirmed) "available"
    /// rule this uses.</summary>
    [HttpGet("parts")]
    public async Task<IActionResult> Parts([FromQuery] string locationCode)
    {
        if (string.IsNullOrWhiteSpace(locationCode)) return Ok(Array.Empty<BaplDmsPartStockRow>());
        try { return Ok(await _baplDms.GetPartsInventoryAsync(locationCode, HttpContext.RequestAborted)); }
        catch (InvalidOperationException ex) { return StatusCode(502, new { message = ex.Message }); }
    }

    /// <summary>
    /// GET /api/bapl-dms/labour?jobTypeId=&amp;serviceHeadId=&amp;serviceTypeId=&amp;dealerCode=&amp;q=... -
    /// backs the Job Card Detail page's "Labour Suggestion" panel. All params optional - jobTypeId/
    /// serviceHeadId/serviceTypeId default the list to the job card's own already-selected cascade
    /// (see JobCardDetail.baplJobTypeId etc on the frontend), dealerCode (2026-09-03, see
    /// JobCardDetail.baplDealerCode - JobCardsController's GetById now returns the job card's own
    /// resolved DMS dealer code alongside Dealer) scopes the PartWiseLabourMaster union (skipped
    /// entirely without one), q is a free-text search across LabourCode/LabourDescription (and, for
    /// PartWiseLabourMaster rows, PartCode/PartDescription too) combined with (not replacing) any
    /// cascade filter - see BaplDmsLabourRow's doc comment for why both matter (many LabourMaster
    /// rows have no cascade mapping yet).
    /// </summary>
    [HttpGet("labour")]
    public async Task<IActionResult> Labour([FromQuery] int? jobTypeId, [FromQuery] int? serviceHeadId, [FromQuery] int? serviceTypeId, [FromQuery] string? dealerCode, [FromQuery] string? q)
    {
        try { return Ok(await _baplDms.GetLabourAsync(jobTypeId, serviceHeadId, serviceTypeId, dealerCode, q, HttpContext.RequestAborted)); }
        catch (InvalidOperationException ex) { return StatusCode(502, new { message = ex.Message }); }
    }

    /// <summary>
    /// GET /api/bapl-dms/aspnet-users?q=... - backs Admin -&gt; Users' "DMS Logins" panel: lists
    /// every dealer/workshop login DMS's own AspNetUsers table knows about (the same table the
    /// "Dealer / Workshop Login" fallback checks - see BaplDmsService.VerifyDealerCredentialsAsync),
    /// cross-referenced against JobCardScannerDb's own Dealers (does this row's DealerCode already
    /// resolve to a known local Dealer?) and Users (has anyone actually signed in with this email
    /// yet, and are they active?). Lets an admin see, at a glance, exactly why a given login is or
    /// isn't working yet - no DealerCode, an unresolved DealerCode, or simply never signed in -
    /// instead of everyone pasting raw SQL dumps back and forth to figure it out. Read-only:
    /// PasswordHash is never read (see SearchAspNetUsersAsync) or returned. Admin-gated
    /// (DealerAdminUp) since this spans every dealer's login accounts, not just one dealer's own -
    /// same gate as the existing Azure AD directory browse (AdminDirectoryController).
    /// </summary>
    [HttpGet("aspnet-users")]
    [Authorize(Policy = Policies.DealerAdminUp)]
    public async Task<IActionResult> AspNetUsers([FromQuery] string? q)
    {
        IReadOnlyList<BaplDmsAspNetUserRow> rows;
        try { rows = await _baplDms.SearchAspNetUsersAsync(q, HttpContext.RequestAborted); }
        catch (InvalidOperationException ex) { return StatusCode(502, new { message = ex.Message }); }

        var codes = rows.Where(r => !string.IsNullOrWhiteSpace(r.DealerCode))
            .Select(r => r.DealerCode!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var knownDealers = await _db.Dealers.AsNoTracking()
            .Where(d => codes.Contains(d.Code) || (d.BaplDmsDealerCode != null && codes.Contains(d.BaplDmsDealerCode)))
            .Select(d => new { d.Id, d.Name, d.Code, d.BaplDmsDealerCode })
            .ToListAsync();

        var emails = rows.Where(r => !string.IsNullOrWhiteSpace(r.Email)).Select(r => r.Email.Trim().ToLower()).ToList();
        var localUsers = await _db.Users.AsNoTracking()
            .Where(u => u.AuthType == UserAuthType.Local && emails.Contains(u.Email.ToLower()))
            .ToDictionaryAsync(u => u.Email.ToLower(), u => u);

        var results = rows.Select(r =>
        {
            var dealer = string.IsNullOrWhiteSpace(r.DealerCode) ? null
                : knownDealers.FirstOrDefault(d =>
                    string.Equals(d.Code, r.DealerCode, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(d.BaplDmsDealerCode, r.DealerCode, StringComparison.OrdinalIgnoreCase));
            localUsers.TryGetValue(r.Email.Trim().ToLower(), out var local);
            return new
            {
                r.Id,
                r.Email,
                r.UserName,
                r.PhoneNumber,
                r.DealerCode,
                r.LockoutEnabled,
                r.EmailConfirmed,
                ResolvedDealerId = dealer?.Id,
                ResolvedDealerName = dealer?.Name,
                Provisioned = local is not null,
                LocalActive = local?.Active,
                LocalUserId = local?.Id,
            };
        });

        return Ok(results);
    }
}

