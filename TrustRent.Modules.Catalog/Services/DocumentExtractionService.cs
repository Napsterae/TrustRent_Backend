using TrustRent.Modules.Catalog.Contracts.DTOs;
using TrustRent.Modules.Catalog.Contracts.Interfaces;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models.DocumentExtraction;
using TrustRent.Shared.Services;

namespace TrustRent.Modules.Catalog.Services;

public class DocumentExtractionService : IDocumentExtractionService
{
    private readonly IGeminiDocumentService _geminiService;

    public DocumentExtractionService(IGeminiDocumentService geminiService)
    {
        _geminiService = geminiService;
    }

    public async Task<DocumentExtractionResultDto> ExtractDataAsync(
        Stream fileStream, string fileName, string docType)
    {
        if (docType == "auto") return await ReadPropertyAsync(fileStream, fileName);
        var prompt = DocumentPrompts.GetPromptForDocType(docType);

        return docType switch
        {
            "caderneta" => await ExtractCadernetaAsync(fileStream, fileName, prompt),
            "certificado" => await ExtractCertificadoAsync(fileStream, fileName, prompt),
            "modelo2" => await ExtractRegistoAtAsync(fileStream, fileName, prompt),
            "certidao" => await ExtractCertidaoAsync(fileStream, fileName, prompt),
            "licenca" => await ExtractLicencaAsync(fileStream, fileName, prompt),
            _ => throw new Exception("Tipo de documento não suportado.")
        };
    }

    private async Task<DocumentExtractionResultDto> ReadPropertyAsync(Stream stream, string fileName)
    {
        var data = await _geminiService.ExtractDocumentAsync<PropertyDocumentRead>(stream, fileName, DocumentPrompts.PropertyRead);
        if (!data.IsAuthentic || data.ImageQuality != "good")
            throw new InvalidOperationException("Não foi possível ler o documento com segurança. Usa o PDF original ou uma fotografia nítida.");
        static bool Has(string? value) => !string.IsNullOrWhiteSpace(value);
        static string? Date(string? value) => DateOnly.TryParseExact(value, "yyyy-MM-dd",
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _) ? value : null;
        var read = data.DocumentType switch
        {
            "caderneta" when Has(data.MatrixArticle) => new DocumentExtractionResultDto(
                MatrixArticle: data.MatrixArticle, PropertyFraction: data.PropertyFraction,
                ParishConcelho: data.ParishConcelho, Holders: data.Holders ?? []),
            "certidao" when Has(data.PermanentCertNumber) => new DocumentExtractionResultDto(
                PermanentCertNumber: data.PermanentCertNumber, PermanentCertOffice: data.PermanentCertOffice,
                Holders: data.Holders ?? []),
            "certificado" when Has(data.EnergyCertNumber) && Has(data.EnergyClass) => new DocumentExtractionResultDto(
                EnergyClass: data.EnergyClass, EnergyCertNumber: data.EnergyCertNumber, EnergyExpiry: Date(data.EnergyExpiry)),
            "licenca" when Has(data.LicenseNumber) => new DocumentExtractionResultDto(
                LicenseNumber: data.LicenseNumber, LicenseDate: Date(data.LicenseDate), LicenseIssuer: data.LicenseIssuer),
            "procuracao" => new DocumentExtractionResultDto(AuthorityToLease: data.AuthorityToLease,
                AuthorityToCollect: data.AuthorityToCollect),
            _ => throw new InvalidOperationException("Não foi possível identificar o documento. Envia um documento por ficheiro.")
        };
        if (data.DocumentType is "caderneta" or "certificado")
            read = read with { Street = data.Street, DoorNumber = data.DoorNumber,
                PostalCode = data.PostalCode, Area = data.Area is > 0 and < 100000 ? data.Area : null,
                Typology = data.Typology is ['T', >= '0' and <= '9'] ? data.Typology : null };
        return read with { DocumentType = data.DocumentType, ReadConfidence = data.ReadConfidence };
    }

