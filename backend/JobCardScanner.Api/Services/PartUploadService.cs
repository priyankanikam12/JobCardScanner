using ClosedXML.Excel;
using JobCardScanner.Api.Data;
using JobCardScanner.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace JobCardScanner.Api.Services;

// =====================================================================================
// 2026-09-21 "Part Upload" tab - see Models/PartUploads.cs's doc comment for the confirmed Excel
// column layout, why this writes to JobCardScannerDb (not DMS), and why Location+Date are now
// required inputs on the upload form itself (2026-09-21 correction) rather than parsed from the
// file. Column-detection/parsing helpers below mirror LabourMasterImportService.cs's own
// (case/space/punctuation-insensitive header match, raw-numeric-first cell reads) for the same
// reasons documented there, adapted from raw ADO.NET to EF Core since this table lives in
// JobCardScannerDb, where every other *Docs table already has a DbContext.
//
// 2026-09-29 (SECTION 158, "still parts-upload in that that location data not shown ... no
// worries to upload from that login if any login uploaded data shown that linked location"):
// GetAsync gained `allowedLocations` - see its own doc comment below for the fix. Everything else
// in this file is unchanged from what you pasted.
// =====================================================================================

public record PartUploadImportResult(int TotalDataRows, int Inserted, int Updated, int Unchanged, int SkippedBlank, IReadOnlyList<string> Warnings, int SkippedExisting = 0);

/// <summary>Editable fields for one uploaded part row (the grid's own Edit button) - matches the
/// columns actually shown in the grid (Part No/Location/Report Date/upload metadata are not
/// editable here: Part No and Location are the row's identity, Report Date and upload metadata
/// are provenance, not part data).</summary>
public record PartUploadUpdate(
    string? Description, decimal? BalQty, decimal? BalAmnt, decimal? BillPrice,
    decimal? QtyReqd, decimal? MinOrder, string? HsnSacCode, string? GroupName, string? ItemType);

public interface IPartUploadService
{
    Task<IReadOnlyList<PartUpload>> GetAsync(Guid dealerId, string? locationCode, string? search, CancellationToken ct = default, IReadOnlyList<string>? allowedLocations = null, DateOnly? dateFrom = null, DateOnly? dateTo = null);
    Task<PartUploadImportResult> ImportAsync(Stream excelStream, Guid dealerId, string locationCode, DateOnly reportDate, string fileName, string? actor, CancellationToken ct = default, bool newPartsOnly = false, bool dryRun = false, bool addToStock = false);
    Task<PartUpload?> UpdateAsync(Guid id, Guid dealerId, PartUploadUpdate update, CancellationToken ct = default, string? actor = null);
    Task<bool> DeleteAsync(Guid id, Guid dealerId, CancellationToken ct = default, string? actor = null);
}

public class PartUploadService : IPartUploadService
{
    private readonly JobCardScannerDbContext _db;

    public PartUploadService(JobCardScannerDbContext db)
    {
        _db = db;
    }

