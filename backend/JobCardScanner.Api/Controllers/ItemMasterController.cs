using System.Data;
using JobCardScanner.Api.Auth;
using JobCardScanner.Api.Data;
using JobCardScanner.Api.Models;
using JobCardScanner.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Data.SqlClient;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace JobCardScanner.Api.Controllers;

/// <summary>
/// "Item Master" sidebar page (2026-09-21: "add in sidebar option in Item master page fetch data
/// from C _ItemMaster table from baplfinal databse") - a read-only browse/search over BAPL's own
/// C_ItemMaster catalog (baplfinal, via BaplConnection - the same connection BaplDealerService's
/// dealer-import already reads C_CustomerMaster from). This is the same table Material Transfer/
/// Repair Bill's Rate/MRP/CGST/SGST/IGST calculation now sources its per-item Dealer Price and GST%
/// from (see BaplItemMasterRow's doc comment in BaplDealerService.cs) - this page is the
/// human-readable view of that same data, not a separate feature. Read-only: this app never writes
/// to baplfinal, same convention as every other BAPL-sourced integration in this codebase.
///
/// 2026-10-05 ("i want to create this table in our Jobcard Db, fetch data from baplfinal ... and show on
/// our UI from our C_ItemMaster and also in jobcard"): the page (and Job Card Part Suggestion - see
/// JobCardsController.PartsCatalog) now reads JobCardScannerDb's OWN dbo.C_ItemMaster - a copy of BAPL's table
/// created by sql/2026-10-05_create_c_itemmaster_table.sql and filled by POST /api/item-master/sync (below) -
/// instead of querying baplfinal live on every search. The two new endpoints:
///   POST /api/item-master/sync        - CorporateAdmin/SystemAdmin only: refresh the copy from baplfinal.
///   GET  /api/item-master/sync-status - when it was last synced and how many rows it holds (any staff).
/// 2026-10-06 ("fetch only ProductMainGroupId = 2" + role-wise visibility): the local table holds ONLY spare parts
/// (ProductMainGroupId = 2, copied by the sync). CorporateAdmin / SystemAdmin see all of them; every other role sees only the
/// ACTIVE (Status Y or NULL) parts whose ItemName does NOT start with A2 / B8 (discontinued models) - the rule lives in
/// LocalItemMasterService.SearchAsync, so this list, Material Transfer's item-code picker and Job Card Part Suggestion all
/// behave the same. by-codes below is deliberately NOT filtered: it only prices lines that are already on a bill.
/// GET /api/item-master/by-codes (Material Transfer / Repair Bill pricing) reads the local copy first and falls
/// back to baplfinal (IBaplDealerService) only until the first sync has run.
/// 2026-12-17: POST /api/item-master/internal (SystemAdmin only) adds an internal part typed in by the admin to
/// dbo.InternalItemMasters, which is independent of the BAPL sync (the table is created by a SQL script, not here).
/// </summary>
[ApiController]
[Route("api/item-master")]
[Authorize(Policy = Policies.ServiceAdvisorUp)]
public class ItemMasterController : ControllerBase
{
    private readonly IBaplDealerService _baplDealer;
    private readonly ILocalItemMasterService _localItemMaster;
    private readonly IPartUploadService _partUploads;
    private readonly ICurrentUserService _currentUser;
    private readonly ILogger<ItemMasterController> _logger;
    private readonly JobCardScannerDbContext _db;

    public ItemMasterController(
        IBaplDealerService baplDealer, ILocalItemMasterService localItemMaster, IPartUploadService partUploads,
        ICurrentUserService currentUser, ILogger<ItemMasterController> logger, JobCardScannerDbContext db)
    {
        _baplDealer = baplDealer;
        _localItemMaster = localItemMaster;
        _partUploads = partUploads;
        _currentUser = currentUser;
        _logger = logger;
        _db = db;
    }

