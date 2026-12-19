using JobCardScanner.Api.Auth;
using JobCardScanner.Api.Data;
using JobCardScanner.Api.Dtos;
using JobCardScanner.Api.Models;
using JobCardScanner.Api.Security;
using JobCardScanner.Api.Services;
using JobCardScanner.Api.Services.Integrations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace JobCardScanner.Api.Controllers;

[ApiController]
[Route("api/jobcards")]
[Authorize(Policy = Policies.Staff)]
public class JobCardsController : ControllerBase
{
    private readonly JobCardScannerDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly IJobCardNumberingService _numbering;
    private readonly IErpClient _erp;
    private readonly INotificationClient _notifications;
    private readonly IOtpService _otp;
    private readonly IAuditLogService _audit;
    private readonly IWebHostEnvironment _env;
    private readonly IBaplDmsService _baplDms;
    private readonly IInvoicePdfService _invoicePdf;
    private readonly IEstimatePdfService _estimatePdf;
    private readonly IEmailClient _email;
    private readonly ILogger<JobCardsController> _logger;
    // 2026-09-24 ("link with our labour-master, item-master and part-upload in that page and fetch
    // details"): Part Suggestion/Labour Suggestion's picker data now comes from these THREE local
    // services instead of DMS's live PartsInventory/LabourMaster (see PartsCatalog/LabourCatalog
    // below) - consistent with dropping DMS involvement from the job card flow generally. Distinct
    // from _baplDms above (BAPLDMSvad, the live job-card DMS this controller no longer writes to at
    // all) - these three read BAPL's separate reference/catalog data (baplfinal's C_ItemMaster,
    // DMSBAPLDATA's LabourMaster/PartWiseLabourMaster) or this app's OWN uploaded stock
    // (PartUploads), none of which is "the job card" itself.
    private readonly IBaplDealerService _baplDealer;
    private readonly ILabourMasterImportService _labourMaster;
    private readonly IPartUploadService _partUploads;
    // 2026-09-25 ("worklocation chassis no and reg no use from vehicle sale which we data fetch"):
    // backs the wizard's chassis/reg-no lookup and typeahead suggestions (VehicleLookupForWizard /
    // VehicleSuggestionsForWizard below), reading BaplConnection's DMS_SaleBill/DMS_SaleBillCustomer -
    // the same source DmsBaplDataService.GetVehicleSalesAsync uses for the "Vehicle Sale" sidebar
    // page (see that service's SECTION 95 migration notes). Replaces the wizard's previous use of
    // _baplDms (BAPLDMSvad)'s VehicleLookupAsync/VehicleSuggestionsAsync for this purpose - _baplDms
    // itself is unchanged and still used elsewhere in this controller (workshops, etc.).
    private readonly IDmsBaplDataService _dmsBaplData;
    private readonly ILocalItemMasterService _localItemMaster;

    public JobCardsController(
        JobCardScannerDbContext db, ICurrentUserService currentUser, IJobCardNumberingService numbering,
        IErpClient erp, INotificationClient notifications, IOtpService otp, IAuditLogService audit,
        IWebHostEnvironment env, IBaplDmsService baplDms, IInvoicePdfService invoicePdf,
        IEstimatePdfService estimatePdf, IEmailClient email, ILogger<JobCardsController> logger,
        IBaplDealerService baplDealer, ILabourMasterImportService labourMaster, IPartUploadService partUploads,
        IDmsBaplDataService dmsBaplData,ILocalItemMasterService localItemMaster)
    {
        _db = db;
        _currentUser = currentUser;
        _numbering = numbering;
        _erp = erp;
        _notifications = notifications;
        _otp = otp;
        _audit = audit;
        _env = env;
        _baplDms = baplDms;
        _invoicePdf = invoicePdf;
        _estimatePdf = estimatePdf;
        _email = email;
        _logger = logger;
        _baplDealer = baplDealer;
        _labourMaster = labourMaster;
        _partUploads = partUploads;
        _dmsBaplData = dmsBaplData;
        _localItemMaster = localItemMaster;
    }

    // ---------------- Part Suggestion / Labour Suggestion picker data (2026-09-24) ----------------
    /// <summary>GET /api/jobcards/parts-catalog?q=&locationCode= - replaces the old
    /// GET /api/bapl-dms/parts?locationCode= (DMS's live PartsInventory) as Part Suggestion's
    /// search source. Item code/description/HSN/MRP/GST come from ItemMasterController's own
    /// source (BAPL's C_ItemMaster, via IBaplDealerService.SearchItemMasterAsync - the same catalog
    /// Material Transfer/Repair Bill already price against); "available qty" is best-effort
    /// enriched from this dealer's own uploaded Part Upload data for the given location when a
    /// matching PartNo exists there (locationCode optional - omit it to search without a stock
    /// hint). Gated ServiceAdvisorUp, same floor as AddPartSuggestion itself.
    ///
    /// 2026-09-25 ("(avail. ) placeholder blank" - FACT/diagnosis: Job Type/Service Head/Service
    /// Type/Service Location became OPTIONAL on the wizard once DMS write-back was removed (see
    /// JobCardsController.Create's own 2026-09-24 doc comment) - so an increasing share of job
    /// cards carry no BaplServiceLocationCode at all, meaning the frontend never sends locationCode
    /// here (see JobCardDetailPage.tsx/PartSuggestionSection.tsx's own "locationCode is optional"
    /// comment), and availableQtyByCode stayed empty for every one of them): when locationCode is
    /// blank, this now falls back to this dealer's Part Upload stock summed ACROSS EVERY LOCATION
    /// they've uploaded for, instead of showing no quantity hint at all. INTERPRETATION / disclosed
    /// trade-off: for a dealer with more than one workshop location (W1, W2, ...) with genuinely
    /// different stock levels, this dealer-wide fallback can overstate what's actually on the shelf
    /// at the specific workshop this job is at - it is a best-effort hint, same as before, not a
    /// stock guarantee. Picking a Service Location on the job card (still optional) gives the exact
    /// per-workshop number instead of this fallback.</summary>
    [HttpGet("parts-catalog")]
    [Authorize(Policy = Policies.Staff)]
    public async Task<IActionResult> PartsCatalog([FromQuery] string? q, [FromQuery] string? locationCode /* accepted for compatibility; stock is no longer narrowed to one location */)
    {
        IReadOnlyList<LocalItemMasterRow> items;
        try
        {
            items = await _localItemMaster.SearchAsync(q, 5000, HttpContext.RequestAborted, activeOnly: true);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "PartsCatalog: could not read item master (q: {Q})", q);
            return StatusCode(502, new { message = ex.Message });
        }

        // Work Area scoping of the Part Upload STOCK (unchanged from before): DealerAdmin / CorporateAdmin / SystemAdmin always see every
        // location; any other account with a Work Area only counts stock uploaded at its own location(s).
        var allowedLocations = _currentUser.WorkLocationCodes;
        var isDealerAdminOrAbove = _currentUser.Role is StaffRole.DealerAdmin or StaffRole.CorporateAdmin or StaffRole.SystemAdmin;
        var isLocationRestricted = allowedLocations.Count > 0 && !isDealerAdminOrAbove;