    private async Task<DocumentExtractionResultDto> ExtractCadernetaAsync(
        Stream fileStream, string fileName, string prompt)
    {
        var response = await _geminiService.ExtractDocumentAsync<CadernetaPredialResponse>(fileStream, fileName, prompt);
        ValidateResponse(response);
        return new DocumentExtractionResultDto(
            MatrixArticle: response.MatrixArticle,
            PropertyFraction: response.PropertyFraction,
            ParishConcelho: response.ParishConcelho,
            OwnerName: response.OwnerName,
            OwnerNif: response.OwnerNif,
            ReadConfidence: response.ReadConfidence, Holders: response.Holders ?? (response.OwnerName != null || response.OwnerNif != null
                ? [new RegisteredHolder(response.OwnerName, response.OwnerNif)] : [])
        );
    }

    private async Task<DocumentExtractionResultDto> ExtractCertificadoAsync(
        Stream fileStream, string fileName, string prompt)
    {
        var response = await _geminiService.ExtractDocumentAsync<CertificadoEnergeticoResponse>(fileStream, fileName, prompt);
        ValidateResponse(response);
        return new DocumentExtractionResultDto(
            EnergyClass: response.EnergyClass,
            EnergyCertNumber: response.EnergyCertNumber
        );
    }

    private async Task<DocumentExtractionResultDto> ExtractRegistoAtAsync(
        Stream fileStream, string fileName, string prompt)
    {
        var response = await _geminiService.ExtractDocumentAsync<RegistoAtResponse>(fileStream, fileName, prompt);
        ValidateResponse(response);
        return new DocumentExtractionResultDto(
            AtRegistrationNumber: response.AtRegistrationNumber
        );
    }

    private async Task<DocumentExtractionResultDto> ExtractCertidaoAsync(
        Stream fileStream, string fileName, string prompt)
    {
        var response = await _geminiService.ExtractDocumentAsync<CertidaoPermanenteResponse>(fileStream, fileName, prompt);
        ValidateResponse(response);
        return new DocumentExtractionResultDto(
            PermanentCertNumber: response.PermanentCertNumber,
            PermanentCertOffice: response.PermanentCertOffice, Holders: response.Holders
        );
    }

    private async Task<DocumentExtractionResultDto> ExtractLicencaAsync(
        Stream fileStream, string fileName, string prompt)
    {
        var response = await _geminiService.ExtractDocumentAsync<LicencaUtilizacaoResponse>(fileStream, fileName, prompt);
        ValidateResponse(response);
        return new DocumentExtractionResultDto(
            LicenseNumber: response.LicenseNumber,
            LicenseDate: response.LicenseDate,
            LicenseIssuer: response.LicenseIssuer
        );
    }

    private static void ValidateResponse(GeminiDocumentResponse response)
    {
        if (!response.IsAuthentic)
        {
            throw new Exception(
                "O documento enviado não passou na verificação de autenticidade. " +
                "Por favor, envia o documento original sem alterações."
            );
        }

        var qualityMessage = response.ImageQuality switch
        {
            "blurry" => "A imagem está desfocada. Tira uma nova foto com melhor foco e iluminação.",
            "dark" => "A imagem está muito escura. Tira uma nova foto com melhor iluminação.",
            "cropped" => "O documento parece estar cortado. Certifica-te que todo o documento está visível na foto.",
            "unreadable" => "Não foi possível ler o documento. Tenta com uma foto mais nítida ou com o PDF original.",
            _ => null
        };

        if (qualityMessage != null)
            throw new Exception(qualityMessage);

        if (!response.AllFieldsExtracted)
        {
            throw new Exception(
                "Não foi possível extrair toda a informação necessária do documento. " +
                "Verifica que o documento está completo, legível e bem iluminado. " +
                "Se estás a usar uma foto, tenta enviar o ficheiro PDF original."
            );
        }
    }
}