using JobCardScanner.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace JobCardScanner.Api.Services.Zoho;

/// <summary>
/// 2026-12-18 ("push stock every day"): sends the DMS stock to Zoho Books as inventory adjustments, once a day, for every location that is confirmed in dbo.ZohoLocationMap.
/// It reuses ZohoAdjustmentPushService unchanged (one location per call, item lookup by SKU, unique cf_bgauss_dms_adjustment_id, results in dbo.ZohoAdjustmentPush).
///
/// WHY THE MODE MATTERS: a sent Zoho invoice already lowers the stock in Zoho. The adjustment push sends the CHANGE of the DMS balance, and a sale lowers that balance too - so with the
/// invoice push live, a "Delta" run would take every sale off twice. Therefore:
///   Mode = OpeningOnly (default): only a location that has NO Sent adjustment yet is pushed (its opening balance). Run it late in the day and start the invoice push
///                                 (ZohoInvoiceAutoPush:FromBillDate) on the NEXT day, so no bill is in both.
///   Mode = Delta                  : every confirmed location, change since its last push. Refused while the invoice auto push is live, unless ZohoAdjustmentAutoPush:AllowDeltaWithInvoicePush = true.
///
/// SAFE DEFAULTS - nothing is sent until you switch it on step by step:
///   ZohoAdjustmentAutoPush:Enabled   false   master switch
///   ZohoAdjustmentAutoPush:DryRun    true    true = build and check only (result in the log); false = send for real
///   ZohoAdjustmentAutoPush:RunAtIst  "23:30" time of day (IST), once a day
///   ZohoAdjustmentAutoPush:Mode      "OpeningOnly"
/// A live run ALSO needs ZohoAdjustmentPush:Enabled = true and ZohoAdjustmentPush:Reason (the same settings the manual push uses).
/// </summary>
public sealed class ZohoAdjustmentAutoPushHostedService : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IConfiguration _cfg;
    private readonly ILogger<ZohoAdjustmentAutoPushHostedService> _log;
    private DateOnly _doneDay = DateOnly.MinValue;
    private DateTime _retryAfterUtc = DateTime.MinValue;

    public ZohoAdjustmentAutoPushHostedService(IServiceScopeFactory scopes, IConfiguration cfg, ILogger<ZohoAdjustmentAutoPushHostedService> log)
    { _scopes = scopes; _cfg = cfg; _log = log; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(90), stoppingToken); } catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_cfg.GetValue("ZohoAdjustmentAutoPush:Enabled", false) && DueNow())
                {
                    var finished = await RunOnceAsync(stoppingToken);
                    var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5));
                    if (finished) _doneDay = today; else _retryAfterUtc = DateTime.UtcNow.AddMinutes(15);   // Zoho down / rate limit: try again in 15 minutes
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { _log.LogError(ex, "Zoho stock auto push run failed."); _retryAfterUtc = DateTime.UtcNow.AddMinutes(15); }
            try { await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }

    private bool DueNow()
    {
        var ist = DateTime.UtcNow.AddHours(5.5);
        var today = DateOnly.FromDateTime(ist);
        if (_doneDay == today || DateTime.UtcNow < _retryAfterUtc) return false;
        var at = TimeOnly.TryParse(_cfg["ZohoAdjustmentAutoPush:RunAtIst"], out var t) ? t : new TimeOnly(23, 30);
        return TimeOnly.FromDateTime(ist) >= at;
    }

    /// <summary>true = the day's run is complete (even if some locations had nothing to send); false = stopped early, to be retried.</summary>
    private async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        var dryRun = _cfg.GetValue("ZohoAdjustmentAutoPush:DryRun", true);
        var delta = string.Equals(_cfg["ZohoAdjustmentAutoPush:Mode"]?.Trim(), "Delta", StringComparison.OrdinalIgnoreCase);
        if (!dryRun)
        {
            if (!ZohoAdjustmentPushService.Enabled(_cfg)) { _log.LogWarning("Zoho stock auto push is live (DryRun=false) but ZohoAdjustmentPush:Enabled is false - nothing sent."); return true; }
            var invoiceLive = ZohoInvoicePushService.Enabled(_cfg) && _cfg.GetValue("ZohoInvoiceAutoPush:Enabled", false) && !_cfg.GetValue("ZohoInvoiceAutoPush:DryRun", true);
            if (delta && invoiceLive && !_cfg.GetValue("ZohoAdjustmentAutoPush:AllowDeltaWithInvoicePush", false))
            {
                _log.LogWarning("Zoho stock auto push: Mode=Delta is refused while the invoice auto push is live - every sale would be taken off twice (the invoice and the stock change). Use Mode=OpeningOnly, or set ZohoAdjustmentAutoPush:AllowDeltaWithInvoicePush=true if that is really intended.");
                return true;
            }
        }

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<JobCardScannerDbContext>();
        var client = scope.ServiceProvider.GetRequiredService<ZohoBooksApiClient>();
        var svc = new ZohoAdjustmentPushService(db, _cfg, client);

        var confirmed = (await db.Database.SqlQueryRaw<ZohoInvoicePushService.StrRow>(
            "SELECT DISTINCT COALESCE(NULLIF(LTRIM(RTRIM(SubLocation)), N''), LTRIM(RTRIM(DealerCode))) AS Value FROM dbo.ZohoLocationMap WHERE Confirmed = 1").ToListAsync(ct))
            .Select(x => x.Value).Where(x => !string.IsNullOrWhiteSpace(x)).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        var already = (await db.Database.SqlQueryRaw<ZohoInvoicePushService.StrRow>("SELECT DISTINCT LocationCode AS Value FROM dbo.ZohoAdjustmentPush WHERE Status = 'Sent'").ToListAsync(ct))
            .Select(x => x.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var unmapped = (await db.Database.SqlQueryRaw<ZohoInvoicePushService.StrRow>(
            @"SELECT DISTINCT p.LocationCode AS Value FROM dbo.PartUploads p WHERE p.BalQty IS NOT NULL AND NOT EXISTS
              (SELECT 1 FROM dbo.ZohoLocationMap m WHERE m.Confirmed = 1 AND (m.SubLocation = p.LocationCode OR (ISNULL(m.SubLocation, N'') = N'' AND m.DealerCode = p.LocationCode)))").ToListAsync(ct))
            .Select(x => x.Value).ToList();
        if (unmapped.Count > 0) _log.LogWarning("Zoho stock auto push: locations with stock but no confirmed Zoho mapping (not pushed): {Locations}", string.Join(", ", unmapped));

        var maxRounds = Math.Clamp(_cfg.GetValue("ZohoAdjustmentAutoPush:MaxRoundsPerLocation", 10), 1, 50);   // one adjustment holds at most ZohoAdjustmentPush:MaxLines lines
        var summary = new List<string>();
        foreach (var loc in confirmed)
        {
            ct.ThrowIfCancellationRequested();
            if (!delta && already.Contains(loc)) { summary.Add($"{loc}: opening balance already sent"); continue; }
            for (var round = 0; round < (dryRun ? 1 : maxRounds); round++)
            {
                var r = await svc.RunAsync(loc, dryRun, ct);
                summary.Add($"{loc}: {r.Result} ({r.Lines} line(s), net {r.NetQty}) {(r.Result is "Sent" or "DryRunOK" or "Nothing" ? "" : r.Detail)}".Trim());
                if (r.Result == "Stopped") { _log.LogWarning("Zoho stock auto push stopped at {Loc}: {Detail}", loc, r.Detail); return false; }
                if (r.Result is not "Sent" || !r.Skipped.Any(s => s.Contains("beyond MaxLines"))) break;   // more lines left for this location: run it again
            }
        }
        _log.LogInformation("Zoho stock auto push ({Mode}, {Kind}): {Summary}", dryRun ? "DRY RUN" : "LIVE", delta ? "Delta" : "OpeningOnly", string.Join(" | ", summary));
        return true;
    }
}
