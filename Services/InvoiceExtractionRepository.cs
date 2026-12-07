using System.Data;
using Microsoft.Data.SqlClient;
using Nwp.InvoiceAutomation.Web.Models;

namespace Nwp.InvoiceAutomation.Web.Services;

public interface IInvoiceExtractionRepository
{
    Task<InvoiceExtractionResult> UpsertAsync(InvoiceExtractionRequest request, CancellationToken cancellationToken);
    Task<IReadOnlyDictionary<(string DriveId, string DriveItemId), InvoiceExtraction>> GetBatchAsync(
        IEnumerable<(string DriveId, string DriveItemId)> keys,
        ExtractionReadMode mode,
        CancellationToken cancellationToken);
    Task SaveReviewAsync(InvoiceExtractionReview review, CancellationToken cancellationToken);
}

public enum ExtractionReadMode
{
    HeadersOnly,
    Full
}

public sealed class InvoiceExtractionRepository : IInvoiceExtractionRepository
{
    private readonly string? _connectionString;

    public InvoiceExtractionRepository(IConfiguration configuration) =>
        _connectionString = configuration.GetConnectionString("InvoiceAutomation");

    private SqlConnection CreateConnection() => !string.IsNullOrWhiteSpace(_connectionString)
        ? new SqlConnection(_connectionString)
        : throw new InvalidOperationException("ConnectionStrings:InvoiceAutomation is not configured.");

    public async Task<InvoiceExtractionResult> UpsertAsync(InvoiceExtractionRequest request, CancellationToken cancellationToken)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        try
        {
            const string headerSql = """
                DECLARE @Id bigint, @Created bit = 0;
                SELECT @Id = Id FROM dbo.InvoiceExtraction WITH (UPDLOCK, HOLDLOCK)
                WHERE DriveId = @DriveId AND DriveItemId = @DriveItemId;
                IF @Id IS NULL
                BEGIN
                    INSERT dbo.InvoiceExtraction
                        (DriveId, DriveItemId, SiteId, SupplierName, InvoiceNumber, InvoiceDate, Reference, Currency, Total, Confidence, Model, ExtractedAt, RawResponse)
                    VALUES
                        (@DriveId, @DriveItemId, @SiteId, @SupplierName, @InvoiceNumber, @InvoiceDate, @Reference, @Currency, @Total, @Confidence, @Model, @ExtractedAt, @RawResponse);
                    SET @Id = SCOPE_IDENTITY(); SET @Created = 1;
                END
                ELSE IF NOT EXISTS (SELECT 1 FROM dbo.InvoiceExtraction WHERE Id=@Id AND ReviewStatus=2)
                    UPDATE dbo.InvoiceExtraction SET SiteId=@SiteId, SupplierName=@SupplierName, InvoiceNumber=@InvoiceNumber,
                        InvoiceDate=@InvoiceDate, Reference=@Reference, Currency=@Currency, Total=@Total, Confidence=@Confidence,
                        Model=@Model, ExtractedAt=@ExtractedAt, RawResponse=@RawResponse, UpdatedAt=SYSUTCDATETIME() WHERE Id=@Id;
                SELECT @Id, @Created,
                    CONVERT(bit, CASE WHEN @Created=1 OR NOT EXISTS (SELECT 1 FROM dbo.InvoiceExtraction WHERE Id=@Id AND ReviewStatus=2) THEN 1 ELSE 0 END);
                """;
            await using var command = new SqlCommand(headerSql, connection, transaction);
            Add(command, "@DriveId", SqlDbType.NVarChar, 200, request.DriveId.Trim());
            Add(command, "@DriveItemId", SqlDbType.NVarChar, 200, request.DriveItemId.Trim());
            Add(command, "@SiteId", SqlDbType.NVarChar, 200, Clean(request.SiteId));
            Add(command, "@SupplierName", SqlDbType.NVarChar, 300, Clean(request.SupplierName));
            Add(command, "@InvoiceNumber", SqlDbType.NVarChar, 100, Clean(request.InvoiceNumber));
            Add(command, "@InvoiceDate", SqlDbType.Date, null, request.InvoiceDate?.ToDateTime(TimeOnly.MinValue));
            Add(command, "@Reference", SqlDbType.NVarChar, 100, Clean(request.Reference));
            Add(command, "@Currency", SqlDbType.Char, 3, Clean(request.Currency)?.ToUpperInvariant());
            AddDecimal(command, "@Total", request.Total, 18, 4);
            AddDecimal(command, "@Confidence", request.Confidence, 6, 5);
            Add(command, "@Model", SqlDbType.NVarChar, 100, Clean(request.Model));
            Add(command, "@ExtractedAt", SqlDbType.DateTimeOffset, null, request.ExtractedAt ?? DateTimeOffset.UtcNow);
            Add(command, "@RawResponse", SqlDbType.NVarChar, -1, Clean(request.RawResponse));

            long id; bool created; bool written;
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                await reader.ReadAsync(cancellationToken);
                id = reader.GetInt64(0); created = reader.GetBoolean(1); written = reader.GetBoolean(2);
            }

