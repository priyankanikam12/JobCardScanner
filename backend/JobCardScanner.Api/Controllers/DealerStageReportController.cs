using JobCardScanner.Api.Auth;
using JobCardScanner.Api.Data;
using JobCardScanner.Api.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace JobCardScanner.Api.Controllers;

/// <summary>
/// 2026-10-05 ("Job Cards Submitted change Job Cards Created, then want Open, In Progress, Ready
/// for delivery, Invoiced ... on dashboard default today Open jobcard, Closed Job card, Ready For
/// Delivery, Invoiced that was redirect on 1 page ... Filters shown Date select and below All KPI
/// cards using daterange count update and on that card click then dealer ... and click on dealer
/// cards that under all user and jobcard"): the data behind the stage-wise Dealer Role Report.
///
/// This is a SEPARATE controller from DealerRoleReportController (the older submitted/open/closed/
/// cancelled report, which the Android screen still uses and which is left untouched) - same
/// CorporateAdminUp gate, new route /api/dashboard/dealer-stage-report:
///   GET .../summary?dateFrom=&amp;dateTo=&amp;dealerIds=a,b,c  - one row per dealer + grand totals
///        (the dashboard cards and the page's "all dealers" view and dealer cards).
///   GET .../?dealerId=&amp;dateFrom=&amp;dateTo=                 - one dealer: role -> person counts
///        plus the flat job-card list behind them (the role/user/job-card drill-down).
/// `dealerIds` is optional: the web app passes the ids of the dealers it chose to show (see
/// web/src/lib/reportDealers.ts), so no dealer names are hard-coded here; omit it for every dealer.
///
/// DEFINITIONS - INTERPRETATIONS, not something you spelled out, so please check them. Each job card
/// falls into exactly ONE bucket (so Open + In Progress + Ready + Invoiced + Other = Created), decided
/// in JobCardStageBuckets.Classify below (change it there, it is the only place):
///   - Invoiced           = current stage "invoice_generated" OR a Billed Repair Bill exists OR Status Closed (2026-11-29; so Invoiced >= Closed).
///   - Ready for Delivery = current stage is "ready_for_delivery" (the same stage key the dashboard's "Vehicles Ready" tile counts).
///   - In Progress        = Status InProgress (set when a technician starts the work-log timer).
///   - Open               = Status Open (created, work not started yet).
///   - Other              = everything else: Cancelled, Pending* statuses, or Closed without ever reaching the invoice stage.
///   - Created            = every job card created in the period (the total).
///   - Not Closed         = Status neither Closed nor Cancelled - exactly the dashboard's "Open Job Cards Count" rule
///                          (so it can include In Progress, Ready for Delivery and Pending*). Overlaps the buckets; not part of the split.
///   - Closed             = Status Closed. NOT a separate bucket: it overlaps Invoiced (an invoiced job card is
///                          closed) and can also include ones closed another way, so Closed is reported
///                          alongside the buckets and is not part of the sum above.
/// "Period" = the job card's CreatedAt date by default (same as the older report); pass dateBasis=closed to use
/// the ClosedAt date instead. Dates are India days (IST), not UTC days. "Created by" = JobCard.CreatedById
/// (not the advisor/technician assigned). Job cards with no known creator are kept under an "Unknown" role
/// so totals still add up.
/// </summary>
[ApiController]
[Route("api/dashboard/dealer-stage-report")]
[Authorize(Policy = Policies.CorporateAdminUp)]
public class DealerStageReportController : ControllerBase
{
    /// <summary>Cap on the flat job-card list (counts are always exact; only this detail list is capped).</summary>
    private const int MaxJobCardRows = 5000;

    /// <summary>Cap on the documents list for one dealer (the exact count is always returned alongside).</summary>
    private const int MaxDocRows = 500;

    private readonly JobCardScannerDbContext _db;

    public DealerStageReportController(JobCardScannerDbContext db) => _db = db;

    /// <summary>The single place that decides which stage bucket a job card belongs to.</summary>
    internal static class JobCardStageBuckets
    {
        public const string Open = "Open";
        public const string InProgress = "InProgress";
        public const string ReadyForDelivery = "ReadyForDelivery";
        public const string Invoiced = "Invoiced";
        public const string Other = "Other";

        // 2026-11-29 ("Invoiced shows 10 but Closed is 133"): a job card is closed only after its invoice, but its CURRENT stage moves on from "invoice_generated", so counting
        // the current stage alone showed only the few cards still sitting at that stage. Invoiced now = current stage is invoice_generated OR the job card has a Billed (Save as
        // Invoice) Repair Bill OR it is Closed. Hence Invoiced >= Closed, and a closed job card is never lost into "Other".
        public static string Classify(JobCardStatus status, string? stageKey, bool billed = false)
        {
            if (status == JobCardStatus.Cancelled) return Other;
            if (stageKey == "invoice_generated" || billed || status == JobCardStatus.Closed) return Invoiced;
            if (stageKey == "ready_for_delivery") return ReadyForDelivery;
            if (status == JobCardStatus.InProgress) return InProgress;
            if (status == JobCardStatus.Open) return Open;
            return Other;
        }
    }

    private sealed class Counter
    {
        public int Created, Open, InProgress, ReadyForDelivery, Invoiced, Closed, Other, NotClosed;

        public void Add(JobCardStatus status, string bucket)
        {
            Created++;
            if (status == JobCardStatus.Closed) Closed++;
            // NotClosed = every job card that is neither Closed nor Cancelled - the SAME rule the
            // dashboard's "Open Job Cards Count" tile uses, so that tile's number and this report agree.
            if (status != JobCardStatus.Closed && status != JobCardStatus.Cancelled) NotClosed++;
            switch (bucket)
            {
                case JobCardStageBuckets.Open: Open++; break;
                case JobCardStageBuckets.InProgress: InProgress++; break;
                case JobCardStageBuckets.ReadyForDelivery: ReadyForDelivery++; break;
                case JobCardStageBuckets.Invoiced: Invoiced++; break;
                default: Other++; break;
            }
        }
    }

    /// <summary>India has no daylight saving: IST is a fixed UTC+05:30.</summary>
    private static readonly TimeSpan IstOffset = TimeSpan.FromMinutes(330);

