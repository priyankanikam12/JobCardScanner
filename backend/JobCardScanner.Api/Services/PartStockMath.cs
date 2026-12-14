using JobCardScanner.Api.Models;

namespace JobCardScanner.Api.Services;

/// <summary>
/// 2026-12-14 ("stock free ... and again added in this stock"): ONE place that changes a PartUploads row's BalQty so that Bal Amount always follows.
/// Before this, a Repair Bill / Material Transfer create, edit or delete changed only BalQty, so Bal Amount drifted away from Bal Qty (the Stock Report then showed a quantity with a wrong amount).
/// Unit price = BillPrice when the row has one (the same basis as sql/2026-12-12_recalc_bal_amount_all_parts.sql), otherwise the row's own previous amount per unit; when neither is known Bal Amount is left as it is.
/// </summary>
public static class PartStockMath
{
    public static void SetBalQty(PartUpload pu, decimal newQty)
    {
        var before = pu.BalQty ?? 0m;
        decimal? unit = null;
        if (pu.BillPrice.HasValue && pu.BillPrice.Value > 0) unit = pu.BillPrice.Value;
        else if (before > 0 && pu.BalAmnt.HasValue) unit = pu.BalAmnt.Value / before;
        pu.BalQty = newQty;
        if (unit.HasValue) pu.BalAmnt = Math.Round(newQty * unit.Value, 2, MidpointRounding.AwayFromZero);
    }
}
