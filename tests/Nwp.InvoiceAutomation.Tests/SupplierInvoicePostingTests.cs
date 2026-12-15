using Microsoft.Extensions.Options;
using Nwp.InvoiceAutomation.Web.Services;
using Xunit;

namespace Nwp.InvoiceAutomation.Tests;

public sealed class SupplierInvoicePostingTests
{
    [Fact]
    public void FileName_IsDeterministicSafeCollisionResistantAndWithinSqlLimit()
    {
        var id=Guid.Parse("11111111-2222-3333-4444-555555555555");
        var first=SupplierInvoiceFileName.Create(" INV/123:*? " + new string('x',300),"Attachment.PDF",id);
        var second=SupplierInvoiceFileName.Create(" INV/123:*? " + new string('x',300),"Attachment.PDF",id);
        Assert.Equal(first,second);
        Assert.StartsWith("Invoice INV_123___",first);
        Assert.EndsWith("_11111111222233334444555555555555.pdf",first);
        Assert.True(first.Length<=255);
        Assert.DoesNotContain('/',first);
    }

    [Fact]
    public async Task FileStore_RetryAcceptsMatchingFile_ButNeverOverwritesDifferentFile()
    {
        var directory=Path.Combine(Path.GetTempPath(),"nwp-posting-tests-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path=Path.Combine(directory,"invoice.pdf"); var store=new SupplierInvoiceFileStore();
            await store.StoreAsync(new MemoryStream("same"u8.ToArray()),path,default);
            await store.StoreAsync(new MemoryStream("same"u8.ToArray()),path,default);
            var exception=await Assert.ThrowsAsync<IOException>(()=>store.StoreAsync(new MemoryStream("different"u8.ToArray()),path,default));
            Assert.Contains("Refusing to overwrite",exception.Message);
            Assert.Equal("same",await File.ReadAllTextAsync(path));
        }
        finally { Directory.Delete(directory,true); }
    }

    [Theory]
    [InlineData("12345", "Invoice 12345_11111111222233334444555555555555.pdf")]
    [InlineData("Invoice 12345", "Invoice 12345_11111111222233334444555555555555.pdf")]
    [InlineData("invoice 12345", "invoice 12345_11111111222233334444555555555555.pdf")]
    public void FileName_PrefixesInvoiceNumberWithoutDuplicatingExistingPrefix(string invoiceNumber, string expected)
    {
        var id=Guid.Parse("11111111-2222-3333-4444-555555555555");
        Assert.Equal(expected,SupplierInvoiceFileName.Create(invoiceNumber,"Attachment.pdf",id));
    }

    [Fact]
    public void FileName_FallsBackToOriginalStem_WhenInvoiceNumberMissing()
    {
        var result=SupplierInvoiceFileName.Create(null,"Attachment.pdf",Guid.Empty);
        Assert.StartsWith("Attachment_",result);
    }

    [Fact]
    public void LiveInvoiceDateMapping_IsTypedDateTimeAtMidnight()
    {
        var result=SupplierInvoicePostingProcessor.ToSqlInvoiceDateTime(new DateOnly(2026,12,7));
        Assert.Equal(new DateTime(2026,12,7,0,0,0),result);
        Assert.Null(SupplierInvoicePostingProcessor.ToSqlInvoiceDateTime(null));
    }

    [Fact]
    public void ValidationQuery_UsesVerifiedLiveErpColumnNames()
    {
        Assert.Contains("PL_DocumentTypes WHERE OID=@DocumentTypeOID",SupplierInvoicePostingProcessor.ValidationSql);
        Assert.DoesNotContain("PL_DocumentTypes WHERE O_I_D=@DocumentTypeOID",SupplierInvoicePostingProcessor.ValidationSql);
        Assert.Contains("PL_Currencies WHERE Code=@Currency AND Active=-1",SupplierInvoicePostingProcessor.ValidationSql);
    }

    [Fact]
    public async Task DisabledPosting_DoesNotEnqueue()
    {
        var repository=new FakeRepository();
        var enqueuer=new SupplierInvoicePostingEnqueuer(repository,Options.Create(new SupplierInvoicePostingOptions { Enabled=false }));
        await enqueuer.EnqueueIfEnabledAsync(Guid.NewGuid(),default);
        Assert.Equal(0,repository.EnqueueCalls);
    }

    private sealed class FakeRepository : ISupplierInvoicePostingRepository
    {
        public int EnqueueCalls { get; private set; }
        public Task<Guid> EnqueueAsync(Guid capturedDocumentId,CancellationToken cancellationToken) { EnqueueCalls++; return Task.FromResult(Guid.NewGuid()); }
        public Task<SupplierInvoicePostingItem?> ClaimAsync(int maxAttempts,CancellationToken cancellationToken)=>Task.FromResult<SupplierInvoicePostingItem?>(null);
        public Task MarkPostedAsync(long id,CancellationToken cancellationToken)=>Task.CompletedTask;
        public Task MarkFailedAsync(long id,string error,CancellationToken cancellationToken)=>Task.CompletedTask;
    }
}