    /// <summary>
    /// Applies the date window. 2026-10-05: (1) `byClosed` filters on the job card's ClosedAt instead of
    /// CreatedAt - used by the dashboard's "Closed today" / "Invoiced today" cards, which mean "closed
    /// today", not "created today" (a job card created last week and invoiced this morning must count).
    /// (2) The dates are now read as INDIA days: CreatedAt/ClosedAt are stored in UTC, and a day that
    /// starts at 00:00 IST starts at 18:30 UTC the evening before, so the old plain-UTC window
    /// dropped anything created or closed between 00:00 and 05:30 IST into the wrong day.
    /// A null ClosedAt never matches a closed-date window.
    /// </summary>
    private static IQueryable<JobCard> ApplyDates(IQueryable<JobCard> q, DateOnly? dateFrom, DateOnly? dateTo, bool byClosed)
    {
        if (dateFrom is not null)
        {
            var from = dateFrom.Value.ToDateTime(TimeOnly.MinValue) - IstOffset;
            q = byClosed ? q.Where(j => j.ClosedAt >= from) : q.Where(j => j.CreatedAt >= from);
        }
        if (dateTo is not null)
        {
            var to = dateTo.Value.ToDateTime(TimeOnly.MaxValue) - IstOffset;
            q = byClosed ? q.Where(j => j.ClosedAt <= to) : q.Where(j => j.CreatedAt <= to);
        }
        return q;
    }

