using JobCardScanner.Api.Data;
using JobCardScanner.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace JobCardScanner.Api.Services;

/// <summary>
/// 2026-12-03: writes the Stock Report history (see Models/PartUploadHistory.cs). RecordAsync only ADDS the row to the caller's DbContext - the caller's own SaveChanges saves it together
/// with the stock change, so the two can never disagree.
///
/// SAFETY: if the PartUploadHistories table has not been created yet (sql/2026-12-03_part_upload_history.sql not run), nothing is recorded and stock changes work exactly as before - a missing
/// history table must never stop a Material Transfer or a stock upload. The check runs at most once every 30 seconds until the table exists, then never again.
/// </summary>
public static class PartStockHistory
{
    private static volatile bool _tableReady;
    private static DateTime _nextCheckUtc = DateTime.MinValue;

    public static async Task<bool> IsReadyAsync(JobCardScannerDbContext db, CancellationToken ct = default)
    {
        if (_tableReady) return true;
        if (DateTime.UtcNow < _nextCheckUtc) return false;
        try
        {
            var found = await db.Database
                .SqlQueryRaw<int>("SELECT CASE WHEN OBJECT_ID(N'dbo.PartUploadHistories', N'U') IS NULL THEN 0 ELSE 1 END AS [Value]")
                .SingleAsync(ct);
            _tableReady = found == 1;
        }
        catch
        {
            _tableReady = false;
        }
        if (!_tableReady) _nextCheckUtc = DateTime.UtcNow.AddSeconds(30);
        return _tableReady;
    }

    /// <summary>Adds one history row (nothing when the quantity did not change, or when the table does not exist yet). Does NOT save.</summary>
    public static async Task RecordAsync(JobCardScannerDbContext db, Guid dealerId, string? locationCode, string? partNo, decimal? previous, decimal? now,
        string changeType, string? changedBy, string? reference, CancellationToken ct = default, bool force = false)
    {
        if (previous == now && !force) return;   // force: an Excel upload is recorded even when the quantity stayed the same (2026-12-05)
        if (string.IsNullOrWhiteSpace(locationCode) || string.IsNullOrWhiteSpace(partNo)) return;
        if (!await IsReadyAsync(db, ct)) return;
        db.PartUploadHistories.Add(new PartUploadHistory
        {
            DealerId = dealerId,
            LocationCode = locationCode.Trim(),
            PartNo = partNo.Trim(),
            ChangedAt = DateTime.UtcNow,
            ChangeType = changeType,
            PreviousBalQty = previous,
            NewBalQty = now,
            ChangedBy = changedBy is { Length: > 120 } ? changedBy[..120] : changedBy,
            Reference = reference is { Length: > 255 } ? reference[..255] : reference,
        });
    }
}
