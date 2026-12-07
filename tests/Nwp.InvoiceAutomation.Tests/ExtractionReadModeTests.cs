using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Nwp.InvoiceAutomation.Web.Models;
using Nwp.InvoiceAutomation.Web.Services;
using Xunit;

namespace Nwp.InvoiceAutomation.Tests;

public sealed class ExtractionReadModeTests
{
    [Fact]
    public async Task AllAsync_LoadsExtractionHeadersOnly()
    {
        var fixture = CreateStore();

        var documents = await fixture.Store.AllAsync();

        Assert.Single(documents);
        Assert.Equal([ExtractionReadMode.HeadersOnly], fixture.Extractions.RequestedModes);
    }

    [Fact]
    public async Task GetAsync_LoadsFullExtraction_ForReviewAndQuickApproval()
    {
        var fixture = CreateStore();

        var document = await fixture.Store.GetAsync(fixture.Document.Id);

        Assert.NotNull(document);
        Assert.Equal([ExtractionReadMode.Full], fixture.Extractions.RequestedModes);
        Assert.Equal("raw response", document.Extraction?.RawResponse);
        Assert.Single(document.Extraction?.Lines ?? []);
    }

    [Fact]
    public void HeaderQuery_UsesValuesJoin_WithoutLinesOrRawResponse()
    {
        using var connection = new SqlConnection();
        using var command = InvoiceExtractionRepository.BuildBatchReadCommand(
            connection,
            [("drive-1", "item-1"), ("drive-2", "item-2")],
            ExtractionReadMode.HeadersOnly);

        Assert.Contains("INNER JOIN (VALUES", command.CommandText);
        Assert.DoesNotContain("InvoiceExtractionLine", command.CommandText);
        Assert.DoesNotContain("RawResponse", command.CommandText);
        Assert.Equal(4, command.Parameters.Count);
    }

    [Fact]
    public void FullQuery_LoadsLinesAndRawResponse()
    {
        using var connection = new SqlConnection();
        using var command = InvoiceExtractionRepository.BuildBatchReadCommand(
            connection,
            [("drive-1", "item-1")],
            ExtractionReadMode.Full);

        Assert.Contains("InvoiceExtractionLine", command.CommandText);
        Assert.Contains("RawResponse", command.CommandText);
    }

    private static StoreFixture CreateStore()
    {
        var document = new CapturedDocument
        {
            Id = Guid.NewGuid(),
            Subject = "Invoice INV-1",
            GraphDriveId = "drive-1",
            GraphItemId = "item-1"
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["DocumentSource"] = "Sql" }).Build();
        var documents = new FakeCapturedDocumentRepository(document);
        var extractions = new RecordingExtractionRepository();
        var store = new SqlCapturedDocumentStore(
            documents,
            new MockDocumentStore(configuration),
            configuration,
            extractions,
            NullLogger<SqlCapturedDocumentStore>.Instance);
        return new StoreFixture(store, document, extractions);
    }

    private sealed record StoreFixture(
        SqlCapturedDocumentStore Store,
        CapturedDocument Document,
        RecordingExtractionRepository Extractions);

    private sealed class RecordingExtractionRepository : IInvoiceExtractionRepository
    {
        public List<ExtractionReadMode> RequestedModes { get; } = [];

        public Task<IReadOnlyDictionary<(string DriveId, string DriveItemId), InvoiceExtraction>> GetBatchAsync(
            IEnumerable<(string DriveId, string DriveItemId)> keys,
            ExtractionReadMode mode,
            CancellationToken cancellationToken)
        {
            RequestedModes.Add(mode);
            var key = keys.Single();
            var extraction = new InvoiceExtraction
            {
                Id = 1,
                DriveId = key.DriveId,
                DriveItemId = key.DriveItemId,
                SupplierName = "Supplier One",
                InvoiceNumber = "INV-1",
                RawResponse = mode == ExtractionReadMode.Full ? "raw response" : null,
                Lines = mode == ExtractionReadMode.Full
                    ? [new InvoiceExtractionLine { LineNumber = 1, Description = "Apples" }]
                    : []
            };
            IReadOnlyDictionary<(string, string), InvoiceExtraction> result =
                new Dictionary<(string, string), InvoiceExtraction> { [key] = extraction };
            return Task.FromResult(result);
        }

        public Task<InvoiceExtractionResult> UpsertAsync(InvoiceExtractionRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task SaveReviewAsync(InvoiceExtractionReview review, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class FakeCapturedDocumentRepository(CapturedDocument document) : ICapturedDocumentRepository
    {
        public Task<IReadOnlyList<CapturedDocument>> GetAllAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CapturedDocument>>([document]);

        public Task<CapturedDocument?> GetAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(id == document.Id ? document : null);

        public Task<string?> GetDeltaLinkAsync(string syncKey, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task SetDeltaLinkAsync(string syncKey, string? deltaLink, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task ApplyDeltaAsync(string driveId, IReadOnlyList<CapturedDocument> upserts, IReadOnlyList<(string DriveId, string GraphItemId)> deletions, bool reconcileMissingAsDeleted, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> ResolveExceptionAsync(Guid id, ExceptionResolution resolution, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task RecordSyncRunAsync(string syncKey, DateTimeOffset startedAt, bool succeeded, string? error, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<ProcessingCandidate>> ClaimForProcessingAsync(int batchSize, DateOnly? cutoff, int maxAttempts, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task MarkProcessedAsync(Guid id, ProcessingOutcome outcome, string? classifiedDocumentType, string? error, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
