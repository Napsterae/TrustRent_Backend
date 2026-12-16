using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using iText.Kernel.Geom;
using iText.Kernel.Pdf.Canvas.Parser.Data;
using iText.Kernel.Pdf.Canvas.Parser.Listener;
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

    // Called only after seal verification and a fresh provider-side original hash check.
    internal static void RequireSameContract(byte[] original, byte[] signed, string envelopeId, string[] emails, bool requireCertificate = false)
    {
        const string message = "O documento assinado não corresponde à versão anterior do contrato.";
        try
        {
            using var before = new PdfDocument(new PdfReader(new MemoryStream(original)));
            using var after = new PdfDocument(new PdfReader(new MemoryStream(signed)));
            var pages = before.GetNumberOfPages();
            var hasCertificate = after.GetNumberOfPages() == pages + 1;
            if ((requireCertificate && !hasCertificate) || pages == 0 || original.AsSpan().SequenceEqual(signed) ||
                (!hasCertificate && after.GetNumberOfPages() != pages))
                throw new InvalidOperationException(message);

            for (int i = 1; i <= pages; i++)
            {
                var a = before.GetPage(i);
                var b = after.GetPage(i);
                if (a.GetRotation() != b.GetRotation() || !a.GetCropBox().EqualsWithEpsilon(b.GetCropBox()) ||
                    !a.GetMediaBox().EqualsWithEpsilon(b.GetMediaBox()) ||
                    b.GetAnnotations().Any(item => item.GetSubtype() != PdfName.Widget ||
                        item.GetRectangle().ToRectangle().GetWidth() > 0) ||
                    string.IsNullOrWhiteSpace(PdfTextExtractor.GetTextFromPage(a)))
                    throw new InvalidOperationException(message);

                if (i == pages && hasCertificate)
                {
                    RequireSigningLayer(a, b, SignaturePlacement.Find(original, emails.Length));
                    continue;
                }
                if (!a.GetContentBytes().AsSpan().SequenceEqual(b.GetContentBytes()) ||
                    PdfTextExtractor.GetTextFromPage(a) != PdfTextExtractor.GetTextFromPage(b))
                    throw new InvalidOperationException(message);
            }
            if (hasCertificate)
            {
                var certificate = Regex.Replace(PdfTextExtractor.GetTextFromPage(after.GetLastPage(), new SimpleTextExtractionStrategy()), @"\s+", "");
                if (string.IsNullOrWhiteSpace(envelopeId) || !certificate.Contains(envelopeId, StringComparison.Ordinal) ||
                    emails.Any(email => !certificate.Contains(email, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException(message);
            }
        }
        catch (Exception ex) { throw new InvalidOperationException(message, ex); }
    }

    private static void RequireSigningLayer(PdfPage original, PdfPage result, IReadOnlyList<SignaturePlacement> areas)
    {
        // Documenso 2.23 wraps the unchanged page in q/Q, then draws a single form.
        if (result.GetContentStreamCount() != 4 ||
            !result.GetContentStream(0).GetBytes().AsSpan().SequenceEqual("q\n"u8) ||
            !result.GetContentStream(1).GetBytes().AsSpan().SequenceEqual(original.GetContentBytes()) ||
            !result.GetContentStream(2).GetBytes().AsSpan().SequenceEqual("\nQ"u8))
            throw new InvalidOperationException("Conteúdo da página de assinaturas alterado.");
        var draw = result.GetContentStream(3).GetBytes();
        if (!Regex.IsMatch(Encoding.ASCII.GetString(draw), @"^\s*q\s+1 0 0 1 0 0 cm\s+/Fm[0-9]+ Do\s+Q\s*$"))
            throw new InvalidOperationException("Camada de assinaturas inesperada.");
        var listener = new SigningLayer(areas);
        new PdfCanvasProcessor(listener).ProcessContent(draw, result.GetResources());
        if (!listener.Complete) throw new InvalidOperationException("Faltam assinaturas visíveis.");
    }

    private sealed class SigningLayer(IReadOnlyList<SignaturePlacement> areas) : IEventListener
    {
        private readonly HashSet<SignaturePlacement> _used = [];
        public bool Complete => areas.Count > 0 && _used.Count == areas.Count;
        public ICollection<EventType> GetSupportedEvents() =>
            new[] { EventType.RENDER_TEXT, EventType.RENDER_IMAGE, EventType.RENDER_PATH };

        public void EventOccurred(IEventData data, EventType type)
        {
            if (data is PathRenderInfo path && path.GetOperation() == PathRenderInfo.NO_OP) return;
            Vector[] corners;
            if (data is TextRenderInfo text && text.GetTextRenderMode() == 0)
            {
                if (string.IsNullOrWhiteSpace(text.GetText())) return;
                corners = [text.GetAscentLine().GetStartPoint(), text.GetAscentLine().GetEndPoint(),
                    text.GetDescentLine().GetStartPoint(), text.GetDescentLine().GetEndPoint()];
            }
            else if (data is ImageRenderInfo image)
            {
                var matrix = image.GetImageCtm();
                corners = [new Vector(0, 0, 1).Cross(matrix), new Vector(1, 1, 1).Cross(matrix),
                    new Vector(1, 0, 1).Cross(matrix), new Vector(0, 1, 1).Cross(matrix)];
            }
            else throw new InvalidOperationException("Elemento inesperado na assinatura.");
            // Allow font ascent/descent beyond the line box, within the template's blank margin.
            var area = areas.Single(a => corners.All(v => v.Get(0) >= a.X - 2 && v.Get(0) <= a.X + a.Width + 2 &&
                a.PageHeight - v.Get(1) >= a.Y - 4 && a.PageHeight - v.Get(1) <= a.Y + a.Height + 4));
            _used.Add(area);
        }
    }

    internal static async Task<string> SaveAsync(string? root, Guid leaseId, byte[] bytes)
    {
        var directory = System.IO.Path.Combine(root ?? "contracts", "signed", leaseId.ToString());
        Directory.CreateDirectory(directory);
        var path = System.IO.Path.Combine(directory, $"{Guid.NewGuid():N}.pdf");
        await File.WriteAllBytesAsync(path, bytes);
        return path;
    }
}
