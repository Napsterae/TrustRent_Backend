using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas.Parser;
using iText.Kernel.Pdf.Canvas.Parser.Listener;

namespace TrustRent.Modules.Leasing.Services;

internal record SignaturePlacement(int Page, float X, float Y, float Width, float Height, float PageWidth, float PageHeight)
{
    // Match the labels in the generated signature block, including a third party without a co-tenant.
    internal static IReadOnlyList<SignaturePlacement> Find(byte[] pdf, int count)
    {
        using var doc = new PdfDocument(new PdfReader(new MemoryStream(pdf)));
        var page = doc.GetLastPage();
        var size = page.GetPageSize();
        string[] labels = ["PRIMEIRO", "SEGUNDO", "TERCEIRO", "QUARTO"];
        var result = new List<SignaturePlacement>();
        foreach (var label in labels.Take(count))
        {
            var strategy = new RegexBasedLocationExtractionStrategy($@"O\s+{label}\s+OUTORGANTE");
            new PdfCanvasProcessor(strategy).ProcessPageContent(page);
            var anchor = strategy.GetResultantLocations().SingleOrDefault()?.GetRectangle()
                ?? throw new InvalidOperationException("Falta a área de assinatura na última página da minuta.");
            result.Add(new(doc.GetNumberOfPages(), anchor.GetLeft(), size.GetHeight() - anchor.GetTop() + 30,
                216, 37, size.GetWidth(), size.GetHeight()));
        }
        return result;
    }
}
