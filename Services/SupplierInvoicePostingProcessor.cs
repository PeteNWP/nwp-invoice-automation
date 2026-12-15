using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Nwp.InvoiceAutomation.Web.Services;

public sealed class SupplierInvoicePostingProcessor
{
    private readonly string _erpConnectionString;
    private readonly IGraphDocumentClient _graph;
    private readonly ISupplierInvoiceFileStore _files;
    private readonly SupplierInvoicePostingOptions _options;

    public SupplierInvoicePostingProcessor(IConfiguration configuration, IGraphDocumentClient graph,
        ISupplierInvoiceFileStore files, IOptions<SupplierInvoicePostingOptions> options)
    {
        _erpConnectionString = configuration.GetConnectionString("NwpTradingSystem")
            ?? throw new InvalidOperationException("ConnectionStrings:NwpTradingSystem is not configured.");
        _graph = graph; _files = files; _options = options.Value;
    }

    public async Task ProcessAsync(SupplierInvoicePostingItem item, CancellationToken cancellationToken)
    {
        if (_options.DocumentTypeOid == Guid.Empty) throw new InvalidOperationException("SupplierInvoicePosting:DocumentTypeOid is required.");
        if (!string.Equals(_options.DocumentTypeCode, "SINV", StringComparison.Ordinal))
            throw new InvalidOperationException("Supplier Invoice document type code must be SINV.");
        var currency = item.Currency?.Trim().ToUpperInvariant();
        if (currency is not { Length: 3 }) throw new InvalidOperationException("The approved invoice has no valid three-character currency code.");

        await using var connection = new SqlConnection(_erpConnectionString);
        await connection.OpenAsync(cancellationToken);
        var validation = await ValidateAndGetRootAsync(connection, currency, cancellationToken);
        var fileName = SupplierInvoiceFileName.Create(item.InvoiceNumber, item.OriginalFileName, item.CapturedDocumentId);
        var destination = Path.Combine(validation.Root, item.SupplierOid.Trim(), _options.DocumentTypeCode, fileName);

        using (var content = await _graph.DownloadDriveItemAsync(item.SiteId,item.DriveId,item.ItemId,item.OriginalFileName,"application/pdf",cancellationToken))
            await _files.StoreAsync(content.Stream, destination, cancellationToken);

        // The deterministic TargetOID and filename make a retry after either side succeeded safe.
        const string insert = """
            SET XACT_ABORT ON; BEGIN TRANSACTION;
            IF EXISTS (SELECT 1 FROM NWPDev.dbo.SupplierInvoicesReceived WITH (UPDLOCK,HOLDLOCK) WHERE OID=@OID)
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM NWPDev.dbo.SupplierInvoicesReceived WHERE OID=@OID AND DocumentFileName=@DocumentFileName)
                    THROW 51001, 'The persisted ERP target OID belongs to a different document.', 1;
            END
            ELSE
                INSERT NWPDev.dbo.SupplierInvoicesReceived
                    (OID,SupplierOID,PLDocumentTypeOID,DocumentFileName,ReceivedDate,InvoiceNo,InvoiceReference,InvoiceDate,InvoiceCurrencyOID,InvoiceTotal,Created)
                VALUES
                    (@OID,@SupplierOID,@DocumentTypeOID,@DocumentFileName,@ReceivedDate,@InvoiceNo,@InvoiceReference,@InvoiceDate,@Currency,@Total,SYSUTCDATETIME());
            COMMIT;
            """;
        await using var command = new SqlCommand(insert, connection);
        command.Parameters.Add("@OID",SqlDbType.UniqueIdentifier).Value=item.TargetOid;
        Add(command,"@SupplierOID",SqlDbType.Char,15,item.SupplierOid.Trim());
        command.Parameters.Add("@DocumentTypeOID",SqlDbType.UniqueIdentifier).Value=_options.DocumentTypeOid;
        Add(command,"@DocumentFileName",SqlDbType.VarChar,255,fileName);
        command.Parameters.Add("@ReceivedDate",SqlDbType.DateTime).Value=item.ReceivedAt.UtcDateTime;
        Add(command,"@InvoiceNo",SqlDbType.VarChar,50,item.InvoiceNumber);
        Add(command,"@InvoiceReference",SqlDbType.VarChar,50,item.Reference);
        // The live ERP column is datetime. Send a typed midnight DateTime rather than date text.
        var invoiceDate=command.Parameters.Add("@InvoiceDate",SqlDbType.DateTime);
        invoiceDate.Value=ToSqlInvoiceDateTime(item.InvoiceDate) ?? (object)DBNull.Value;
        Add(command,"@Currency",SqlDbType.Char,3,validation.CurrencyOid);
        var total=command.Parameters.Add("@Total",SqlDbType.Money); total.Value=item.Total ?? (object)DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal const string ValidationSql = """
        SELECT
          (SELECT TOP (1) [Value] FROM NWPDev.dbo._InternalSettings WHERE [Attribute]='ERPDocsPath_Supplier'),
          (SELECT TOP (1) Code FROM NWPDev.dbo.PL_DocumentTypes WHERE OID=@DocumentTypeOID AND TypeSupplier=1),
          (SELECT TOP (1) O_I_D FROM NWPDev.dbo.PL_Currencies WHERE Code=@Currency AND Active=-1);
        """;

    private async Task<(string Root, string CurrencyOid)> ValidateAndGetRootAsync(SqlConnection connection, string currency, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(ValidationSql,connection);
        command.Parameters.Add("@DocumentTypeOID",SqlDbType.UniqueIdentifier).Value=_options.DocumentTypeOid;
        Add(command,"@Currency",SqlDbType.Char,3,currency);
        await using var reader=await command.ExecuteReaderAsync(cancellationToken); await reader.ReadAsync(cancellationToken);
        var root=reader.IsDBNull(0)?null:reader.GetString(0); var code=reader.IsDBNull(1)?null:reader.GetString(1); var foundCurrency=reader.IsDBNull(2)?null:reader.GetString(2);
        if (string.IsNullOrWhiteSpace(root)) throw new InvalidOperationException("NWPDev setting ERPDocsPath_Supplier is missing.");
        if (!string.Equals(code,"SINV",StringComparison.Ordinal)) throw new InvalidOperationException("Configured document type is not the active Supplier Invoice type SINV.");
        if (string.IsNullOrWhiteSpace(foundCurrency)) throw new InvalidOperationException($"Active currency code {currency} does not exist in NWPDev.dbo.PL_Currencies.");
        return (root.Trim(), foundCurrency.Trim());
    }

    internal static DateTime? ToSqlInvoiceDateTime(DateOnly? value) => value?.ToDateTime(TimeOnly.MinValue);

    private static void Add(SqlCommand command,string name,SqlDbType type,int size,object? value)
    { var parameter=command.Parameters.Add(name,type,size); parameter.Value=string.IsNullOrWhiteSpace(value?.ToString())?DBNull.Value:value; }
}

public sealed class SupplierInvoicePostingWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes; private readonly IOptions<SupplierInvoicePostingOptions> _options; private readonly ILogger<SupplierInvoicePostingWorker> _logger;
    public SupplierInvoicePostingWorker(IServiceScopeFactory scopes,IOptions<SupplierInvoicePostingOptions> options,ILogger<SupplierInvoicePostingWorker> logger)
    { _scopes=scopes;_options=options;_logger=logger; }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Value.Enabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            using var scope=_scopes.CreateScope();
            var repository=scope.ServiceProvider.GetRequiredService<ISupplierInvoicePostingRepository>();
            var processor=scope.ServiceProvider.GetRequiredService<SupplierInvoicePostingProcessor>();
            var item=await repository.ClaimAsync(_options.Value.MaxAttempts,stoppingToken);
            if (item is null) { await Task.Delay(TimeSpan.FromSeconds(Math.Max(5,_options.Value.PollSeconds)),stoppingToken); continue; }
            try { await processor.ProcessAsync(item,stoppingToken); await repository.MarkPostedAsync(item.Id,stoppingToken); }
            catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested) { throw; }
            catch(Exception ex) { _logger.LogError(ex,"ERP posting failed for captured document {DocumentId}.",item.CapturedDocumentId); await repository.MarkFailedAsync(item.Id,ex.Message,stoppingToken); }
        }
    }
}
