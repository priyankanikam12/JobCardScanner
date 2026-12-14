using System.Text.RegularExpressions;
using JobCardScanner.Api.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace JobCardScanner.Api.Services.Zoho;

public sealed record ZohoLocationOutcome(string LocationCode, string? DealerCode, string Name, string Status, string? ZohoLocationId, string? Message);

public interface IZohoLocationSyncService
{
    /// <summary>One pass: every active DMS location (DealerLocations) of a Zoho dealer that is not in Zoho yet is created there and mapped. dryRun = only report what would be created (no call to Zoho).</summary>
    Task<List<ZohoLocationOutcome>> RunAsync(bool dryRun, CancellationToken ct = default);
}

/// <summary>
/// 2026-12-14 (Zoho: "for future locations create a new location using our create location API" / BGauss: "locations added in DMS must update in Zoho Books automatically"):
/// DMS location (dbo.DealerLocations, filled hourly from the ERP) -> Zoho Books location (POST /locations) -> dbo.ZohoLocationMap, which is what the invoice / stock-adjustment push already uses to find a bill's location.
///
/// Which locations: active DealerLocations whose dealer code is a Zoho dealer = ZohoLocationSync:DealerCodes, or (when not set) every DealerCode already present in dbo.ZohoLocationMap. A location that already has a row
/// in ZohoLocationMap (any Confirmed value) is never created again. Before creating, Zoho's own list is read: a location with the same name is NOT created a second time - it is linked (Confirmed = 0, for a person to check).
/// A location created here is linked with Confirmed = 1 (the id came straight from Zoho). Outcome per DMS location is kept in dbo.ZohoLocationSync (Created / Matched / Failed / Blocked) - nothing is ever deleted or changed in Zoho.
///
/// Zoho rules: a location must be provisioned in the Zoho licence (LOCATION add-on) before it can be created - when it is not, Zoho refuses, the row is stored as Failed with Zoho's message and tried again later (backoff, max attempts).
/// For India Zoho also needs tax_settings_id (ZohoLocationSync:TaxSettingsId) - without it nothing is sent and the rows are Blocked.
/// </summary>
public sealed class ZohoLocationSyncService : IZohoLocationSyncService
{
    private readonly JobCardScannerDbContext _db;
    private readonly ZohoBooksApiClient _zoho;
    private readonly IConfiguration _config;
    private readonly ILogger<ZohoLocationSyncService> _logger;

    public ZohoLocationSyncService(JobCardScannerDbContext db, ZohoBooksApiClient zoho, IConfiguration config, ILogger<ZohoLocationSyncService> logger)
    {
        _db = db; _zoho = zoho; _config = config; _logger = logger;
    }

    private sealed class MapRow { public string? DealerCode { get; set; } public string? SubLocation { get; set; } }
    private sealed class SyncRow { public string LocationCode { get; set; } = ""; public string Status { get; set; } = ""; public int Attempts { get; set; } public DateTime UpdatedAt { get; set; } }

    private static string Norm(string? s) => Regex.Replace((s ?? "").Trim().ToLowerInvariant(), @"\s+", " ");

    private string BuildName(string? locationName, string locationCode, string dealerCode)
    {
        var format = _config["ZohoLocationSync:NameFormat"];
        if (string.IsNullOrWhiteSpace(format)) format = "{LocationName}";
        var name = format.Replace("{LocationName}", string.IsNullOrWhiteSpace(locationName) ? locationCode : locationName.Trim())
                         .Replace("{LocationCode}", locationCode).Replace("{DealerCode}", dealerCode).Trim();
        return name.Length > 100 ? name[..100] : name;
    }

