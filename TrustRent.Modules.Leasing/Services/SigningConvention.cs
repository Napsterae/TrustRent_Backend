namespace TrustRent.Modules.Leasing.Services;

/// <summary>Version the entire text shown before opening Documenso, including both declarations.</summary>
public static class SigningConvention
{
    public const string Version = "documenso-v2";
    public const string Title = "Convenção sobre assinatura eletrónica e valor probatório";
    public const string Text = "As partes acordam expressamente na utilização da assinatura eletrónica disponibilizada através da plataforma WeKaza para a celebração do presente contrato, reconhecendo este método como manifestação da sua vontade de contratar e aceitando os respetivos registos eletrónicos como meios de prova da autoria, integridade e celebração do contrato, nos termos do artigo 3.º, n.º 9, do Decreto-Lei n.º 12/2021, de 9 de fevereiro, sem prejuízo dos direitos legalmente reconhecidos a cada uma das partes.";
    public const string SigningLabel = "Aceito usar o Documenso para assinar eletronicamente este contrato. A confirmação do código apenas abre o documento.";
    public const string ConventionLabel = "Li e aceito a convenção sobre assinatura eletrónica e valor probatório.";
    public const string Error = "Pede um novo código e confirma a assinatura eletrónica e a convenção para esta versão do contrato.";

    public static object Offer(string? contractFileHash)
    {
        if (string.IsNullOrWhiteSpace(contractFileHash))
            throw new InvalidOperationException("A minuta ainda não está disponível.");
        return new { Version, Title, Text, SigningLabel, ConventionLabel, ContractFileHash = contractFileHash };
    }
}

public sealed record SigningAcceptance(string? Version, string? ContractFileHash,
    bool ElectronicSigningAccepted, bool ConventionAccepted)
{
    public bool Matches(string? hash) => ElectronicSigningAccepted && ConventionAccepted &&
        Version == SigningConvention.Version && !string.IsNullOrWhiteSpace(hash) && ContractFileHash == hash;
}
