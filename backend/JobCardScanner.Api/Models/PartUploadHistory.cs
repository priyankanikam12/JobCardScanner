using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace JobCardScanner.Api.Models;

/// <summary>
/// 2026-12-03 ("in the Stock Report keep a history: on which day the stock was updated and how much was left before and now"): one row for every change to a part's Bal Qty at a location -
/// an Excel upload, the Edit button, Delete, and the Material Transfer that issues / returns the part. Keyed by Dealer + Location + Part No (not by the PartUploads row id), so the history
/// survives a Delete and re-upload of the same part. Written in the SAME SaveChanges as the stock change itself (see Services/PartStockHistory.cs). Created by
/// sql/2026-12-03_part_upload_history.sql. History starts from the day this was deployed - earlier changes were never recorded.
/// 2026-12-17: BgInvoiceDate added (date the BG invoice was issued, picked on the BG Spare Parts inward form).
/// </summary>
public class PartUploadHistory
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid DealerId { get; set; }
    [Required, MaxLength(30)] public string LocationCode { get; set; } = default!;
    [Required, MaxLength(60)] public string PartNo { get; set; } = default!;
    /// <summary>UTC. The screen shows it in IST.</summary>
    public DateTime ChangedAt { get; set; } = DateTime.UtcNow;
    /// <summary>Excel upload | Excel upload (new part) | Edit | Deleted | Material Transfer issued | Material Transfer edited (old qty returned) | Material Transfer deleted (qty returned)</summary>
    [Required, MaxLength(60)] public string ChangeType { get; set; } = default!;
    [Column(TypeName = "decimal(14,2)")] public decimal? PreviousBalQty { get; set; }
    [Column(TypeName = "decimal(14,2)")] public decimal? NewBalQty { get; set; }
    [MaxLength(120)] public string? ChangedBy { get; set; }
    /// <summary>The Excel file name, or the Material Transfer number.</summary>
    [MaxLength(255)] public string? Reference { get; set; }

    [MaxLength(60)] public string? BgInvoiceNo { get; set; }
    /// <summary>Date on the BG invoice (date only, no time). NULL for older rows and for non-BG changes.</summary>
    [Column(TypeName = "date")] public DateOnly? BgInvoiceDate { get; set; }
    public DateTime? InwardedAt { get; set; }
    [MaxLength(255)] public string? BgInvoiceProofFileName { get; set; }
    [MaxLength(500)] public string? BgInvoiceProofUrl { get; set; }
}