    /// <summary>GET /api/item-master?q=...&amp;limit=... - the sidebar page's own browse/search list. q is
    /// optional (substring match on ItemCode/ItemName/DisplayName/HSNCode); omit for an unfiltered browse.
    ///
    /// 2026-10-05 ("why only 1000 records shown on ui" - the table holds 6,063): the fixed 1000-row cap is REMOVED.
    /// With no `limit` this returns EVERY matching row (the whole catalogue is ~6,000 rows, a few hundred KB of
    /// JSON); pass `limit=N` to cap it. Used by the Item Master page and by Material Transfer's Item Code picker
    /// (which preloads the catalogue), so both now see every item instead of just the first 1000 by name.
    ///
    /// 2026-10-06: `activeOnly=true` (sent by Material Transfer's Item Code picker) applies the "active + continuing" filter even for
    /// CorporateAdmin / SystemAdmin - those pages must never offer a deactivated or discontinued (A2 / B8) part. The Item Master page
    /// itself does not send it, so an admin still sees everything there.
    ///
    /// 2026-10-05: reads JobCardScannerDb's own C_ItemMaster copy (see this controller's doc comment), not
    /// baplfinal live. The response shape is unchanged, so the web page and the Android screen keep working
    /// as they are.
    ///
    /// 2026-09-25 ("in item master also qty bind in this page"): C_ItemMaster (baplfinal) itself
    /// has NO quantity/stock column at all - FACT, see BaplItemMasterRow's own doc comment, this
    /// table only carries Dlr_Price/GST%, never stock. The only quantity source in this codebase
    /// that isn't the live BAPLDMSvad connection (which the rest of this app's 2026-09-24 direction
    /// is moving away from - see JobCardsController.PartsCatalog's doc comment) is this dealer's own
    /// uploaded Part Upload data (PartUploads.BalQty) - the SAME source Part Suggestion's
    /// "(avail. X)" hint now uses. Summed across every location this dealer has uploaded stock for,
    /// since this page has no per-location filter UI. INTERPRETATION: a part with no "qty" value
    /// here means nothing has been uploaded for it yet, not necessarily "zero in stock"; a
    /// multi-workshop dealer's total here can overstate what's on the shelf at any one specific
    /// location - same disclosed trade-off as PartsCatalog's fallback.</summary>
    [HttpGet]
    public async Task<IActionResult> Search([FromQuery] string? q, [FromQuery] int? limit = null, [FromQuery] bool activeOnly = false)
    {
        IReadOnlyList<LocalItemMasterRow> items;
        try
        {
            items = await _localItemMaster.SearchAsync(q, limit ?? 0, HttpContext.RequestAborted, activeOnly: activeOnly);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Could not read the local Item Master (q: {Q})", q);
            return StatusCode(502, new { message = ex.Message });
        }

        Dictionary<string, decimal> qtyByCode = new(StringComparer.OrdinalIgnoreCase);
        if (_currentUser.DealerId.HasValue)
        {
            var uploads = await _partUploads.GetAsync(_currentUser.DealerId.Value, null, null, HttpContext.RequestAborted);
            foreach (var u in uploads)
                if (!string.IsNullOrWhiteSpace(u.PartNo) && u.BalQty.HasValue)
                    qtyByCode[u.PartNo] = (qtyByCode.TryGetValue(u.PartNo, out var existing) ? existing : 0m) + u.BalQty.Value;
        }

        // 2026-12-23: parts edited by hand (dbo.ItemMasterOverrides) are flagged so the page can show an "Edited" badge. Best-effort - a missing table just means none.
        var editedFields = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var exists = await _db.Database.SqlQueryRaw<int>("SELECT CASE WHEN OBJECT_ID(N'dbo.ItemMasterOverrides', N'U') IS NULL THEN 0 ELSE 1 END AS [Value]").SingleAsync(HttpContext.RequestAborted);
            if (exists == 1)
            {
                var rows = await _db.Database.SqlQueryRaw<ItemOverrideInfo>(@"SELECT [ItemCode] AS ItemCode, CONCAT_WS(', ',
                        CASE WHEN [ItemName] IS NOT NULL THEN 'Item Name' END, CASE WHEN [DisplayName] IS NOT NULL THEN 'Display Name' END, CASE WHEN [HsnCode] IS NOT NULL THEN 'HSN' END,
                        CASE WHEN [DlrPrice] IS NOT NULL THEN 'Dealer Price' END, CASE WHEN [Sgst] IS NOT NULL THEN 'SGST' END, CASE WHEN [Cgst] IS NOT NULL THEN 'CGST' END,
                        CASE WHEN [Igst] IS NOT NULL THEN 'IGST' END, CASE WHEN [ItemType] IS NOT NULL THEN 'Type' END, CASE WHEN [Status] IS NOT NULL THEN 'Status' END) AS Fields
                    FROM [dbo].[ItemMasterOverrides]").ToListAsync(HttpContext.RequestAborted);
                foreach (var r in rows) editedFields[r.ItemCode] = r.Fields;
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not read dbo.ItemMasterOverrides."); }

        return Ok(items.Select(i => new
        {
            edited = editedFields.ContainsKey(i.ItemCode),
            editedFields = editedFields.TryGetValue(i.ItemCode, out var ef) ? ef : null,
            itemCode = i.ItemCode,
            itemName = i.ItemName,
            displayName = i.DisplayName,
            hsnCode = i.HsnCode,
            dlrPrice = i.DlrPrice,
            sgst = i.Sgst,
            cgst = i.Cgst,
            igst = i.Igst,
            itemType = i.ItemType,
            status = i.Status,
            qty = qtyByCode.TryGetValue(i.ItemCode, out var qty) ? (decimal?)qty : null,
        }));
    }

    /// <summary>GET /api/item-master/sync-status - whether the local C_ItemMaster table exists, how many rows it
    /// holds and when it was last copied from baplfinal (UTC). The Item Master page shows this under its title.</summary>
    [HttpGet("sync-status")]
    public async Task<IActionResult> SyncStatus()
    {
        var status = await _localItemMaster.GetStatusAsync(HttpContext.RequestAborted);
        return Ok(new { tableExists = status.TableExists, rows = status.Rows, lastSyncedAt = status.LastSyncedAt });
    }

    /// <summary>POST /api/item-master/internal - adds one internal spare part typed in by a SystemAdmin.
    /// Stored in dbo.InternalItemMasters, which a BAPL sync never touches. 400 on bad input, 409 if the
    /// item code already exists (in the internal table or in the synced C_ItemMaster).</summary>
    [HttpPost("internal")]
    [Authorize(Policy = Policies.CorporateAdminUp)]
    public async Task<IActionResult> AddInternal([FromBody] AddInternalItemRequest req)
    {
        if (_currentUser.Role.ToString() != "SystemAdmin")
            return Forbid();

        var code = (req.ItemCode ?? "").Trim();
        var name = (req.ItemName ?? "").Trim();
        var display = string.IsNullOrWhiteSpace(req.DisplayName) ? name : req.DisplayName.Trim();
        var hsn = string.IsNullOrWhiteSpace(req.HsnCode) ? null : req.HsnCode.Trim();
        var type = string.IsNullOrWhiteSpace(req.ItemType) ? "Internal" : req.ItemType.Trim();
        var status = string.Equals(req.Status?.Trim(), "N", StringComparison.OrdinalIgnoreCase) ? "N" : "Y";

        if (code.Length == 0) return BadRequest(new { message = "Item Code is required." });
        if (name.Length == 0) return BadRequest(new { message = "Item Name is required." });
        if (code.Length > 60) return BadRequest(new { message = "Item Code can be at most 60 characters." });
        if (name.Length > 300 || display.Length > 300) return BadRequest(new { message = "Item Name / Display Name can be at most 300 characters." });
        if (hsn is { Length: > 30 }) return BadRequest(new { message = "HSN Code can be at most 30 characters." });
        if (type.Length > 100) return BadRequest(new { message = "Type can be at most 100 characters." });
        if (req.DlrPrice < 0) return BadRequest(new { message = "Dealer Price cannot be negative." });
        if (req.Sgst is < 0 or > 100 || req.Cgst is < 0 or > 100 || req.Igst is < 0 or > 100)
            return BadRequest(new { message = "SGST / CGST / IGST must be between 0 and 100." });

        // Duplicate check: the internal table first, then the synced BAPL copy (so an internal code never shadows a real part).
        if (await _db.InternalItemMasters.AnyAsync(x => x.ItemCode == code, HttpContext.RequestAborted))
            return Conflict(new { message = $"Item Code {code} already exists in the internal items." });

        try
        {
            var existing = await _localItemMaster.GetByCodesAsync(new[] { code }, HttpContext.RequestAborted);
            if (existing is not null && existing.Count > 0)
                return Conflict(new { message = $"Item Code {code} already exists in the Item Master." });
        }
        catch (Exception ex)
        {
            // Table missing / never synced: nothing to clash with, so carry on.
            _logger.LogWarning(ex, "Could not check C_ItemMaster for duplicate code {Code}", code);
        }

        _db.InternalItemMasters.Add(new InternalItemMaster
        {
            ItemCode = code,
            ItemName = name,
            DisplayName = display,
            HsnCode = hsn,
            DlrPrice = req.DlrPrice,
            Sgst = req.Sgst,
            Cgst = req.Cgst,
            Igst = req.Igst,
            ItemType = type,
            Status = status,
        });
        await _db.SaveChangesAsync(HttpContext.RequestAborted);

        return Ok(new { itemCode = code, itemName = name });
    }

    /// <summary>
    /// PUT /api/item-master/{itemCode} - 2026-12-23 ("add Edit for SystemAdmin and CorporateAdmin; a field edited here must not be changed by the BAPL sync; ask for confirmation"):
    /// edits one part in JobCardScannerDb. Only the fields whose value actually changed are written: they are saved on the part's own dbo.C_ItemMaster row AND remembered in
    /// dbo.ItemMasterOverrides (a value only for those fields), which "Sync from BAPL" re-applies after every copy - so an edited field is never overwritten, while every field
    /// that was NOT edited keeps following BAPL. A part added as an internal item is edited in place (a sync never touches it). The body must carry confirm = true (the page asks first).
    /// The part is also queued for Zoho as an item update (best-effort). 400 bad input / nothing changed, 404 unknown part, 409 when the overrides table has not been created yet.
    /// </summary>
    [HttpPut("{itemCode}")]
    [Authorize(Policy = Policies.CorporateAdminUp)]
    public async Task<IActionResult> Edit(string itemCode, [FromBody] EditItemRequest req)
    {
        if (_currentUser.Role is not (StaffRole.CorporateAdmin or StaffRole.SystemAdmin)) return Forbid();
        if (req.Confirm != true) return BadRequest(new { message = "Please confirm the change before it is saved." });
        var ct = HttpContext.RequestAborted;

        var code = (itemCode ?? "").Trim();
        var name = (req.ItemName ?? "").Trim();
        var display = (req.DisplayName ?? "").Trim();
        var hsn = (req.HsnCode ?? "").Trim();
        var type = (req.ItemType ?? "").Trim();
        var status = string.Equals(req.Status?.Trim(), "N", StringComparison.OrdinalIgnoreCase) ? "N" : "Y";
        if (code.Length == 0) return BadRequest(new { message = "Item Code is required." });
        if (name.Length == 0) return BadRequest(new { message = "Item Name is required." });
        if (name.Length > 300 || display.Length > 300) return BadRequest(new { message = "Item Name / Display Name can be at most 300 characters." });
        if (hsn.Length > 30) return BadRequest(new { message = "HSN Code can be at most 30 characters." });
        if (type.Length > 100) return BadRequest(new { message = "Type can be at most 100 characters." });
        if (req.DlrPrice < 0) return BadRequest(new { message = "Dealer Price cannot be negative." });
        if (req.Sgst is < 0 or > 100 || req.Cgst is < 0 or > 100 || req.Igst is < 0 or > 100)
            return BadRequest(new { message = "SGST / CGST / IGST must be between 0 and 100." });

        // The part as stored now: an internal item, or a row of the synced C_ItemMaster copy.
        var internalRow = await _db.InternalItemMasters.FirstOrDefaultAsync(x => x.ItemCode == code, ct);
        string curName, curDisplay, curHsn, curType, curStatus; decimal curPrice, curSgst, curCgst, curIgst; string storedCode = code;
        if (internalRow is not null)
        {
            (curName, curDisplay, curHsn, curType, curStatus) = (internalRow.ItemName.Trim(), (internalRow.DisplayName ?? "").Trim(), (internalRow.HsnCode ?? "").Trim(), (internalRow.ItemType ?? "").Trim(), (internalRow.Status ?? "Y").Trim());
            (curPrice, curSgst, curCgst, curIgst) = (internalRow.DlrPrice, internalRow.Sgst, internalRow.Cgst, internalRow.Igst);
        }
        else
        {
            IReadOnlyDictionary<string, LocalItemMasterRow>? found;
            try { found = await _localItemMaster.GetByCodesAsync(new[] { code }, ct); }
            catch (Exception ex) { _logger.LogWarning(ex, "Could not read C_ItemMaster for edit of {Code}", code); return StatusCode(502, new { message = "Could not read the Item Master." }); }
            if (found is null || !found.TryGetValue(code, out var row)) return NotFound(new { message = $"Item Code {code} was not found in the Item Master." });
            storedCode = row.ItemCode;
            (curName, curDisplay, curHsn, curType) = ((row.ItemName ?? "").Trim(), (row.DisplayName ?? "").Trim(), (row.HsnCode ?? "").Trim(), (row.ItemType ?? "").Trim());
            curStatus = string.IsNullOrWhiteSpace(row.Status) ? "Y" : row.Status.Trim().ToUpperInvariant();
            (curPrice, curSgst, curCgst, curIgst) = (row.DlrPrice, row.Sgst, row.Cgst, row.Igst);
        }

        // Which fields really changed: label, C_ItemMaster column, overrides column, new value, SQL type.
        var changed = new List<(string Label, string Col, string OvCol, object Val, SqlDbType Type, int Size)>();
        if (!string.Equals(curName, name, StringComparison.Ordinal)) changed.Add(("Item Name", "ItemName", "ItemName", name, SqlDbType.NVarChar, 300));
        if (!string.Equals(curDisplay, display, StringComparison.Ordinal)) changed.Add(("Display Name", "DisplayName", "DisplayName", display, SqlDbType.NVarChar, 300));
        if (!string.Equals(curHsn, hsn, StringComparison.Ordinal)) changed.Add(("HSN", "HSNCode", "HsnCode", hsn, SqlDbType.NVarChar, 30));
        if (curPrice != req.DlrPrice) changed.Add(("Dealer Price", "Dlr_Price", "DlrPrice", req.DlrPrice, SqlDbType.Decimal, 0));
        if (curSgst != req.Sgst) changed.Add(("SGST", "SGST", "Sgst", req.Sgst, SqlDbType.Decimal, 0));
        if (curCgst != req.Cgst) changed.Add(("CGST", "CGST", "Cgst", req.Cgst, SqlDbType.Decimal, 0));
        if (curIgst != req.Igst) changed.Add(("IGST", "IGST", "Igst", req.Igst, SqlDbType.Decimal, 0));
        if (!string.Equals(curType, type, StringComparison.Ordinal)) changed.Add(("Type", "Item_Type", "ItemType", type, SqlDbType.NVarChar, 100));
        if (!string.Equals(curStatus, status, StringComparison.Ordinal)) changed.Add(("Status", "Status", "Status", status, SqlDbType.VarChar, 1));
        if (changed.Count == 0) return BadRequest(new { message = "Nothing was changed." });

        var by = _currentUser.Email ?? _currentUser.UserName ?? "unknown";
        if (internalRow is not null)
        {
            internalRow.ItemName = name; internalRow.DisplayName = display.Length == 0 ? name : display; internalRow.HsnCode = hsn.Length == 0 ? null : hsn;
            internalRow.DlrPrice = req.DlrPrice; internalRow.Sgst = req.Sgst; internalRow.Cgst = req.Cgst; internalRow.Igst = req.Igst;
            internalRow.ItemType = type.Length == 0 ? null : type; internalRow.Status = status;
            await _db.SaveChangesAsync(ct);
        }
        else
        {
            var ps = new List<object> { new SqlParameter("@code", SqlDbType.NVarChar, 60) { Value = storedCode }, new SqlParameter("@by", SqlDbType.NVarChar, 200) { Value = by } };
            for (var i = 0; i < changed.Count; i++)
            {
                var c = changed[i];
                var prm = new SqlParameter($"@p{i}", c.Type) { Value = c.Val };
                if (c.Type == SqlDbType.Decimal) { prm.Precision = 18; prm.Scale = 4; } else prm.Size = c.Size;
                ps.Add(prm);
            }
            var setOv = string.Join(", ", changed.Select((c, i) => $"[{c.OvCol}] = @p{i}"));
            var insCols = string.Join(", ", changed.Select(c => $"[{c.OvCol}]"));
            var insVals = string.Join(", ", changed.Select((_, i) => $"@p{i}"));
            var setMain = string.Join(", ", changed.Select((c, i) => $"[{c.Col}] = @p{i}"));
            var sql = $@"
                UPDATE [dbo].[ItemMasterOverrides] SET {setOv}, [EditedBy] = @by, [EditedAt] = SYSUTCDATETIME() WHERE [ItemCode] = @code;
                IF @@ROWCOUNT = 0 INSERT INTO [dbo].[ItemMasterOverrides] ([ItemCode], {insCols}, [EditedBy], [EditedAt]) VALUES (@code, {insVals}, @by, SYSUTCDATETIME());
                UPDATE [dbo].[C_ItemMaster] SET {setMain}, [ModifiedOn] = GETUTCDATE() WHERE [ItemCode] = @code;";
            try
            {
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                await _db.Database.ExecuteSqlRawAsync(sql, ps.ToArray());
                await tx.CommitAsync(ct);
            }
            catch (Exception ex) when (ex.GetBaseException() is SqlException { Number: 208 })
            {
                return Conflict(new { message = "The edit table has not been created yet - run sql/2026-12-23_item_master_overrides.sql on JobCardScannerDb, then try again." });
            }
        }

        // Tell Zoho about the change (an item update). Best-effort: a problem here never fails the edit.
        try
        {
            ZohoPushStore.Configure(HttpContext.RequestServices.GetRequiredService<IConfiguration>());
            await ZohoPushStore.EnqueueItemsAsync(_db, DateTime.UtcNow.AddMinutes(-1), ct, new[] { storedCode });
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning(ex, "Zoho push: could not queue the edited item {Code}.", storedCode); }

        _logger.LogInformation("Item Master edit: {Code} by {By} - {Fields}", storedCode, by, string.Join(", ", changed.Select(c => c.Label)));
        return Ok(new { itemCode = storedCode, changed = changed.Select(c => c.Label).ToArray(), keptOnSync = internalRow is null });
    }

    /// <summary>GET /api/item-master/last-sync - what the latest sync (since the API last started) added / changed, or 204 when none yet.</summary>
    [HttpGet("last-sync")]
    [Authorize(Policy = Policies.CorporateAdminUp)]
    public IActionResult LastSync()
    {
        var r = LocalItemMasterService.LastResult;
        if (r is null) return NoContent();
        return Ok(new
        {
            rows = r.Rows, seconds = r.Seconds, syncedAt = r.SyncedAt,
            addedCount = r.AddedCount, changedPartCount = r.ChangedPartCount, removedCount = r.RemovedCount, firstSync = r.FirstSync,
            added = r.Added ?? Array.Empty<ItemMasterAddedPart>(), changes = r.Changes ?? Array.Empty<ItemMasterChange>(),
        });
    }

    /// <summary>
    /// POST /api/item-master/sync - copies BAPL's C_ItemMaster (baplfinal) into JobCardScannerDb's own
    /// dbo.C_ItemMaster, replacing what was there (all-or-nothing - see LocalItemMasterService.SyncFromBaplAsync).
    /// CorporateAdmin / SystemAdmin only: it replaces a catalogue every dealer searches, and it is a long-ish
    /// call (a few seconds to a minute depending on the row count). 409 if a sync is already running, 502 if
    /// baplfinal or the local table can't be reached (the message says which).
    /// </summary>
    [HttpPost("sync")]
    [Authorize(Policy = Policies.CorporateAdminUp)]
    public async Task<IActionResult> Sync()
    {
        try
        {
            var before = await _localItemMaster.GetStatusAsync(HttpContext.RequestAborted);
            var result = await _localItemMaster.SyncFromBaplAsync(HttpContext.RequestAborted);
            // 2026-10-14 (push to Zoho): queue the continuing items this sync created or changed (item.created / item.updated); best-effort, never fails the sync.
            ZohoPushStore.Configure(HttpContext.RequestServices.GetRequiredService<IConfiguration>());
            await ZohoPushStore.TryEnqueueItemChangesAsync(HttpContext.RequestServices.GetRequiredService<JobCardScannerDbContext>(), before.TableExists ? before.LastSyncedAt : null, _logger, HttpContext.RequestAborted);
            return Ok(new
            {
                rows = result.Rows, seconds = result.Seconds, syncedAt = result.SyncedAt,
                addedCount = result.AddedCount, changedPartCount = result.ChangedPartCount, removedCount = result.RemovedCount, firstSync = result.FirstSync, manualEditsKept = result.ManualEditsKept,
                added = result.Added ?? Array.Empty<ItemMasterAddedPart>(), changes = result.Changes ?? Array.Empty<ItemMasterChange>(),
            });
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("already running", StringComparison.OrdinalIgnoreCase))
        {
            return Conflict(new { message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Item Master sync failed.");
            return StatusCode(502, new { message = ex.Message });
        }
    }

    /// <summary>
    /// GET /api/item-master/by-codes?codes=CODE1,CODE2,... - bulk lookup by exact ItemCode, for
    /// Material Transfer/Repair Bill's part picker to enrich whatever it already has loaded (live
    /// DMS stock rows AND Part Upload rows alike) with this table's Dlr_Price/SGST/CGST/IGST - see
    /// GetItemMasterByCodesAsync's doc comment. Always 200 (even on a connection/schema failure -
    /// this is a best-effort enrichment call, never something that should block a part picker that
    /// otherwise already works); a code with no C_ItemMaster match, or every code on a failure, is
    /// simply absent from the result array rather than erroring.
    ///
    /// 2026-10-05 (now that BaplDealerService.cs is in front of me): reads JobCardScannerDb's own C_ItemMaster copy
    /// first - the JSON is identical (LocalItemMasterRow has the same property names as BaplItemMasterRow). Only
    /// when the local table is missing / has never been synced does it fall back to the old live read of baplfinal,
    /// so Material Transfer / Repair Bill keep pricing correctly before the first sync.
    /// </summary>
    [HttpGet("by-codes")]
    public async Task<IActionResult> ByCodes([FromQuery] string? codes)
    {
        var codeList = (codes ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        try
        {
            var local = await _localItemMaster.GetByCodesAsync(codeList, HttpContext.RequestAborted);
            if (local is not null) return Ok(local.Values);
        }
        catch (Exception ex)
        {
            // Best-effort enrichment (see above): a problem with the local copy must never break the part picker.
            _logger.LogWarning(ex, "Local Item Master by-codes lookup failed - falling back to baplfinal.");
        }
        var byCode = await _baplDealer.GetItemMasterByCodesAsync(codeList, HttpContext.RequestAborted);
        return Ok(byCode.Values);
    }
}

/// <summary>Body of PUT /api/item-master/{itemCode}. Every field is sent (the page pre-fills the current values); only the ones that differ are saved. Confirm must be true.</summary>
public class EditItemRequest
{
    public string? ItemName { get; set; }
    public string? DisplayName { get; set; }
    public string? HsnCode { get; set; }
    public decimal DlrPrice { get; set; }
    public decimal Sgst { get; set; }
    public decimal Cgst { get; set; }
    public decimal Igst { get; set; }
    public string? ItemType { get; set; }
    public string? Status { get; set; }
    public bool? Confirm { get; set; }
}

/// <summary>One row of the "which fields were edited by hand" query used by the Item Master list.</summary>
public class ItemOverrideInfo
{
    public string ItemCode { get; set; } = "";
    public string? Fields { get; set; }
}

/// <summary>Body of POST /api/item-master/internal. Only ItemCode and ItemName are required.</summary>
public class AddInternalItemRequest
{
    public string? ItemCode { get; set; }
    public string? ItemName { get; set; }
    public string? DisplayName { get; set; }
    public string? HsnCode { get; set; }
    public decimal DlrPrice { get; set; }
    public decimal Sgst { get; set; }
    public decimal Cgst { get; set; }
    public decimal Igst { get; set; }
    public string? ItemType { get; set; }
    public string? Status { get; set; }
}