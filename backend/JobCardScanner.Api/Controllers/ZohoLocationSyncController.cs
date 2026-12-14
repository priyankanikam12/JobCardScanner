using JobCardScanner.Api.Auth;
using JobCardScanner.Api.Data;
using JobCardScanner.Api.Services;
using JobCardScanner.Api.Services.Zoho;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace JobCardScanner.Api.Controllers;

/// <summary>
/// 2026-12-14: System Admin controls for the DMS -> Zoho Books location push (Services/Zoho/ZohoLocationSyncService.cs).
/// GET  /api/zoho-location-sync/status        settings + the outcome of every location (dbo.ZohoLocationSync).
/// POST /api/zoho-location-sync/run?dryRun=   one pass now. dryRun defaults to TRUE (only reports what would be created); dryRun=false really creates the locations in Zoho Books.
/// </summary>
[ApiController]
[Route("api/zoho-location-sync")]
[Authorize(Policy = Policies.SystemAdminOnly)]
public class ZohoLocationSyncController : ControllerBase
{
    private readonly JobCardScannerDbContext _db;
    private readonly IZohoLocationSyncService _sync;
    private readonly IConfiguration _config;
    private readonly IAuditLogService _audit;
    private readonly ICurrentUserService _currentUser;

    public ZohoLocationSyncController(JobCardScannerDbContext db, IZohoLocationSyncService sync, IConfiguration config, IAuditLogService audit, ICurrentUserService currentUser)
    {
        _db = db; _sync = sync; _config = config; _audit = audit; _currentUser = currentUser;
    }

    public sealed class StatusRow { public string LocationCode { get; set; } = ""; public string? DealerCode { get; set; } public string? ZohoName { get; set; } public string? ZohoLocationId { get; set; } public string Status { get; set; } = ""; public string? LastMessage { get; set; } public int Attempts { get; set; } public DateTime UpdatedAt { get; set; } }

    [HttpGet("status")]
    public async Task<IActionResult> Status(CancellationToken ct)
    {
        try
        {
            var rows = await _db.Database.SqlQueryRaw<StatusRow>("SELECT LocationCode, DealerCode, ZohoName, ZohoLocationId, Status, LastMessage, Attempts, UpdatedAt FROM dbo.ZohoLocationSync ORDER BY UpdatedAt DESC").ToListAsync(ct);
            return Ok(new
            {
                enabled = _config.GetValue("ZohoLocationSync:Enabled", false),
                dryRun = _config.GetValue("ZohoLocationSync:DryRun", true),
                intervalMinutes = Math.Max(5, _config.GetValue("ZohoLocationSync:IntervalMinutes", 10)),
                taxSettingsConfigured = !string.IsNullOrWhiteSpace(_config["ZohoLocationSync:TaxSettingsId"]),
                counts = rows.GroupBy(r => r.Status).ToDictionary(g => g.Key, g => g.Count()),
                rows,
            });
        }
        catch (Exception ex) { return StatusCode(500, new { message = "Run sql/2026-12-14_zoho_location_sync.sql first. " + ex.GetBaseException().Message }); }
    }

    [HttpPost("run")]
    public async Task<IActionResult> Run([FromQuery] bool dryRun = true, CancellationToken ct = default)
    {
        try
        {
            var outcomes = await _sync.RunAsync(dryRun, ct);
            if (!dryRun) await _audit.LogAsync("Run", "ZohoLocationSync", null, $"{_currentUser.UserName}: {outcomes.Count} location(s) - " + string.Join(", ", outcomes.GroupBy(o => o.Status).Select(g => $"{g.Key}={g.Count()}")));
            return Ok(new { dryRun, count = outcomes.Count, outcomes });
        }
        catch (Exception ex) { return StatusCode(502, new { message = ex.GetBaseException().Message }); }
    }
}
