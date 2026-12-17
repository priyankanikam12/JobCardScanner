namespace JobCardScanner.Api.Models;

/// <summary>An internal, locally-added Item Master part that is independent of ERP/BAPL syncs.</summary>
public class InternalItemMaster
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ItemCode { get; set; } = default!;
    public string ItemName { get; set; } = default!;
    public string? DisplayName { get; set; }
    public string? HsnCode { get; set; }
    public decimal DlrPrice { get; set; }
    public decimal Sgst { get; set; }
    public decimal Cgst { get; set; }
    public decimal Igst { get; set; }
    public decimal Ugst { get; set; }
    public string? ItemType { get; set; }
    public string Status { get; set; } = "Y";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
