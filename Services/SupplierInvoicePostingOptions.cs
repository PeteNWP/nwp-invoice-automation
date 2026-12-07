namespace Nwp.InvoiceAutomation.Web.Services;

public sealed class SupplierInvoicePostingOptions
{
    public bool Enabled { get; set; }
    public Guid DocumentTypeOid { get; set; }
    public string DocumentTypeCode { get; set; } = "SINV";
    public int PollSeconds { get; set; } = 60;
    public int MaxAttempts { get; set; } = 10;
}
