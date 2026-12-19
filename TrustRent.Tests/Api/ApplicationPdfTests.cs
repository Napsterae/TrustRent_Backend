using iText.Kernel.Pdf;
using Microsoft.Extensions.Configuration;
using TrustRent.Api.Services;

namespace TrustRent.Tests.Api;

public class ApplicationPdfTests
{
    internal static byte[] Pdf(bool attachment = false)
    {
        using var buffer = new MemoryStream();
        using (var doc = new PdfDocument(new PdfWriter(buffer)))
        {
            if (attachment) doc.GetCatalog().GetPdfObject().Put(PdfName.EmbeddedFiles, new PdfDictionary());
            using var layout = new iText.Layout.Document(doc);
            layout.Add(new iText.Layout.Element.Paragraph("SCE 123456789"));
        }
        return buffer.ToArray();
    }

    [Fact]
    public async Task MissingScannerNeverApproves()
    {
        var scanner = new ApplicationPdfScanner(new ConfigurationBuilder().Build());
        await Assert.ThrowsAsync<IOException>(() => scanner.InspectAsync(Pdf(), null, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => scanner.InspectAsync("plain"u8.ToArray(), null, default));
    }

    [Fact]
    public async Task LocalScannerChecksPdfAndCertificate()
    {
        if (Environment.GetEnvironmentVariable("WK_STORAGE_TEST") != "local" ||
            Environment.GetEnvironmentVariable("Documents__ScannerHost") != "127.0.0.1") return;
        var scanner = new ApplicationPdfScanner(new ConfigurationBuilder().AddEnvironmentVariables().Build());
        await scanner.InspectAsync(Pdf(), "SCE123456789", default);
        await Assert.ThrowsAsync<InvalidDataException>(() => scanner.InspectAsync(Pdf(), "SCE999999", default));
        await Assert.ThrowsAsync<InvalidDataException>(() => scanner.InspectAsync(Pdf(true), null, default));
    }
}
