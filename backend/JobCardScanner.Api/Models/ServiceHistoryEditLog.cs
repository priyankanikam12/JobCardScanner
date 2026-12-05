using System.ComponentModel.DataAnnotations;

namespace JobCardScanner.Api.Models;

/// <summary>2026-12-05: one changed field of a Service History correction (who / role / when / old / new). Table dbo.ServiceHistoryEditLog (sql/2026-12-04_service_history_override.sql).</summary>
public class ServiceHistoryEditLog
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int ServiceHistoryId { get; set; }
    [MaxLength(30)] public string? DealerCode { get; set; }
    [MaxLength(60)] public string? JobNo { get; set; }
    [MaxLength(60)] public string? ChassisNo { get; set; }
    [MaxLength(40)] public string FieldName { get; set; } = "";
    [MaxLength(300)] public string? OldValue { get; set; }
    [MaxLength(300)] public string? NewValue { get; set; }
    [MaxLength(120)] public string? ChangedBy { get; set; }
    [MaxLength(40)] public string? ChangedByRole { get; set; }
    public DateTime ChangedAt { get; set; } = DateTime.UtcNow;
}
