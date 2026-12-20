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
        if (count < 1) throw new InvalidOperationException("É necessário um signatário.");
        string[] labels = ["PRIMEIRO", "SEGUNDO", "TERCEIRO", "QUARTO"];
        var primary = new Dictionary<int, SignaturePlacement>();
        var owners = new Dictionary<int, SignaturePlacement>();
        for (var number = doc.GetNumberOfPages(); number > 0; number--)
        {
            var page = doc.GetPage(number);
            var size = page.GetPageSize();
            var strategy = new RegexBasedLocationExtractionStrategy(
                count == 1 ? @"O\s*TITULAR\s*AUTORIZANTE" :
                @"O\s+(?:(?:PRIMEIRO|SEGUNDO|TERCEIRO|QUARTO)\s+OUTORGANTE|TITULAR\s+\d+\s+DO\s+IMÓVEL)");
            new PdfCanvasProcessor(strategy).ProcessPageContent(page);
            foreach (var item in strategy.GetResultantLocations())
            {
                var text = System.Text.RegularExpressions.Regex.Split(item.GetText().Trim(), @"\s+");
                var extra = count > 1 && text[1] == "TITULAR";
                var position = count == 1 ? 1 : extra ? int.Parse(text[2]) : Array.IndexOf(labels, text[1]) + 1;
                var anchor = item.GetRectangle();
                var area = new SignaturePlacement(number, anchor.GetLeft(), size.GetHeight() - anchor.GetTop() + 30,
                    216, 37, size.GetWidth(), size.GetHeight());
                if (position <= 0 || !(extra ? owners : primary).TryAdd(position, area))
                    throw new InvalidOperationException("Área de assinatura ambígua.");
            }
            // The original block stays together, followed only by optional owner signatures.
            if (primary.Count > 0) break;
            if (owners.Count == 0) throw new InvalidOperationException("Falta a área de assinatura na última página da minuta.");
        }
        if (primary.Count < Math.Min(count, 2) || primary.Count + owners.Count != count ||
            primary.Keys.Max() != primary.Count || owners.Count > 0 && owners.Keys.Max() != owners.Count)
            throw new InvalidOperationException("O número de áreas de assinatura não corresponde aos intervenientes.");
        return primary.OrderBy(p => p.Key).Concat(owners.OrderBy(p => p.Key)).Select(p => p.Value).ToList();
    }
}
