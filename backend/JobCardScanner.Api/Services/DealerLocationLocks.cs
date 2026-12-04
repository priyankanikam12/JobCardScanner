using JobCardScanner.Api.Data;
using JobCardScanner.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace JobCardScanner.Api.Services;

/// <summary>
/// 2026-12-04: reads / writes dbo.DealerLocationLocks (manually deactivated locations). SAFETY: if the table has not been created yet (sql/2026-12-04_stock_transfer_and_location_lock.sql not
/// run), Locked() answers an empty set so the ERP location sync and every list keep working exactly as before; only the Activate / Deactivate action itself says the script is missing.
/// </summary>
public static class DealerLocationLocks
{
    public static async Task<bool> IsReadyAsync(JobCardScannerDbContext db, CancellationToken ct = default)
    {
        try
        {
            return await db.Database
                .SqlQueryRaw<int>("SELECT CASE WHEN OBJECT_ID(N'dbo.DealerLocationLocks', N'U') IS NULL THEN 0 ELSE 1 END AS [Value]")
                .SingleAsync(ct) == 1;
        }
        catch { return false; }
    }

    public static async Task<Dictionary<string, DealerLocationLock>> LockedAsync(JobCardScannerDbContext db, CancellationToken ct = default)
    {
        var result = new Dictionary<string, DealerLocationLock>(StringComparer.OrdinalIgnoreCase);
        if (!await IsReadyAsync(db, ct)) return result;
        foreach (var l in await db.DealerLocationLocks.AsNoTracking().ToListAsync(ct)) result[l.LocationCode] = l;
        return result;
    }
}
