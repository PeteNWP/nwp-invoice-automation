using System.Data;
using Microsoft.Data.SqlClient;

namespace Nwp.InvoiceAutomation.Web.Services;

public sealed record SupplierInvoicePostingItem(
    long Id, Guid CapturedDocumentId, Guid TargetOid, string SiteId, string DriveId, string ItemId,
    string OriginalFileName, string SupplierOid, DateTimeOffset ReceivedAt, string? InvoiceNumber,
    string? Reference, DateOnly? InvoiceDate, string? Currency, decimal? Total);

public interface ISupplierInvoicePostingRepository
{
    Task<Guid> EnqueueAsync(Guid capturedDocumentId, CancellationToken cancellationToken);
    Task<SupplierInvoicePostingItem?> ClaimAsync(int maxAttempts, CancellationToken cancellationToken);
    Task MarkPostedAsync(long id, CancellationToken cancellationToken);
    Task MarkFailedAsync(long id, string error, CancellationToken cancellationToken);
}

public sealed class SupplierInvoicePostingRepository : ISupplierInvoicePostingRepository
{
    private readonly string _connectionString;
    public SupplierInvoicePostingRepository(IConfiguration configuration) =>
        _connectionString = configuration.GetConnectionString("InvoiceAutomation")
            ?? throw new InvalidOperationException("ConnectionStrings:InvoiceAutomation is not configured.");

    public async Task<Guid> EnqueueAsync(Guid capturedDocumentId, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        const string sql = """
            SET XACT_ABORT ON; BEGIN TRANSACTION;
            DECLARE @TargetOID uniqueidentifier;
            SELECT @TargetOID=TargetOID FROM dbo.SupplierInvoicePostingOutbox WITH (UPDLOCK,HOLDLOCK)
             WHERE CapturedDocumentId=@CapturedDocumentId;
            IF @TargetOID IS NULL
            BEGIN
                IF NOT EXISTS (
                    SELECT 1 FROM dbo.CapturedDocument d
                    JOIN dbo.InvoiceExtraction e ON e.DriveId=d.DriveId AND e.DriveItemId=d.GraphItemId
                    WHERE d.Id=@CapturedDocumentId AND d.IsDeleted=0 AND d.ResolvedAt IS NOT NULL
                      AND d.ResolvedStatus=1 AND e.ReviewStatus=2)
                    THROW 51000, 'The invoice must be locally approved and resolved before ERP enqueue.', 1;
                SET @TargetOID=NEWID();
                INSERT dbo.SupplierInvoicePostingOutbox(CapturedDocumentId,TargetOID) VALUES(@CapturedDocumentId,@TargetOID);
            END
            COMMIT; SELECT @TargetOID;
            """;
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@CapturedDocumentId", SqlDbType.UniqueIdentifier).Value = capturedDocumentId;
        return (Guid)(await command.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("ERP enqueue did not return a target OID."));
    }

    public async Task<SupplierInvoicePostingItem?> ClaimAsync(int maxAttempts, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        const string sql = """
            ;WITH nextItem AS (
                SELECT TOP (1) o.Id,o.Status,o.Attempts,o.StartedAt,o.UpdatedAt
                FROM dbo.SupplierInvoicePostingOutbox o WITH (UPDLOCK,READPAST,ROWLOCK)
                WHERE (o.Status IN (0,2) OR (o.Status=1 AND o.StartedAt<DATEADD(minute,-15,SYSUTCDATETIME())))
                  AND o.Attempts < @MaxAttempts
                  AND (o.NextAttemptAt IS NULL OR o.NextAttemptAt <= SYSUTCDATETIME())
                ORDER BY o.Id)
            UPDATE nextItem SET Status=1,Attempts=Attempts+1,StartedAt=SYSUTCDATETIME(),UpdatedAt=SYSUTCDATETIME()
            OUTPUT inserted.Id;
            """;
        await using var claim = new SqlCommand(sql, connection);
        claim.Parameters.Add("@MaxAttempts", SqlDbType.Int).Value = maxAttempts;
        var claimed = await claim.ExecuteScalarAsync(cancellationToken);
        if (claimed is null) return null;
        var id = Convert.ToInt64(claimed);
        const string select = """
            SELECT o.Id,o.CapturedDocumentId,o.TargetOID,d.SiteId,d.DriveId,d.GraphItemId,d.AttachmentName,d.NwpSupplierOID,
                   COALESCE(d.ReceivedAt,CONVERT(datetimeoffset,d.ReceivedDate)),e.InvoiceNumber,e.Reference,e.InvoiceDate,e.Currency,e.Total
            FROM dbo.SupplierInvoicePostingOutbox o
            JOIN dbo.CapturedDocument d ON d.Id=o.CapturedDocumentId
            JOIN dbo.InvoiceExtraction e ON e.DriveId=d.DriveId AND e.DriveItemId=d.GraphItemId
            WHERE o.Id=@Id;
            """;
        await using var command = new SqlCommand(select, connection);
        command.Parameters.Add("@Id", SqlDbType.BigInt).Value = id;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("Claimed ERP outbox item has no approved source record.");
        return new SupplierInvoicePostingItem(reader.GetInt64(0),reader.GetGuid(1),reader.GetGuid(2),reader.GetString(3),reader.GetString(4),reader.GetString(5),reader.GetString(6),reader.GetString(7),reader.GetDateTimeOffset(8),
            reader.IsDBNull(9)?null:reader.GetString(9),reader.IsDBNull(10)?null:reader.GetString(10),reader.IsDBNull(11)?null:DateOnly.FromDateTime(reader.GetDateTime(11)),reader.IsDBNull(12)?null:reader.GetString(12),reader.IsDBNull(13)?null:reader.GetDecimal(13));
    }

    public Task MarkPostedAsync(long id, CancellationToken cancellationToken) => UpdateAsync(id, true, null, cancellationToken);
    public Task MarkFailedAsync(long id, string error, CancellationToken cancellationToken) => UpdateAsync(id, false, error, cancellationToken);
    private async Task UpdateAsync(long id, bool posted, string? error, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString); await connection.OpenAsync(cancellationToken);
        var sql = posted
            ? "UPDATE dbo.SupplierInvoicePostingOutbox SET Status=3,PostedAt=SYSUTCDATETIME(),LastError=NULL,UpdatedAt=SYSUTCDATETIME() WHERE Id=@Id"
            : "UPDATE dbo.SupplierInvoicePostingOutbox SET Status=2,LastError=@Error,NextAttemptAt=DATEADD(minute,5,SYSUTCDATETIME()),UpdatedAt=SYSUTCDATETIME() WHERE Id=@Id";
        await using var command = new SqlCommand(sql, connection); command.Parameters.Add("@Id",SqlDbType.BigInt).Value=id;
        if (!posted) command.Parameters.Add("@Error",SqlDbType.NVarChar,2000).Value=(object?)error?[..Math.Min(error.Length,2000)] ?? DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