    /// <summary>
    /// 2026-09-29 (SECTION 158, "still parts-upload in that that location data not shown ... if
    /// any login uploaded data shown that linked location"): new optional `allowedLocations` -
    /// same "Work Area" (WorkLocationCodes) scoping JobCardsController.List already applies to Job
    /// Cards ("a user assigned to specific DMS workshop locations only sees job cards opened at
    /// one of THEIR locations" - that controller's own doc comment, and this mirrors it exactly:
    /// null/empty = unrestricted, a no-op for every login before this feature shipped or for a
    /// role like DealerAdmin whose own WorkLocationCodes is empty by convention). Applied ON TOP
    /// OF (not instead of) the existing `locationCode` single-location filter param - so a
    /// Supervisor whose own Work Area is, say, ["CUS0288W1"] can still narrow further to that one
    /// location via the page's own Location dropdown (locationCode), but can no longer pass or be
    /// served a DIFFERENT location's rows even by clearing that dropdown, the same way
    /// WorkLocationCodes already can't be bypassed on the Job Cards list.
    ///
    /// 2026-09-29 CORRECTED - your real compile error (CS1503, JobCardsController.cs line 175,
    /// "cannot convert from CancellationToken to IReadOnlyList&lt;string&gt;?"): I'd first added
    /// `allowedLocations` as the 4th parameter, BEFORE `ct` - I didn't know it at the time, but
    /// JobCardsController.cs already had its own EXISTING call to this exact method
    /// (`_partUploads.GetAsync(dealerId, locationCode, null, HttpContext.RequestAborted)`, a plain
    /// 4-positional-argument call, for its own Parts Catalog "Available Qty" computation), and
    /// inserting a new parameter in the middle shifted its 4th argument (a CancellationToken) into
    /// what was now the `allowedLocations` slot. FIXED by moving `allowedLocations` to the END of
    /// the parameter list instead (after `ct`) - the old 4-argument call now binds exactly as it
    /// did before (ct as argument 4, allowedLocations simply omitted/defaulted to null), so
    /// JobCardsController.cs did NOT need to change at all. That call site doesn't need this new
    /// parameter anyway - it already does its own equivalent WorkLocationCodes filtering in-memory
    /// right after calling GetAsync (see its own `isLocationRestricted` block), so leaving
    /// `allowedLocations` null there is correct, not a regression.
    ///
    /// 2026-10-03 ("in part upload also add date filter"): new optional `dateFrom`/`dateTo`,
    /// added at the END of the parameter list (after `allowedLocations`) for the same reason that
    /// parameter was placed there - JobCardsController.cs's own existing 4-positional-argument call
    /// to this method (`_partUploads.GetAsync(dealerId, locationCode, null, HttpContext.
    /// RequestAborted)`) keeps binding exactly as it did before; both new parameters simply default
    /// to null there, unchanged behaviour. Filters on PartUpload.ReportDate (the "as of" date
    /// picked on the upload form), inclusive on both ends, same >=/<= convention every other
    /// Date From/To filter in this codebase uses (RepairBillDocsController.Combined, etc).
    /// </summary>
    public async Task<IReadOnlyList<PartUpload>> GetAsync(Guid dealerId, string? locationCode, string? search, CancellationToken ct = default, IReadOnlyList<string>? allowedLocations = null, DateOnly? dateFrom = null, DateOnly? dateTo = null)
    {
        var query = _db.PartUploads.AsNoTracking().Where(p => p.DealerId == dealerId);
        if (!string.IsNullOrWhiteSpace(locationCode))
            query = query.Where(p => p.LocationCode == locationCode.Trim());
        // 2026-09-29 (SECTION 158) - see this method's own doc comment above. PartUpload.LocationCode
        // is a required, non-nullable column (unlike JobCard.BaplServiceLocationCode, which can be
        // null), so no null-guard is needed before Contains() the way JobCardsController's own
        // WorkLocationCodes filter needs one.
        if (allowedLocations is { Count: > 0 })
        {
            var allowedLocationsList = allowedLocations.ToList(); // EF Core translates List<T>.Contains to SQL IN (...) reliably; IReadOnlyList<T> is not guaranteed to
            query = query.Where(p => allowedLocationsList.Contains(p.LocationCode));
        }
        if (dateFrom is not null) query = query.Where(p => p.ReportDate >= dateFrom);
        if (dateTo is not null) query = query.Where(p => p.ReportDate <= dateTo);
        if (!string.IsNullOrWhiteSpace(search))
        {
            // 2026-12-01 ("the exact Part No does not search"): the typed text used to have to be ONE exact substring, so a Part No stored with a double space, a
            // non-breaking space or a trailing blank never matched the text typed / copied from the screen (the screen collapses spaces). Now every WORD typed must appear
            // somewhere in the Part No, Description or HSN (any order, any spacing) - typing the whole Part No finds it, and so does "3.00-10 energy".
            foreach (var word in search.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                var w = word;
                query = query.Where(p => p.PartNo.Contains(w) || (p.Description != null && p.Description.Contains(w)) || (p.HsnSacCode != null && p.HsnSacCode.Contains(w)));
            }
        }
        var rows = await query.OrderBy(p => p.PartNo).Take(2000).ToListAsync(ct);
        if (rows.Count > 0) await AttachMtTransferQtyAsync(rows, dealerId, ct);
        return rows;
    }

