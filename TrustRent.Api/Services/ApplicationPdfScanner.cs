using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas.Parser;

namespace TrustRent.Api.Services;

public interface IApplicationPdfScanner
{
    Task InspectAsync(byte[] pdf, string? certificateNumber, CancellationToken ct);
}

public sealed class ApplicationPdfScanner(IConfiguration config) : IApplicationPdfScanner
{
    public bool Configured => !string.IsNullOrWhiteSpace(config["Documents:ScannerHost"]);

    public async Task InspectAsync(byte[] pdf, string? certificateNumber, CancellationToken ct)
    {
        if (pdf.Length is 0 or > 20 * 1024 * 1024 || !pdf.AsSpan().StartsWith("%PDF-"u8))
            throw new InvalidDataException("Escolhe um PDF válido.");
        if (!await ScanAsync(pdf, ct)) throw new InvalidDataException("O ficheiro foi recusado pela análise de segurança.");
        InspectContents(pdf, certificateNumber);
    }

    public async Task<bool> ScanAsync(byte[] bytes, CancellationToken ct)
    {
        var host = config["Documents:ScannerHost"];
        if (string.IsNullOrWhiteSpace(host)) throw new IOException("Scanner unavailable.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var client = new TcpClient();
        await client.ConnectAsync(host, config.GetValue("Documents:ScannerPort", 3310), token);
        await using var stream = client.GetStream();
        await stream.WriteAsync("zINSTREAM\0"u8.ToArray(), token);
        var length = new byte[4];
        for (var offset = 0; offset < bytes.Length;)
        {
            var count = Math.Min(65536, bytes.Length - offset);
            BinaryPrimitives.WriteInt32BigEndian(length, count);
            await stream.WriteAsync(length, token);
            await stream.WriteAsync(bytes.AsMemory(offset, count), token);
            offset += count;
        }
        await stream.WriteAsync(new byte[4], token);
        var response = new byte[512];
        for (var i = 0; i < response.Length; i++)
        {
            await stream.ReadExactlyAsync(response.AsMemory(i, 1), token);
            if (response[i] != 0) continue;
            var text = Encoding.ASCII.GetString(response, 0, i);
            if (text == "stream: OK") return true;
            if (text.EndsWith(" FOUND", StringComparison.Ordinal)) return false;
            break;
        }
        throw new IOException("Inconclusive antivirus result.");
    }

    private static readonly HashSet<string> Forbidden = new(StringComparer.Ordinal)
    {
        "JavaScript", "JS", "AA", "Launch", "EmbeddedFiles", "EmbeddedFile", "EF", "RichMedia",
        "XFA", "SubmitForm", "ImportData", "GoToR", "GoToE", "Sound", "Movie", "3D", "Rendition"
    };

    private static void InspectObject(PdfObject? item, int depth, ref int remaining)
    {
        if (depth > 48 || --remaining < 0) throw new InvalidDataException();
        if (item is PdfDictionary dictionary)
        {
            foreach (var key in dictionary.KeySet())
            {
                if (Forbidden.Contains(key.GetValue())) throw new InvalidDataException();
                InspectObject(dictionary.Get(key, false), depth + 1, ref remaining);
            }
        }
        else if (item is PdfArray array)
        {
            for (var i = 0; i < array.Size(); i++) InspectObject(array.Get(i, false), depth + 1, ref remaining);
        }
        else if (item is PdfName name && Forbidden.Contains(name.GetValue())) throw new InvalidDataException();
    }

    private static void InspectContents(byte[] pdf, string? certificateNumber)
    {
        try
        {
            var limits = new MemoryLimitsAwareHandler();
            limits.SetMaxSizeOfSingleDecompressedPdfStream(32 * 1024 * 1024);
            limits.SetMaxSizeOfDecompressedPdfStreamsSum(96 * 1024 * 1024);
            limits.SetMaxNumberOfElementsInXrefStructure(40000);
            using var input = new MemoryStream(pdf, writable: false);
            using var reader = new PdfReader(input, new ReaderProperties().SetMemoryLimitsAwareHandler(limits));
            using var document = new PdfDocument(reader);
            if (reader.IsEncrypted() || reader.HasRebuiltXref() || document.GetNumberOfPages() is < 1 or > 100)
                throw new InvalidDataException();
            var remaining = 400000;
            for (var i = 1; i < document.GetNumberOfPdfObjects(); i++)
                InspectObject(document.GetPdfObject(i), 0, ref remaining);
            if (certificateNumber == null) return;
            var number = Normalize(certificateNumber);
            var text = Normalize(PdfTextExtractor.GetTextFromPage(document.GetPage(1)));
            var match = text.IndexOf(number, StringComparison.Ordinal);
            if (number.Length >= 5 && match >= 0 &&
                (match + number.Length == text.Length || !char.IsAsciiDigit(text[match + number.Length]))) return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidDataException("Usa o PDF original, sem palavra-passe, anexos ou conteúdo ativo.");
        }
        throw new InvalidDataException("Não foi possível confirmar a referência na primeira página. Verifica o certificado e os dados do imóvel.");
    }

    private static string Normalize(string value) =>
        new string(value.Where(char.IsAsciiLetterOrDigit).ToArray()).ToUpperInvariant();
}
