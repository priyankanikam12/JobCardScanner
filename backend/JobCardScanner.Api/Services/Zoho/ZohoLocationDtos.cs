using System.Text.Json.Serialization;

namespace JobCardScanner.Api.Services.Zoho;

// 2026-12-14: Zoho Books Locations API (https://www.zoho.com/books/api/v3/locations/) - GET /locations and POST /locations. OAuth scopes needed on the refresh token: ZohoBooks.settings.READ and ZohoBooks.settings.CREATE.

public class ZohoBooksLocation
{
    [JsonPropertyName("location_id")] public string LocationId { get; set; } = "";
    [JsonPropertyName("location_name")] public string LocationName { get; set; } = "";
    [JsonPropertyName("status")] public string? Status { get; set; }
}

/// <summary>GET /locations reply: "locations" is an array.</summary>
public class ZohoLocationListResponse : ZohoApiEnvelope
{
    [JsonPropertyName("locations")] public List<ZohoBooksLocation> Locations { get; set; } = new();
}

/// <summary>POST /locations reply ("Location has been created."): "locations" is a single object.</summary>
public class ZohoLocationCreateResponse : ZohoApiEnvelope
{
    [JsonPropertyName("locations")] public ZohoBooksLocation? Locations { get; set; }
}