    public async Task<List<ZohoLocationOutcome>> RunAsync(bool dryRun, CancellationToken ct = default)
    {
        var outcomes = new List<ZohoLocationOutcome>();
        List<MapRow> map;
        List<SyncRow> done;
        try
        {
            map = await _db.Database.SqlQueryRaw<MapRow>("SELECT DealerCode, SubLocation FROM dbo.ZohoLocationMap").ToListAsync(ct);
            done = await _db.Database.SqlQueryRaw<SyncRow>("SELECT LocationCode, Status, Attempts, UpdatedAt FROM dbo.ZohoLocationSync").ToListAsync(ct);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("dbo.ZohoLocationSync (or ZohoLocationMap) is missing - run sql/2026-12-14_zoho_location_sync.sql first. " + ex.GetBaseException().Message);
        }

        var configured = _config.GetSection("ZohoLocationSync:DealerCodes").Get<string[]>() ?? Array.Empty<string>();
        var zohoDealers = new HashSet<string>(configured.Length > 0 ? configured : map.Select(m => m.DealerCode ?? "").Where(c => c != ""), StringComparer.OrdinalIgnoreCase);
        var mapped = new HashSet<string>(map.Select(m => m.SubLocation ?? "").Where(c => c != ""), StringComparer.OrdinalIgnoreCase);
        var syncByCode = done.ToDictionary(d => d.LocationCode, StringComparer.OrdinalIgnoreCase);
        var maxAttempts = Math.Max(1, _config.GetValue("ZohoLocationSync:MaxAttempts", 5));

        var candidates = (await _db.DealerLocations.AsNoTracking().Where(l => l.IsActive).ToListAsync(ct))
            .Where(l => zohoDealers.Contains(l.DealerCode) && !mapped.Contains(l.LocationCode))
            .Where(l =>
            {
                if (!syncByCode.TryGetValue(l.LocationCode, out var s)) return true;
                if (s.Status is "Created" or "Matched") return false;                       // done - waiting only for the map row
                if (s.Status == "Failed") return s.Attempts < maxAttempts && s.UpdatedAt < DateTime.UtcNow.AddMinutes(-60);   // retry with a 60 minute back-off
                return true;                                                                  // Blocked / Pending: try again
            })
            .OrderBy(l => l.DealerCode).ThenBy(l => l.LocationCode).ToList();
        if (candidates.Count == 0) return outcomes;

        var taxSettingsId = _config["ZohoLocationSync:TaxSettingsId"];
        var country = _config["ZohoLocationSync:Country"] ?? "India";

        if (dryRun)
        {
            foreach (var l in candidates)
                outcomes.Add(new(l.LocationCode, l.DealerCode, BuildName(l.LocationName, l.LocationCode, l.DealerCode), "WouldCreate", null,
                    string.IsNullOrWhiteSpace(taxSettingsId) ? "ZohoLocationSync:TaxSettingsId is not set - a live run would be Blocked." : null));
            return outcomes;
        }

        if (string.IsNullOrWhiteSpace(taxSettingsId))
        {
            foreach (var l in candidates)
            {
                var n = BuildName(l.LocationName, l.LocationCode, l.DealerCode);
                const string msg = "Blocked: ZohoLocationSync:TaxSettingsId (Zoho GST tax_settings_id, required for India) is not configured.";
                await SaveAsync(l.LocationCode, l.DealerCode, n, null, "Blocked", msg, ct);
                outcomes.Add(new(l.LocationCode, l.DealerCode, n, "Blocked", null, msg));
            }
            return outcomes;
        }

        var existing = await _zoho.ListLocationsAsync(ct);
        if (!existing.Success) throw new InvalidOperationException("Could not read Zoho's location list: " + existing.Message);
        var byName = new Dictionary<string, string>();
        foreach (var z in existing.Data!) byName.TryAdd(Norm(z.LocationName), z.LocationId);

        var consecutiveFailures = 0;
        foreach (var l in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var name = BuildName(l.LocationName, l.LocationCode, l.DealerCode);

            if (byName.TryGetValue(Norm(name), out var foundId))
            {
                await SaveAsync(l.LocationCode, l.DealerCode, name, foundId, "Matched", "Same name already exists in Zoho - linked (Confirmed = 0, please check).", ct);
                await MapAsync(foundId, l.DealerCode, l.LocationCode, confirmed: false, ct);
                outcomes.Add(new(l.LocationCode, l.DealerCode, name, "Matched", foundId, "Existing Zoho location with the same name linked - to be confirmed."));
                continue;
            }

            var address = new Dictionary<string, object?>
            {
                ["street_address1"] = l.Address, ["city"] = l.City, ["state"] = l.State, ["country"] = country, ["zip"] = l.Pincode,
            };
            var body = new Dictionary<string, object?>
            {
                ["location_name"] = name, ["type"] = "general", ["country"] = country, ["tax_settings_id"] = taxSettingsId,
                ["email"] = string.IsNullOrWhiteSpace(l.Email) ? null : l.Email, ["phone"] = string.IsNullOrWhiteSpace(l.Mobile) ? null : l.Mobile,
                ["address"] = address,
            };
            // System.Text.Json writes null dictionary values as null even with WhenWritingNull - leave empty fields out instead
            foreach (var k in address.Where(kv => kv.Value is null or "").Select(kv => kv.Key).ToList()) address.Remove(k);
            foreach (var k in body.Where(kv => kv.Value is null or "").Select(kv => kv.Key).ToList()) body.Remove(k);
            var r = await _zoho.CreateLocationAsync(body, ct);
            if (r.Success && r.Data is not null && !string.IsNullOrWhiteSpace(r.Data.LocationId))
            {
                consecutiveFailures = 0;
                byName[Norm(name)] = r.Data.LocationId;
                await SaveAsync(l.LocationCode, l.DealerCode, name, r.Data.LocationId, "Created", "Created in Zoho Books.", ct);
                await MapAsync(r.Data.LocationId, l.DealerCode, l.LocationCode, confirmed: true, ct);
                outcomes.Add(new(l.LocationCode, l.DealerCode, name, "Created", r.Data.LocationId, "Created in Zoho Books and mapped."));
                _logger.LogInformation("Zoho location created for {Code} ({Name}) -> {Id}.", l.LocationCode, name, r.Data.LocationId);
                continue;
            }

            var message = r.Message ?? "Zoho did not create the location.";
            await SaveAsync(l.LocationCode, l.DealerCode, name, null, "Failed", message, ct, incrementAttempts: true);
            outcomes.Add(new(l.LocationCode, l.DealerCode, name, "Failed", null, message));
            _logger.LogWarning("Zoho location create failed for {Code}: {Message}", l.LocationCode, message);
            // a retryable failure (outage / rate limit / auth) or three failures in a row (e.g. the Zoho LOCATION add-on is used up) - stop, try again next cycle
            if (r.Retryable || ++consecutiveFailures >= 3) break;
        }
        return outcomes;
    }