            // Approved human corrections are immutable to worker retries/reprocessing.
            await using (var delete = new SqlCommand("DELETE dbo.InvoiceExtractionLine WHERE InvoiceExtractionId=@Id AND NOT EXISTS (SELECT 1 FROM dbo.InvoiceExtraction WHERE Id=@Id AND ReviewStatus=2)", connection, transaction))
            {
                delete.Parameters.Add("@Id", SqlDbType.BigInt).Value = id;
                await delete.ExecuteNonQueryAsync(cancellationToken);
            }
            const string lineSql = "INSERT dbo.InvoiceExtractionLine (InvoiceExtractionId,LineNumber,Sku,Description,Quantity,UnitPrice,LineTotal) SELECT @Id,@LineNumber,@Sku,@Description,@Quantity,@UnitPrice,@LineTotal WHERE NOT EXISTS (SELECT 1 FROM dbo.InvoiceExtraction WHERE Id=@Id AND ReviewStatus=2)";
            foreach (var line in request.Lines)
            {
                await using var insert = new SqlCommand(lineSql, connection, transaction);
                insert.Parameters.Add("@Id", SqlDbType.BigInt).Value = id;
                insert.Parameters.Add("@LineNumber", SqlDbType.Int).Value = line.LineNumber;
                Add(insert, "@Sku", SqlDbType.NVarChar, 100, Clean(line.Sku));
                Add(insert, "@Description", SqlDbType.NVarChar, 1000, line.Description.Trim());
                AddDecimal(insert, "@Quantity", line.Quantity, 18, 4);
                AddDecimal(insert, "@UnitPrice", line.UnitPrice, 18, 4);
                AddDecimal(insert, "@LineTotal", line.LineTotal, 18, 4);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            // Promote a learned supplier identity for new/open invoices only. ResolvedAt and
            // non-null identity columns protect explicit human decisions; approved/corrected
            // extraction history is likewise immutable.
            const string applyIdentitySql = """
                UPDATE d
                   SET SupplierMasterName=m.NwpSupplierName,
                       NwpSupplierOID=m.NwpSupplierOID,
                       NwpSupplierReference=m.NwpSupplierReference,
                       UpdatedAt=SYSUTCDATETIME()
                  FROM dbo.CapturedDocument d
                  INNER JOIN dbo.SupplierIdentityMapping m
                    ON m.NormalizedObservedSupplierName=LOWER(LTRIM(RTRIM(@SupplierName)))
                   AND m.IsActive=1
                 WHERE d.DriveId=@DriveId AND d.GraphItemId=@DriveItemId
                   AND d.IsDeleted=0
                   AND d.ResolvedAt IS NULL
                   AND (d.ResolvedStatus IS NULL OR d.ResolvedStatus IN (0,2,4))
                   AND d.SupplierMasterName IS NULL
                   AND d.NwpSupplierOID IS NULL
                   AND d.NwpSupplierReference IS NULL
                   AND EXISTS (SELECT 1 FROM dbo.InvoiceExtraction x WHERE x.Id=@Id AND x.ReviewStatus=0);
                """;
            await using (var applyIdentity = new SqlCommand(applyIdentitySql, connection, transaction))
            {
                applyIdentity.Parameters.Add("@Id", SqlDbType.BigInt).Value = id;
                Add(applyIdentity, "@DriveId", SqlDbType.NVarChar, 200, request.DriveId.Trim());
                Add(applyIdentity, "@DriveItemId", SqlDbType.NVarChar, 200, request.DriveItemId.Trim());
                Add(applyIdentity, "@SupplierName", SqlDbType.NVarChar, 300, Clean(request.SupplierName));
                await applyIdentity.ExecuteNonQueryAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
            return new InvoiceExtractionResult(id, created, written ? request.Lines.Count : 0, written);
        }
        catch { await transaction.RollbackAsync(CancellationToken.None); throw; }
    }

