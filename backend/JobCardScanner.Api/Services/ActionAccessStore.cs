using JobCardScanner.Api.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace JobCardScanner.Api.Services;

/// <summary>
/// 2026-12-14 (Admin: Menu Access -> Action access): per sidebar page and role, which of View / Edit / Delete / Print / Update are allowed (dbo.MenuActionAccess, sql/2026-12-14_menu_action_access.sql).
/// NO row for a page + role = today's behaviour (everything the role could already do). Cached in memory for 30 seconds; the PUT that saves the matrix clears the cache at once.
/// A missing table is treated as "no rows" - nothing is ever blocked because of it.
/// </summary>
public static class ActionAccessStore
{
    public static readonly string[] Actions = { "view", "edit", "delete", "print", "update" };

    public sealed class Row { public string NavKey { get; set; } = ""; public string Role { get; set; } = ""; public string Actions { get; set; } = ""; }

    private static List<Row> _rows = new();
    private static DateTime _loadedUtc = DateTime.MinValue;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static void Invalidate() => _loadedUtc = DateTime.MinValue;

    public static async Task<List<Row>> GetAsync(JobCardScannerDbContext db, CancellationToken ct = default)
    {
        if (DateTime.UtcNow - _loadedUtc < TimeSpan.FromSeconds(30)) return _rows;
        await Gate.WaitAsync(ct);
        try
        {
            if (DateTime.UtcNow - _loadedUtc < TimeSpan.FromSeconds(30)) return _rows;
            try { _rows = await db.Database.SqlQueryRaw<Row>("SELECT NavKey, Role, Actions FROM dbo.MenuActionAccess").ToListAsync(ct); }
            catch { _rows = new List<Row>(); }
            _loadedUtc = DateTime.UtcNow;
            return _rows;
        }
        finally { Gate.Release(); }
    }

    public static HashSet<string> Split(string? csv) =>
        new((csv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);
}
