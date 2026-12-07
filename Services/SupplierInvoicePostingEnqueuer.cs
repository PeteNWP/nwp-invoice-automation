using Microsoft.Extensions.Options;

namespace Nwp.InvoiceAutomation.Web.Services;

public interface ISupplierInvoicePostingEnqueuer
{
    Task EnqueueIfEnabledAsync(Guid capturedDocumentId, CancellationToken cancellationToken);
}

public sealed class SupplierInvoicePostingEnqueuer : ISupplierInvoicePostingEnqueuer
{
    private readonly ISupplierInvoicePostingRepository _repository;
    private readonly IOptions<SupplierInvoicePostingOptions> _options;
    public SupplierInvoicePostingEnqueuer(ISupplierInvoicePostingRepository repository, IOptions<SupplierInvoicePostingOptions> options)
    { _repository=repository; _options=options; }
    public async Task EnqueueIfEnabledAsync(Guid capturedDocumentId, CancellationToken cancellationToken)
    {
        if (_options.Value.Enabled) _ = await _repository.EnqueueAsync(capturedDocumentId,cancellationToken);
    }
}