    public async Task<IReadOnlyDictionary<(string DriveId, string DriveItemId), InvoiceExtraction>> GetBatchAsync(
        IEnumerable<(string DriveId, string DriveItemId)> keys,
        ExtractionReadMode mode,
        CancellationToken cancellationToken)
    {
        var distinct = keys.Distinct().ToList();
        if (distinct.Count == 0) return new Dictionary<(string, string), InvoiceExtraction>();
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        var result = new Dictionary<(string, string), InvoiceExtraction>();
        foreach (var batch in distinct.Chunk(500))
        {
            await using var command = BuildBatchReadCommand(connection, batch, mode);
            await ReadBatchAsync(command, mode, result, cancellationToken);
        }
        return result;
    }

    internal static SqlCommand BuildBatchReadCommand(
        SqlConnection connection,
        IReadOnlyList<(string DriveId, string DriveItemId)> keys,
        ExtractionReadMode mode)
    {
        if (keys.Count is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(keys));
        var command = connection.CreateCommand();
        var values = new List<string>(keys.Count);
        for (var i = 0; i < keys.Count; i++)
        {
            values.Add($"(@d{i},@i{i})");
            Add(command, $"@d{i}", SqlDbType.NVarChar, 200, keys[i].DriveId);
            Add(command, $"@i{i}", SqlDbType.NVarChar, 200, keys[i].DriveItemId);
        }

        var details = mode == ExtractionReadMode.Full
            ? ",e.RawResponse,l.LineNumber,l.Sku,l.Description,l.Quantity,l.UnitPrice,l.LineTotal"
            : "";
        var lineJoin = mode == ExtractionReadMode.Full
            ? "LEFT JOIN dbo.InvoiceExtractionLine l ON l.InvoiceExtractionId=e.Id"
            : "";
        var orderBy = mode == ExtractionReadMode.Full ? ",l.LineNumber" : "";
        command.CommandText = $"""
            SELECT e.Id,e.DriveId,e.DriveItemId,e.SiteId,e.SupplierName,e.InvoiceNumber,e.InvoiceDate,e.Reference,e.Currency,e.Total,e.Confidence,e.Model,e.ExtractedAt,
                   e.ReviewStatus,e.ReviewedAt,e.ReviewedBy,e.ReviewNote,e.ReviewRevision{details}
            FROM dbo.InvoiceExtraction e
            INNER JOIN (VALUES {string.Join(',', values)}) requested(DriveId,DriveItemId)
                ON requested.DriveId=e.DriveId AND requested.DriveItemId=e.DriveItemId
            {lineJoin}
            ORDER BY e.Id{orderBy}
            """;
        return command;
    }