        // 2026-12-05 ("W3 - the parts of the location the job card was created at should show"): when the job card has a Service Location, only that location's Part Upload rows count and only parts uploaded there are listed.
        var locFilter = string.IsNullOrWhiteSpace(locationCode) ? null : locationCode.Trim();
        var codesAtLocation = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var availableQtyByCode = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);     // combined across the locations this login may access
        var stockByCode = new Dictionary<string, Dictionary<string, decimal>>(StringComparer.OrdinalIgnoreCase);
        var partUploadOnlyRows = new List<PartsCatalogRow>();
        if (_currentUser.DealerId.HasValue)
        {
            // ALL of this dealer's locations, limited to the user's Work Area when it has one - the quantity is the SUM over what is left.
            // 2026-12-01 ("the part is in Part Upload for my location but does not show in Suggest a part"): this used to call _partUploads.GetAsync, which returns only the
            // FIRST 2000 rows of the dealer (all locations together) in Part No order - a dealer with more than 2000 uploaded rows lost every part that sorts late (e.g. a code
            // starting "3.00-10 ..." comes after all the "2..." codes), so it never reached the search. Read the rows directly instead: no row cap, only the columns used here.
            var dealerUploadsQuery = _db.PartUploads.AsNoTracking().Where(p => p.DealerId == _currentUser.DealerId.Value);
            if (isLocationRestricted)
            {
                var allowedList = allowedLocations.ToList();
                dealerUploadsQuery = dealerUploadsQuery.Where(p => allowedList.Contains(p.LocationCode));
            }
            if (locFilter is not null) dealerUploadsQuery = dealerUploadsQuery.Where(p => p.LocationCode == locFilter);
            var uploads = await dealerUploadsQuery
                .Select(p => new { p.PartNo, p.LocationCode, p.BalQty, p.Description, p.HsnSacCode, p.BillPrice, p.UploadedAt })
                .ToListAsync(HttpContext.RequestAborted);

            foreach (var u in uploads)
            {
                var code = u.PartNo?.Trim();
                if (!string.IsNullOrEmpty(code)) codesAtLocation.Add(code);
                if (string.IsNullOrEmpty(code) || !u.BalQty.HasValue) continue;
                var loc = (u.LocationCode ?? "").Trim();
                var bal = u.BalQty.Value;

                availableQtyByCode[code] = (availableQtyByCode.TryGetValue(code, out var total) ? total : 0m) + bal;
                if (!stockByCode.TryGetValue(code, out var perLoc))
                    stockByCode[code] = perLoc = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
                perLoc[loc] = (perLoc.TryGetValue(loc, out var atLoc) ? atLoc : 0m) + bal;
            }

            // Upload-only rows: stock the dealer uploaded for a part that is NOT in the (active, continuing) list above. A code the Item Master
            // DOES know - but excluded as inactive / discontinued / another group - must stay hidden, so ask the master which of these codes it
            // knows (an unfiltered lookup) and only keep the ones it has never heard of.
            var activeCodes = new HashSet<string>(items.Select(i => i.ItemCode.Trim()), StringComparer.OrdinalIgnoreCase);
            // 2026-12-01: only the uploaded codes that match what was typed are candidates (the rows are filtered by the search text below anyway), so the 2000 cap on the
            // Item Master code check can no longer cut off the very part being searched for.
            // 2026-12-01 ("the exact Part No does not search"): every WORD typed must appear in the code or description (any order, any spacing), same rule as the Part Upload page.
            var typedWords = (q ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            bool TypedMatches(string code, string? description) =>
                typedWords.All(w => code.Contains(w, StringComparison.OrdinalIgnoreCase) || (description != null && description.Contains(w, StringComparison.OrdinalIgnoreCase)));
            var candidateCodes = uploads
                .Where(u => !string.IsNullOrWhiteSpace(u.PartNo) && TypedMatches(u.PartNo, u.Description))
                .Select(u => u.PartNo.Trim())
                .Where(c => !activeCodes.Contains(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(2000)
                .ToList();
            var knownCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var knownRows = new Dictionary<string, LocalItemMasterRow>(StringComparer.OrdinalIgnoreCase);   // 2026-12-05: master rows of codes hidden from the active list
            if (candidateCodes.Count > 0)
            {
                try
                {
                    var known = await _localItemMaster.GetByCodesAsync(candidateCodes, HttpContext.RequestAborted);
                    if (known is not null) foreach (var kv in known) { knownCodes.Add(kv.Key); knownRows[kv.Key] = kv.Value; }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "PartsCatalog: could not check which uploaded part codes the Item Master knows - treating them as unknown.");
                }
            }

            partUploadOnlyRows = uploads
                .Where(u => !string.IsNullOrWhiteSpace(u.PartNo) && candidateCodes.Contains(u.PartNo.Trim(), StringComparer.OrdinalIgnoreCase)
                    // 2026-12-05 ("the part is in Part Upload but Suggest a part says it does not exist in Item Master"): a code the master marks inactive / discontinued stays hidden UNLESS this dealer actually holds stock of it (Bal Qty > 0 in Part Upload) - stock on the shelf must be billable.
                    && (!knownCodes.Contains(u.PartNo.Trim()) || (availableQtyByCode.TryGetValue(u.PartNo.Trim(), out var heldQty) && heldQty > 0)))
                .GroupBy(u => u.PartNo.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(u => u.UploadedAt).First())
                .Select(u => knownRows.TryGetValue(u.PartNo.Trim(), out var m)
                  ? new PartsCatalogRow(
                    ItemCode: u.PartNo.Trim(),
                    Description: !string.IsNullOrWhiteSpace(m.ItemName) ? m.ItemName : (m.DisplayName ?? u.Description),
                    HsnCode: m.HsnCode ?? u.HsnSacCode,
                    Mrp: (decimal?)m.DlrPrice,
                    Sgst: (decimal?)m.Sgst, Cgst: (decimal?)m.Cgst, Igst: (decimal?)m.Igst,
                    AvailableQty: (int)(availableQtyByCode.TryGetValue(u.PartNo.Trim(), out var mQty) ? mQty : 0m),
                    StockByLocation: StockAt(u.PartNo.Trim()))
                  : new PartsCatalogRow(
                    ItemCode: u.PartNo.Trim(),
                    Description: u.Description,
                    HsnCode: u.HsnSacCode,
                    Mrp: u.BillPrice,
                    Sgst: null,   // the Part Upload sheet carries no GST rate, so none is shown for an upload-only part
                    Cgst: null,
                    Igst: null,
                    AvailableQty: (int)(availableQtyByCode.TryGetValue(u.PartNo.Trim(), out var puQty) ? puQty : 0m),
                    StockByLocation: StockAt(u.PartNo.Trim())))
                .ToList();

            if (!string.IsNullOrWhiteSpace(q))
                partUploadOnlyRows = partUploadOnlyRows.Where(r => TypedMatches(r.ItemCode, r.Description)).ToList();
        }

        IReadOnlyList<PartStockAt>? StockAt(string code) =>
            stockByCode.TryGetValue(code, out var d)
                ? d.Where(kv => kv.Value != 0).OrderByDescending(kv => kv.Value).Select(kv => new PartStockAt(kv.Key, (int)kv.Value)).ToList()
                : null;

        // One row per part code, qty-first then by code. AvailableQty is 0 (never null) when nothing was uploaded.
        var itemMasterRows = items
            .GroupBy(i => i.ItemCode.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Select(i => new PartsCatalogRow(
                ItemCode: i.ItemCode.Trim(),
                Description: !string.IsNullOrWhiteSpace(i.ItemName) ? i.ItemName : i.DisplayName,
                HsnCode: i.HsnCode,
                Mrp: (decimal?)i.DlrPrice,
                Sgst: (decimal?)i.Sgst,
                Cgst: (decimal?)i.Cgst,
                Igst: (decimal?)i.Igst,
                AvailableQty: (int)(availableQtyByCode.TryGetValue(i.ItemCode.Trim(), out var qty) ? qty : 0m),
                StockByLocation: StockAt(i.ItemCode.Trim())));

        // 2026-12-19 ("the part is in C_ItemMaster but does not show on the job card page"): the list is NO LONGER cut down to the parts uploaded at the job card's location.
        // That cut (added 2026-12-05) hid every active Item Master part that this location had never uploaded (e.g. 22VX030180AS, 22VX110060ASBG - both Status Y, in C_ItemMaster, not in
        // this location's Part Upload), and the screen said "does not exist in Item Master" although it does. Every active, continuing Item Master part is listed now; AvailableQty is
        // still this location's own stock (0 when nothing was uploaded there), and the sort below (qty first) keeps the parts the location actually holds at the top.

        return Ok(itemMasterRows.Concat(partUploadOnlyRows)
            .OrderByDescending(r => r.AvailableQty)
            .ThenBy(r => r.ItemCode, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Shared response shape for PartsCatalog - an Item-Master-backed row or a Part-Upload-only row. PascalCase serializes as
    /// camelCase JSON (itemCode / description / hsnCode / mrp / sgst / cgst / igst / availableQty / stockByLocation).</summary>
    private record PartStockAt(string LocationCode, int Qty);

    private record PartsCatalogRow(
        string ItemCode, string? Description, string? HsnCode,
        decimal? Mrp, decimal? Sgst, decimal? Cgst, decimal? Igst, int? AvailableQty,
        IReadOnlyList<PartStockAt>? StockByLocation = null);

    /// <summary>GET /api/jobcards/labour-catalog?search= - replaces the old
    /// GET /api/bapl-dms/labour as Labour Suggestion's search source. Unions LabourMaster
    /// (without-partwise) and PartWiseLabourMaster, same as the old endpoint did, but reading
    /// through ILabourMasterImportService directly rather than LabourMasterController (which is
    /// gated WorkshopManagerUp - too narrow for a plain ServiceAdvisor, who needs this for Labour
    /// Suggestion) - mirrors MaterialTransferDocsController.LabourByPartCode's own established
    /// precedent for exactly this situation (see that method's doc comment).</summary>
    [HttpGet("labour-catalog")]
    [Authorize(Policy = Policies.ServiceAdvisorUp)]
    public async Task<IActionResult> LabourCatalog([FromQuery] string? search)
    {
        try
        {
            var withoutPartwise = await _labourMaster.GetWithoutPartwiseAsync(search, HttpContext.RequestAborted);
            var partwise = await _labourMaster.GetPartwiseAsync(search, HttpContext.RequestAborted);
            var combined = withoutPartwise
                .Select(r => new { id = (object)r.Id, labourCode = r.LabourCode, labourDescription = r.JobDescription, hsnCode = (string?)null, labourRate = r.LabourRate, sgst = r.Sgst, cgst = r.Cgst, igst = r.Igst, partCode = (string?)null, partDescription = (string?)null })
                .Concat(partwise.Select(r => new { id = (object)r.Id, labourCode = r.LabourCode, labourDescription = r.JobDescription, hsnCode = (string?)null, labourRate = r.LabourRate, sgst = r.Sgst, cgst = r.Cgst, igst = r.Igst, partCode = r.PartCode, partDescription = r.PartName }));

            // 2026-09-28 ("in labour which i search only that search its whole shown fix this
            // search in both web and android"): your screenshot - searching "PLPRUV1N0002" in
            // Labour Suggestion returned PLPRUV1N0001, PLPRUV1N0008, PLPRUV1N0009... codes that
            // don't contain the search text at all, i.e. GetWithoutPartwiseAsync/GetPartwiseAsync's
            // OWN search filtering isn't narrowing the result. I don't have
            // Services/LabourMasterImportService.cs (their actual implementation) staged this
            // session, so I can't see why - rather than guess at that file's internals, this
            // re-filters the already-combined result here as a defensive second pass: kept only
            // when LabourCode or Description actually contains the search text (case-insensitive).
            // A blank/absent search still returns everything, matching this endpoint's existing
            // no-search behaviour. This is the ONE endpoint both JobCardDetailPage.tsx (web) and
            // JobCardDetailScreen.tsx (mobile) call for Labour Suggestion's search - neither
            // frontend file applies any filtering of its own (both just render whatever this
            // endpoint returns), so this single backend fix covers both platforms; no frontend
            // change needed or made.
            if (!string.IsNullOrWhiteSpace(search))
            {
                var needle = search.Trim();
                combined = combined.Where(r =>
                    (r.labourCode != null && r.labourCode.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    || (r.labourDescription != null && r.labourDescription.Contains(needle, StringComparison.OrdinalIgnoreCase)));
            }

            return Ok(combined);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "LabourCatalog failed (search: {Search})", search);
            return StatusCode(502, new { message = ex.Message });
        }
    }

    /// <summary>2026-09-24 ("the in jobcard we update stage for every Update Workflow Stage for
    /// evry stage before start required Assign Technician name update"): shared gate for every
    /// action that changes (or can auto-advance) a job card's workflow stage - the manual
    /// ChangeStage endpoint AND every automatic trigger (StartWorklog, AddPartSuggestion,
    /// AddLabourSuggestion). Per explicit choice ("every stage change, including the automatic
    /// ones"), ALL of these are now blocked outright - the whole action is refused with 400, not
    /// just the stage-advance silently skipped - until a Technician has been assigned via
    /// JobCard.AssignedTechnicianName (the Job Card Detail page's own "Assign Technician" field,
    /// now fed by the new Technician Employee dropdown - see TechniciansController). Deliberately
    /// NOT applied to SyncClosedFromDmsAsync's own stage-advance call below - that one reflects
    /// DMS's own observed state on a legacy DMS-linked job card, not a user-initiated action, and
    /// refusing it would leave a job card stuck showing a stale status for no actionable reason.</summary>
    private IActionResult? RequireAssignedTechnician(JobCard jc) =>
        string.IsNullOrWhiteSpace(jc.AssignedTechnicianName)
            ? BadRequest(new { message = "Assign a Technician to this job card first (Update Workflow Stage -> Assign Technician) before doing this." })
            : null;

    // ---------------- List / search / global search ----------------
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] Guid? dealerId, [FromQuery] JobCardStatus? status, [FromQuery] Guid? technicianId, [FromQuery] string? q, [FromQuery] string? stageKey,
        // Dashboard KPI-card/chart deep-links (see DashboardPage.tsx/DashboardScreen.tsx and
        // DashboardController.Kpis - each of these names matches one of that endpoint's own
        // computed fields exactly, so a KPI card and this list filter always agree on what counts).
        [FromQuery] bool? excludeClosed, [FromQuery] bool? overdue, [FromQuery] bool? createdToday,
        [FromQuery] bool? deliveredToday, [FromQuery] bool? closedThisMonth, [FromQuery] bool? warrantyOnly,
        [FromQuery] bool? pendingBucket,
        // 2026-11-26 (more filters on /jobcards): chassis no, created date range, and - Corporate Admin / System Admin only - who created the card (a person, or a designation: Captain / ViceCaptain / Other).
        [FromQuery] string? chassisNo, [FromQuery] DateTime? dateFrom, [FromQuery] DateTime? dateTo,
        [FromQuery] Guid? createdById, [FromQuery] string? createdByDesignation,
        // 2026-11-26 (multi-select checkbox filters): comma-separated lists, e.g. statuses=Open,Closed  dealerIds=guid,guid  createdByDesignations=Captain,ViceCaptain,Other  locationCodes=CUS0260W1,CUS0260W2.
        // dealerIds / createdByIds / createdByDesignations are honoured for Corporate Admin / System Admin only; statuses and locationCodes for everyone (on top of the caller's own dealer / Work Area scope).
        [FromQuery] string? statuses = null, [FromQuery] string? dealerIds = null, [FromQuery] string? createdByIds = null,
        [FromQuery] string? createdByDesignations = null, [FromQuery] string? locationCodes = null)
    {
        static List<string> Csv(string? s) => (s ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        static List<Guid> CsvGuids(string? s) => Csv(s).Select(x => Guid.TryParse(x, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToList();
        var query = _db.JobCards.AsNoTracking()
            .Include(j => j.Customer).Include(j => j.Vehicle).Include(j => j.CurrentStage)
            .Include(j => j.ServiceAdvisor).Include(j => j.AssignedTechnician).Include(j => j.Photos)
            // 2026-09-24 FIX: the 2026-09-05 "DMS is the sole source of truth" rule (which hid any
            // job card with no BaplJobCardHeaderId) is gone - see Create()'s own 2026-09-24 doc
            // comment ("DMS write-back REMOVED"). That change made BaplJobCardHeaderId null on
            // EVERY newly created job card with no code path left to ever set it, but this filter
            // was mistakenly left in place, which meant every job card created after that change
            // was silently invisible here even though its row existed and Search()/direct
            // stage/worklog/suggestion endpoints (none of which filter on this) worked fine against
            // it - exactly the "shows in `select * from JobCards` but not in the app's own Job
            // Cards list" symptom this was caught from. Removed - every local job card is shown
            // again, DMS-linked or not, same as Search() already did.
            .AsQueryable();

        // Two bugs fixed here (found while chasing "dealer login sees every dealer's job cards"):
        //   1) `dealerId` from the query string used to win for EVERYONE, including a plain
        //      dealer-scoped user - so ?dealerId=<some other dealer's guid> could page around a
        //      dealer's own scope and see a different dealer's job cards. Now only
        //      Corporate/SystemAdmin (who already see every dealer by default) can use it to narrow
        //      to one dealer - anyone else's `dealerId` query param is ignored outright.
        //   2) When a non-Corporate/SystemAdmin user's own DealerId was unresolved (Guid? null -
        //      can happen for an account created before DealerAuthController's pending-assignment
        //      safety net existed, e.g. a manually-added Admin -> Users row with no dealer picked),
        //      `effectiveDealerId.HasValue` was false, so the `if` below never ran at all - no WHERE
        //      clause applied, silently returning every dealer's job cards instead of none. Now the
        //      dealer filter is ALWAYS applied for a non-Corporate/SystemAdmin caller: when their own
        //      DealerId is null, `j.DealerId == (Guid?)null` matches zero rows (DealerId is a
        //      non-nullable Guid column on JobCard) rather than skipping the filter - a safe "show
        //      nothing" default instead of an accidental "show everything" leak.
        var isOrgWideRole = _currentUser.Role is StaffRole.CorporateAdmin or StaffRole.SystemAdmin;
        if (isOrgWideRole)
        {
            if (dealerId.HasValue) query = query.Where(j => j.DealerId == dealerId);
            var dealerIdList = CsvGuids(dealerIds);
            if (dealerIdList.Count > 0) query = query.Where(j => dealerIdList.Contains(j.DealerId));
        }
        else
        {
            query = query.Where(j => j.DealerId == _currentUser.DealerId);
        }
        // 2026-09-17 "Employees" page - Work Area location scoping (see User.WorkLocationCodes's
        // doc comment): a user assigned to specific DMS workshop locations only sees job cards
        // opened at one of THEIR locations, on top of (not instead of) the dealer scoping above.
        // Empty = unrestricted, so this is a no-op for every user before this feature shipped.
        // 2026-11-26: Corporate Admin / System Admin always see every dealer, every role and every location - a Work Area never narrows them. Every other role sees only its assigned locations.
        var allowedLocations = isOrgWideRole ? new List<string>() : _currentUser.WorkLocationCodes.ToList();
        if (allowedLocations.Count > 0)
        {
            var allowedLocationsList = allowedLocations.ToList(); // EF Core translates List<T>.Contains to SQL IN (...) reliably; IReadOnlyList<T> is not guaranteed to
            query = query.Where(j => j.BaplServiceLocationCode != null && allowedLocationsList.Contains(j.BaplServiceLocationCode));
        }
        var effectiveDealerId = isOrgWideRole ? dealerId : _currentUser.DealerId;
        if (status.HasValue) query = query.Where(j => j.Status == status);
        var statusList = Csv(statuses).Select(x => Enum.TryParse<JobCardStatus>(x, true, out var st) ? (JobCardStatus?)st : null).Where(x => x.HasValue).Select(x => x!.Value).ToList();
        if (statusList.Count > 0) query = query.Where(j => statusList.Contains(j.Status));
        var locationList = Csv(locationCodes);
        if (locationList.Count > 0) query = query.Where(j => j.BaplServiceLocationCode != null && locationList.Contains(j.BaplServiceLocationCode));
        if (technicianId.HasValue) query = query.Where(j => j.AssignedTechnicianId == technicianId);
        // Lets the Dealer Dashboard's Quick Links ("Waiting for Parts", "Ready for Pickup") deep-link
        // straight to the filtered list by workflow stage, not just by the coarser Status enum.
        if (!string.IsNullOrWhiteSpace(stageKey)) query = query.Where(j => j.CurrentStage!.StageKey == stageKey);
        if (!string.IsNullOrWhiteSpace(q))
        {
            // 2026-09-18: a registration number is commonly typed/stored with inconsistent
            // spacing/hyphenation ("MH12AB1234" vs "MH12 AB 1234" vs "MH-12-AB-1234"), so a plain
            // Contains(q) against the stored RegNo can silently miss a real row when the search
            // term's formatting differs from what's stored. Strip spaces/hyphens from BOTH sides
            // before comparing (EF Core translates .Replace() on strings to SQL REPLACE) so a
            // search matches regardless of formatting - mirrors the same fix already applied to
            // BaplDmsService's LookupVehicleAsync/SearchVehiclesAsync. JobCardNumber/Name/Mobile
            // are left untouched; they don't have this formatting-inconsistency problem.
            var normalizedQ = q.Replace(" ", "").Replace("-", "");
            query = query.Where(j =>
                j.JobCardNumber.Contains(q) ||
                j.Customer!.Name.Contains(q) ||
                j.Customer!.Mobile.Contains(q) ||
                (j.Vehicle!.RegNo != null && j.Vehicle.RegNo.Replace(" ", "").Replace("-", "").Contains(normalizedQ)) ||
                (j.Vehicle!.Vin != null && j.Vehicle.Vin.Contains(q)));   // 2026-11-26: the Search box also matches the chassis no
        }
        if (!string.IsNullOrWhiteSpace(chassisNo))
        {
            var ch = chassisNo.Trim();
            query = query.Where(j => j.Vehicle!.Vin != null && j.Vehicle.Vin.Contains(ch));
        }
        if (dateFrom.HasValue) { var from = dateFrom.Value.Date; query = query.Where(j => j.CreatedAt >= from); }
        if (dateTo.HasValue) { var toExclusive = dateTo.Value.Date.AddDays(1); query = query.Where(j => j.CreatedAt < toExclusive); }
        // Creator filters: org-wide roles only (a dealer login already sees just its own dealer, and the person filter is a head-office tool).
        if (isOrgWideRole)
        {
            if (createdById.HasValue) query = query.Where(j => j.CreatedById == createdById.Value);
            var desig = (createdByDesignation ?? string.Empty).Trim();
            if (desig.Length > 0)
            {
                if (desig.Equals("Other", StringComparison.OrdinalIgnoreCase))
                    query = query.Where(j => !_db.Users.Any(u => u.Id == j.CreatedById && (u.Designation == "Captain" || u.Designation == "ViceCaptain")));
                else
                    query = query.Where(j => _db.Users.Any(u => u.Id == j.CreatedById && u.Designation == desig));
            }
            var createdByList = CsvGuids(createdByIds);
            var createdByNullable = createdByList.Select(g => (Guid?)g).ToList();
            if (createdByNullable.Count > 0) query = query.Where(j => createdByNullable.Contains(j.CreatedById));
            var desigList = Csv(createdByDesignations);
            if (desigList.Count > 0)
            {
                var includeOther = desigList.Any(x => x.Equals("Other", StringComparison.OrdinalIgnoreCase));
                var named = desigList.Where(x => !x.Equals("Other", StringComparison.OrdinalIgnoreCase)).ToList();
                var hasNamed = named.Count > 0;
                query = query.Where(j =>
                    (hasNamed && _db.Users.Any(u => u.Id == j.CreatedById && u.Designation != null && named.Contains(u.Designation))) ||
                    (includeOther && !_db.Users.Any(u => u.Id == j.CreatedById && (u.Designation == "Captain" || u.Designation == "ViceCaptain"))));
            }
        }

        // Dashboard KPI-card deep-link filters - each mirrors the exact same WHERE clause
        // DashboardController.Kpis uses to compute the matching card's number, so clicking a card
        // always lands on the same set of job cards it just counted.
        if (excludeClosed == true) query = query.Where(j => j.Status != JobCardStatus.Closed && j.Status != JobCardStatus.Cancelled);
        if (overdue == true) query = query.Where(j => j.ExpectedDeliveryAt < DateTime.UtcNow && j.Status != JobCardStatus.Closed && j.Status != JobCardStatus.Cancelled);
        if (createdToday == true) { var todayStart = DateTime.UtcNow.Date; query = query.Where(j => j.CreatedAt >= todayStart); }
        if (deliveredToday == true) { var todayStart = DateTime.UtcNow.Date; var tomorrowStart = todayStart.AddDays(1); query = query.Where(j => j.ActualDeliveryAt >= todayStart && j.ActualDeliveryAt < tomorrowStart); }
        if (closedThisMonth == true) { var monthStart = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc); query = query.Where(j => j.ClosedAt >= monthStart); }
        if (warrantyOnly == true) query = query.Where(j => j.ServiceType == ServiceType.Warranty);
        if (pendingBucket == true) query = query.Where(j =>
            j.Status == JobCardStatus.PendingCustomerApproval || j.Status == JobCardStatus.PendingQc ||
            j.Status == JobCardStatus.PendingClosure || j.Status == JobCardStatus.PendingInvoice);

        var results = await query.OrderByDescending(j => j.CreatedAt).Take(200).ToListAsync();

        // 2026-09-28 ("from dms dont fetch jobcards and dont save jobcards only in our jobcard db
        // save this"): this endpoint used to (a) call SyncClosedFromDmsAsync to pull DMS's own
        // Closed/Billed status into local rows, and (b) blend in extra, read-only rows for job
        // cards that exist ONLY in DMS (opened there directly, never created in JobCardScanner) via
        // _baplDms.SearchJobCardsAsync. Both are DMS FETCHES of job card data - per this explicit
        // instruction, both are removed entirely. This list is now JobCardScanner's own JobCards
        // table only, nothing blended in or synced from DMS. SyncClosedFromDmsAsync/SummarizeBapl
        // below are left defined but unused (same "kept, not deleted" convention the frontend's
        // QcCard/InvoiceCard/ClosureCard already use) in case DMS status sync needs to come back.
        // baplDmsWarning stays in the response shape (always null now) so the frontend doesn't
        // need a matching change just to keep reading `data.items`/`data.baplDmsWarning`.
        var localRows = results.Select(j => (SortKey: j.CreatedAt, Row: Summarize(j)));
        var merged = localRows.OrderByDescending(x => x.SortKey).Take(200).Select(x => x.Row).ToList();
        return Ok(new { items = merged, baplDmsWarning = (string?)null });
    }

    /// <summary>
    /// GET /api/jobcards/search?dateFrom=&amp;dateTo=&amp;jobNo=&amp;regNo=&amp;chassisNo= -
    /// lightweight job-card picker for the Repair Bill / Material Transfer Bill create pages' "Job
    /// Search" (2026-09-21, modelled on the reference DMS app's own Job Search modal screenshot:
    /// Date From/To, Job No, Registration No, Chassis Number filters, returning Job No/Job Date/
    /// Location/Job Type-Service Name/Party Name/Regn.-Chassis No/Vehicle Type/Job Source).
    /// Searches THIS APP'S OWN JobCards table only (not the blended DMS view List() above builds) -
    /// both RepairBillDoc.JobCardId and MaterialTransferDoc.JobCardId are FKs into JobCardScanner's
    /// own JobCards, not a raw DMS JobCardHeaderId, so only a local job card is ever a valid pick
    /// here. Same dealer + Work Area (WorkLocationCodes) scoping as List() above.
    ///
    /// 2026-09-21 ("jobcards wants to save in our JobCardScannerDb not in dms" - clarified via
    /// AskUserQuestion to mean specifically this picker at the time, not yet a reversal of the
    /// 2026-09-05 "DMS is the sole source of truth" rule on List()/Get()/Create()): this picker was
    /// never restricted to BaplJobCardHeaderId != null, unlike List()/Get() at the time. That rule
    /// was fully reversed on 2026-09-24 (DMS write-back removed from Create() entirely, and the
    /// same now-stale BaplJobCardHeaderId != null filter removed from List()/Get() too - see both
    /// methods' own doc comments), so all three endpoints now agree: it returns every JobCardScanner
    /// job card in scope, DMS-linked or not, since a Repair Bill/Material
    /// Transfer can legitimately be raised against a job card that hasn't synced to DMS (or never
    /// will, e.g. DMS is unreachable) - it only needs a local JobCard row to link
    /// RepairBillDoc.JobCardId/MaterialTransferDoc.JobCardId to. IsDmsLinked in the response tags
    /// which is which, so the Job Search modal can label them rather than hiding the difference.
    ///
    /// 2026-09-23 ("not added grid button on this clcik open material transfered job cards history"
    /// - the THIRD restatement of the original "add grid button ... job card shown which will
    /// transfer from material transfer to save as proforma" ask, after two rounds that missed the
    /// mark): new optional `onlyWithMaterialTransfer` param. When true, this only returns job cards
    /// that already have at least one MaterialTransferDoc saved against them - i.e. exactly
    /// "material transferred job cards history" - via an EXISTS check, not a join (avoids returning
    /// duplicate rows for a job with more than one Material Transfer doc). Default false leaves
    /// every existing caller (the plain "Search Job" modal on this page and on Material Transfer
    /// Bill) returning every job card, unchanged.
    ///
    /// 2026-09-28 (SECTION 153, "in web\...\MaterialTransferCreatePage.tsx and
    /// web\...\RepairBillCreatePage.tsx for android also in that which we jobcard search in that
    /// only open jobcard show in that search jobcard dont show closed job card"): new optional
    /// `excludeClosed` param, same name/convention as List()'s own KPI-deep-link parameter of the
    /// same name. Default FALSE - deliberately NOT flipped on by default here, because this same
    /// endpoint is also used by the `onlyWithMaterialTransfer` "material transferred job cards
    /// history" grid button just above, which most likely SHOULD still be able to show a Material
    /// Transfer against a job that has since been closed (a completed transfer doesn't stop being
    /// history just because the job closed afterwards) - defaulting this on for everyone would risk
    /// silently breaking that other feature. Matches Closed AND Cancelled, same two statuses List's
    /// excludeClosed already treats as "not open" - not just Closed alone - since a Cancelled job
    /// card shouldn't be pickable for a brand-new Repair Bill/Material Transfer either.
    ///
    /// NOT WIRED IN YET on the frontend: I don't have your real MaterialTransferCreatePage.tsx,
    /// RepairBillCreatePage.tsx, or their Android/mobile equivalents in this session (only this
    /// backend controller), so nothing calls this with excludeClosed=true yet. Once you paste those
    /// files (or tell me their Job Search call sites), the fix is a one-line query-param addition
    /// in each: add `excludeClosed: true` to the GET /api/jobcards/search params used specifically
    /// by the "create new" Job Search modal - leave any OTHER call to this same endpoint (e.g. a
    /// history/lookup view) without it, so closed job cards stay searchable there.
    /// </summary>
    [HttpGet("search")]
    public async Task<IActionResult> Search(
        [FromQuery] DateOnly? dateFrom, [FromQuery] DateOnly? dateTo, [FromQuery] string? jobNo,
        [FromQuery] string? regNo, [FromQuery] string? chassisNo, [FromQuery] bool onlyWithMaterialTransfer = false,
        [FromQuery] bool excludeClosed = false)
    {
        var isOrgWideRole = _currentUser.Role is StaffRole.CorporateAdmin or StaffRole.SystemAdmin;
        var query = _db.JobCards.AsNoTracking()
            .Include(j => j.Customer).Include(j => j.Vehicle)
            .AsQueryable();

        query = isOrgWideRole ? query : query.Where(j => j.DealerId == _currentUser.DealerId);

        var allowedLocations = isOrgWideRole ? new List<string>() : _currentUser.WorkLocationCodes.ToList(); // 2026-11-26: org-wide roles are never narrowed by a Work Area
        if (allowedLocations.Count > 0)
        {
            var allowedLocationsList = allowedLocations.ToList();
            query = query.Where(j => j.BaplServiceLocationCode != null && allowedLocationsList.Contains(j.BaplServiceLocationCode));
        }

        if (dateFrom is not null) { var from = dateFrom.Value.ToDateTime(TimeOnly.MinValue); query = query.Where(j => j.CreatedAt >= from); }
        if (dateTo is not null) { var to = dateTo.Value.ToDateTime(TimeOnly.MaxValue); query = query.Where(j => j.CreatedAt <= to); }
        if (!string.IsNullOrWhiteSpace(jobNo)) query = query.Where(j => j.JobCardNumber.Contains(jobNo));
        if (!string.IsNullOrWhiteSpace(regNo)) query = query.Where(j => j.Vehicle!.RegNo != null && j.Vehicle.RegNo.Contains(regNo));
        if (!string.IsNullOrWhiteSpace(chassisNo)) query = query.Where(j => j.Vehicle!.Vin != null && j.Vehicle.Vin.Contains(chassisNo));
        if (onlyWithMaterialTransfer) query = query.Where(j => _db.MaterialTransferDocs.Any(m => m.JobCardId == j.Id));
        // 2026-09-28 (SECTION 153) - see the method doc comment above.
        if (excludeClosed) query = query.Where(j => j.Status != JobCardStatus.Closed && j.Status != JobCardStatus.Cancelled);

        var rows = await query.OrderByDescending(j => j.CreatedAt).Take(100).ToListAsync();

        return Ok(rows.Select(j => new
        {
            j.Id,
            j.JobCardNumber,
            JobDate = DateOnly.FromDateTime(j.CreatedAt.AddHours(5.5)),   // 2026-12-16: the job card's IST date (CreatedAt is UTC) - the Repair Bill screen uses it as the earliest allowed Bill Date
            Location = j.BaplServiceLocation,
            LocationCode = j.BaplServiceLocationCode,
            // Now includes job cards that never synced to DMS (see the widened Search() doc
            // comment above) - flagged so the Job Search modal can show which is which rather than
            // presenting them identically.
            IsDmsLinked = j.BaplJobCardHeaderId != null,
            JobTypeService = string.Join(" / ", new[] { j.BaplJobType, j.BaplServiceTypeName }.Where(s => !string.IsNullOrWhiteSpace(s))),
            PartyName = j.Customer != null ? j.Customer.Name : null,
            // 2026-09-21 ("according to state Intra state and inter state"): so the Repair Bill /
            // Material Transfer create pages can compare this against the signed-in user's own
            // Dealer.State (GET /api/auth/me's new DealerState) the same way the reference's
            // repair-bill.ts addLabour()/calculatePart() compare dealerState/custState, instead of
            // requiring a manual Same State/Different State pick every time.
            PartyState = j.Customer != null ? j.Customer.State : null,
            RegNo = j.Vehicle != null ? j.Vehicle.RegNo : null,
            ChassisNo = j.Vehicle != null ? j.Vehicle.Vin : null,
            VehicleType = j.Vehicle != null ? j.Vehicle.Model : null,
            JobSource = j.BaplJobSourceName,
            // 2026-09-22 ("in labour after jobcard serach this automatically details fetch") -
            // added for the Repair Bill create page's new "Selected Job Details" panel, matching
            // the reference DMS app's own KMs/Technician fields on that panel. Both already existed
            // on this app's own JobCard/Vehicle rows (JobCard.AssignedTechnicianName,
            // Vehicle.Odometer) but were never returned by this search endpoint before - real data,
            // not invented for this panel.
            Odometer = j.Vehicle != null ? j.Vehicle.Odometer : (double?)null,
            Technician = j.AssignedTechnicianName,
        }));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id)
    {
        // 2026-09-24 FIX: same stale "DMS is the sole source of truth" filter removed from List()
        // above, for the same reason - see that method's doc comment. A job card with no
        // BaplJobCardHeaderId (i.e. every job card created since DMS write-back was removed from
        // Create()) used to 404 here instead of opening.
        var jc = await FullQuery().FirstOrDefaultAsync(j => j.Id == id);
        if (jc is null) return NotFound();
        // 2026-09-17 "Employees" page - same Work Area location scoping as List() above. A job
        // card at a location outside the caller's Work Area 404s, same as one that doesn't exist -
        // not a 403, so this doesn't reveal that a job card exists at a location the caller can't see.
        var allowedLocationsForGet = (_currentUser.Role is StaffRole.CorporateAdmin or StaffRole.SystemAdmin) ? new List<string>() : _currentUser.WorkLocationCodes.ToList(); // 2026-11-26: org-wide roles see every location
        if (allowedLocationsForGet.Count > 0 && (jc.BaplServiceLocationCode is null || !allowedLocationsForGet.Contains(jc.BaplServiceLocationCode, StringComparer.OrdinalIgnoreCase)))
            return NotFound();
        // 2026-09-28 ("from dms dont fetch jobcards and dont save jobcards only in our jobcard db
        // save this"): this used to call SyncClosedFromDmsAsync to pull DMS's own Closed/Billed
        // status into this job card on every open - a DMS fetch. Removed per this explicit
        // instruction - see List() above's matching removal and its doc comment for the full
        // reasoning. SyncClosedFromDmsAsync is left defined (now unused) in case this needs to
        // come back.
        // 2026-12-10 (Open Points 10/12 - GSTIN / dealer header on the invoice): the work location's own address/GSTIN/phone/email (DealerLocations, synced from the ERP) for the invoice header.
        DealerLocation? loc = null;
        if (!string.IsNullOrWhiteSpace(jc.BaplServiceLocationCode))
        {
            var lc = jc.BaplServiceLocationCode.Trim();
            loc = await _db.DealerLocations.AsNoTracking().FirstOrDefaultAsync(l => l.LocationCode == lc);
        }
        return Ok(Detail(jc, null, loc));
    }

    /// <summary>
    /// GET /api/jobcards/{id}/invoice-pdf - "Download Invoice from DMS": renders DMS's own
    /// repair bill (RepairBillHeader/RepairBillDetail, read live) for this job card as a GST tax
    /// invoice PDF matching DMS's own layout - see IInvoicePdfService.BuildInvoicePdfAsync.
    /// Same [Authorize(Policy = Policies.Staff)] as this controller's other GET endpoints (Get()
    /// above, List()) - no stricter policy needed, viewing an invoice PDF isn't a more sensitive
    /// operation than viewing the job card itself. 404 covers both "no such job card" and "nothing
    /// to download yet" (never synced to DMS, or synced but no repair bill raised there yet) -
    /// both are normal, everyday states, not errors. A real DMS problem (bad connection/schema
    /// drift) surfaces as 502 with the underlying message, same convention as BaplDmsController.
    /// </summary>
    [HttpGet("{id:guid}/invoice-pdf")]
    public async Task<IActionResult> InvoicePdf(Guid id)
    {
        byte[]? bytes;
        try
        {
            bytes = await _invoicePdf.BuildInvoicePdfAsync(id, HttpContext.RequestAborted);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Could not build the DMS invoice PDF for job card {JobCardId}", id);
            return StatusCode(502, new { message = ex.Message });
        }
        if (bytes is null) return NotFound();

        var jobCardNumber = await _db.JobCards.AsNoTracking().Where(j => j.Id == id).Select(j => j.JobCardNumber).FirstOrDefaultAsync();
        var fileNamePart = string.IsNullOrWhiteSpace(jobCardNumber) ? id.ToString() : jobCardNumber;
        return File(bytes, "application/pdf", $"invoice-{fileNamePart}.pdf");
    }

    /// <summary>
    /// POST /api/jobcards/{id}/estimates/email - Estimates Amount card's "Done" flow: builds the
    /// same Estimates Amount PDF as the "Estimate" browser-print option
    /// (IEstimatePdfService.BuildEstimatePdfAsync - Part Details/Labour Details/Grand Total, same
    /// numbers shown on screen) and emails it to whatever address the user typed into the textbox
    /// that appears once "Done" is clicked, via Microsoft Graph (IEmailClient - see
    /// GraphEmailClient's doc comment for the AzureAdGraph:SenderMailbox/Mail.Send setup this
    /// needs). Returns 400 for a missing/malformed address, 404 if the job card doesn't exist, and
    /// 502 if BuildEstimatePdfAsync or the Graph send itself fails - matches this controller's
    /// existing InvoicePdf/BaplDms error-response convention.
    ///
    /// 2026-09-24 CHANGE ("mail going from fixed mailid currently... which user logged from this
    /// logged user mailid wants to sent mail add this"): sent "as" _currentUser.Email - the
    /// signed-in staff user's own mailbox (same on web and mobile, since both call this one
    /// endpoint) - instead of always AzureAdGraph:SenderMailbox. See GraphEmailClient's
    /// fromMailbox doc comment for the one real caveat (an Exchange Application Access Policy, if
    /// the tenant has one, could still restrict which mailboxes this app is allowed to send "as" -
    /// that would surface here as the 502 below, not a silent failure).
    ///
    /// SECTION 175 (2026-09-30) REVERT ("now fix from oat@bgauss.com mail going and in cc that
    /// dealer using sending and for which this sending that bind"): the 2026-09-24 change above
    /// (_currentUser.Email as sender) is exactly what caused an ErrorInvalidUser failure - a staff
    /// account's login email happened to be a personal Gmail address, which Microsoft Graph can
    /// never send "as" (no Azure setting fixes that). Reverted to a fixed sender, oat@bgauss.com,
    /// regardless of who clicks "Send Estimate" - plus a CC of every ACTIVE DealerAdmin user on
    /// this job card's own dealer. FACT/ASSUMPTION flagged: assumes Models/User.cs's Email
    /// property is named exactly `Email` - every other place in this controller (_currentUser.Email
    /// above) already relies on that same name, so this isn't a fresh guess; a wrong name here
    /// would surface as one CS1061 compile error, not a silent bug.
    /// INTERPRETATION, not confirmed: "the DealerAdmin" (singular) could mean exactly one person
    /// is expected - this CCs EVERY active DealerAdmin found for the dealer (zero, one, or more).
    /// Tell me if you want exactly one specific person instead.
    /// BLOCKED, NOT DONE YET: IEmailClient.SendAsync's signature (SendAsync(to, subject, htmlBody,
    /// attachment, fromMailbox, ct) - 5 args, no CC param) has no CC slot today. I don't have
    /// Services/Integrations/IEmailClient.cs or GraphEmailClient.cs this session to add one, so the
    /// CC list below is resolved and logged but NOT actually attached to the outgoing email yet -
    /// see the TODO at the SendAsync call. Send me those two files to finish the wiring.
    /// If a dealer has no active DealerAdmin at all, no CC is added and the email still sends to
    /// the customer normally - this never blocks the send.
    ///
    /// SECTION 177 (2026-09-30) ("thank u daealer name"): the email body was repeating
    /// {jc.JobCardNumber} in the "contact your dealer" line (copy-paste slip) and printing the
    /// literal placeholder text "DealerName" in the signature - both replaced with the job card's
    /// real Dealer.Name (FACT - confirmed via this same controller's Detail() action further down,
    /// which already projects j.Dealer.Name), falling back to "your dealer" if Dealer is somehow
    /// null so the signature is never blank.
    /// </summary>
    [HttpPost("{id:guid}/estimates/email")]
    public async Task<IActionResult> EmailEstimate(Guid id, EmailEstimateRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Email) || !req.Email.Contains('@'))
            return BadRequest(new { message = "Enter a valid email address." });

        // DealerName added to this projection (SECTION 177) alongside DealerId (SECTION 175) - used
        // in the email body below instead of the literal "DealerName" placeholder text.
        var jc = await _db.JobCards.AsNoTracking().Where(j => j.Id == id)
            .Select(j => new
            {
                j.JobCardNumber,
                j.DealerId,
                DealerName = j.Dealer != null ? j.Dealer.Name : null,
                CustomerName = j.Customer != null ? j.Customer.Name : null,
            })
            .FirstOrDefaultAsync();
        if (jc is null) return NotFound();

        byte[]? pdf;
        try
        {
            pdf = await _estimatePdf.BuildEstimatePdfAsync(id, HttpContext.RequestAborted);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not build the Estimates Amount PDF for job card {JobCardId}", id);
            return StatusCode(502, new { message = "Could not build the estimate PDF." });
        }
        if (pdf is null) return NotFound();

        var dealerDisplayName = string.IsNullOrWhiteSpace(jc.DealerName) ? "your dealer" : jc.DealerName;

        var subject = $"Estimate for Job Card {jc.JobCardNumber}";
        var htmlBody =
            $"<p>Dear {jc.CustomerName ?? "Customer"},</p>" +
            $"<p>Please find attached the estimate for your job card <strong>{jc.JobCardNumber}</strong>.</p>" +
            // SECTION 177 fix: was repeating {jc.JobCardNumber} here (copy-paste from the line
            // above) - now shows the actual dealer name.
            $"<p>If any query please contact your dealer <strong>{dealerDisplayName}</strong>.</p>" +
            // SECTION 177 fix: was the literal text "DealerName" - now the real dealer's name,
            // falling back to "your dealer" (never a blank signature) if Dealer is somehow null.
            $"<p>Thank you,<br/>{dealerDisplayName}</p>";
        var attachment = new EmailAttachment($"estimate-{jc.JobCardNumber}.pdf", "application/pdf", pdf);

        // SECTION 175 (2026-09-30), change 1: fixed sender, not _currentUser.Email any more -
        // see this method's doc comment for why.
        const string fromMailbox = "oat@bgauss.com";

        // SECTION 175 (2026-09-30), change 2: dealer CC lookup - resolved and logged below, but
        // still blocked on IEmailClient/GraphEmailClient.cs for the actual CC wiring - see this
        // method's doc comment.
        var dealerAdminEmails = await _db.Users.AsNoTracking()
            .Where(u => u.DealerId == jc.DealerId && u.Role == StaffRole.DealerAdmin && u.Active)
            .Select(u => u.Email)
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .ToListAsync();

        if (dealerAdminEmails.Count == 0)
            _logger.LogInformation("EmailEstimate: no active DealerAdmin found for dealer {DealerId} (job card {JobCardId}) - sending with no CC.", jc.DealerId, id);
        else
            _logger.LogInformation("EmailEstimate: would CC {Emails} for dealer {DealerId} (job card {JobCardId}) - not yet wired into the Graph call, see this method's doc comment.", string.Join(", ", dealerAdminEmails), jc.DealerId, id);

        // TODO (blocked - see this method's doc comment): once IEmailClient.SendAsync accepts a
        // CC list, change this call to pass dealerAdminEmails through too.
        var emailResult = await _email.SendAsync(req.Email, subject, htmlBody, attachment, fromMailbox, HttpContext.RequestAborted);
        if (!emailResult.Success)
            return StatusCode(502, new { message = $"Could not send the email: {emailResult.Error ?? "unknown error"}" });

        return Ok(new { message = $"Estimate emailed to {req.Email}." });
    }

    // ---------------- Job Card Opening Wizard: finalize ----------------
    [HttpPost]
    [Authorize(Policy = Policies.ServiceAdvisorUp)]
    public async Task<IActionResult> Create(CreateJobCardRequest req)
    {
        var vehicle = await _db.Vehicles.FirstOrDefaultAsync(v => v.Id == req.VehicleId);
        if (vehicle is null) return BadRequest(new { message = "Vehicle not found." });

        // A chassis can only be "checked in" once at a time per dealer - block opening a second
        // job card for the same chassis + dealer while an earlier one for it is still open.
        // Matches by VehicleId (this dealer's own Vehicle row for the chassis) and, in case a
        // duplicate Vehicle row exists for the same physical chassis, by the chassis number
        // itself (Vin) too.
        var openJobCardForChassis = await _db.JobCards.AsNoTracking()
            .Where(j => j.DealerId == req.DealerId && j.Status != JobCardStatus.Closed)
            .Where(j => j.VehicleId == req.VehicleId || (vehicle.Vin != null && j.Vehicle!.Vin == vehicle.Vin))
            .Select(j => j.JobCardNumber)
            .FirstOrDefaultAsync();
        if (openJobCardForChassis is not null)
            return BadRequest(new { message = $"This chassis already has an open job card ({openJobCardForChassis}). It must be closed before a new job card can be created for it." });

        // ---------------- 2026-09-24 CHANGE: DMS write-back REMOVED ("dont save this jobcard in
        // dms remove this all over flow that save in jobcard db only") ----------------
        // This used to be mandatory (2026-09-05's "DMS is now the sole source of truth" design,
        // itself a reversal of an even earlier best-effort design - see git history/the README for
        // both prior rounds): nothing was saved anywhere unless _baplDms.CreateJobCardAsync
        // succeeded first. Per this explicit new instruction, that is reversed again: a job card is
        // now saved ONLY into JobCardScanner's own database, exactly as every other feature in this
        // app already does (Repair Bill, Material Transfer, ...) - DMS's JobCardHeader is never
        // written to from here at all any more. FACT/consequence: BaplJobCardHeaderId/BaplJobNo/
        // BaplSyncStatus/BaplSyncError (still present on the JobCard model/DB column for OLD rows
        // that DO have DMS data from before this change) are simply left null on every new row -
        // there is no longer any code path that sets them. JobCardNumber goes back to being
        // generated locally (_numbering.NextJobCardNumberAsync), same as it worked before the
        // 2026-09-05 change. Job Type/Service Head/Service Type/Service Location are no longer
        // REQUIRED to create a job card (they existed only because DMS needed them) - they stay as
        // OPTIONAL descriptive fields on the wizard, still useful for Print/reporting.
        //
        // 2026-09-28 FURTHER CHANGE ("from dms dont fetch jobcards and dont save jobcards only in
        // our jobcard db save this"): this method used to ALSO run a read-only "does DMS already
        // show an open job card for this chassis" check right here (dealerBaplCode resolved, then
        // _baplDms.GetOpenJobCardForChassisAsync) - explicitly flagged in the previous round's
        // comment as "tell me if you'd rather this check go too, now that job cards are otherwise
        // fully decoupled from DMS." This instruction answers that: it's removed. DMS is no longer
        // fetched from OR written to anywhere in job card creation - the local open-job-card check
        // just above (against JobCardScanner's own JobCards table) is the only duplicate-work
        // safety check left, and DMS and JobCardScanner job cards are now two fully independent
        // systems with no cross-check between them at all.
        var customer = await _db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == req.CustomerId);

        // 2026-09-17 "Employees" page - Work Area location scoping (see User.WorkLocationCodes's
        // doc comment). Empty WorkLocationCodes = unrestricted, unchanged from before this feature.
        // A user WITH assigned locations can only create a job card at one of them. Kept unchanged -
        // this is JobCardScanner's own access control, unrelated to the DMS write-back removed
        // above - but now only enforced when a Service Location was actually picked (it's optional
        // now, see above), since there's nothing to scope-check against otherwise.
        var allowedLocations = _currentUser.WorkLocationCodes;
        if (allowedLocations.Count > 0 && !string.IsNullOrWhiteSpace(req.BaplServiceLocationCode)
            && !allowedLocations.Contains(req.BaplServiceLocationCode, StringComparer.OrdinalIgnoreCase))
            return StatusCode(403, new { message = "You're not assigned to this service location. Ask your admin to add it under your Work Area on Admin -> Users." });

        var firstStage = await _db.WorkflowStages.AsNoTracking()
            .Where(s => (s.DealerId == null || s.DealerId == req.DealerId) && s.Active)
            .OrderBy(s => s.Seq).FirstOrDefaultAsync();

        // 2026-11-25 ("Failed to create job card." with no reason): the job card number was generated INSIDE the object initializer below, i.e. outside the try/catch that reports the real cause - if the
        // numbering service failed (Counters table, FY, dealer code ...) the request ended as a bare HTTP 500 with no message. Generated here first, with its own readable error.
        string jobCardNumber;
        try
        {
            jobCardNumber = await _numbering.NextJobCardNumberAsync(req.DealerId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not generate a job card number for dealer {DealerId}", req.DealerId);
            return StatusCode(500, new { message = $"Could not generate the job card number: {ex.GetBaseException().Message}" });
        }

        var jobCard = new JobCard
        {
            // Local numbering again (JC/{dealer code}/{FY}/{seq}) - see this method's doc comment
            // above for why the DMS-derived number is no longer used for new rows.
            JobCardNumber = jobCardNumber,
            DealerId = req.DealerId,
            CustomerId = req.CustomerId,
            VehicleId = req.VehicleId,
            ServiceType = req.ServiceType,
            Source = req.Source,
            Priority = req.Priority,
            OdometerAtCheckIn = req.OdometerAtCheckIn,
            BatteryLevelAtCheckIn = req.BatteryLevelAtCheckIn,
            ExpectedDeliveryAt = req.ExpectedDeliveryAt,
            ServiceAdvisorId = req.ServiceAdvisorId ?? _currentUser.UserId,
            CustomerConsentNotes = req.CustomerConsentNotes,
            BaplJobType = req.BaplJobType,
            BaplServiceLocation = req.BaplServiceLocation,
            BaplSupervisorName = req.BaplSupervisorName,
            BaplTechnicianName = req.BaplTechnicianName,
            BaplManualJobNo = req.BaplManualJobNo,
            BaplJobTypeId = req.BaplJobTypeId,
            BaplServiceHeadId = req.BaplServiceHeadId,
            BaplServiceHeadName = req.BaplServiceHeadName,
            BaplServiceTypeId = req.BaplServiceTypeId,
            BaplServiceTypeName = req.BaplServiceTypeName,
            BaplServiceLocationCode = req.BaplServiceLocationCode,
            BaplJobSourceId = req.BaplJobSourceId,
            BaplJobSourceName = req.BaplJobSourceName,
            // No BaplJobCardHeaderId/BaplJobNo/BaplSyncStatus - this job card was never written to
            // DMS, see this method's doc comment above.
            Status = JobCardStatus.Open,
            CurrentStageId = firstStage?.Id,
            CreatedById = _currentUser.UserId,
        };
        foreach (var c in req.Complaints)
            jobCard.Complaints.Add(new JobCardComplaint { Description = c.Description, Category = c.Category, IsCustomerVoice = c.IsCustomerVoice });

        // 2026-09-28 ("jobcard create in our JobCardScanner db now its not craete jobcards"): the
        // actual save was NOT wrapped at all - any failure here (a bad/missing required field, a
        // uniqueness clash on JobCardNumber, a DB constraint) came back as a bare, unhandled 500
        // with no message body, which is exactly why the frontend fell through to its generic
        // "Failed to create job card." text and neither of us could see what actually broke. Unlike
        // the ERP/SMS wrapping above, this one is NOT best-effort/swallowed - a save failure here is
        // real and the request should still fail - it's now caught ONLY so the response carries the
        // real exception message, so the UI (and you) can see the actual cause immediately next time
        // instead of needing backend log access.
        try
        {
            _db.JobCards.Add(jobCard);
            await _db.SaveChangesAsync();

            if (firstStage is not null)
                _db.JobCardStageHistories.Add(new JobCardStageHistory { JobCardId = jobCard.Id, StageId = firstStage.Id, ChangedById = _currentUser.UserId });
            vehicle.Odometer = Math.Max(vehicle.Odometer, req.OdometerAtCheckIn);
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not save job card for dealer {DealerId}, vehicle {VehicleId}", req.DealerId, req.VehicleId);
            // 2026-09-28: your report confirmed the outer message alone ("An error occurred while
            // saving the entity changes. See the inner exception for details...") is exactly
            // EF Core's generic DbUpdateException text - it NEVER includes the actual cause. The
            // real SQL Server error (the constraint/column/value that actually failed) is always one
            // level down, in InnerException - EF wraps it, it doesn't replace it. Walking to the
            // innermost exception now, so this returns the real SqlException text (e.g. "Violation
            // of UNIQUE KEY constraint...", "Cannot insert the value NULL into column...") instead of
            // the generic wrapper.
            var root = ex;
            while (root.InnerException is not null) root = root.InnerException;
            return StatusCode(500, new { message = $"Could not create the job card: {root.Message}" });
        }

        // 2026-09-28 ("jobcard create in our JobCardScanner db now its not craete jobcards" - real
        // symptom confirmed: browser console showed a raw HTTP 500 on POST, and the frontend's
        // generic "Failed to create job card." fallback text - see JobCardWizardPage.tsx line ~761 -
        // meant the ACTUAL exception was invisible to both of us).
        //
        // FACT, found by re-reading this exact method: at this point the job card is ALREADY fully
        // committed - both SaveChangesAsync() calls above have already run. Everything from here on
        // (ERP push, SMS notification) is a side effect of an already-successful creation, not part
        // of it - exactly like every OTHER external-system call in this file (DMS reads throughout
        // this controller: see the ~13 try/catch blocks around _baplDms/_dmsBaplData calls). Those
        // two calls were the only ones in this entire file NOT wrapped that way. If your ERP
        // endpoint or SMS gateway was unreachable/slow/erroring at the moment you tested (very
        // plausible - it's a live external system), that alone would throw here, AFTER the job card
        // already exists in JobCardScannerDb, and the whole request would still come back as a 500 -
        // which matches your report far better than "job cards aren't being created" literally does.
        // ASSUMPTION (I can't confirm without your backend log, which would show the exact exception
        // type/message/line): this IS the cause. If your log turns out to show something else
        // entirely, tell me and I'll fix that instead - but this was a real, pre-existing gap in this
        // file's own established pattern either way, worth closing regardless.
        //
        // FIXED: both now best-effort, matching this file's convention elsewhere - logged as a
        // warning, never fail the (already-successful) job card creation because of them.
        try
        {
            await _erp.PushJobCardAsync(jobCard);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Job card {JobCardNumber} was created, but the ERP push failed - the job card itself is unaffected.", jobCard.JobCardNumber);
        }

        await _audit.LogAsync("JobCard.Create", "JobCard", jobCard.Id.ToString(), new { jobCard.JobCardNumber });

        if (customer is not null)
        {
            try
            {
                await _notifications.SendAsync(NotificationChannel.Sms, customer.Mobile,
                    $"Hi {customer.Name}, your job card {jobCard.JobCardNumber} has been created. Track: /track/{jobCard.TrackingToken}",
                    templateKey: "JobCardOpened", jobCardId: jobCard.Id, customerId: customer.Id);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Job card {JobCardNumber} was created, but the SMS notification failed - the job card itself is unaffected.", jobCard.JobCardNumber);
            }
        }

        var full = await FullQuery().FirstAsync(j => j.Id == jobCard.Id);
        return CreatedAtAction(nameof(Get), new { id = jobCard.Id }, Detail(full));
    }

    // ---------------- Assignment / priority / ETA ----------------
    [HttpPut("{id:guid}")]
    [Authorize(Policy = Policies.ServiceAdvisorUp)]
    public async Task<IActionResult> Update(Guid id, UpdateJobCardRequest req)
    {
        var jc = await _db.JobCards.FirstOrDefaultAsync(j => j.Id == id);
        if (jc is null) return NotFound();

        // AssignedTechnicianId is a JobCardScanner User FK (used by Worklogs) - a different concept
        // from AssignedTechnicianName below, and stays local; DMS has no equivalent.
        if (req.AssignedTechnicianId.HasValue) jc.AssignedTechnicianId = req.AssignedTechnicianId;

        // 2026-09-24 CHANGE ("dont save this jobcard in dms remove this all over flow that save in
        // jobcard db only"): AssignedTechnicianName/Priority/ExpectedDeliveryAt go back to being
        // JobCardScanner-local-only fields, saved ONLY here - the 2026-09-05 design this replaces
        // wrote them straight into DMS's own JobCardHeader (BaplDmsService.UpdateJobCardAsync) and
        // REFUSED to save at all if the job card had no BaplJobCardHeaderId. Since Create() no
        // longer links any new job card to DMS at all (see Create()'s own doc comment), that old
        // behavior would now 502-refuse this save for every job card created after that change -
        // this rewrite removes the DMS call and the BaplJobCardHeaderId requirement entirely, so
        // Assign Technician/Priority/Expected Delivery work the same for every job card regardless
        // of whether it happens to carry old DMS-linkage data from before this change.
        var trimmedTechnicianName = req.AssignedTechnicianName is null ? null
            : string.IsNullOrWhiteSpace(req.AssignedTechnicianName) ? null : req.AssignedTechnicianName.Trim();
        if (req.AssignedTechnicianName is not null) jc.AssignedTechnicianName = trimmedTechnicianName;
        if (req.Priority.HasValue) jc.Priority = req.Priority.Value;
        if (req.ExpectedDeliveryAt.HasValue) jc.ExpectedDeliveryAt = req.ExpectedDeliveryAt;
        jc.UpdatedAt = DateTime.UtcNow;

        // 2026-11-25 ("Assign Technician -> Save gives HTTP 500, technician not saved"): this action had no try/catch, so any failure here reached the browser as a bare 500 with no text ("Action failed.")
        // and the real cause was invisible. Now (1) a failure of the SAVE returns the real SQL / EF cause, the same way Create() does, and is written to the server log; (2) the audit-log write is a
        // side effect of an already-committed save, so if IT fails (audit table / column problem) the assignment is still kept and Save reports success - the failure is only logged.
        try
        {
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not save Assign Technician / Expected Completion for job card {JobCardId}", id);
            var root = ex;
            while (root.InnerException is not null) root = root.InnerException;
            return StatusCode(500, new { message = $"Could not save the technician / expected completion: {root.Message}" });
        }

        try
        {
            await _audit.LogAsync("JobCard.Update", "JobCard", jc.Id.ToString(), req);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Job card {JobCardId} was saved, but writing the JobCard.Update audit-log entry failed - the save itself is unaffected.", id);
        }
        return Ok(new { jc.Id });
    }

    // ---------------- Configurable workflow: stage transition ----------------
    [HttpPost("{id:guid}/stage")]
    [Authorize(Policy = Policies.ServiceAdvisorUp)]
    public async Task<IActionResult> ChangeStage(Guid id, ChangeStageRequest req)
    {
        var jc = await _db.JobCards.Include(j => j.StageHistory).FirstOrDefaultAsync(j => j.Id == id);
        var stage = await _db.WorkflowStages.AsNoTracking().FirstOrDefaultAsync(s => s.Id == req.StageId);
        if (jc is null || stage is null) return NotFound();
        var technicianGate = RequireAssignedTechnician(jc);
        if (technicianGate is not null) return technicianGate;

        // 2026-10-07 ("after Estimate Created ... Mark Repair Completed / Mark Invoice Generated / Mark Ready for Delivery - do MT and RB first, before that can't click"): these three
        // stages need at least one Material Transfer (not Cancelled) and one Repair Bill (not deleted / Cancelled) on this job card.
        if (stage.StageKey is "repair_completed" or "ready_for_delivery" or "invoice_generated")
        {
            var hasMaterialTransfer = await _db.MaterialTransferDocs.AnyAsync(m => m.JobCardId == jc.Id && m.Status != MaterialTransferDocStatus.Cancelled);
            var hasRepairBill = await _db.RepairBillDocs.AnyAsync(r => r.JobCardId == jc.Id && !r.IsDeleted && r.Status != RepairBillDocStatus.Cancelled);
            if (!hasMaterialTransfer || !hasRepairBill)
            {
                var missing = new List<string>();
                if (!hasMaterialTransfer) missing.Add("Material Transfer");
                if (!hasRepairBill) missing.Add("Repair Bill");
                return BadRequest(new { message = $"{string.Join(" and ", missing)} must be done for this job card before it can be moved to {stage.Label}." });
            }
        }

        var openHistory = jc.StageHistory.Where(h => h.ExitedAt == null).OrderByDescending(h => h.EnteredAt).FirstOrDefault();
        if (openHistory is not null) openHistory.ExitedAt = DateTime.UtcNow;

        _db.JobCardStageHistories.Add(new JobCardStageHistory { JobCardId = jc.Id, StageId = stage.Id, ChangedById = _currentUser.UserId, Notes = req.Notes });
        jc.CurrentStageId = stage.Id;
        jc.UpdatedAt = DateTime.UtcNow;
        // Reaching a terminal stage (the 7-step pipeline's "Invoice Generated" - see
        // redefine-workflow-stages-to-7-steps.sql) now closes the job card immediately, per explicit
        // decision: "invoice generated = closed immediately" (skips the separate customer-facing OTP
        // closure flow below - /closure/otp + /closure/verify - which is still here and still works,
        // just no longer the only path to Status=Closed). Previously this only set PendingClosure and
        // left the OTP step as the sole way to actually reach Closed.
        if (stage.IsTerminal && jc.Status != JobCardStatus.Closed)
        {
            jc.Status = JobCardStatus.Closed;
            jc.ClosedAt = DateTime.UtcNow;
            jc.ActualDeliveryAt ??= DateTime.UtcNow;
        }

        await _db.SaveChangesAsync();
        await _audit.LogAsync("JobCard.ChangeStage", "JobCard", jc.Id.ToString(), new { stage.StageKey });
        return Ok(new { jc.Id, jc.CurrentStageId });
    }

    // ---------------- Inspection ----------------
    [HttpPost("{id:guid}/inspections")]
    [Authorize(Policy = Policies.ServiceAdvisorUp)]
    public async Task<IActionResult> AddInspection(Guid id, AddInspectionRequest req)
    {
        if (!await _db.JobCards.AnyAsync(j => j.Id == id)) return NotFound();
        var item = new JobCardInspection { JobCardId = id, Component = req.Component, Condition = req.Condition, Notes = req.Notes, TechnicianId = req.TechnicianId ?? _currentUser.UserId };
        _db.JobCardInspections.Add(item);
        await _db.SaveChangesAsync();
        return Ok(item);
    }

    // ---------------- Photos ----------------
    [HttpPost("{id:guid}/photos")]
    [Authorize(Policy = Policies.ServiceAdvisorUp)]
    public async Task<IActionResult> AddPhoto(Guid id, AddPhotoRequest req)
    {
        if (!await _db.JobCards.AnyAsync(j => j.Id == id)) return NotFound();
        // 2026-10-23 (VAPT DMS-06 / DMS-14): this action used to store ANY caller-supplied address. It now accepts only an address inside this job card's own photo folder (what UploadPhoto returns) -
        // never another site, a javascript: / data: address, a path climb or a query string.
        var photoUrl = (req.Url ?? "").Trim();
        if (!photoUrl.StartsWith($"/uploads/jobcard-photos/{id}/", StringComparison.OrdinalIgnoreCase)
            || photoUrl.Contains("..") || photoUrl.Contains('?') || photoUrl.Contains('#') || photoUrl.Contains('\\'))
            return BadRequest(new { message = "Photos are added through the upload; an address that is not one of this job card's uploaded photos is not accepted." });
        if (req.Caption is { Length: > 500 }) return BadRequest(new { message = "The caption can be at most 500 characters." });
        var photo = new JobCardPhoto { JobCardId = id, Stage = req.Stage, Url = photoUrl, Caption = req.Caption, UploadedById = _currentUser.UserId };
        _db.JobCardPhotos.Add(photo);
        await _db.SaveChangesAsync();
        return Ok(photo);
    }

    private static readonly string[] AllowedPhotoContentTypes = { "image/jpeg", "image/png", "image/webp", "image/heic", "image/heif" };
    /// <summary>2026-09-03 - the Part Suggestion grid's Picture column ("upload photos and video")
    /// needs video too, unlike the general Photos card above which stays images-only. Kept as its
    /// own list rather than widening AllowedPhotoContentTypes itself, so the general Photos card's
    /// error message/behavior is unaffected.</summary>
    private static readonly string[] AllowedVideoContentTypes = { "video/mp4", "video/quicktime", "video/webm", "video/3gpp", "video/x-msvideo" };

    /// <summary>
    /// POST /api/jobcards/{id}/photos/upload - the real "capture and upload" behind the Job Card
    /// Detail page's Photos card (unlike AddPhoto above, which only ever stored a caller-supplied
    /// Url and had no upload/storage behind it anywhere in this codebase). Accepts a single image
    /// file plus the optional GPS coordinates the browser's Geolocation API captured at the same
    /// moment, stores the file on local disk under wwwroot/uploads/jobcard-photos/{jobCardId}/, and
    /// records a JobCardPhoto row pointing at the resulting static URL. 1 GB cap matches the
    /// [RequestSizeLimit] below (raised from the original 20 MB per your request, since the Review
    /// &amp; Create step's Photos section is now required rather than optional) - Kestrel's own
    /// default max request body size (~28.6 MB) would otherwise still reject a large upload before
    /// this action even runs, but [RequestSizeLimit] overrides that per-endpoint limit, which is all
    /// this app needs since there's no separate reverse proxy/IIS in front of Kestrel here.
    /// </summary>
    [HttpPost("{id:guid}/photos/upload")]
    [Authorize(Policy = Policies.ServiceAdvisorUp)]
    [RequestSizeLimit(1_000_000_000)]
    public async Task<IActionResult> UploadPhoto(Guid id, [FromForm] UploadPhotoForm form)
    {
        var jobCardForPhoto = await _db.JobCards.FirstOrDefaultAsync(j => j.Id == id);
        if (jobCardForPhoto is null) return NotFound();
        if (form.File is null || form.File.Length == 0) return BadRequest(new { message = "A photo file is required." });
        // 2026-09-03: video is only ever sent by the Part Suggestion grid's Picture column today,
        // but this check is intentionally not gated on PartSuggestionId being set - no reason to
        // reject a video from a future caller that also has a legitimate reason to upload one.
        // 2026-10-23 (VAPT DMS-06, stored XSS): the file is judged by what is IN it (its first bytes), never by the Content-Type the browser claims or by its file name - a file called x.png.html,
        // declared image/png and holding a web page was accepted, kept as .html and served as a page on this site's own address. Now: photo / video bytes only, stored under a GUID with the extension
        // the CONTENT proves (SafeUpload); everything else (HTML, SVG, scripts, executables ...) is refused. 1 GB is the same size cap as the [RequestSizeLimit] above.
        var check = await SafeUpload.ValidateAsync(form.File, 1_000_000_000L, HttpContext.RequestAborted);
        if (!check.Ok) return BadRequest(new { message = check.Error });
        var ext = check.Extension;
        var fileName = $"{Guid.NewGuid():N}{ext}";
        var webRoot = _env.WebRootPath ?? Path.Combine(_env.ContentRootPath, "wwwroot");
        var relativeDir = Path.Combine("uploads", "jobcard-photos", id.ToString());
        var absoluteDir = Path.Combine(webRoot, relativeDir);
        Directory.CreateDirectory(absoluteDir);

        var absolutePath = Path.Combine(absoluteDir, fileName);
        await using (var stream = System.IO.File.Create(absolutePath))
        {
            await form.File.CopyToAsync(stream);
        }

        // Served by app.UseStaticFiles() in Program.cs - a relative path so the frontend prefixes
        // it with the same VITE_API_BASE_URL it already uses for every other API call.
        var url = "/" + relativeDir.Replace(Path.DirectorySeparatorChar, '/') + "/" + fileName;

        var photo = new JobCardPhoto
        {
            JobCardId = id,
            Stage = form.Stage,
            Url = url,
            Caption = form.Caption is { Length: > 500 } ? form.Caption[..500] : form.Caption,
            Latitude = form.Latitude,
            Longitude = form.Longitude,
            PartSuggestionId = form.PartSuggestionId,
            UploadedById = _currentUser.UserId,
        };
        _db.JobCardPhotos.Add(photo);
        await _db.SaveChangesAsync();

        // 2026-09-28 ("from dms dont fetch jobcards and dont save jobcards only in our jobcard db
        // save this"): this used to also best-effort mirror the photo into DMS's own database
        // (_baplDms.SaveJobCardPhotoAsync) whenever this job card had a BaplJobCardHeaderId - a DMS
        // SAVE. Removed per this explicit instruction; the local save just above (JobCardPhotos,
        // JobCardScannerDb) is now the only place a job card photo is ever written.
        return Ok(photo);
    }

    /// <summary>PUT /api/jobcards/photos/{photoId} - edits a photo's caption after upload. Added so
    /// the Photos card can offer a caption box under each already-uploaded photo instead of only
    /// letting the caption be typed once before choosing the file.</summary>
    [HttpPut("photos/{photoId:guid}")]
    [Authorize(Policy = Policies.ServiceAdvisorUp)]
    public async Task<IActionResult> UpdatePhotoCaption(Guid photoId, UpdatePhotoCaptionRequest req)
    {
        var photo = await _db.JobCardPhotos.FirstOrDefaultAsync(p => p.Id == photoId);
        if (photo is null) return NotFound();
        photo.Caption = string.IsNullOrWhiteSpace(req.Caption) ? null : req.Caption.Trim();
        await _db.SaveChangesAsync();
        return Ok(photo);
    }

    // ---------------- Technician worklog (start/stop timer) ----------------
    [HttpPost("{id:guid}/worklogs/start")]
    [Authorize(Policy = Policies.ServiceAdvisorUp)]
    public async Task<IActionResult> StartWorklog(Guid id, StartWorklogRequest req)
    {
        var jc = await _db.JobCards.FirstOrDefaultAsync(j => j.Id == id);
        if (jc is null) return NotFound();
        var technicianGate = RequireAssignedTechnician(jc);
        if (technicianGate is not null) return technicianGate;

        var log = new JobCardWorklog { JobCardId = id, TechnicianId = req.TechnicianId, TaskDescription = req.TaskDescription };
        _db.JobCardWorklogs.Add(log);
        if (jc.Status != JobCardStatus.InProgress) jc.Status = JobCardStatus.InProgress;
        // Workflow Timeline auto-advances to "Work In Progress" the first time a technician starts a
        // worklog - see WorkflowStageAutomation's doc comment.
        await WorkflowStageAutomation.AdvanceIfAheadAsync(_db, jc, "in_repair", _currentUser.UserId, "Auto-advanced: work started.");
        await _db.SaveChangesAsync();
        return Ok(log);
    }

    [HttpPost("worklogs/{worklogId:guid}/end")]
    [Authorize(Policy = Policies.ServiceAdvisorUp)]
    public async Task<IActionResult> EndWorklog(Guid worklogId, EndWorklogRequest req)
    {
        var log = await _db.JobCardWorklogs.FirstOrDefaultAsync(w => w.Id == worklogId);
        if (log is null) return NotFound();
        log.EndedAt = DateTime.UtcNow;
        log.DurationMinutes = (int)(log.EndedAt.Value - log.StartedAt).TotalMinutes;
        log.Notes = req.Notes;
        await _db.SaveChangesAsync();
        return Ok(log);
    }

    // ---------------- Quality check ----------------
    [HttpPost("{id:guid}/qc-items")]
    [Authorize(Policy = Policies.WorkshopManagerUp)]
    public async Task<IActionResult> UpsertQcItem(Guid id, UpsertQcItemRequest req)
    {
        var item = await _db.QcChecklistItems.FirstOrDefaultAsync(x => x.JobCardId == id && x.ItemName == req.ItemName);
        if (item is null)
        {
            item = new QcChecklistItem { JobCardId = id, ItemName = req.ItemName };
            _db.QcChecklistItems.Add(item);
        }
        item.Passed = req.Passed;
        item.Notes = req.Notes;
        item.CheckedById = _currentUser.UserId;
        item.CheckedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        // Note: we deliberately do NOT auto-transition the job card here. Unlike a fixed
        // checklist, QC items are added one at a time (see JobCardDetailPage's per-item "Mark
        // Pass" buttons), so checking "are all items passed" mid-way would trigger on the very
        // first item added rather than a real completed checklist. The Workshop Manager moves
        // the job card to its next stage explicitly via POST /api/jobcards/{id}/stage once QC
        // is actually complete.
        return Ok(item);
    }

    /// <summary>
    /// 2026-12-07 ("jobcard delete rights add for SystemAdmin and CorporateAdmin"): DELETE /api/jobcards/{id}?reason=... - removes a job card created in JobCardScanner together with its own complaints, inspections,
    /// photos records, stage history, worklogs, QC items, estimates, parts and part / labour suggestions. CorporateAdmin and SystemAdmin only; a written reason (min 10 characters) is mandatory and the delete is audit-logged
    /// with the job card's details. REFUSED (409) while the job still has a Repair Bill, a Material Transfer (stock already moved) or an Invoice - those must be dealt with first, otherwise stock and billing would be orphaned.
    /// DMS (ERP) job cards are read-only for this app and cannot be deleted here.
    /// </summary>
    [HttpDelete("{id:guid}")]
    [Authorize(Policy = Policies.CorporateAdminUp)]
    public async Task<IActionResult> Delete(Guid id, [FromQuery] string? reason)
    {
        var ct = HttpContext.RequestAborted;
        var why = reason?.Trim();
        if (string.IsNullOrEmpty(why) || why.Length < 10)
            return BadRequest(new { message = "A reason of at least 10 characters is required to delete a job card." });

        var jc = await _db.JobCards.FirstOrDefaultAsync(j => j.Id == id, ct);
        if (jc is null) return NotFound(new { message = "Job card not found." });

        var bills = await _db.RepairBillDocs.Where(b => b.JobCardId == id && !b.IsDeleted).Select(b => b.BillNumber).ToListAsync(ct);   // 2026-12-14: a deleted bill no longer blocks deleting the job card
        var transfers = await _db.MaterialTransferDocs.Where(m => m.JobCardId == id).CountAsync(ct);
        var hasInvoice = await _db.Invoices.AnyAsync(i => i.JobCardId == id, ct);
        if (bills.Count > 0 || transfers > 0 || hasInvoice)
        {
            var parts = new List<string>();
            if (bills.Count > 0) parts.Add($"{bills.Count} repair bill(s) ({string.Join(", ", bills.Take(5))})");
            if (transfers > 0) parts.Add($"{transfers} material transfer(s)");
            if (hasInvoice) parts.Add("an invoice");
            return Conflict(new { code = "JOBCARD_HAS_DOCUMENTS", message = $"This job card cannot be deleted because it still has {string.Join(", ", parts)}. Cancel / remove those first, then delete the job card." });
        }

        var snapshot = new { jc.JobCardNumber, jc.Status, jc.DealerId, jc.CustomerId, jc.VehicleId, jc.CreatedAt, Reason = why };

        // System records that merely point at the job card (no business value on their own).
        _db.NotificationRecords.RemoveRange(_db.NotificationRecords.Where(n => n.JobCardId == id));
        _db.OtpRequests.RemoveRange(_db.OtpRequests.Where(o => o.JobCardId == id));
        // deleted (soft) bills keep their row for the record; only their link to this job card is cleared so the job card can be removed
        foreach (var gone in await _db.RepairBillDocs.Where(b => b.JobCardId == id && b.IsDeleted).ToListAsync(ct)) gone.JobCardId = null;
        _db.JobCards.Remove(jc);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            return Conflict(new { code = "JOBCARD_LINKED", message = "This job card is still linked to other records and could not be deleted: " + (ex.GetBaseException().Message.Length > 200 ? ex.GetBaseException().Message[..200] : ex.GetBaseException().Message) });
        }
        await _audit.LogAsync("JobCard.Delete", "JobCard", id.ToString(), snapshot);
        return Ok(new { deleted = true, jc.JobCardNumber });
    }

    // ---------------- OTP-based job card closure ----------------
    [HttpPost("{id:guid}/closure/otp")]
    [Authorize(Policy = Policies.ServiceAdvisorUp)]
    public async Task<IActionResult> InitiateClosureOtp(Guid id)
    {
        var jc = await _db.JobCards.Include(j => j.Customer).FirstOrDefaultAsync(j => j.Id == id);
        if (jc?.Customer is null) return NotFound();
        var result = await _otp.IssueOtpAsync(OtpPurpose.JobCardClosure, jc.Customer.Mobile, jc.Id, email: jc.Customer.Email);
        return Ok(new OtpIssueResponse(result.RequestId, jc.Customer.Mobile, "OTP sent to the customer's registered mobile to confirm job card closure.", result.DevCode));
    }

    [HttpPost("{id:guid}/closure/verify")]
    [Authorize(Policy = Policies.ServiceAdvisorUp)]
    public async Task<IActionResult> VerifyClosureOtp(Guid id, OtpVerifyRequest req)
    {
        var verified = await _otp.VerifyOtpAsync(req.OtpRequestId, req.Code);
        if (!verified) return BadRequest(new { message = "Invalid or expired OTP." });

        var jc = await _db.JobCards.FirstOrDefaultAsync(j => j.Id == id);
        if (jc is null) return NotFound();
        jc.Status = JobCardStatus.Closed;
        jc.ClosedAt = DateTime.UtcNow;
        jc.ActualDeliveryAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        await _audit.LogAsync("JobCard.Close", "JobCard", jc.Id.ToString());
        return Ok(new { jc.Id, jc.Status, jc.ClosedAt });
    }

    // ---------------- Technicians available for assignment (Workflow Timeline panel) ----------------
    /// <summary>Minimal technician list for the "Assign Technician" field on the Job Card detail
    /// page's Workflow Timeline panel. Deliberately its own lightweight, dealer-scoped endpoint
    /// rather than reusing GET /api/users: that endpoint is DealerAdminUp-gated (Dealer/Corporate/
    /// System Admin only), but a WorkshopManager - who IS allowed to assign a technician via
    /// PUT /api/jobcards/{id} below - doesn't clear DealerAdminUp, so they'd never be able to
    /// populate the dropdown they're otherwise allowed to use.</summary>
    [HttpGet("technicians")]
    [Authorize(Policy = Policies.WorkshopManagerUp)]
    public async Task<IActionResult> Technicians([FromQuery] Guid? dealerId)
    {
        // Same fix as List() above's doc comment on this exact bug.
        var isOrgWideRole = _currentUser.Role is StaffRole.CorporateAdmin or StaffRole.SystemAdmin;
        var effectiveDealerId = isOrgWideRole ? dealerId : _currentUser.DealerId;
        var q = _db.Users.AsNoTracking().Where(u => u.Role == StaffRole.Technician && u.Active);
        q = isOrgWideRole
            ? (effectiveDealerId.HasValue ? q.Where(u => u.DealerId == effectiveDealerId) : q)
            : q.Where(u => u.DealerId == effectiveDealerId);

        var technicians = await q.OrderBy(u => u.Name).Select(u => new { u.Id, u.Name }).ToListAsync();
        return Ok(technicians);
    }

    // ---------------- helpers ----------------

    /// <summary>
    /// Closes local JobCard rows that DMS already considers Closed (RepairbillStatus = 'Billed')
    /// but whose local Status hasn't caught up yet. Reported directly: "from dms which we created
    /// jobcard...close from there this will close but from our jobscanner...this will not close" -
    /// before this, JobCardScanner's own Status was only ever changed by JobCardScanner's own actions
    /// (worklog start, the closure-OTP flow, workflow stage automation), so closing/billing a job
    /// card directly in DMS never touched it at all, no matter how long ago that happened.
    /// Called from List() and Get() - the two places a user would actually notice a stale status -
    /// with a sync-on-read approach rather than a background poller, matching this codebase's
    /// existing pattern of reading DMS live (InvoicePdfService, GetOpenJobCardForChassisAsync,
    /// etc.) instead of running a separate sync job. Mutates each passed-in JobCard's Status/
    /// ClosedAt/ActualDeliveryAt in place (so THIS request's response reflects it immediately, not
    /// just the next one) and persists the same change via a small separately-tracked query, since
    /// callers query with AsNoTracking(). Best-effort: a DMS hiccup here is logged and swallowed
    /// rather than breaking the list/detail page - the same "still show JobCardScanner's own data"
    /// convention List() already uses when blending in DMS rows fails.
    /// </summary>
    private async Task SyncClosedFromDmsAsync(IReadOnlyList<JobCard> jobCards, CancellationToken ct)
    {
        var openHeaderIds = jobCards
            .Where(j => j.Status != JobCardStatus.Closed && j.Status != JobCardStatus.Cancelled && j.BaplJobCardHeaderId.HasValue)
            .Select(j => j.BaplJobCardHeaderId!.Value)
            .Distinct()
            .ToList();
        if (openHeaderIds.Count == 0) return;

        IReadOnlyDictionary<int, string> dmsStatuses;
        try
        {
            dmsStatuses = await _baplDms.GetJobStatusesAsync(openHeaderIds, ct);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Could not sync DMS closed-status into JobCardScanner for {Count} job card(s)", openHeaderIds.Count);
            return;
        }

        var newlyClosed = jobCards
            .Where(j => j.BaplJobCardHeaderId.HasValue && dmsStatuses.TryGetValue(j.BaplJobCardHeaderId.Value, out var s) && s == "Closed")
            .ToList();
        if (newlyClosed.Count == 0) return;

        var idsToClose = newlyClosed.Select(j => j.Id).ToList();
        var tracked = await _db.JobCards.Where(j => idsToClose.Contains(j.Id)).ToListAsync(ct);
        var now = DateTime.UtcNow;
        foreach (var t in tracked)
        {
            t.Status = JobCardStatus.Closed;
            t.ClosedAt ??= now;
            t.ActualDeliveryAt ??= now;
            // 2026-09-07 ("in dms after jobcard closed invoice create so in our jobscanner also
            // when jobcard close from dms invoice generate...same as it is like dms in flow") -
            // DMS closing/billing a job card directly means DMS has already raised its own invoice
            // for it, but until now this method only ever flipped the local Status field - the
            // Workflow Timeline's CurrentStage stayed wherever it was (typically stuck at "Repair
            // Completed"), so a job card DMS closed on its own never showed "Invoice Generated"
            // here, only the manual "Generate Invoice" button (JobCardsController.ChangeStage) ever
            // reached that stage. AdvanceIfAheadAsync targets that exact same terminal stage - same
            // stage, same StageHistory record shape - just system-triggered (changedById: null)
            // instead of a button click, mirroring what already happened in DMS. It never moves a
            // job card backwards, and its own terminal-stage handling is a no-op here since Status
            // is already Closed by the two lines above (guarded by `jc.Status !=
            // JobCardStatus.Closed`), so ClosedAt/ActualDeliveryAt above aren't touched twice.
            await WorkflowStageAutomation.AdvanceIfAheadAsync(_db, t, "invoice_generated", null, "Auto-advanced: DMS closed this job card (invoice already generated in DMS).");
        }
        await _db.SaveChangesAsync(ct);

        foreach (var j in newlyClosed)
        {
            j.Status = JobCardStatus.Closed;
            j.ClosedAt ??= now;
            j.ActualDeliveryAt ??= now;
        }
    }

    private IQueryable<JobCard> FullQuery() => _db.JobCards.AsNoTracking()
        .Include(j => j.Customer).Include(j => j.Vehicle).ThenInclude(v => v!.Warranty)
        .Include(j => j.Dealer).Include(j => j.CurrentStage)
        .Include(j => j.ServiceAdvisor).Include(j => j.AssignedTechnician)
        .Include(j => j.Complaints).Include(j => j.Inspections)
        .Include(j => j.Photos).Include(j => j.StageHistory).ThenInclude(h => h.Stage)
        // ChangedBy - a second Include(...).ThenInclude(...) chain off the same StageHistory
        // collection, since ThenInclude only continues from its own immediately-preceding
        // Include/ThenInclude and Stage/ChangedBy are sibling properties on JobCardStageHistory, not
        // nested off each other. Needed so the Workflow Timeline's history grid (JobCardDetailPage's
        // WorkflowHistoryGrid) can show who made each change, not just what/when.
        .Include(j => j.StageHistory).ThenInclude(h => h.ChangedBy)
        .Include(j => j.Worklogs).Include(j => j.QcChecklistItems)
        .Include(j => j.Estimates).ThenInclude(e => e.Lines)
        .Include(j => j.Parts).ThenInclude(p => p.Part)
        .Include(j => j.PartSuggestions)
        .Include(j => j.LabourSuggestions)
        .Include(j => j.Invoice)
        // 2026-11-27 ("job card stuck on Loading... for 5 minutes"): this query joins ~14 collections (complaints, inspections, photos, stage history, worklogs, QC items, estimate lines,
        // parts, suggestions...). As ONE SQL statement the rows multiply (photos x history x worklogs x ...), so a job card with a lot of history took minutes or timed out on RDS.
        // AsSplitQuery() runs one small query per collection instead - same data, a tiny fraction of the rows.
        .AsSplitQuery();

    private static object Summarize(JobCard j) => new
    {
        j.Id,
        j.JobCardNumber,
        Status = j.Status.ToString(),
        ServiceType = j.ServiceType.ToString(),
        Priority = j.Priority.ToString(),
        CustomerName = j.Customer?.Name,
        CustomerMobile = j.Customer?.Mobile,
        VehicleModel = j.Vehicle?.Model,
        VehicleRegNo = j.Vehicle?.RegNo,
        VehicleChassisNo = j.Vehicle?.Vin,
        StageLabel = j.CurrentStage?.Label,
        ServiceAdvisorName = j.ServiceAdvisor?.Name,
        TechnicianName = j.AssignedTechnician?.Name ?? j.AssignedTechnicianName,
        j.CreatedAt,
        j.ExpectedDeliveryAt,
        PhotoCount = j.Photos.Count,
        Source = "JobCardScanner",
    };

    /// <summary>Shapes a DMS job card row (see BaplDmsService.SearchJobCardsAsync) into the
    /// same field names as Summarize() above so the /jobcards list page can render both kinds of
    /// row through one table - Source distinguishes them (BaplDms rows have no JobCardScanner Id,
    /// so the frontend must not try to link to a Job Card Detail page for one). Fields
    /// JobCardScanner tracks but DMS's own job card doesn't (ServiceType/Priority/StageLabel/
    /// ExpectedDeliveryAt) come through null rather than guessed.</summary>
    private static object SummarizeBapl(BaplDmsJobCardListRow r) => new
    {
        Id = $"bapl-{r.JobCardHeaderId}",
        JobCardNumber = $"{r.JobPrefix}{r.JobNo}".Trim(),
        Status = string.IsNullOrWhiteSpace(r.JobStatus) ? "Unknown" : r.JobStatus,
        ServiceType = (string?)null,
        Priority = (string?)null,
        CustomerName = r.CustomerName,
        CustomerMobile = r.CustomerMobile,
        VehicleModel = r.ModelName,
        VehicleRegNo = string.IsNullOrWhiteSpace(r.RegisterNo) ? r.ChassisNo : r.RegisterNo,
        VehicleChassisNo = r.ChassisNo, // NEW
        StageLabel = (string?)null,
        ServiceAdvisorName = r.Supervisor,
        TechnicianName = r.Technician,
        CreatedAt = r.JobInDate?.ToDateTime(TimeOnly.MinValue) ?? (DateTime?)null,
        ExpectedDeliveryAt = (DateTime?)null,
        PhotoCount = (int?)null,
        Source = "BaplDms",
    };

    private static object Detail(JobCard j, string? baplSyncWarning = null, DealerLocation? loc = null) => new
    {
        j.Id,
        j.JobCardNumber,
        Status = j.Status.ToString(),
        ServiceType = j.ServiceType.ToString(),
        Source = j.Source.ToString(),
        Priority = j.Priority.ToString(),
        j.OdometerAtCheckIn,
        j.BatteryLevelAtCheckIn,
        j.ExpectedDeliveryAt,
        j.ActualDeliveryAt,
        j.ClosedAt,
        j.TrackingToken,
        j.CreatedAt,
        j.BaplJobType,
        j.BaplServiceLocation,
        j.BaplSupervisorName,
        j.BaplTechnicianName,
        j.BaplManualJobNo,
        // *Id fields (not just the display-only *Name strings above) are needed so the Labour
        // Suggestion panel can scope its DMS LabourMaster search by this job card's own
        // already-selected Job Type/Service Head/Service Type cascade, same IDs the wizard used.
        j.BaplJobTypeId,
        j.BaplServiceHeadId,
        j.BaplServiceHeadName,
        j.BaplServiceTypeId,
        j.BaplServiceTypeName,
        j.BaplJobSourceName,
        j.BaplServiceLocationCode,
        j.BaplJobCardHeaderId,
        j.BaplJobNo,
        j.BaplSyncStatus,
        j.BaplSyncError,
        BaplSyncWarning = baplSyncWarning,
        Customer = j.Customer,
        Vehicle = j.Vehicle,
        Dealer = j.Dealer is null ? null : new { j.Dealer.Id, j.Dealer.Name, j.Dealer.Code },
        // Invoice header: the work location's details win, the dealer's own master data is the fallback.
        InvoiceHeader = j.Dealer is null ? null : new
        {
            Name = j.Dealer.Name,
            Code = j.Dealer.Code,
            LocationCode = loc?.LocationCode,
            Address = string.Join(", ", new[] { loc?.Address ?? j.Dealer.Address, loc?.City ?? j.Dealer.City, (loc?.State ?? j.Dealer.State) + (string.IsNullOrWhiteSpace(loc?.Pincode) ? "" : " - " + loc!.Pincode) }.Where(x => !string.IsNullOrWhiteSpace(x))),
            Phone = !string.IsNullOrWhiteSpace(loc?.Mobile) ? loc!.Mobile : j.Dealer.Phone,
            Email = !string.IsNullOrWhiteSpace(loc?.Email) ? loc!.Email : j.Dealer.Email,
            Gstin = !string.IsNullOrWhiteSpace(loc?.Gstin) ? loc!.Gstin : j.Dealer.Gstin,
        },
        // 2026-09-03: this job card's own dealer, resolved to DMS's own dealer code (distinct
        // from j.Dealer.Code above, which is JobCardScanner's own local code) - needed so the
        // Labour Suggestion panel's GET /api/bapl-dms/labour?dealerCode=... call can scope the new
        // PartWiseLabourMaster union to the right dealer, the same way baplServiceLocationCode
        // already scopes Part Suggestion's PartsInventory lookup.
        BaplDealerCode = j.Dealer == null ? null : j.Dealer.BaplDmsDealerCode,
        CurrentStage = j.CurrentStage,
        ServiceAdvisor = j.ServiceAdvisor is null ? null : new { j.ServiceAdvisor.Id, j.ServiceAdvisor.Name },
        AssignedTechnician = j.AssignedTechnician is null ? null : new { j.AssignedTechnician.Id, j.AssignedTechnician.Name },
        j.AssignedTechnicianName,
        j.Complaints,
        j.Inspections,
        j.Photos,
        StageHistory = j.StageHistory.OrderBy(h => h.EnteredAt),
        j.Worklogs,
        j.QcChecklistItems,
        Estimates = j.Estimates,
        Parts = j.Parts,
        PartSuggestions = j.PartSuggestions,
        LabourSuggestions = j.LabourSuggestions,
        Invoice = j.Invoice,
    };

    // ---------------- Part Suggestion ("Part Suggestion" panel) ----------------
    /// <summary>POST /api/jobcards/{id}/part-suggestions - saves one DMS PartsInventory item
    /// suggested for this job card, with a Paid/U-W status tracked only in JobCardScannerDb (see
    /// JobCardPartSuggestion's doc comment - this does not write anything back into DMS).</summary>
    [HttpPost("{id:guid}/part-suggestions")]
    [Authorize(Policy = Policies.ServiceAdvisorUp)]
    public async Task<IActionResult> AddPartSuggestion(Guid id, AddPartSuggestionRequest req)
    {
        var jc = await _db.JobCards.FirstOrDefaultAsync(j => j.Id == id);
        if (jc is null) return NotFound();
        var technicianGate = RequireAssignedTechnician(jc);
        if (technicianGate is not null) return technicianGate;
        if (string.IsNullOrWhiteSpace(req.ItemCode)) return BadRequest(new { message = "itemCode is required." });
        if (req.Status != "Paid" && req.Status != "U/W" && req.Status != "FOC")
            return BadRequest(new { message = "status must be 'Paid', 'U/W', or 'FOC'." });
        // 2026-10-23 (VAPT DMS-08): the same kind of server-side check discounts already had - the price (MRP) must be 0 .. 1 crore and the quantity 1 .. 10,000. The browser could send a negative price
        // or a quantity of 999,999,999 and it was saved as it came.
        var partCheck = FinancialInputValidator.ValidateRateQty(req.ItemCode.Trim(), Convert.ToDecimal(req.Quantity), Convert.ToDecimal(req.Mrp ?? 0));
        if (partCheck is not null) return BadRequest(new { message = partCheck });
        var suggestion = new JobCardPartSuggestion
        {
            JobCardId = id,
            ItemCode = req.ItemCode.Trim(),
            AvailableQtyAtSuggestion = req.AvailableQtyAtSuggestion,
            Status = req.Status,
            Quantity = req.Quantity < 1 ? 1 : req.Quantity,
            Description = string.IsNullOrWhiteSpace(req.Description) ? null : req.Description.Trim(),
            HsnCode = string.IsNullOrWhiteSpace(req.HsnCode) ? null : req.HsnCode.Trim(),
            Mrp = req.Mrp,
            SuggestedById = _currentUser.UserId,
        };
        _db.JobCardPartSuggestions.Add(suggestion);
        try
        {
            // Workflow Timeline auto-advances to "Part Suggestion" the first time one is added - see
            // WorkflowStageAutomation's doc comment. No-ops (stays put) on every suggestion after the
            // first, or if the job card has already moved further along.
            await WorkflowStageAutomation.AdvanceIfAheadAsync(_db, jc, "part_suggestion", _currentUser.UserId, "Auto-advanced: part suggested.");
            // 2026-09-03: also push straight on to "Estimate Created" - a part suggestion is exactly
            // what makes the Estimates Amount tab non-empty (see EstimatesCard on the frontend), so
            // an estimate now genuinely exists the moment this is added. The OLD trigger for this
            // stage (EstimatesController.Create, the "Send Estimate to Customer" OTP flow) is no
            // longer reachable from the UI - that whole flow was replaced by EstimatesCard reading
            // Part/Labour Suggestions directly - which meant "Estimate Created" could never actually
            // fire any more even though Part/Labour Suggestions kept landing in Estimates Amount.
            // Chained (not "either/or" with the part_suggestion advance above): AdvanceIfAheadAsync
            // only ever moves forward, using jc.CurrentStageId as already updated by the call above,
            // so a job card that was behind both stages correctly lands on Estimate Created in one
            // request, and one already at/past it is untouched either way.
            await WorkflowStageAutomation.AdvanceIfAheadAsync(_db, jc, "estimate_created", _currentUser.UserId, "Auto-advanced: estimate created (part suggested).");
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            // This save writes into the Quantity/Description/HsnCode/Mrp columns added by
            // deploy/add-part-suggestion-columns.sql - on a database that migration was never run
            // against, SQL Server throws "Invalid column name" here, which without this catch just
            // surfaces as an opaque 500 in the browser Network tab with no way to tell that apart
            // from any other failure. Log the full exception and echo its message back so the
            // actual cause (missing column vs. something else) is visible without digging through
            // server logs.
            _logger.LogError(ex, "Could not save part suggestion for job card {JobCardId}", id);
            return StatusCode(500, new { message = "Could not save the part suggestion.", detail = ex.GetBaseException().Message });
        }
        return Ok(suggestion);
    }

    /// <summary>PUT /api/jobcards/part-suggestions/{suggestionId} - flips a suggested part between
    /// Paid and U/W after the fact.</summary>
    [HttpPut("part-suggestions/{suggestionId:guid}")]
    [Authorize(Policy = Policies.ServiceAdvisorUp)]
    public async Task<IActionResult> UpdatePartSuggestionStatus(Guid suggestionId, UpdatePartSuggestionStatusRequest req)
    {
        if (req.Status != "Paid" && req.Status != "U/W" && req.Status != "FOC")
            return BadRequest(new { message = "status must be 'Paid', 'U/W', or 'FOC'." });
        var suggestion = await _db.JobCardPartSuggestions.FirstOrDefaultAsync(s => s.Id == suggestionId);
        if (suggestion is null) return NotFound();
        suggestion.Status = req.Status;
        await _db.SaveChangesAsync();
        return Ok(suggestion);
    }

    /// <summary>DELETE /api/jobcards/part-suggestions/{suggestionId} - removes a suggested part
    /// (Item 16 - "multiple add and remove"), mirroring DeleteLabourSuggestion below.</summary>
    [HttpDelete("part-suggestions/{suggestionId:guid}")]
    [Authorize(Policy = Policies.ServiceAdvisorUp)]
    public async Task<IActionResult> DeletePartSuggestion(Guid suggestionId)
    {
        var suggestion = await _db.JobCardPartSuggestions.FirstOrDefaultAsync(s => s.Id == suggestionId);
        if (suggestion is null) return NotFound();
        _db.JobCardPartSuggestions.Remove(suggestion);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    // ---------------- Labour Suggestion ("Labour Suggestion" panel) ----------------
    /// <summary>POST /api/jobcards/{id}/labour-suggestions - saves one DMS LabourMaster line
    /// suggested for this job card. Snapshots Description/HSN/GST/Rate from the request as picked
    /// on the frontend (same trust level as AddPartSuggestion's AvailableQtyAtSuggestion - this is
    /// JobCardScanner-only history/reporting, not re-verified against DMS server-side) - see
    /// JobCardLabourSuggestion's doc comment. Does not write anything back into DMS.</summary>
    [HttpPost("{id:guid}/labour-suggestions")]
    [Authorize(Policy = Policies.ServiceAdvisorUp)]
    public async Task<IActionResult> AddLabourSuggestion(Guid id, AddLabourSuggestionRequest req)
    {
        var jc = await _db.JobCards.FirstOrDefaultAsync(j => j.Id == id);
        if (jc is null) return NotFound();
        var technicianGate = RequireAssignedTechnician(jc);
        if (technicianGate is not null) return technicianGate;
        if (string.IsNullOrWhiteSpace(req.LabourCode)) return BadRequest(new { message = "labourCode is required." });
        if (req.Quantity < 1) return BadRequest(new { message = "quantity must be at least 1." });
        // 2026-10-23 (VAPT DMS-08): rate 0 .. 1 crore, quantity up to 10,000, and the tax rates must be statutory ones (see FinancialInputValidator for the allowed lists).
        // Labour Master keeps GST as a FRACTION (0.09 / 0.18), so the rates are turned into percent first (GstAsPercent) - checked as 0.09 the line was refused and could never be added.
        var labourCheck = FinancialInputValidator.ValidateLine(req.LabourCode.Trim(), Convert.ToDecimal(req.Quantity), Convert.ToDecimal(req.RateAtSuggestion ?? 0), null, 0m, GstAsPercent(req.Cgst), GstAsPercent(req.Sgst), GstAsPercent(req.Igst));
        if (labourCheck is not null) return BadRequest(new { message = labourCheck });

        var suggestion = new JobCardLabourSuggestion
        {
            JobCardId = id,
            LabourCode = req.LabourCode.Trim(),
            LabourDescription = string.IsNullOrWhiteSpace(req.LabourDescription) ? null : req.LabourDescription.Trim(),
            HsnCode = string.IsNullOrWhiteSpace(req.HsnCode) ? null : req.HsnCode.Trim(),
            Sgst = req.Sgst,
            Cgst = req.Cgst,
            Igst = req.Igst,
            RateAtSuggestion = req.RateAtSuggestion,
            Quantity = req.Quantity,
            IssueType = string.IsNullOrWhiteSpace(req.IssueType) ? null : req.IssueType.Trim(),
            SuggestedById = _currentUser.UserId,
        };
        _db.JobCardLabourSuggestions.Add(suggestion);
        try
        {
            // Workflow Timeline auto-advances to "Labour Suggestion" the first time one is added -
            // see WorkflowStageAutomation's doc comment.
            await WorkflowStageAutomation.AdvanceIfAheadAsync(_db, jc, "labour_suggestion", _currentUser.UserId, "Auto-advanced: labour suggested.");
            // 2026-09-03: also push straight on to "Estimate Created" - see the matching comment in
            // AddPartSuggestion above for why (Estimates Amount now has content either way).
            await WorkflowStageAutomation.AdvanceIfAheadAsync(_db, jc, "estimate_created", _currentUser.UserId, "Auto-advanced: estimate created (labour suggested).");
            await _db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            // Same reasoning as AddPartSuggestion's catch above - surface the real cause instead of
            // a bare 500.
            _logger.LogError(ex, "Could not save labour suggestion for job card {JobCardId}", id);
            return StatusCode(500, new { message = "Could not save the labour suggestion.", detail = ex.GetBaseException().Message });
        }
        return Ok(suggestion);
    }

    /// <summary>2026-10-23 ("in Labour Suggestion when i try to add labour its not added"): the Labour Master stores GST as a FRACTION (0.09, 0.18 - the Repair Bill page multiplies it by 100), but the VAPT rate
    /// check compares PERCENT (9, 18), so every labour line picked from the catalogue was refused with "CGST / SGST must be one of ...". A value between 0 and 1 is a fraction and becomes percent here;
    /// a value typed as a percent (9, 18) stays as it is. Only the check uses the converted number - what is saved is exactly what was sent.</summary>
    private static decimal GstAsPercent(object? value)
    {
        var x = value is null ? 0m : Convert.ToDecimal(value);
        return x > 0m && x < 1m ? x * 100m : x;
    }

    /// <summary>PUT /api/jobcards/labour-suggestions/{suggestionId} - edits a suggested labour line after the fact: Quantity and Issue Type always.
    ///
    /// 2026-10-22 ("in the Edit button of Labour Suggestion the Rate and HSN are editable, only for a line whose rate is 0, not for all"): Rate and HSN can now ALSO be set - but only on a
    /// line whose saved RateAtSuggestion is 0 or missing (a labour whose Labour Master rate is 0, so there was nothing to lock it to). A line that already has a rate keeps it locked
    /// from Labour Master's own rate card (the original design - to change such a rate, remove the line and add it again): a request that sends a rate for it is refused with 400, so
    /// the rule holds even if someone calls the API directly instead of using the page. Rate and HSN are applied together, only when the request carries a RateAtSuggestion - a caller
    /// that sends none (e.g. the mobile app today) leaves both exactly as they are. The rate must be 0 or more; the HSN is optional, digits only, up to 8 (blank clears it). Every rate
    /// change is written to the audit log (old rate, new rate, HSN). REQUIRES UpdateLabourSuggestionRequest (Dtos) to carry the two optional fields RateAtSuggestion and HsnCode.</summary>
    [HttpPut("labour-suggestions/{suggestionId:guid}")]
    [Authorize(Policy = Policies.ServiceAdvisorUp)]
    public async Task<IActionResult> UpdateLabourSuggestion(Guid suggestionId, UpdateLabourSuggestionRequest req)
    {
        if (req.Quantity < 1) return BadRequest(new { message = "quantity must be at least 1." });
        if (req.Quantity > FinancialInputValidator.MaxQty) return BadRequest(new { message = $"quantity can be at most {FinancialInputValidator.MaxQty:0}." });
        var suggestion = await _db.JobCardLabourSuggestions.FirstOrDefaultAsync(s => s.Id == suggestionId);
        if (suggestion is null) return NotFound();

        // decided from the SAVED rate, before anything below changes it
        var rateWasOpen = !((suggestion.RateAtSuggestion ?? 0) > 0);
        var oldRate = suggestion.RateAtSuggestion;

        if (req.RateAtSuggestion.HasValue)
        {
            if (!rateWasOpen)
                return BadRequest(new { message = "This labour line's rate comes from Labour Master and cannot be changed here. Remove the line and add it again to use a different rate." });
            if (req.RateAtSuggestion.Value < 0 || req.RateAtSuggestion.Value > FinancialInputValidator.MaxMoney)
                return BadRequest(new { message = $"rate must be between 0 and {FinancialInputValidator.MaxMoney:0}." });
            var hsn = string.IsNullOrWhiteSpace(req.HsnCode) ? null : req.HsnCode.Trim();
            if (hsn is not null && (hsn.Length > 8 || !hsn.All(char.IsDigit)))
                return BadRequest(new { message = "HSN must be digits only (up to 8)." });

            suggestion.RateAtSuggestion = req.RateAtSuggestion;
            suggestion.HsnCode = hsn;
        }

        suggestion.Quantity = req.Quantity;
        suggestion.IssueType = string.IsNullOrWhiteSpace(req.IssueType) ? null : req.IssueType.Trim();
        await _db.SaveChangesAsync();

        if (req.RateAtSuggestion.HasValue)
            await _audit.LogAsync("JobCard.LabourRateEdit", "JobCardLabourSuggestion", suggestion.Id.ToString(),
                new { suggestion.JobCardId, suggestion.LabourCode, OldRate = oldRate, NewRate = suggestion.RateAtSuggestion, suggestion.HsnCode });
        return Ok(suggestion);
    }

    /// <summary>DELETE /api/jobcards/labour-suggestions/{suggestionId} - removes a suggested labour
    /// line (e.g. added by mistake, or being replaced with a different rate/quantity - see
    /// UpdateLabourSuggestion's doc comment on why a rate change means remove-and-re-add).</summary>
    [HttpDelete("labour-suggestions/{suggestionId:guid}")]
    [Authorize(Policy = Policies.ServiceAdvisorUp)]
    public async Task<IActionResult> DeleteLabourSuggestion(Guid suggestionId)
    {
        var suggestion = await _db.JobCardLabourSuggestions.FirstOrDefaultAsync(s => s.Id == suggestionId);
        if (suggestion is null) return NotFound();
        _db.JobCardLabourSuggestions.Remove(suggestion);
        await _db.SaveChangesAsync();
        return Ok(new { message = "Removed." });
    }

    // ---------------- Wizard vehicle lookup (2026-09-25, off BAPLDMSvad, onto Vehicle Sale) ----------------

    /// <summary>true = dealer logins may use "Search all dealers" (?global=true); false = only CorporateAdmin / SystemAdmin.</summary>
    private const bool AllowCrossDealerVehicleSearchForDealerLogins = true;

    /// <summary>CorporateAdmin / SystemAdmin (same rule List() uses), or whatever DealerScope.IsCorporate says.</summary>
    private bool IsOrgWideCaller => (_currentUser.Role is StaffRole.CorporateAdmin or StaffRole.SystemAdmin) || DealerScope.IsCorporate(User);

    /// <summary>The dealer the wizard is working for. An org-wide caller may pick one (dealerId); everybody else is always their own dealer,
    /// whatever dealerId the request says - so a dealer login cannot read another dealer's job-card customers through this endpoint.</summary>
    private Guid? ResolveWizardDealerId(Guid? requested) => IsOrgWideCaller ? requested : _currentUser.DealerId;

    /// <summary>GET /api/jobcards/vehicle-lookup?value=&amp;dealerId=&amp;global=
    /// Looks a chassis / reg. no. up in Vehicle Sale. Default = scoped to the working dealer (unchanged, incl. the 2026-10-31 DMS-03 rule).
    /// global=true = search the sales of EVERY dealer (the wizard's "Search all dealers"); dealerId is still sent so the local checks
    /// (open job card here, last customer saved here) keep working. 404 = not found; 403 = cross-dealer search switched off for this login.</summary>
    [HttpGet("vehicle-lookup")]
    [Authorize(Policy = Policies.ServiceAdvisorUp)]
    public async Task<IActionResult> VehicleLookupForWizard([FromQuery] string? value, [FromQuery] Guid? dealerId, [FromQuery] bool global = false)
    {
        if (string.IsNullOrWhiteSpace(value)) return BadRequest(new { message = "value is required." });

        var workingDealerId = ResolveWizardDealerId(dealerId);
        string? ownDealerCode = null;
        if (workingDealerId.HasValue)
        {
            ownDealerCode = await _db.Dealers.AsNoTracking()
                .Where(d => d.Id == workingDealerId)
                .Select(d => d.BaplDmsDealerCode)
                .FirstOrDefaultAsync();
        }

        string? scopeDealerCode = ownDealerCode;
        var searchingAllDealers = false;
        if (global)
        {
            if (!IsOrgWideCaller && !AllowCrossDealerVehicleSearchForDealerLogins)
                return StatusCode(403, new { message = "Searching the vehicle sales of other dealers is not allowed for this login." });
            scopeDealerCode = null;
            searchingAllDealers = true;
        }
        else if (string.IsNullOrWhiteSpace(scopeDealerCode) && !IsOrgWideCaller)
        {
            // 2026-10-31 (VAPT retest DMS-03) - kept: a dealer login is only ever shown ITS OWN dealer's sales. No BAPL dealer code = nothing found.
            return NotFound(new { message = $"\"{value}\" wasn't found in Vehicle Sale." });
        }

        DmsBaplDataVehicleSaleRow? hit;
        try
        {
            hit = await _dmsBaplData.LookupVehicleForWizardAsync(value.Trim(), scopeDealerCode, HttpContext.RequestAborted);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Vehicle lookup for wizard failed for value {Value}, dealerId {DealerId}, global {Global}", value, workingDealerId, global);
            return StatusCode(502, new { message = ex.Message });
        }

        if (hit is null) return NotFound(new { message = $"\"{value}\" wasn't found in Vehicle Sale." });

        // Audit every cross-dealer hit that belongs to ANOTHER dealer (best-effort: an audit problem never blocks the lookup).
        if (searchingAllDealers && !string.Equals(hit.DealerCode ?? "", ownDealerCode ?? "", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                await _audit.LogAsync("VehicleSale.CrossDealerLookup", "Vehicle", hit.ChassisNo ?? value.Trim(),
                    new { searched = value.Trim(), byDealerId = workingDealerId, byDealerCode = ownDealerCode, soldByDealerCode = hit.DealerCode });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not write the audit entry for a cross-dealer vehicle lookup of {Value}.", value);
            }
        }

        string? openJobCardNumber = null;
        string? openJobCardStatus = null;
        if (workingDealerId.HasValue && !string.IsNullOrWhiteSpace(hit.ChassisNo))
        {
            var openJc = await _db.JobCards.AsNoTracking()
                .Where(j => j.DealerId == workingDealerId && j.Status != JobCardStatus.Closed)
                .Where(j => j.Vehicle != null && j.Vehicle.Vin == hit.ChassisNo)
                .Select(j => new { j.JobCardNumber, j.Status })
                .FirstOrDefaultAsync();
            if (openJc is not null)
            {
                openJobCardNumber = openJc.JobCardNumber;
                openJobCardStatus = openJc.Status.ToString();
            }
        }

        // Previous KM: the local Vehicle row keeps the running max of every job card's check-in odometer (see Create); matched by VIN only.
        int? vehiclePrevKms = null;
        if (!string.IsNullOrWhiteSpace(hit.ChassisNo))
        {
            var localVehicle = await _db.Vehicles.AsNoTracking()
                .Where(v => v.Vin == hit.ChassisNo)
                .Select(v => new { v.Odometer })
                .FirstOrDefaultAsync();
            if (localVehicle is not null) vehiclePrevKms = (int)localVehicle.Odometer;
        }

        // 2026-10-03: first job card on a chassis has no local Vehicle row yet - fall back to the most recent numeric KMS in DMS_ServiceHistory.
        // Best-effort: if that source cannot be read, the lookup continues without the previous-KM hint.
        if (vehiclePrevKms is null && !string.IsNullOrWhiteSpace(hit.ChassisNo))
        {
            try
            {
                var history = await _dmsBaplData.GetServiceHistoryAsync(hit.ChassisNo, HttpContext.RequestAborted);
                var latestWithKms = history.FirstOrDefault(h =>
                    h.ChassisNo == hit.ChassisNo &&
                    decimal.TryParse(h.Kms, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out _));
                if (latestWithKms is not null &&
                    decimal.TryParse(latestWithKms.Kms, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var kmsVal))
                {
                    vehiclePrevKms = (int)kmsVal;
                }
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogWarning(ex, "Could not read ServiceHistory for the previous-KM fallback on chassis {ChassisNo} - continuing without it.", hit.ChassisNo);
            }
        }

        // 2026-10-01: a hand-corrected Reg No (Vehicle Sale page inline edit, VehicleSaleOverrides keyed by chassis) wins over DMS's own value.
        string? registerNo = hit.RegNo;
        if (!string.IsNullOrWhiteSpace(hit.ChassisNo))
        {
            var overrideRegNo = await _db.VehicleSaleOverrides.AsNoTracking()
                .Where(o => o.ChassisNo == hit.ChassisNo)
                .Select(o => o.RegNo)
                .FirstOrDefaultAsync();
            if (!string.IsNullOrWhiteSpace(overrideRegNo)) registerNo = overrideRegNo;
        }

        // 2026-10-07: the customer saved on this chassis's most recent job card AT THIS DEALER wins over Vehicle Sale's customer;
        // Vehicle Sale's own customer is still returned in vehicleSaleCustomer so the wizard can offer "Use Vehicle Sale details".
        var saleAddress = string.Join(", ", new[] { hit.Address1, hit.Address2 }.Where(s => !string.IsNullOrWhiteSpace(s)));
        var lastCustomer = workingDealerId.HasValue && !string.IsNullOrWhiteSpace(hit.ChassisNo)
            ? await _db.JobCards.AsNoTracking()
                .Where(j => j.DealerId == workingDealerId && j.Customer != null && j.Vehicle != null && j.Vehicle.Vin == hit.ChassisNo)
                .OrderByDescending(j => j.CreatedAt)
                .Select(j => new
                {
                    j.JobCardNumber,
                    j.Customer!.Name,
                    j.Customer.Mobile,
                    j.Customer.Email,
                    j.Customer.City,
                    j.Customer.State,
                    j.Customer.Address,
                })
                .FirstOrDefaultAsync()
            : null;

        return Ok(new
        {
            chassisNo = hit.ChassisNo,
            registerNo,
            modelName = hit.ItemModel ?? hit.Oemmodel,
            locationCode = hit.LocCode,
            dealerCode = hit.DealerCode,
            saleDate = hit.InvoiceDate,
            motorNo = hit.MotorNo,
            controllerNo = hit.ControllerNo,
            converterNo = hit.Converter,
            chargerNumber = hit.ChargerNo,
            batteryNumber = hit.Battery,
            batteryChemical = hit.BatteryChemical,
            batteryCapacity = hit.BatteryCapacity,
            batteryMake = hit.BatteryMake,
            customerName = lastCustomer?.Name ?? hit.SoldTo,
            customerMobile = lastCustomer?.Mobile ?? hit.CusMob,
            customerEmail = lastCustomer?.Email ?? hit.PartyEmail,
            customerCity = lastCustomer?.City ?? hit.City,
            customerState = lastCustomer?.State ?? hit.State,
            customerAddress = lastCustomer?.Address ?? saleAddress,
            // the job card the customer above was taken from (null = it is Vehicle Sale's own customer) and what Vehicle Sale itself says
            customerFromJobCard = lastCustomer?.JobCardNumber,
            vehicleSaleCustomer = lastCustomer is null ? null : new { name = hit.SoldTo, mobile = hit.CusMob, email = hit.PartyEmail, city = hit.City, state = hit.State, address = saleAddress },
            vehiclePrevKms,
            openJobCardNumber,
            openJobCardSource = openJobCardNumber != null ? "local" : null,
            openJobCardStatus,
        });
    }

    /// <summary>GET /api/jobcards/vehicle-suggestions?q=&amp;dealerId=&amp;global= - the typeahead. Same rules as VehicleLookupForWizard:
    /// default = the working dealer's own sales (2026-10-31 DMS-03 rule kept); global=true = every dealer (audit-logged, switchable).</summary>
    [HttpGet("vehicle-suggestions")]
    [Authorize(Policy = Policies.ServiceAdvisorUp)]
    public async Task<IActionResult> VehicleSuggestionsForWizard([FromQuery] string? q, [FromQuery] Guid? dealerId, [FromQuery] bool global = false)
    {
        var workingDealerId = ResolveWizardDealerId(dealerId);
        string? ownDealerCode = null;
        if (workingDealerId.HasValue)
        {
            ownDealerCode = await _db.Dealers.AsNoTracking()
                .Where(d => d.Id == workingDealerId)
                .Select(d => d.BaplDmsDealerCode)
                .FirstOrDefaultAsync();
        }

        string? scopeDealerCode = ownDealerCode;
        if (global)
        {
            if (!IsOrgWideCaller && !AllowCrossDealerVehicleSearchForDealerLogins)
                return StatusCode(403, new { message = "Searching the vehicle sales of other dealers is not allowed for this login." });
            scopeDealerCode = null;
        }
        else if (string.IsNullOrWhiteSpace(scopeDealerCode) && !IsOrgWideCaller)
        {
            return Ok(Array.Empty<object>());   // 2026-10-31 (VAPT retest DMS-03) - kept
        }

        try
        {
            var hits = await _dmsBaplData.SearchVehiclesForWizardAsync(q, scopeDealerCode, 100, HttpContext.RequestAborted);
            return Ok(hits.Select(h => new { chassisNo = h.ChassisNo, regNo = h.RegNo, modelName = h.ModelName, saleDate = h.SaleDate }));
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Vehicle suggestions for wizard failed for q {Q}, dealerId {DealerId}, global {Global}", q, workingDealerId, global);
            return StatusCode(502, new { message = ex.Message });
        }
    }
}
