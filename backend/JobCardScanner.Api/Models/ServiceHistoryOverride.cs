using System.ComponentModel.DataAnnotations;

namespace JobCardScanner.Api.Models;

/// <summary>
/// 2026-12-04 ("/service-history - also give edit option to update details for CorporateAdmin, SystemAdmin, DealerAdmin"): a hand correction of one DMS_ServiceHistory row. DMSBAPLDATA is read-only for
/// this app, so the corrected values live here (one row per ServiceHistoryId, table dbo.ServiceHistoryOverride from sql/2026-12-04_service_history_override.sql) and are laid over the DMSBAPLDATA
/// values by DmsBaplDataController.ServiceHistory on every load. A field is null when it was not changed (the DMSBAPLDATA value shows through).
/// </summary>
public class ServiceHistoryOverride
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int ServiceHistoryId { get; set; }
    [MaxLength(30)] public string? DealerCode { get; set; }
    [MaxLength(60)] public string? JobNo { get; set; }
    [MaxLength(60)] public string? ChassisNo { get; set; }
    [MaxLength(40)] public string? RegNo { get; set; }
    [MaxLength(200)] public string? PartyName { get; set; }
    [MaxLength(30)] public string? MobileNumber { get; set; }
    [MaxLength(120)] public string? Model { get; set; }
    [MaxLength(30)] public string? Kms { get; set; }
    [MaxLength(120)] public string? Technician { get; set; }
    [MaxLength(120)] public string? Supervisor { get; set; }
    [MaxLength(120)] public string? ServiceHead { get; set; }
    [MaxLength(120)] public string? JobType { get; set; }
    [MaxLength(60)] public string? JobStatus { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
    [MaxLength(120)] public string? UpdatedBy { get; set; }
}