    private Task<int> SaveAsync(string code, string dealerCode, string name, string? zohoId, string status, string? message, CancellationToken ct, bool incrementAttempts = false) =>
        _db.Database.ExecuteSqlRawAsync(@"
MERGE dbo.ZohoLocationSync AS t USING (SELECT @code AS LocationCode) s ON t.LocationCode = s.LocationCode
WHEN MATCHED THEN UPDATE SET DealerCode = @dealer, ZohoName = @name, ZohoLocationId = COALESCE(@zid, t.ZohoLocationId), Status = @status, LastMessage = @msg,
                             Attempts = CASE WHEN @inc = 1 THEN t.Attempts + 1 ELSE t.Attempts END, UpdatedAt = SYSUTCDATETIME(),
                             PushedAt = CASE WHEN @status IN ('Created','Matched') THEN SYSUTCDATETIME() ELSE t.PushedAt END
WHEN NOT MATCHED THEN INSERT (LocationCode, DealerCode, ZohoName, ZohoLocationId, Status, LastMessage, Attempts, CreatedAt, UpdatedAt, PushedAt)
                      VALUES (@code, @dealer, @name, @zid, @status, @msg, CASE WHEN @inc = 1 THEN 1 ELSE 0 END, SYSUTCDATETIME(), SYSUTCDATETIME(), CASE WHEN @status IN ('Created','Matched') THEN SYSUTCDATETIME() ELSE NULL END);",
            new[]
            {
                new SqlParameter("@code", code), new SqlParameter("@dealer", dealerCode), new SqlParameter("@name", name),
                new SqlParameter("@zid", (object?)zohoId ?? DBNull.Value), new SqlParameter("@status", status),
                new SqlParameter("@msg", (object?)(message is { Length: > 500 } ? message[..500] : message) ?? DBNull.Value), new SqlParameter("@inc", incrementAttempts ? 1 : 0),
            }, ct);

    /// <summary>Links the Zoho location to the DMS sub-location in dbo.ZohoLocationMap (what the invoice and stock-adjustment push read). Nothing is added when the Zoho id or the sub-location is already there.</summary>
    private async Task MapAsync(string zohoId, string dealerCode, string locationCode, bool confirmed, CancellationToken ct)
    {
        try
        {
            await _db.Database.ExecuteSqlRawAsync(@"
IF NOT EXISTS (SELECT 1 FROM dbo.ZohoLocationMap WHERE ZohoLocationId = @zid OR SubLocation = @sub)
  INSERT INTO dbo.ZohoLocationMap (ZohoLocationId, DealerCode, SubLocation, Confirmed) VALUES (@zid, @dealer, @sub, @conf);",
                new SqlParameter("@zid", zohoId), new SqlParameter("@dealer", dealerCode), new SqlParameter("@sub", locationCode), new SqlParameter("@conf", confirmed ? 1 : 0));
        }
        catch (Exception ex)
        {
            // the location exists in Zoho and is recorded in ZohoLocationSync; only the map row failed - say so, a person can add it (the id is in ZohoLocationSync)
            _logger.LogError(ex, "Zoho location {Id} was created for {Code} but the ZohoLocationMap row could not be added.", zohoId, locationCode);
            await _db.Database.ExecuteSqlRawAsync("UPDATE dbo.ZohoLocationSync SET LastMessage = @m WHERE LocationCode = @c",
                new SqlParameter("@m", "Created in Zoho, but the ZohoLocationMap row could not be added: " + ex.GetBaseException().Message), new SqlParameter("@c", locationCode));
        }
    }
}
