using System.Security.Cryptography;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas.Parser;

namespace TrustRent.Modules.Leasing.Services;

internal static class ContractEvidence
{
    internal static string Hash(byte[] bytes) => Convert.ToBase64String(SHA256.HashData(bytes));

    internal static void RequireHash(byte[] bytes, string? hash)
    {
        if (hash == null || Hash(bytes) != hash)
            throw new InvalidOperationException("O ficheiro não corresponde à versão registada do contrato.");
    }

    // The certificate alone cannot bind a returned PDF to this lease.
    internal static void RequireSameContract(byte[] original, byte[] signed, bool incremental)
    {
        const string message = "O documento assinado não corresponde à versão anterior do contrato.";
        if (original.AsSpan().SequenceEqual(signed) || (incremental && !signed.AsSpan().StartsWith(original)))
            throw new InvalidOperationException(message);
        try
        {
            using var before = new PdfDocument(new PdfReader(new MemoryStream(original)));
            using var after = new PdfDocument(new PdfReader(new MemoryStream(signed)));
            if (after.GetNumberOfPages() != before.GetNumberOfPages() || before.GetNumberOfPages() == 0)
                throw new InvalidOperationException(message);
            for (int i = 1; i <= before.GetNumberOfPages(); i++)
            {
                var a = before.GetPage(i);
                var b = after.GetPage(i);
                var text = PdfTextExtractor.GetTextFromPage(a);
                if (string.IsNullOrWhiteSpace(text) || text != PdfTextExtractor.GetTextFromPage(b) ||
                    a.GetRotation() != b.GetRotation() || !a.GetCropBox().EqualsWithEpsilon(b.GetCropBox()) ||
                    !a.GetContentBytes().AsSpan().SequenceEqual(b.GetContentBytes()))
                    throw new InvalidOperationException(message);
            }
        }
        catch (Exception ex) { throw new InvalidOperationException(message, ex); }
    }

    internal static async Task<string> SaveAsync(string? root, Guid leaseId, byte[] bytes)
    {
        var directory = Path.Combine(root ?? "contracts", "signed", leaseId.ToString());
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}.pdf");
        await File.WriteAllBytesAsync(path, bytes);
        return path;
    }
}
