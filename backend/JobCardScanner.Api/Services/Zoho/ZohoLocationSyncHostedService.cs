namespace JobCardScanner.Api.Services.Zoho;

/// <summary>
/// 2026-12-14: runs ZohoLocationSyncService on a timer so a location that appears in the DMS (ERP sync, hourly) reaches Zoho Books without anybody doing anything.
/// SWITCHED OFF BY DEFAULT and, when switched on, a DRY RUN by default - nothing is sent to Zoho until both are set on purpose:
///   "ZohoLocationSync": { "Enabled": true, "DryRun": false, "IntervalMinutes": 10, "TaxSettingsId": "...", "DealerCodes": [ ... optional ... ], "NameFormat": "{LocationName}", "MaxAttempts": 5 }
/// First run 3 minutes after the API starts (the ERP location sync runs at 90 seconds), then every IntervalMinutes (default 10, minimum 5). A failed pass is logged and tried again next time - it never stops the API.
/// POST /api/zoho-location-sync/run (System Admin) runs one pass on demand.
/// </summary>
public class ZohoLocationSyncHostedService : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IConfiguration _config;
    private readonly ILogger<ZohoLocationSyncHostedService> _logger;

    public ZohoLocationSyncHostedService(IServiceScopeFactory scopes, IConfiguration config, ILogger<ZohoLocationSyncHostedService> logger)
    {
        _scopes = scopes; _config = config; _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_config.GetValue("ZohoLocationSync:Enabled", false))
        {
            _logger.LogInformation("Zoho location sync is switched off (ZohoLocationSync:Enabled = false).");
            return;
        }
        var interval = TimeSpan.FromMinutes(Math.Max(5, _config.GetValue("ZohoLocationSync:IntervalMinutes", 10)));
        try { await Task.Delay(TimeSpan.FromMinutes(3), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var dryRun = _config.GetValue("ZohoLocationSync:DryRun", true);
                using var scope = _scopes.CreateScope();
                var sync = scope.ServiceProvider.GetRequiredService<IZohoLocationSyncService>();
                var outcomes = await sync.RunAsync(dryRun, stoppingToken);
                if (outcomes.Count > 0)
                    _logger.LogInformation("Zoho location sync ({Mode}): {Summary}", dryRun ? "DRY RUN" : "live",
                        string.Join(", ", outcomes.GroupBy(o => o.Status).Select(g => $"{g.Key}={g.Count()}")));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _logger.LogWarning(ex, "Zoho location sync failed - will try again in {Minutes} minutes.", interval.TotalMinutes); }

            try { await Task.Delay(interval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
