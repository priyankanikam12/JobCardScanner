using JobCardScanner.Api.Data;

namespace JobCardScanner.Api.Services.Zoho;

/// <summary>
/// 2026-12-16 ("I closed the job card - it should close in Zoho Books in real time"): pushes Billed Repair Bills to Zoho Books as invoices automatically.
/// A Repair Bill becoming Billed IS the job card closing (RepairBillDocsController.UpdateStatus sets the job card Closed in the same save), and it calls Nudge() right after, so the invoice
/// goes out within a few seconds. A timer (IntervalSeconds) retries anything that could not be sent (Zoho down, rate limit) and picks up bills that failed a check once they are fixed.
/// It reuses ZohoInvoicePushService unchanged (customer / location / item checks, invoice number = DMS bill number, created then marked Sent so stock moves, one live run at a time).
///
/// SAFE DEFAULTS - nothing is sent until you switch it on step by step:
///   ZohoInvoiceAutoPush:Enabled        false   master switch (this service does nothing while false)
///   ZohoInvoiceAutoPush:DryRun         true    true = build and check the invoices, send NOTHING (result in the log, at most every 10 minutes); false = send for real
///   ZohoInvoiceAutoPush:FromBillDate   ""      REQUIRED for a live run, yyyy-MM-dd: only bills dated on / after this are pushed, so the old backlog is never sent by accident
///   ZohoInvoiceAutoPush:IntervalSeconds 60     retry timer (min 15)
///   ZohoInvoiceAutoPush:MaxPerRun      20      bills per run
///   ZohoInvoiceAutoPush:RetryFailedAfterMinutes 30   a bill that failed a check is tried again only after this long
/// A live run ALSO needs ZohoInvoicePush:Enabled = true (the same switch the manual push uses) and the Zoho OAuth settings. Results are stored in dbo.ZohoInvoicePush (status Sent / Created / Failed)
/// - GET api/zoho-push-ops/invoice-status shows them.
/// </summary>
public sealed class ZohoInvoiceAutoPushHostedService : BackgroundService
{
    private static readonly SemaphoreSlim Wake = new(0, int.MaxValue);
    private static DateTime _lastDryRunUtc = DateTime.MinValue;

    /// <summary>Wake the push loop now (called after a bill becomes Billed). Never throws.</summary>
    public static void Nudge() { try { Wake.Release(); } catch (SemaphoreFullException) { } }

    private readonly IServiceScopeFactory _scopes;
    private readonly IConfiguration _cfg;
    private readonly ILogger<ZohoInvoiceAutoPushHostedService> _log;

    public ZohoInvoiceAutoPushHostedService(IServiceScopeFactory scopes, IConfiguration cfg, ILogger<ZohoInvoiceAutoPushHostedService> log)
    { _scopes = scopes; _cfg = cfg; _log = log; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken); } catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_cfg.GetValue("ZohoInvoiceAutoPush:Enabled", false)) await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { _log.LogError(ex, "Zoho invoice auto push run failed."); }

            var interval = Math.Max(15, _cfg.GetValue("ZohoInvoiceAutoPush:IntervalSeconds", 60));
            try
            {
                await Wake.WaitAsync(TimeSpan.FromSeconds(interval), stoppingToken);   // a Nudge() ends the wait early
                await Task.Delay(2000, stoppingToken);                                   // let the saving request finish, and merge several bills closed together
                while (Wake.CurrentCount > 0) await Wake.WaitAsync(0, stoppingToken);
            }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        var dryRun = _cfg.GetValue("ZohoInvoiceAutoPush:DryRun", true);
        DateOnly? from = DateOnly.TryParse(_cfg["ZohoInvoiceAutoPush:FromBillDate"], out var fd) ? fd : null;
        if (!dryRun)
        {
            if (!ZohoInvoicePushService.Enabled(_cfg)) { _log.LogWarning("Zoho invoice auto push is live (DryRun=false) but ZohoInvoicePush:Enabled is false - nothing sent."); return; }
            if (from is null) { _log.LogWarning("Zoho invoice auto push is live but ZohoInvoiceAutoPush:FromBillDate is not set (yyyy-MM-dd) - nothing sent, so the old backlog is not pushed by accident."); return; }
        }
        else
        {
            if ((DateTime.UtcNow - _lastDryRunUtc).TotalMinutes < 10) return;   // dry runs read Zoho; keep them rare
            _lastDryRunUtc = DateTime.UtcNow;
        }

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<JobCardScannerDbContext>();
        var client = scope.ServiceProvider.GetRequiredService<ZohoBooksApiClient>();
        var svc = new ZohoInvoicePushService(db, _cfg, client);
        var max = Math.Clamp(_cfg.GetValue("ZohoInvoiceAutoPush:MaxPerRun", 20), 1, 200);
        var retryAfter = Math.Max(0, _cfg.GetValue("ZohoInvoiceAutoPush:RetryFailedAfterMinutes", 30));
        var results = await svc.RunAsync(null, dryRun, max, ct, from, retryAfter);
        var summary = string.Join(", ", results.GroupBy(r => r.Result).Select(g => $"{g.Key}={g.Count()}"));
        if (results.All(r => r.Result == "Nothing")) return;
        _log.LogInformation("Zoho invoice auto push ({Mode}): {Summary}", dryRun ? "DRY RUN" : "LIVE", summary);
        foreach (var r in results.Where(r => r.Result is "NotSent" or "Failed" or "Stopped" or "DraftOnly" or "SentTotalDiffers").Take(20))
            _log.LogWarning("Zoho invoice auto push: bill {Bill} {Result} - {Detail}", r.BillNumber, r.Result, r.Detail);
    }
}
