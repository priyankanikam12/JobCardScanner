using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace JobCardScanner.Api.Models;

/// <summary>
/// 2026-12-04 ("in /part-upload add stock transfer from one location to another - DealerAdmin, only within the locations they have"): one stock transfer document. Moves parts between two
/// locations of the SAME dealer: the source location's PartUploads.BalQty goes down, the destination's goes up (a new PartUploads row is created there when the part has none yet).
/// Created by sql/2026-12-04_stock_transfer_and_location_lock.sql. Every quantity change is also written to PartUploadHistories (Stock Report history) with this TransferNo as the reference.
/// </summary>
public class PartStockTransfer
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid DealerId { get; set; }
    [Required, MaxLength(40)] public string TransferNo { get; set; } = default!;
    [Required, MaxLength(30)] public string FromLocationCode { get; set; } = default!;
    [Required, MaxLength(30)] public string ToLocationCode { get; set; } = default!;
    public DateOnly TransferDate { get; set; }
    [MaxLength(300)] public string? Remarks { get; set; }
    public int TotalLines { get; set; }
    [Column(TypeName = "decimal(14,2)")] public decimal TotalQty { get; set; }
    [MaxLength(120)] public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public List<PartStockTransferItem> Items { get; set; } = new();
}

public class PartStockTransferItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TransferId { get; set; }
    public PartStockTransfer? Transfer { get; set; }
    [Required, MaxLength(60)] public string PartNo { get; set; } = default!;
    [MaxLength(300)] public string? Description { get; set; }
    [Column(TypeName = "decimal(14,2)")] public decimal Qty { get; set; }
    [Column(TypeName = "decimal(14,2)")] public decimal? FromQtyBefore { get; set; }
    [Column(TypeName = "decimal(14,2)")] public decimal? FromQtyAfter { get; set; }
    [Column(TypeName = "decimal(14,2)")] public decimal? ToQtyBefore { get; set; }
    [Column(TypeName = "decimal(14,2)")] public decimal? ToQtyAfter { get; set; }
}

/// <summary>2026-12-04: a location switched off BY HAND (see DealerLocationsController.SetActive). Its presence stops Services/DealerLocationSyncService from switching it back on from the ERP.</summary>
public class DealerLocationLock
{
    [Key, MaxLength(30)] public string LocationCode { get; set; } = default!;
    [MaxLength(300)] public string? Reason { get; set; }
    [MaxLength(120)] public string? LockedBy { get; set; }
    public DateTime LockedAt { get; set; } = DateTime.UtcNow;
}