    private static async Task ReadBatchAsync(
        SqlCommand command,
        ExtractionReadMode mode,
        IDictionary<(string DriveId, string DriveItemId), InvoiceExtraction> result,
        CancellationToken cancellationToken)
    {
        var builders = new Dictionary<long, (InvoiceExtraction Header, List<InvoiceExtractionLine> Lines)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetInt64(0);
            if (!builders.TryGetValue(id, out var entry))
            {
                entry = (new InvoiceExtraction { Id=id, DriveId=reader.GetString(1), DriveItemId=reader.GetString(2), SiteId=NullableString(reader,3), SupplierName=NullableString(reader,4), InvoiceNumber=NullableString(reader,5), InvoiceDate=reader.IsDBNull(6)?null:DateOnly.FromDateTime(reader.GetDateTime(6)), Reference=NullableString(reader,7), Currency=NullableString(reader,8), Total=NullableDecimal(reader,9), Confidence=NullableDecimal(reader,10), Model=NullableString(reader,11), ExtractedAt=reader.GetDateTimeOffset(12), ReviewStatus=(ExtractionReviewStatus)reader.GetByte(13), ReviewedAt=reader.IsDBNull(14)?null:reader.GetDateTimeOffset(14), ReviewedBy=NullableString(reader,15), ReviewNote=NullableString(reader,16), ReviewRevision=reader.GetInt64(17), RawResponse=mode == ExtractionReadMode.Full ? NullableString(reader,18) : null }, []);
                builders[id] = entry;
            }
            if (mode == ExtractionReadMode.Full && !reader.IsDBNull(19)) entry.Lines.Add(new InvoiceExtractionLine { LineNumber=reader.GetInt32(19), Sku=NullableString(reader,20), Description=reader.GetString(21), Quantity=NullableDecimal(reader,22), UnitPrice=NullableDecimal(reader,23), LineTotal=NullableDecimal(reader,24) });
        }
        foreach (var entry in builders.Values)
        {
            var header = entry.Header;
            result[(header.DriveId, header.DriveItemId)] = new InvoiceExtraction { Id=header.Id, DriveId=header.DriveId, DriveItemId=header.DriveItemId, SiteId=header.SiteId, SupplierName=header.SupplierName, InvoiceNumber=header.InvoiceNumber, InvoiceDate=header.InvoiceDate, Reference=header.Reference, Currency=header.Currency, Total=header.Total, Confidence=header.Confidence, Model=header.Model, ExtractedAt=header.ExtractedAt, ReviewStatus=header.ReviewStatus, ReviewedAt=header.ReviewedAt, ReviewedBy=header.ReviewedBy, ReviewNote=header.ReviewNote, ReviewRevision=header.ReviewRevision, RawResponse=header.RawResponse, Lines=entry.Lines };
        }
    }

    public async Task SaveReviewAsync(InvoiceExtractionReview review, CancellationToken cancellationToken)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        const string sql = """
            UPDATE dbo.InvoiceExtraction SET SupplierName=@SupplierName, InvoiceNumber=@InvoiceNumber,
                InvoiceDate=@InvoiceDate, Reference=@Reference, Currency=@Currency, Total=@Total,
                ReviewStatus=@ReviewStatus, ReviewedAt=SYSUTCDATETIME(), ReviewedBy=@ReviewedBy,
                ReviewNote=@ReviewNote, ReviewRevision=ReviewRevision+1, UpdatedAt=SYSUTCDATETIME()
            WHERE Id=@Id AND ReviewRevision=@ExpectedRevision;
            """;
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.Add("@Id", SqlDbType.BigInt).Value=review.Id;
        command.Parameters.Add("@ExpectedRevision", SqlDbType.BigInt).Value=review.ExpectedRevision;
        Add(command,"@SupplierName",SqlDbType.NVarChar,300,Clean(review.SupplierName));
        Add(command,"@InvoiceNumber",SqlDbType.NVarChar,100,Clean(review.InvoiceNumber));
        Add(command,"@InvoiceDate",SqlDbType.Date,null,review.InvoiceDate?.ToDateTime(TimeOnly.MinValue));
        Add(command,"@Reference",SqlDbType.NVarChar,100,Clean(review.Reference));
        Add(command,"@Currency",SqlDbType.Char,3,Clean(review.Currency)?.ToUpperInvariant());
        AddDecimal(command,"@Total",review.Total,18,4);
        command.Parameters.Add("@ReviewStatus",SqlDbType.TinyInt).Value=(byte)(review.Approve?ExtractionReviewStatus.Approved:ExtractionReviewStatus.Corrected);
        Add(command,"@ReviewedBy",SqlDbType.NVarChar,320,Clean(review.ReviewedBy));
        Add(command,"@ReviewNote",SqlDbType.NVarChar,1000,Clean(review.ReviewNote));
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1) { await transaction.RollbackAsync(CancellationToken.None); throw new InvoiceExtractionConcurrencyException(); }
        await using (var delete = new SqlCommand("DELETE dbo.InvoiceExtractionLine WHERE InvoiceExtractionId=@Id",connection,transaction)) { delete.Parameters.Add("@Id",SqlDbType.BigInt).Value=review.Id; await delete.ExecuteNonQueryAsync(cancellationToken); }
        const string lineSql="INSERT dbo.InvoiceExtractionLine (InvoiceExtractionId,LineNumber,Sku,Description,Quantity,UnitPrice,LineTotal) VALUES (@Id,@LineNumber,@Sku,@Description,@Quantity,@UnitPrice,@LineTotal)";
        foreach(var line in review.Lines)
        {
            await using var insert=new SqlCommand(lineSql,connection,transaction); insert.Parameters.Add("@Id",SqlDbType.BigInt).Value=review.Id; insert.Parameters.Add("@LineNumber",SqlDbType.Int).Value=line.LineNumber;
            Add(insert,"@Sku",SqlDbType.NVarChar,100,Clean(line.Sku)); Add(insert,"@Description",SqlDbType.NVarChar,1000,line.Description.Trim()); AddDecimal(insert,"@Quantity",line.Quantity,18,4); AddDecimal(insert,"@UnitPrice",line.UnitPrice,18,4); AddDecimal(insert,"@LineTotal",line.LineTotal,18,4); await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static string? NullableString(SqlDataReader r,int i)=>r.IsDBNull(i)?null:r.GetString(i);
    private static decimal? NullableDecimal(SqlDataReader r,int i)=>r.IsDBNull(i)?null:r.GetDecimal(i);
    private static void Add(SqlCommand c,string name,SqlDbType type,int? size,object? value) { var p=size.HasValue?c.Parameters.Add(name,type,size.Value):c.Parameters.Add(name,type); p.Value=value??DBNull.Value; }
    private static void AddDecimal(SqlCommand c,string name,decimal? value,byte precision,byte scale) { var p=c.Parameters.Add(name,SqlDbType.Decimal); p.Precision=precision;p.Scale=scale;p.Value=value??(object)DBNull.Value; }
}