    /// <summary>2026-09-22 ("after Bal Qty column add MT Transfer Qty column for maintaining how
    /// much qty was transfered"): populates PartUpload.MtTransferQty (a computed, [NotMapped]
    /// field - see its own doc comment in Models/PartUploads.cs for the exact match key and why
    /// Cancelled transfer docs are deliberately included in the sum) for a page of already-loaded
    /// rows. Grouped in one query rather than per-row to avoid an N+1 for a 2000-row page.</summary>
    private async Task AttachMtTransferQtyAsync(IReadOnlyList<PartUpload> rows, Guid dealerId, CancellationToken ct)
    {
        var partNos = rows.Select(r => r.PartNo).Distinct().ToList();
        var items = await _db.MaterialTransferDocItems.AsNoTracking()
            .Where(i => i.MaterialTransferDoc!.DealerId == dealerId && partNos.Contains(i.ItemCode))
            .Select(i => new { i.ItemCode, i.MaterialTransferDoc!.Location, i.Qty })
            .ToListAsync(ct);

        // Same match key as MaterialTransferDocsController.Create's own partUploadCache lookup
        // (ItemCode == PartNo, doc.Location == LocationCode, raw string equality - no
        // trim/case-fold, matching that existing lookup exactly so the two stay consistent).
        var totals = items
            .GroupBy(i => (i.ItemCode, Location: i.Location ?? string.Empty))
            .ToDictionary(g => g.Key, g => (decimal)g.Sum(i => i.Qty));

        foreach (var row in rows)
            row.MtTransferQty = totals.TryGetValue((row.PartNo, row.LocationCode), out var qty) ? qty : 0m;
    }

    public async Task<PartUpload?> UpdateAsync(Guid id, Guid dealerId, PartUploadUpdate u, CancellationToken ct = default, string? actor = null)
    {
        var row = await _db.PartUploads.FirstOrDefaultAsync(p => p.Id == id && p.DealerId == dealerId, ct);
        if (row is null) return null;
        var balBefore = row.BalQty;   // 2026-12-03 stock history
        row.Description = u.Description;
        // 2026-12-12: Bal Qty edited but Bal Amount left as it was -> Bal Amount follows (new qty x the row's unit amount, or the Bill Price when it had no amount). Bal Amount typed by hand is kept as typed.
        var amntBefore = row.BalAmnt;
        var unit = (row.BalQty ?? 0m) > 0m && (row.BalAmnt ?? 0m) > 0m ? row.BalAmnt!.Value / row.BalQty!.Value
                 : (u.BillPrice ?? row.BillPrice ?? 0m) > 0m ? (u.BillPrice ?? row.BillPrice)!.Value : (decimal?)null;
        row.BalQty = u.BalQty;
        row.BalAmnt = u.BalAmnt == amntBefore && u.BalQty != balBefore && unit.HasValue && u.BalQty.HasValue
            ? decimal.Round(u.BalQty.Value * unit.Value, 2) : u.BalAmnt;
        row.BillPrice = u.BillPrice;
        row.QtyReqd = u.QtyReqd;
        row.MinOrder = u.MinOrder;
        row.HsnSacCode = u.HsnSacCode;
        row.GroupName = u.GroupName;
        row.ItemType = u.ItemType;
        row.UpdatedAt = DateTime.UtcNow;
        await PartStockHistory.RecordAsync(_db, dealerId, row.LocationCode, row.PartNo, balBefore, row.BalQty, "Edit", actor, "Stock Report page", ct);
        await _db.SaveChangesAsync(ct);
        return row;
    }

    public async Task<bool> DeleteAsync(Guid id, Guid dealerId, CancellationToken ct = default, string? actor = null)
    {
        var row = await _db.PartUploads.FirstOrDefaultAsync(p => p.Id == id && p.DealerId == dealerId, ct);
        if (row is null) return false;
        await PartStockHistory.RecordAsync(_db, dealerId, row.LocationCode, row.PartNo, row.BalQty, 0m, "Deleted", actor, "Stock Report page", ct);
        _db.PartUploads.Remove(row);
        await _db.SaveChangesAsync(ct);
        return true;
    }