    private static bool IsClosedBasis(string? dateBasis) => string.Equals(dateBasis, "closed", StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ summary (all dealers)

    [HttpGet("summary")]
    public async Task<IActionResult> Summary([FromQuery] DateOnly? dateFrom, [FromQuery] DateOnly? dateTo, [FromQuery] string? dealerIds, [FromQuery] string? dateBasis)
    {
        var wanted = (dealerIds ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => Guid.TryParse(s, out var g) ? g : (Guid?)null)
            .Where(g => g.HasValue).Select(g => g!.Value)
            .ToList();

        var dealersQuery = _db.Dealers.AsNoTracking().AsQueryable();
        if (wanted.Count > 0) dealersQuery = dealersQuery.Where(d => wanted.Contains(d.Id));
        var dealers = await dealersQuery.OrderBy(d => d.Name).Select(d => new { d.Id, d.Name, d.Code }).ToListAsync();
        var dealerIdList = dealers.Select(d => d.Id).ToList();

        var byClosed = IsClosedBasis(dateBasis);
        var jobs = await ApplyDates(_db.JobCards.AsNoTracking().Where(j => dealerIdList.Contains(j.DealerId)), dateFrom, dateTo, byClosed)
            .Select(j => new
            {
                j.DealerId, j.Status,
                StageKey = j.CurrentStage != null ? j.CurrentStage.StageKey : null,
                Billed = _db.RepairBillDocs.Any(r => !r.IsDeleted && r.JobCardId == j.Id && r.Status == RepairBillDocStatus.Billed),
            })
            .ToListAsync();

        var perDealer = dealers.ToDictionary(d => d.Id, _ => new Counter());
        var total = new Counter();
        foreach (var j in jobs)
        {
            var bucket = JobCardStageBuckets.Classify(j.Status, j.StageKey, j.Billed);
            perDealer[j.DealerId].Add(j.Status, bucket);
            total.Add(j.Status, bucket);
        }

        // 2026-10-05 ("Material Transfer, Repair Bill" cards on the dashboard): how many Material Transfer
        // and Repair Bill DOCUMENTS each dealer has. Dated by the DOCUMENT's own date (TransferDate /
        // BillDate - plain dates, so no IST shift is needed), never by the job card's created/closed date,
        // so dateBasis does not affect these two numbers. Every document counts, whatever its status
        // (Draft/Confirmed/Cancelled, Performa/Billed...); only a soft-deleted Repair Bill is left out.
        // Tell me if cancelled ones should be excluded.
        var rbQuery = _db.RepairBillDocs.AsNoTracking().Where(r => !r.IsDeleted && dealerIdList.Contains(r.DealerId));
        var mtQuery = _db.MaterialTransferDocs.AsNoTracking().Where(m => dealerIdList.Contains(m.DealerId));
        if (dateFrom is not null)
        {
            var f = dateFrom.Value;
            rbQuery = rbQuery.Where(r => r.BillDate >= f);
            mtQuery = mtQuery.Where(m => m.TransferDate >= f);
        }
        if (dateTo is not null)
        {
            var t = dateTo.Value;
            rbQuery = rbQuery.Where(r => r.BillDate <= t);
            mtQuery = mtQuery.Where(m => m.TransferDate <= t);
        }
        var rbByDealer = (await rbQuery.GroupBy(r => r.DealerId).Select(g => new { DealerId = g.Key, Count = g.Count() }).ToListAsync())
            .ToDictionary(x => x.DealerId, x => x.Count);
        // 2026-12-14 ("Invoiced card = Repair Bill Status Billed; Repair Bills card = Proforma"): Billed and Proforma repair bill counts per dealer, same period / same document date as above.
        // RepairBillDocStatus.Performa is the Proforma status (the enum spelling); Cancelled bills are in neither.
        var rbStatusByDealer = (await rbQuery.GroupBy(r => new { r.DealerId, r.Status }).Select(g => new { g.Key.DealerId, g.Key.Status, Count = g.Count() }).ToListAsync());
        var rbBilledByDealer = rbStatusByDealer.Where(x => x.Status == RepairBillDocStatus.Billed).ToDictionary(x => x.DealerId, x => x.Count);
        var rbProformaByDealer = rbStatusByDealer.Where(x => x.Status == RepairBillDocStatus.Performa).ToDictionary(x => x.DealerId, x => x.Count);
        var mtByDealer = (await mtQuery.GroupBy(m => m.DealerId).Select(g => new { DealerId = g.Key, Count = g.Count() }).ToListAsync())
            .ToDictionary(x => x.DealerId, x => x.Count);

        return Ok(new
        {
            generatedAt = DateTime.UtcNow,
            dateFrom,
            dateTo,
            dateBasis = byClosed ? "closed" : "created",
            totals = ToCounts(total, mtByDealer.Values.Sum(), rbByDealer.Values.Sum(), rbBilledByDealer.Values.Sum(), rbProformaByDealer.Values.Sum()),
            dealers = dealers.Select(d =>
            {
                var c = perDealer[d.Id];
                return new DealerStageRow(d.Id, d.Name, d.Code, c.Created, c.Open, c.InProgress, c.ReadyForDelivery, c.Invoiced, c.Closed, c.Other, c.NotClosed,
                    mtByDealer.GetValueOrDefault(d.Id), rbByDealer.GetValueOrDefault(d.Id), rbBilledByDealer.GetValueOrDefault(d.Id), rbProformaByDealer.GetValueOrDefault(d.Id));
            }).ToList(),
        });
    }

    // ------------------------------------------------------------------ one dealer: roles -> people -> job cards

    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] Guid dealerId, [FromQuery] DateOnly? dateFrom, [FromQuery] DateOnly? dateTo, [FromQuery] string? dateBasis, [FromQuery] string? locationCodes = null)
    {
        var locList = LocCsv(locationCodes);
        var dealer = await _db.Dealers.AsNoTracking()
            .Where(d => d.Id == dealerId)
            .Select(d => new { d.Id, d.Name, d.Code })
            .FirstOrDefaultAsync();
        if (dealer is null) return NotFound(new { message = "Dealer not found." });

        var users = await _db.Users.AsNoTracking()
            .Where(u => u.DealerId == dealerId)
            .Select(u => new { u.Id, u.Name, u.Role, u.Designation, u.Active })
            .ToListAsync();
        var userById = users.ToDictionary(u => u.Id);
        var locNames = await LocationNamesAsync(dealerId);

        var byClosed = IsClosedBasis(dateBasis);
        var jobsBase = _db.JobCards.AsNoTracking().Where(j => j.DealerId == dealerId);
        // 2026-11-26 (Service Location filter): only job cards opened at the ticked locations (counts, roles, people and the job-card list all follow it).
        if (locList.Count > 0) jobsBase = jobsBase.Where(j => j.BaplServiceLocationCode != null && locList.Contains(j.BaplServiceLocationCode));
        var jobs = await ApplyDates(jobsBase, dateFrom, dateTo, byClosed)
            .OrderByDescending(j => j.CreatedAt)
            .Select(j => new
            {
                j.Id,
                j.JobCardNumber,
                j.CreatedAt,
                j.ClosedAt,
                j.Status,
                StageKey = j.CurrentStage != null ? j.CurrentStage.StageKey : null,
                StageLabel = j.CurrentStage != null ? j.CurrentStage.Label : null,
                Billed = _db.RepairBillDocs.Any(r => !r.IsDeleted && r.JobCardId == j.Id && r.Status == RepairBillDocStatus.Billed),
                CreatedById = (Guid?)j.CreatedById,
                RegNo = j.Vehicle != null ? j.Vehicle.RegNo : null,
                ChassisNo = j.Vehicle != null ? j.Vehicle.Vin : null,   // 2026-10-07: Chassis No column in the job card list / Excel / PDF
                LocName = j.BaplServiceLocation,                          // 2026-11-26: Service Location column
                LocCode = j.BaplServiceLocationCode,
                CustomerName = j.Customer != null ? j.Customer.Name : null,
            })
            .ToListAsync();

        var perUser = new Dictionary<Guid, Counter>();
        var unknown = new Counter();
        foreach (var j in jobs)
        {
            var bucket = JobCardStageBuckets.Classify(j.Status, j.StageKey, j.Billed);
            if (j.CreatedById is Guid uid && userById.ContainsKey(uid))
            {
                if (!perUser.TryGetValue(uid, out var c)) perUser[uid] = c = new Counter();
                c.Add(j.Status, bucket);
            }
            else
            {
                unknown.Add(j.Status, bucket);
            }
        }

        var roles = users
            .GroupBy(u => u.Role.ToString())
            .Select(g =>
            {
                var people = g
                    .Select(u =>
                    {
                        perUser.TryGetValue(u.Id, out var c);
                        c ??= new Counter();
                        return new PersonRow(u.Id, u.Name, u.Designation, u.Active,
                            c.Created, c.Open, c.InProgress, c.ReadyForDelivery, c.Invoiced, c.Closed, c.Other, c.NotClosed);
                    })
                    .OrderByDescending(p => p.Created).ThenBy(p => p.Name)
                    .ToList();
                return MakeRole(g.Key, people.Count, people);
            })
            .OrderByDescending(r => r.Created).ThenBy(r => r.Role)
            .ToList();

        if (unknown.Created > 0)
        {
            roles.Add(MakeRole("Unknown (creator not recorded / not in this dealer)", 0, new List<PersonRow>
            {
                new PersonRow(null, "—", null, true,
                    unknown.Created, unknown.Open, unknown.InProgress, unknown.ReadyForDelivery, unknown.Invoiced, unknown.Closed, unknown.Other, unknown.NotClosed),
            }));
        }

        var totals = new
        {
            created = jobs.Count,
            open = roles.Sum(r => r.Open),
            inProgress = roles.Sum(r => r.InProgress),
            readyForDelivery = roles.Sum(r => r.ReadyForDelivery),
            invoiced = roles.Sum(r => r.Invoiced),
            closed = roles.Sum(r => r.Closed),
            other = roles.Sum(r => r.Other),
            notClosed = roles.Sum(r => r.NotClosed),
            users = users.Count,
            activeUsers = users.Count(u => u.Active),
        };

        var jobCards = jobs.Take(MaxJobCardRows).Select(j =>
        {
            string createdBy = "—", role = "Unknown";
            if (j.CreatedById is Guid uid && userById.TryGetValue(uid, out var u))
            {
                createdBy = u.Name;
                role = u.Role.ToString();
            }
            return new JobRow(j.Id, j.JobCardNumber, j.CreatedAt, j.Status.ToString(), j.StageLabel,
                JobCardStageBuckets.Classify(j.Status, j.StageKey, j.Billed), j.ClosedAt, j.CreatedById, createdBy, role, j.RegNo, j.ChassisNo, j.CustomerName,
                ShowLocation(null, j.LocName, j.LocCode, locNames));
        }).ToList();

        return Ok(new
        {
            dealer,
            generatedAt = DateTime.UtcNow,
            dateFrom,
            dateTo,
            dateBasis = byClosed ? "closed" : "created",
            totals,
            roles,
            jobCards,
            jobCardsTruncated = jobs.Count > MaxJobCardRows,
        });
    }

    // ------------------------------------------------------------------ job-card detail list across dealers (Download Excel / PDF on the all-dealers view)

    /// <summary>Cap on the all-dealers job-card download (the exact count is returned alongside).</summary>
    private const int MaxJobListRows = 20000;

    /// <summary>
    /// 2026-11-30 ("click Job Cards Created, then Download Excel / PDF should download the created job cards with every detail, dealer and work location"):
    /// GET .../job-cards?stage=&amp;dateFrom=&amp;dateTo=&amp;dateBasis=&amp;dealerIds= - one row per job card across the chosen dealers (all dealers when dealerIds is empty), for the KPI
    /// card that was clicked. `stage` is created | notClosed | open | inProgress | readyForDelivery | invoiced | closed | other - the SAME rules as the cards (Classify / Closed /
    /// not Closed-or-Cancelled), so the rows always add up to the card's number. Dates are India days, by created date unless dateBasis=closed. Newest first, capped at 20,000 rows
    /// (`total` is the exact count). CorporateAdmin / SystemAdmin only (the controller's policy). Read-only.
    /// </summary>
    [HttpGet("job-cards")]
    public async Task<IActionResult> JobCardsAcrossDealers([FromQuery] string? stage, [FromQuery] DateOnly? dateFrom, [FromQuery] DateOnly? dateTo, [FromQuery] string? dateBasis, [FromQuery] string? dealerIds)
    {
        var wanted = (dealerIds ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => Guid.TryParse(s, out var g) ? g : (Guid?)null)
            .Where(g => g.HasValue).Select(g => g!.Value)
            .ToList();
        var stageKey = (stage ?? "created").Trim();

        var dealersQuery = _db.Dealers.AsNoTracking().AsQueryable();
        if (wanted.Count > 0) dealersQuery = dealersQuery.Where(d => wanted.Contains(d.Id));
        var dealers = await dealersQuery.Select(d => new { d.Id, d.Name, d.Code }).ToListAsync();
        var dealerById = dealers.ToDictionary(d => d.Id);
        var dealerIdList = dealerById.Keys.ToList();

        // location code -> name, for every dealer in scope (codes like CUS0288W7 are unique across dealers)
        var locRows = await _db.DealerLocations.AsNoTracking().Where(l => l.DealerId != null && dealerIdList.Contains(l.DealerId.Value))
            .Select(l => new { l.LocationCode, l.LocationName }).ToListAsync();
        var locNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in locRows)
            if (!string.IsNullOrWhiteSpace(r.LocationCode)) locNames[r.LocationCode.Trim()] = string.IsNullOrWhiteSpace(r.LocationName) ? r.LocationCode.Trim() : r.LocationName!.Trim();

        var byClosed = IsClosedBasis(dateBasis);
        var jobs = await ApplyDates(_db.JobCards.AsNoTracking().Where(j => dealerIdList.Contains(j.DealerId)), dateFrom, dateTo, byClosed)
            .OrderByDescending(j => j.CreatedAt)
            .Select(j => new
            {
                j.Id, j.JobCardNumber, j.DealerId, j.CreatedAt, j.ClosedAt, j.Status,
                StageKey = j.CurrentStage != null ? j.CurrentStage.StageKey : null,
                StageLabel = j.CurrentStage != null ? j.CurrentStage.Label : null,
                Billed = _db.RepairBillDocs.Any(r => !r.IsDeleted && r.JobCardId == j.Id && r.Status == RepairBillDocStatus.Billed),
                CreatedById = (Guid?)j.CreatedById,
                RegNo = j.Vehicle != null ? j.Vehicle.RegNo : null,
                ChassisNo = j.Vehicle != null ? j.Vehicle.Vin : null,
                Model = j.Vehicle != null ? j.Vehicle.Model : null,
                CustomerName = j.Customer != null ? j.Customer.Name : null,
                CustomerMobile = j.Customer != null ? j.Customer.Mobile : null,
                LocName = j.BaplServiceLocation,
                LocCode = j.BaplServiceLocationCode,
            })
            .ToListAsync();

        bool InStage(JobCardStatus status, string bucket) => stageKey switch
        {
            "closed" => status == JobCardStatus.Closed,
            "notClosed" => status != JobCardStatus.Closed && status != JobCardStatus.Cancelled,
            "open" => bucket == JobCardStageBuckets.Open,
            "inProgress" => bucket == JobCardStageBuckets.InProgress,
            "readyForDelivery" => bucket == JobCardStageBuckets.ReadyForDelivery,
            "invoiced" => bucket == JobCardStageBuckets.Invoiced,
            "other" => bucket == JobCardStageBuckets.Other,
            _ => true, // created = every job card in the period
        };

        var picked = jobs
            .Select(j => new { J = j, Bucket = JobCardStageBuckets.Classify(j.Status, j.StageKey, j.Billed) })
            .Where(x => InStage(x.J.Status, x.Bucket))
            .ToList();

        var creatorIds = picked.Where(x => x.J.CreatedById != null).Select(x => x.J.CreatedById!.Value).Distinct().ToList();
        var creators = await _db.Users.AsNoTracking().Where(u => creatorIds.Contains(u.Id)).Select(u => new { u.Id, u.Name, u.Role, u.Designation }).ToListAsync();
        var creatorById = creators.ToDictionary(u => u.Id);

        string? Pretty(string? v)
        {
            if (string.IsNullOrWhiteSpace(v)) return null;
            v = v.Trim();
            return locNames.TryGetValue(v, out var n) && !n.Equals(v, StringComparison.OrdinalIgnoreCase) ? n : v;
        }

        // 2026-12-01 ("show the amount and the items / labour added"): each job card's Repair Bill - the Billed one when there is one, else the latest - with its amounts and the parts and labour lines added.
        // Amounts are the bill's own line totals (tax included, the invoice's Net Amount column); Total Amount is the bill total after any bill-level discount. A job card with no Repair Bill yet has blanks.
        var billByJob = new Dictionary<Guid, BillSummary>();
        foreach (var chunk in picked.Take(MaxJobListRows).Select(x => x.J.Id).Chunk(1000))
        {
            var bills = await _db.RepairBillDocs.AsNoTracking().Include(b => b.Items)
                .Where(b => !b.IsDeleted && b.JobCardId != null && chunk.Contains(b.JobCardId.Value)).ToListAsync();
            foreach (var g in bills.GroupBy(b => b.JobCardId!.Value))
            {
                var b = g.OrderByDescending(x => x.Status == RepairBillDocStatus.Billed).ThenByDescending(x => x.CreatedAt).First();
                var parts = b.Items.Where(i => i.ItemType == RepairBillDocItemType.Part).ToList();
                var labour = b.Items.Where(i => i.ItemType == RepairBillDocItemType.Labour).ToList();
                string Join(List<RepairBillDocItem> l) { var t = string.Join("; ", l.Select(i => $"{i.ItemCode} - {i.ItemDescription} x{i.Qty:0.##} = {i.TotalAmount:0.00}")); return t.Length > 30000 ? t[..30000] + " ..." : t; }
                billByJob[g.Key] = new BillSummary(b.BillNumber, b.Status.ToString(), parts.Sum(i => i.TotalAmount), labour.Sum(i => i.TotalAmount), b.TotalAmount, Join(parts), Join(labour));
            }
        }

        var rows = picked.Take(MaxJobListRows).Select(x =>
        {
            var j = x.J;
            var d = dealerById[j.DealerId];
            string createdBy = "—", role = "Unknown";
            string? designation = null;
            if (j.CreatedById is Guid uid && creatorById.TryGetValue(uid, out var u)) { createdBy = u.Name; role = u.Role.ToString(); designation = string.IsNullOrWhiteSpace(u.Designation) ? null : u.Designation.Trim(); }
            var code = string.IsNullOrWhiteSpace(j.LocCode) ? null : j.LocCode.Trim();
            // the saved location NAME wins; else the name of the saved CODE from the ERP-synced list; else the code itself
            var name = !string.IsNullOrWhiteSpace(j.LocName) ? j.LocName.Trim() : Pretty(code);
            billByJob.TryGetValue(j.Id, out var bl);
            return new JobListRow(j.Id, j.JobCardNumber, d.Name, d.Code, code, name, j.CreatedAt, j.ClosedAt, j.Status.ToString(), j.StageLabel, x.Bucket,
                createdBy, role, designation, j.CustomerName, j.CustomerMobile, j.Model, j.RegNo, j.ChassisNo,
                bl?.BillNumber, bl?.BillStatus, bl?.PartsAmount, bl?.LabourAmount, bl?.TotalAmount, bl?.Parts, bl?.Labour);
        }).ToList();

        return Ok(new
        {
            generatedAt = DateTime.UtcNow,
            dateFrom,
            dateTo,
            dateBasis = byClosed ? "closed" : "created",
            stage = stageKey,
            total = picked.Count,
            truncated = picked.Count > MaxJobListRows,
            rows,
        });
    }

    // ------------------------------------------------------------------ one dealer's documents (dashboard Material Transfer / Repair Bill cards)

    /// <summary>
    /// GET .../repair-bills?dealerId=&amp;dateFrom=&amp;dateTo= and GET .../material-transfers?... - 2026-10-05: the
    /// documents behind the dashboard's "Repair Bill" / "Material Transfer" cards, for ONE dealer, so that
    /// clicking a dealer card on the report page opens that dealer's documents the way the other cards open its
    /// job cards. Dated by the DOCUMENT's own date (BillDate / TransferDate - plain dates, no IST shift needed).
    /// Needed as its own endpoint: the dealer-scoped GET /api/repair-bill-docs and /api/material-transfer-docs
    /// scope to the SIGNED-IN user's dealer, and a Corporate/System Admin has none, so they cannot read another
    /// dealer's documents through those. Read-only, newest first, capped at 500 rows (`total` is the exact count,
    /// `truncated` says the list was cut). Each row carries its item lines so the page can expand it in place.
    /// </summary>
    [HttpGet("repair-bills")]
    public async Task<IActionResult> RepairBillsForDealer([FromQuery] Guid dealerId, [FromQuery] DateOnly? dateFrom, [FromQuery] DateOnly? dateTo, [FromQuery] string? locationCodes = null, [FromQuery] string? billStatus = null)
    {
        var locList = LocCsv(locationCodes);
        var locNames = await LocationNamesAsync(dealerId);
        var locOrNames = LocFilterValues(locList, locNames);
        var dealer = await _db.Dealers.AsNoTracking().Where(d => d.Id == dealerId).Select(d => new { d.Id, d.Name, d.Code }).FirstOrDefaultAsync();
        if (dealer is null) return NotFound(new { message = "Dealer not found." });

        var q = _db.RepairBillDocs.AsNoTracking().Where(r => r.DealerId == dealerId && !r.IsDeleted);
        q = ApplyBillStatus(q, billStatus);   // 2026-12-14: billed | proforma (blank = every status)
        if (locList.Count > 0)
            q = q.Where(r => (r.Location != null && locOrNames.Contains(r.Location))
                          || (r.JobCard != null && r.JobCard.BaplServiceLocationCode != null && locList.Contains(r.JobCard.BaplServiceLocationCode)));
        if (dateFrom is not null) { var f = dateFrom.Value; q = q.Where(r => r.BillDate >= f); }
        if (dateTo is not null) { var t = dateTo.Value; q = q.Where(r => r.BillDate <= t); }
        var total = await q.CountAsync();

        var bills = await q.Include(r => r.Items).Include(r => r.JobCard).Include(r => r.CreatedBy)
            .OrderByDescending(r => r.BillDate).ThenByDescending(r => r.CreatedAt)
            .Take(MaxDocRows).ToListAsync();

        var rows = bills.Select(b => new DocRow(
            b.Id, b.BillNumber, b.BillDate, b.Status.ToString(), b.PartyName, b.RegNo, b.ChassisNo,
            ShowLocation(b.Location, b.JobCard?.BaplServiceLocation, b.JobCard?.BaplServiceLocationCode, locNames), b.BillType,
            b.JobCard?.JobCardNumber, b.Items.Count, b.TotalAmount, b.CreatedBy?.Name,
            b.Items.Select(i => new DocItemRow(i.ItemCode, i.ItemDescription, i.ItemType.ToString(), (decimal)i.Qty, i.Rate, i.TotalAmount)).ToList())).ToList();

        return Ok(new { dealer, generatedAt = DateTime.UtcNow, dateFrom, dateTo, total, truncated = total > rows.Count, rows });
    }

    [HttpGet("material-transfers")]
    public async Task<IActionResult> MaterialTransfersForDealer([FromQuery] Guid dealerId, [FromQuery] DateOnly? dateFrom, [FromQuery] DateOnly? dateTo, [FromQuery] string? locationCodes = null)
    {
        var locList = LocCsv(locationCodes);
        var locNames = await LocationNamesAsync(dealerId);
        var locOrNames = LocFilterValues(locList, locNames);
        var dealer = await _db.Dealers.AsNoTracking().Where(d => d.Id == dealerId).Select(d => new { d.Id, d.Name, d.Code }).FirstOrDefaultAsync();
        if (dealer is null) return NotFound(new { message = "Dealer not found." });

        var q = _db.MaterialTransferDocs.AsNoTracking().Where(m => m.DealerId == dealerId);
        if (locList.Count > 0)
            q = q.Where(m => (m.Location != null && locOrNames.Contains(m.Location))
                          || (m.JobCard != null && m.JobCard.BaplServiceLocationCode != null && locList.Contains(m.JobCard.BaplServiceLocationCode)));
        if (dateFrom is not null) { var f = dateFrom.Value; q = q.Where(m => m.TransferDate >= f); }
        if (dateTo is not null) { var t = dateTo.Value; q = q.Where(m => m.TransferDate <= t); }
        var total = await q.CountAsync();

        var docs = await q.Include(m => m.Items).Include(m => m.JobCard)
            .OrderByDescending(m => m.TransferDate).ThenByDescending(m => m.CreatedAt)
            .Take(MaxDocRows).ToListAsync();

        var rows = docs.Select(m => new DocRow(
            m.Id, m.TransferNumber, m.TransferDate, m.Status.ToString(), m.PartyName, null, null,
            ShowLocation(m.Location, m.JobCard?.BaplServiceLocation, m.JobCard?.BaplServiceLocationCode, locNames), m.TransferType.ToString(),
            m.JobCard?.JobCardNumber, m.Items.Count, m.TotalAmount, null,
            m.Items.Select(i => new DocItemRow(i.ItemCode, i.ItemDescription, i.ItemType.ToString(), (decimal)i.Qty, i.Rate, i.Amount)).ToList())).ToList();

        return Ok(new { dealer, generatedAt = DateTime.UtcNow, dateFrom, dateTo, total, truncated = total > rows.Count, rows });
    }

    // ------------------------------------------------------------------ item-line detail of the Material Transfer / Repair Bill cards (Download Excel / PDF)

    private const int MaxDocsForExport = 20000;
    private const int MaxDocLines = 40000;

    /// <summary>
    /// 2026-12-03 ("Material Transfers and Repair Bills cards: download the whole report in detail - JC, item, labour, qty, MRP, rate, all columns - so it can be shared with the other DMS"):
    /// GET .../doc-lines?kind=materialTransfers|repairBills&amp;dateFrom=&amp;dateTo=&amp;dealerIds= - ONE ROW PER ITEM LINE (part or labour) of every Material Transfer / Repair Bill of the chosen
    /// dealers (all dealers when dealerIds is empty), with the document's own details (dealer, work location, number, date, status, party, job card, vehicle, who created it, insurance) repeated on
    /// each line. SAME rules as the card numbers: dated by the DOCUMENT's own date (TransferDate / BillDate), every status counts, only a soft-deleted Repair Bill is left out - so the number of
    /// documents returned always equals the card. A document with no item lines still gets one row (line 0) so it is not lost. Newest first; capped at 20,000 documents / 40,000 lines
    /// (`truncated` says so). Material Transfer lines carry no tax columns because the Material Transfer does not store GST (it shows "Total excl. GST, not persisted"). CorporateAdmin /
    /// SystemAdmin only (the controller's policy). Read-only.
    /// </summary>
    [HttpGet("doc-lines")]
    public async Task<IActionResult> DocLinesAcrossDealers([FromQuery] string? kind, [FromQuery] DateOnly? dateFrom, [FromQuery] DateOnly? dateTo, [FromQuery] string? dealerIds, [FromQuery] string? billStatus = null, [FromQuery] string? locationCodes = null)
    {
        var isRb = string.Equals(kind, "repairBills", StringComparison.OrdinalIgnoreCase);
        if (!isRb && !string.Equals(kind, "materialTransfers", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { message = "kind must be materialTransfers or repairBills." });

        var wanted = (dealerIds ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => Guid.TryParse(s, out var g) ? g : (Guid?)null)
            .Where(g => g.HasValue).Select(g => g!.Value)
            .ToList();
        var dealersQuery = _db.Dealers.AsNoTracking().AsQueryable();
        if (wanted.Count > 0) dealersQuery = dealersQuery.Where(d => wanted.Contains(d.Id));
        var dealers = await dealersQuery.Select(d => new { d.Id, d.Name, d.Code }).ToListAsync();
        var dealerById = dealers.ToDictionary(d => d.Id);
        var dealerIdList = dealerById.Keys.ToList();

        var locRows = await _db.DealerLocations.AsNoTracking().Where(l => l.DealerId != null && dealerIdList.Contains(l.DealerId.Value))
            .Select(l => new { l.LocationCode, l.LocationName }).ToListAsync();
        var locNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in locRows)
            if (!string.IsNullOrWhiteSpace(r.LocationCode)) locNames[r.LocationCode.Trim()] = string.IsNullOrWhiteSpace(r.LocationName) ? r.LocationCode.Trim() : r.LocationName!.Trim();

        // 2026-12-16 ("download according to the selected filter, not every service location"): the Service Location dropdown of the page is honoured here too.
        var locList = LocCsv(locationCodes);
        var locOrNames = LocFilterValues(locList, locNames);

        var lines = new List<DocLineRow>();
        int totalDocs, shownDocs = 0;
        var truncated = false;

        if (isRb)
        {
            var q = _db.RepairBillDocs.AsNoTracking().Where(r => !r.IsDeleted && dealerIdList.Contains(r.DealerId));
            q = ApplyBillStatus(q, billStatus);   // 2026-12-14: billed | proforma (blank = every status)
            if (locList.Count > 0)
                q = q.Where(r => (r.Location != null && locOrNames.Contains(r.Location))
                              || (r.JobCard != null && r.JobCard.BaplServiceLocationCode != null && locList.Contains(r.JobCard.BaplServiceLocationCode)));
            if (dateFrom is not null) { var f = dateFrom.Value; q = q.Where(r => r.BillDate >= f); }
            if (dateTo is not null) { var t = dateTo.Value; q = q.Where(r => r.BillDate <= t); }
            totalDocs = await q.CountAsync();
            var docs = await q.Include(r => r.Items).Include(r => r.JobCard).ThenInclude(j => j!.Vehicle).Include(r => r.CreatedBy)
                .AsSplitQuery().OrderByDescending(r => r.BillDate).ThenByDescending(r => r.CreatedAt).Take(MaxDocsForExport).ToListAsync();
            foreach (var b in docs)
            {
                if (lines.Count >= MaxDocLines) { truncated = true; break; }
                shownDocs++;
                var d = dealerById[b.DealerId];
                var loc = ShowLocation(b.Location, b.JobCard?.BaplServiceLocation, b.JobCard?.BaplServiceLocationCode, locNames);
                var reg = b.RegNo ?? b.JobCard?.Vehicle?.RegNo;
                var chassis = b.ChassisNo ?? b.JobCard?.Vehicle?.Vin;
                var model = b.JobCard?.Vehicle?.Model;
                var n = 0;
                foreach (var i in b.Items)
                {
                    n++;
                    lines.Add(new DocLineRow(b.Id, "Repair Bill", d.Name, d.Code, loc, b.BillNumber, b.BillDate, b.Status.ToString(), b.BillType, b.PartyName, b.JobCard?.JobCardNumber, reg, chassis, model,
                        n, i.ItemType.ToString(), i.ItemCode, i.ItemDescription, i.HsnCode, i.IssueType, (decimal)i.Qty, null, i.Rate, i.DiscountType, i.DiscountValue,
                        i.TaxableAmount, i.CgstPct, i.SgstPct, i.IgstPct, i.CgstAmount, i.SgstAmount, i.IgstAmount, i.TotalAmount,
                        b.TotalAmount, b.TotalDiscount, b.CreatedBy?.Name, b.CreatedAt, null, null, b.InsuranceCompanyName, b.Remarks) { JobCardCreatedAt = b.JobCard?.CreatedAt });
                }
                if (n == 0)
                    lines.Add(new DocLineRow(b.Id, "Repair Bill", d.Name, d.Code, loc, b.BillNumber, b.BillDate, b.Status.ToString(), b.BillType, b.PartyName, b.JobCard?.JobCardNumber, reg, chassis, model,
                        0, "-", "-", "(no item lines)", null, null, 0m, null, 0m, null, null, null, null, null, null, null, null, null, 0m,
                        b.TotalAmount, b.TotalDiscount, b.CreatedBy?.Name, b.CreatedAt, null, null, b.InsuranceCompanyName, b.Remarks) { JobCardCreatedAt = b.JobCard?.CreatedAt });
            }
        }
        else
        {
            var q = _db.MaterialTransferDocs.AsNoTracking().Where(m => dealerIdList.Contains(m.DealerId));
            if (locList.Count > 0)
                q = q.Where(m => (m.Location != null && locOrNames.Contains(m.Location))
                              || (m.JobCard != null && m.JobCard.BaplServiceLocationCode != null && locList.Contains(m.JobCard.BaplServiceLocationCode)));
            if (dateFrom is not null) { var f = dateFrom.Value; q = q.Where(m => m.TransferDate >= f); }
            if (dateTo is not null) { var t = dateTo.Value; q = q.Where(m => m.TransferDate <= t); }
            totalDocs = await q.CountAsync();
            var docs = await q.Include(m => m.Items).Include(m => m.JobCard).ThenInclude(j => j!.Vehicle).Include(m => m.CreatedBy).Include(m => m.Technician)
                .AsSplitQuery().OrderByDescending(m => m.TransferDate).ThenByDescending(m => m.CreatedAt).Take(MaxDocsForExport).ToListAsync();
            foreach (var m in docs)
            {
                if (lines.Count >= MaxDocLines) { truncated = true; break; }
                shownDocs++;
                var d = dealerById[m.DealerId];
                var loc = ShowLocation(m.Location, m.JobCard?.BaplServiceLocation, m.JobCard?.BaplServiceLocationCode, locNames);
                var reg = m.JobCard?.Vehicle?.RegNo;
                var chassis = m.JobCard?.Vehicle?.Vin;
                var model = m.JobCard?.Vehicle?.Model;
                var n = 0;
                foreach (var i in m.Items)
                {
                    n++;
                    lines.Add(new DocLineRow(m.Id, "Material Transfer", d.Name, d.Code, loc, m.TransferNumber, m.TransferDate, m.Status.ToString(), m.TransferType.ToString(), m.PartyName, m.JobCard?.JobCardNumber, reg, chassis, model,
                        n, i.ItemType.ToString(), i.ItemCode, i.ItemDescription, i.HsnCode, i.IssueType ?? m.IssueType, (decimal)i.Qty, i.Mrp, i.Rate, null, null,
                        null, null, null, null, null, null, null, i.Amount,
                        m.TotalAmount, null, m.CreatedBy?.Name, m.CreatedAt, i.Technician?.Name ?? m.Technician?.Name, i.SerialNo, null, m.Remarks) { JobCardCreatedAt = m.JobCard?.CreatedAt });
                }
                if (n == 0)
                    lines.Add(new DocLineRow(m.Id, "Material Transfer", d.Name, d.Code, loc, m.TransferNumber, m.TransferDate, m.Status.ToString(), m.TransferType.ToString(), m.PartyName, m.JobCard?.JobCardNumber, reg, chassis, model,
                        0, "-", "-", "(no item lines)", null, null, 0m, null, 0m, null, null, null, null, null, null, null, null, null, 0m,
                        m.TotalAmount, null, m.CreatedBy?.Name, m.CreatedAt, m.Technician?.Name, null, null, m.Remarks) { JobCardCreatedAt = m.JobCard?.CreatedAt });
            }
        }

        return Ok(new
        {
            generatedAt = DateTime.UtcNow,
            kind = isRb ? "repairBills" : "materialTransfers",
            dateFrom,
            dateTo,
            totalDocs,
            shownDocs,
            totalLines = lines.Count,
            truncated = truncated || totalDocs > shownDocs,
            lines,
        });
    }

    // ------------------------------------------------------------------ helpers / DTOs

    private static List<string> LocCsv(string? s) =>
        (s ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Location code -> name for one dealer (dbo.DealerLocations, the ERP-synced list; inactive ones too so old documents still resolve).</summary>
    private async Task<Dictionary<string, string>> LocationNamesAsync(Guid dealerId)
    {
        var rows = await _db.DealerLocations.AsNoTracking().Where(l => l.DealerId == dealerId)
            .Select(l => new { l.LocationCode, l.LocationName }).ToListAsync();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows)
            if (!string.IsNullOrWhiteSpace(r.LocationCode)) map[r.LocationCode.Trim()] = string.IsNullOrWhiteSpace(r.LocationName) ? r.LocationCode : r.LocationName!.Trim();
        return map;
    }

    /// <summary>A document's Location text may hold the code or the name, so a location filter matches both.</summary>
    private static List<string> LocFilterValues(List<string> codes, Dictionary<string, string> names)
    {
        var all = new List<string>(codes);
        foreach (var c in codes) if (names.TryGetValue(c, out var n)) all.Add(n);
        return all.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// 2026-11-26 ("fix location"): what the Location column shows. A saved value that is a location CODE is shown as "Name (CODE)"; a name is kept as is.
    /// When the document has no location of its own (it was often left blank) the linked job card's service location is used instead; "-" only if neither exists.
    /// </summary>
    private static string? ShowLocation(string? own, string? jcName, string? jcCode, Dictionary<string, string> names)
    {
        string? Pretty(string? v)
        {
            if (string.IsNullOrWhiteSpace(v)) return null;
            v = v.Trim();
            return names.TryGetValue(v, out var n) && !n.Equals(v, StringComparison.OrdinalIgnoreCase) ? $"{n} ({v})" : v;
        }
        return Pretty(own) ?? Pretty(jcName) ?? Pretty(jcCode);
    }

    /// <summary>2026-12-14: billStatus = "billed" (Status Billed) or "proforma" (Status Performa); anything else leaves the query unchanged.</summary>
    private static IQueryable<RepairBillDoc> ApplyBillStatus(IQueryable<RepairBillDoc> q, string? billStatus)
    {
        if (string.Equals(billStatus, "billed", StringComparison.OrdinalIgnoreCase)) return q.Where(r => r.Status == RepairBillDocStatus.Billed);
        if (string.Equals(billStatus, "proforma", StringComparison.OrdinalIgnoreCase)) return q.Where(r => r.Status == RepairBillDocStatus.Performa);
        return q;
    }

    private static object ToCounts(Counter c, int materialTransfers = 0, int repairBills = 0, int repairBillsBilled = 0, int repairBillsProforma = 0) => new
    {
        materialTransfers,
        repairBills,
        repairBillsBilled,
        repairBillsProforma,
        created = c.Created,
        open = c.Open,
        inProgress = c.InProgress,
        readyForDelivery = c.ReadyForDelivery,
        invoiced = c.Invoiced,
        closed = c.Closed,
        other = c.Other,
        notClosed = c.NotClosed,
    };

    private static RoleRow MakeRole(string role, int users, List<PersonRow> people) => new(
        role, users,
        people.Sum(p => p.Created), people.Sum(p => p.Open), people.Sum(p => p.InProgress),
        people.Sum(p => p.ReadyForDelivery), people.Sum(p => p.Invoiced), people.Sum(p => p.Closed), people.Sum(p => p.Other), people.Sum(p => p.NotClosed),
        people);

    // PascalCase record members serialize as camelCase JSON (same global naming policy every other
    // controller relies on) - matching web/src/lib/dealerRoleReportExport.ts exactly.
    private sealed record DealerStageRow(Guid DealerId, string DealerName, string? DealerCode, int Created, int Open, int InProgress, int ReadyForDelivery, int Invoiced, int Closed, int Other, int NotClosed, int MaterialTransfers, int RepairBills, int RepairBillsBilled = 0, int RepairBillsProforma = 0);
    private sealed record PersonRow(Guid? UserId, string Name, string? Designation, bool Active, int Created, int Open, int InProgress, int ReadyForDelivery, int Invoiced, int Closed, int Other, int NotClosed);
    private sealed record RoleRow(string Role, int Users, int Created, int Open, int InProgress, int ReadyForDelivery, int Invoiced, int Closed, int Other, int NotClosed, List<PersonRow> People);
    private sealed record DocItemRow(string? Code, string? Description, string? ItemType, decimal Qty, decimal Rate, decimal Amount);
    private sealed record DocRow(Guid Id, string Number, DateOnly Date, string Status, string? Party, string? RegNo, string? ChassisNo, string? Location, string? Type, string? JobNo, int ItemCount, decimal TotalAmount, string? PreparedBy, List<DocItemRow> Items);
    private sealed record DocLineRow(Guid DocId, string DocType, string DealerName, string? DealerCode, string? Location, string DocNumber, DateOnly DocDate, string DocStatus, string? DocSubType, string? PartyName,
        string? JobCardNo, string? RegNo, string? ChassisNo, string? Model, int LineNo, string ItemType, string ItemCode, string ItemDescription, string? Hsn, string? IssueType, decimal Qty, decimal? Mrp, decimal Rate,
        string? DiscountType, decimal? DiscountValue, decimal? Taxable, decimal? CgstPct, decimal? SgstPct, decimal? IgstPct, decimal? CgstAmt, decimal? SgstAmt, decimal? IgstAmt, decimal LineTotal,
        decimal DocTotal, decimal? BillDiscount, string? CreatedBy, DateTime CreatedAt, string? Technician, string? SerialNo, string? InsuranceCompany, string? Remarks)
    {
        /// <summary>2026-12-16: the linked job card's created time (UTC) - shown as "Job Card Created (IST)" next to the Job Card No in the Excel / PDF.</summary>
        public DateTime? JobCardCreatedAt { get; init; }
    }
    private sealed record JobListRow(Guid Id, string JobCardNumber, string DealerName, string? DealerCode, string? LocationCode, string? LocationName, DateTime CreatedAt, DateTime? ClosedAt, string Status, string? Stage, string Bucket, string CreatedBy, string Role, string? Designation, string? CustomerName, string? CustomerMobile, string? Model, string? RegNo, string? ChassisNo,
        string? BillNumber, string? BillStatus, decimal? PartsAmount, decimal? LabourAmount, decimal? TotalAmount, string? Parts, string? Labour);
    private sealed record BillSummary(string BillNumber, string BillStatus, decimal PartsAmount, decimal LabourAmount, decimal TotalAmount, string Parts, string Labour);
    private sealed record JobRow(Guid Id, string JobCardNumber, DateTime CreatedAt, string Status, string? Stage, string Bucket, DateTime? ClosedAt, Guid? CreatedById, string CreatedBy, string Role, string? RegNo, string? ChassisNo, string? CustomerName, string? Location);
}