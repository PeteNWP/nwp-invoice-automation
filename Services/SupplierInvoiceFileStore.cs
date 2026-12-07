using System.Security.Cryptography;
using System.Text;

namespace Nwp.InvoiceAutomation.Web.Services;

public static class SupplierInvoiceFileName
{
    public static string Create(string? invoiceNumber, string originalName, Guid capturedDocumentId)
    {
        var extension = Path.GetExtension(originalName);
        if (!string.Equals(extension, ".pdf", StringComparison.OrdinalIgnoreCase)) extension = ".pdf";
        var preferred = Path.GetFileNameWithoutExtension(originalName);
        if (!string.IsNullOrWhiteSpace(invoiceNumber))
        {
            var trimmedInvoiceNumber = invoiceNumber.Trim();
            preferred = trimmedInvoiceNumber.StartsWith("Invoice ", StringComparison.OrdinalIgnoreCase)
                ? trimmedInvoiceNumber
                : $"Invoice {trimmedInvoiceNumber}";
        }
        // ERP storage is a Windows/UNC share; use the Windows invalid set even when tests run on Linux.
        var invalid = Path.GetInvalidFileNameChars().Concat("<>:\"/\\|?*").ToHashSet();
        var stem = new string((preferred ?? "invoice").Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim(' ', '.');
        if (string.IsNullOrWhiteSpace(stem)) stem = "invoice";
        var suffix = "_" + capturedDocumentId.ToString("N");
        var maxStem = 255 - suffix.Length - extension.Length;
        if (maxStem < 1) throw new InvalidOperationException("The source file extension is too long.");
        if (stem.Length > maxStem) stem = stem[..maxStem].TrimEnd(' ', '.');
        return stem + suffix + extension.ToLowerInvariant();
    }
}

public interface ISupplierInvoiceFileStore
{
    Task StoreAsync(Stream source, string destinationPath, CancellationToken cancellationToken);
}

public sealed class SupplierInvoiceFileStore : ISupplierInvoiceFileStore
{
    public async Task StoreAsync(Stream source, string destinationPath, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)
            ?? throw new InvalidOperationException("The ERP document destination has no directory."));
        var temp = destinationPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
                await source.CopyToAsync(output, cancellationToken);

            var tempInfo = new FileInfo(temp);
            var tempLength = tempInfo.Length;
            var tempHash = await HashAsync(temp, cancellationToken);
            if (File.Exists(destinationPath))
            {
                var existing = new FileInfo(destinationPath);
                var existingHash = await HashAsync(destinationPath, cancellationToken);
                if (existing.Length == tempLength && CryptographicOperations.FixedTimeEquals(tempHash, existingHash))
                    return;
                throw new IOException($"Refusing to overwrite a different existing ERP document: {destinationPath}");
            }

            File.Move(temp, destinationPath, overwrite: false); // atomic on the destination volume
            var final = new FileInfo(destinationPath);
            var finalHash = await HashAsync(destinationPath, cancellationToken);
            if (final.Length != tempLength || !CryptographicOperations.FixedTimeEquals(tempHash, finalHash))
                throw new IOException("ERP document verification failed after the atomic rename.");
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static async Task<byte[]> HashAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
        return await SHA256.HashDataAsync(stream, cancellationToken);
    }
}