    // ---------------------------------------------------------------------------------
    // Excel parsing helpers (same forgiving approach as LabourMasterImportService.cs)
    // ---------------------------------------------------------------------------------

    private static string Normalize(string s) => s.Trim().ToLowerInvariant().Replace(".", "").Replace("_", " ").Replace("  ", " ");

    private static Dictionary<string, int> BuildHeaderMap(IXLWorksheet ws)
    {
        var map = new Dictionary<string, int>();
        var lastCol = ws.LastColumnUsed()?.ColumnNumber() ?? 0;
        for (var c = 1; c <= lastCol; c++)
        {
            var h = Normalize(ws.Cell(1, c).GetString());
            if (!string.IsNullOrEmpty(h) && !map.ContainsKey(h)) map[h] = c;
        }
        return map;
    }

    private static int FindCol(Dictionary<string, int> headerMap, params string[] candidates)
    {
        foreach (var c in candidates)
            if (headerMap.TryGetValue(Normalize(c), out var col)) return col;
        return -1;
    }

    private static string? CellText(IXLWorksheet ws, int row, int col) =>
        col < 1 ? null : (ws.Cell(row, col).GetString() is { Length: > 0 } s ? s.Trim() : null);

    private static decimal? CellDecimal(IXLWorksheet ws, int row, int col)
    {
        if (col < 1) return null;
        var cell = ws.Cell(row, col);
        if (cell.IsEmpty()) return null;
        if (cell.DataType == XLDataType.Number) return (decimal)cell.GetDouble();
        var s = cell.GetString().Trim().TrimEnd('%');
        return s.Length > 0 && decimal.TryParse(s, out var d) ? d : null;
    }

    /// <summary>One data row of the Excel as read, before repeated Part_No rows are merged (see ImportAsync).</summary>
    private sealed class ParsedPartRow
    {
        public int Row; public string PartNo = default!; public string? Desc;
        public decimal? OpenBal, Purchase, Receipt, PPurChln, Total, Sale, BrIss, MtrlIss, StAdj, PartsChln, PurReturn, SaleReturn, SaleChln, BalQty, BalAmnt, QtyReqd, MinOrder, BillPrice;
        public string? Hsn, Group, ItemType;
        public ParsedPartRow Clone() => (ParsedPartRow)MemberwiseClone();
    }

    public async Task<PartUploadImportResult> ImportAsync(Stream excelStream, Guid dealerId, string locationCode, DateOnly reportDate, string fileName, string? actor, CancellationToken ct = default, bool newPartsOnly = false, bool dryRun = false, bool addToStock = false)
    {
        locationCode = locationCode.Trim();
        using var workbook = new XLWorkbook(excelStream);
        var ws = workbook.Worksheets.First();
        var headerMap = BuildHeaderMap(ws);

        var colPartNo = FindCol(headerMap, "Part_No", "Part No", "PartNo");
        var colDesc = FindCol(headerMap, "Description");
        var colOpenBal = FindCol(headerMap, "OpenBal");
        var colPurchase = FindCol(headerMap, "Purchase");
        var colReceipt = FindCol(headerMap, "Receipt");
        var colPPurChln = FindCol(headerMap, "PPurChln");
        var colTotal = FindCol(headerMap, "Total");
        var colSale = FindCol(headerMap, "Sale");
        var colBrIss = FindCol(headerMap, "BrIss");
        var colMtrlIss = FindCol(headerMap, "MtrlIss");
        var colStAdj = FindCol(headerMap, "StAdj");
        var colPartsChln = FindCol(headerMap, "PartsChln");
        var colPurReturn = FindCol(headerMap, "PurReturn");
        var colSaleReturn = FindCol(headerMap, "SaleReturn");
        var colSaleChln = FindCol(headerMap, "SaleChln");
        var colBalQty = FindCol(headerMap, "BalQty");
        var colBalAmnt = FindCol(headerMap, "BalAmnt");
        var colQtyReqd = FindCol(headerMap, "QtyReqd");
        var colMinOrder = FindCol(headerMap, "MinOrder");
        var colBillPrice = FindCol(headerMap, "BillPrice");
        var colHsn = FindCol(headerMap, "HSNSAC_Code", "HSNSAC Code", "HSN SAC Code", "HSN Code");
        var colGroup = FindCol(headerMap, "Group Name", "GroupName");
        var colItemType = FindCol(headerMap, "Item Type", "ItemType");

        var warnings = new List<string>();
        if (colPartNo < 0)
        {
            warnings.Add("Could not find a 'Part_No' column - every row was skipped.");
            return new PartUploadImportResult(0, 0, 0, 0, 0, warnings);
        }

        var lastRow = ws.LastRowUsed()?.RowNumber() ?? 1;

        // Upsert key is (LocationCode, PartNo) WITHIN this dealer - a part's stock genuinely
        // differs by location, same as DMS's own PartsInventory, so only rows already uploaded for
        // THIS location are candidates for update; a part uploaded before for a different location
        // is left alone and this upload adds its own row for the new location.
        var existing = await _db.PartUploads
            .Where(p => p.DealerId == dealerId && p.LocationCode == locationCode)
            .ToDictionaryAsync(p => p.PartNo.Trim().ToUpperInvariant(), ct);

        int inserted = 0, updated = 0, unchanged = 0, skipped = 0, total = 0, skippedExisting = 0;

        // 2026-12-01 ("repeated Part_No: add the Bal Qty into one row, and import the details of the row with the highest Bal Qty"): the file is read first, then every Part_No that
        // appears more than once is merged into ONE row - Bal Qty and Bal Amnt are ADDED together, every other column (description, rate, HSN, group ...) comes from the repeated row that
        // has the highest Bal Qty (the later row on a tie). Each merge is named in a warning, with the Excel rows and the quantities added, so nothing is merged silently.
        var parsed = new List<ParsedPartRow>();
        for (var r = 2; r <= lastRow; r++)
        {
            var partNo = CellText(ws, r, colPartNo);
            if (string.IsNullOrWhiteSpace(partNo))
            {
                var anyOther = new[] { colDesc, colBalQty, colBillPrice }.Any(c => !string.IsNullOrWhiteSpace(CellText(ws, r, c)));
                if (anyOther) skipped++;
                continue;
            }
            total++;
            parsed.Add(new ParsedPartRow
            {
                Row = r, PartNo = partNo, Desc = CellText(ws, r, colDesc),
                OpenBal = CellDecimal(ws, r, colOpenBal), Purchase = CellDecimal(ws, r, colPurchase), Receipt = CellDecimal(ws, r, colReceipt),
                PPurChln = CellDecimal(ws, r, colPPurChln), Total = CellDecimal(ws, r, colTotal), Sale = CellDecimal(ws, r, colSale),
                BrIss = CellDecimal(ws, r, colBrIss), MtrlIss = CellDecimal(ws, r, colMtrlIss), StAdj = CellDecimal(ws, r, colStAdj),
                PartsChln = CellDecimal(ws, r, colPartsChln), PurReturn = CellDecimal(ws, r, colPurReturn), SaleReturn = CellDecimal(ws, r, colSaleReturn),
                SaleChln = CellDecimal(ws, r, colSaleChln), BalQty = CellDecimal(ws, r, colBalQty), BalAmnt = CellDecimal(ws, r, colBalAmnt),
                QtyReqd = CellDecimal(ws, r, colQtyReqd), MinOrder = CellDecimal(ws, r, colMinOrder), BillPrice = CellDecimal(ws, r, colBillPrice),
                Hsn = CellText(ws, r, colHsn), Group = CellText(ws, r, colGroup), ItemType = CellText(ws, r, colItemType),
            });
        }

        var merged = new List<ParsedPartRow>();
        var mergeNotes = new List<string>();
        int mergedRepeats = 0;
        foreach (var g in parsed.GroupBy(x => x.PartNo.Trim().ToUpperInvariant()))
        {
            var rows = g.ToList();
            if (rows.Count == 1) { merged.Add(rows[0]); continue; }
            var best = rows[0];
            foreach (var x in rows) if ((x.BalQty ?? 0) >= (best.BalQty ?? 0)) best = x;
            decimal? SumOf(Func<ParsedPartRow, decimal?> f) => rows.Any(x => f(x) != null) ? rows.Sum(x => f(x) ?? 0) : null;
            var m = best.Clone();
            m.BalQty = SumOf(x => x.BalQty);
            m.BalAmnt = SumOf(x => x.BalAmnt);
            merged.Add(m);
            mergedRepeats += rows.Count - 1;
            if (mergeNotes.Count < 15)
                mergeNotes.Add($"{best.PartNo.Trim()} (Excel rows {string.Join(", ", rows.Select(x => x.Row))}: Bal Qty {string.Join(" + ", rows.Select(x => (x.BalQty ?? 0).ToString("0.##")))} = {(m.BalQty ?? 0):0.##}; details from row {best.Row})");
        }
        if (mergedRepeats > 0)
            warnings.Add($"{mergedRepeats} repeated Part_No row(s) were merged into one row per part - Bal Qty added together, other details taken from the row with the highest Bal Qty: {string.Join("; ", mergeNotes)}{(mergeNotes.Count < parsed.GroupBy(x => x.PartNo.Trim().ToUpperInvariant()).Count(g => g.Count() > 1) ? "; ..." : "")}.");

        foreach (var p in merged)
        {
            var partNo = p.PartNo; var desc = p.Desc; var openBal = p.OpenBal; var purchase = p.Purchase; var receipt = p.Receipt; var pPurChln = p.PPurChln;
            var totalCol = p.Total; var sale = p.Sale; var brIss = p.BrIss; var mtrlIss = p.MtrlIss; var stAdj = p.StAdj; var partsChln = p.PartsChln;
            var purReturn = p.PurReturn; var saleReturn = p.SaleReturn; var saleChln = p.SaleChln; var balQty = p.BalQty; var balAmnt = p.BalAmnt;
            var qtyReqd = p.QtyReqd; var minOrder = p.MinOrder; var billPrice = p.BillPrice; var hsn = p.Hsn; var group = p.Group; var itemType = p.ItemType;

            var key = partNo.Trim().ToUpperInvariant();
            if (existing.TryGetValue(key, out var row))
            {
                // 2026-12-05 ("ask: update whole stock or only add new parts"): in 'new parts only' mode a part that already exists at this location is left exactly as it is.
                if (newPartsOnly) { skippedExisting++; continue; }
                // 2026-12-11 ("when I upload Excel to add stock, Bal Qty and Bal Amnt must ADD to the previous - 10 + 10 = 20 - and the amount too"): add mode. Only Bal Qty and Bal Amnt are summed; the report's own movement columns
                // (Open Bal, Purchase, Sale ...) describe one report period and are left as they were. Description / HSN / group / type / Bill Price take the file's value when the file has one.
                if (addToStock)
                {
                    var addQty = balQty ?? 0m; var addAmnt = balAmnt ?? 0m;
                    if (addQty == 0m && addAmnt == 0m) { unchanged++; continue; }
                    var before = row.BalQty;
                    row.BalQty = (row.BalQty ?? 0m) + addQty;
                    row.BalAmnt = (row.BalAmnt ?? 0m) + addAmnt;
                    if (!string.IsNullOrWhiteSpace(desc)) row.Description = desc;
                    if (billPrice.HasValue && billPrice.Value > 0) row.BillPrice = billPrice;
                    if (!string.IsNullOrWhiteSpace(hsn)) row.HsnSacCode = hsn;
                    if (!string.IsNullOrWhiteSpace(group)) row.GroupName = group;
                    if (!string.IsNullOrWhiteSpace(itemType)) row.ItemType = itemType;
                    row.ReportDate = reportDate; row.SourceFileName = fileName; row.UploadedBy = actor; row.UpdatedAt = DateTime.UtcNow;
                    await PartStockHistory.RecordAsync(_db, dealerId, locationCode, row.PartNo, before, row.BalQty, "Excel upload (added to stock)", actor, fileName, ct, force: true);
                    updated++; continue;
                }
                var changed = row.Description != desc || row.OpenBal != openBal || row.Purchase != purchase || row.Receipt != receipt
                    || row.PPurChln != pPurChln || row.Total != totalCol || row.Sale != sale || row.BrIss != brIss || row.MtrlIss != mtrlIss
                    || row.StAdj != stAdj || row.PartsChln != partsChln || row.PurReturn != purReturn || row.SaleReturn != saleReturn
                    || row.SaleChln != saleChln || row.BalQty != balQty || row.BalAmnt != balAmnt || row.QtyReqd != qtyReqd
                    || row.MinOrder != minOrder || row.BillPrice != billPrice || row.HsnSacCode != hsn || row.GroupName != group
                    || row.ItemType != itemType || row.ReportDate != reportDate;
                if (!changed)
                {
                    // 2026-12-05 ("stock history not shown - I uploaded yesterday"): an upload that leaves a part's quantity as it was is still an upload - record it, and stamp who / which file / when, so the History popup shows the last upload.
                    row.SourceFileName = fileName; row.UploadedBy = actor; row.UpdatedAt = DateTime.UtcNow;
                    await PartStockHistory.RecordAsync(_db, dealerId, locationCode, row.PartNo, row.BalQty, row.BalQty, "Excel upload (qty unchanged)", actor, fileName, ct, force: true);
                    unchanged++; continue;
                }

                var balBefore = row.BalQty;   // 2026-12-03 stock history: the quantity this upload replaces
                row.Description = desc; row.OpenBal = openBal; row.Purchase = purchase; row.Receipt = receipt;
                row.PPurChln = pPurChln; row.Total = totalCol; row.Sale = sale; row.BrIss = brIss; row.MtrlIss = mtrlIss;
                row.StAdj = stAdj; row.PartsChln = partsChln; row.PurReturn = purReturn; row.SaleReturn = saleReturn;
                row.SaleChln = saleChln; row.BalQty = balQty; row.BalAmnt = balAmnt; row.QtyReqd = qtyReqd;
                row.MinOrder = minOrder; row.BillPrice = billPrice; row.HsnSacCode = hsn; row.GroupName = group; row.ItemType = itemType;
                row.ReportDate = reportDate; row.SourceFileName = fileName; row.UploadedBy = actor; row.UpdatedAt = DateTime.UtcNow;
                await PartStockHistory.RecordAsync(_db, dealerId, locationCode, row.PartNo, balBefore, balQty, "Excel upload", actor, fileName, ct, force: true);
                updated++;
            }
            else
            {
                var newRow = new PartUpload
                {
                    DealerId = dealerId, LocationCode = locationCode, ReportDate = reportDate,
                    PartNo = partNo, Description = desc,
                    OpenBal = openBal, Purchase = purchase, Receipt = receipt, PPurChln = pPurChln, Total = totalCol,
                    Sale = sale, BrIss = brIss, MtrlIss = mtrlIss, StAdj = stAdj, PartsChln = partsChln,
                    PurReturn = purReturn, SaleReturn = saleReturn, SaleChln = saleChln, BalQty = balQty, BalAmnt = balAmnt,
                    QtyReqd = qtyReqd, MinOrder = minOrder, BillPrice = billPrice, HsnSacCode = hsn, GroupName = group,
                    ItemType = itemType, SourceFileName = fileName, UploadedBy = actor,
                };
                _db.PartUploads.Add(newRow);
                await PartStockHistory.RecordAsync(_db, dealerId, locationCode, partNo, null, balQty, "Excel upload (new part)", actor, fileName, ct);
                existing[key] = newRow;
                inserted++;
            }
        }

        // 2026-12-05 ("first check how many parts in the file are new"): dryRun reads and counts exactly like a real import (Inserted = new parts, Updated = existing parts whose figures differ, Unchanged = identical) but saves nothing.
        if (dryRun) return new PartUploadImportResult(total, inserted, updated, unchanged, skipped, warnings, skippedExisting);

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            throw new InvalidOperationException($"Import failed partway through and was rolled back - no rows were changed: {ex.Message}", ex);
        }

        return new PartUploadImportResult(total, inserted, updated, unchanged, skipped, warnings, skippedExisting);
    }
}
