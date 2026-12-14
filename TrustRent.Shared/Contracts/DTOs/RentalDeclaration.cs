using System.Security.Cryptography;
using System.Text;

namespace TrustRent.Shared.Contracts.DTOs;

public static class RentalDeclaration
{
    public const string Statement = "Declaro que tenho legitimidade para disponibilizar este imóvel para arrendamento, que as informações prestadas são verdadeiras e que as condições anunciadas, incluindo a renda, respeitam a legislação aplicável.";
    public const string PlatformTerms = "A WeKaza disponibiliza ferramentas de publicação, comunicação, gestão de candidaturas, pagamentos, gestão do arrendamento e avaliações. Os valores cobrados remuneram a utilização da plataforma. O senhorio e o arrendatário escolhem com quem contratar, negoceiam as condições e são responsáveis pela formalização do contrato e pelas respetivas obrigações legais e fiscais. A WeKaza não representa as partes nem é parte no arrendamento. A simulação da renda e a geração de uma minuta para assinatura são facultativas. Quem dispensa a minuta deve tratar do contrato escrito diretamente com a outra parte. Cada utilizador responde, nos termos da lei, pela informação que presta. Perante denúncias ou indícios fundamentados de irregularidade, a WeKaza pode pedir esclarecimentos ou suspender o anúncio, sem prejuízo dos direitos e deveres legais de todos os intervenientes.";
    public const string Communications = "As partes acordam utilizar a WeKaza para comunicações correntes. As notificações formais obedecem às disposições legais aplicáveis, incluindo os artigos 9.º a 12.º do NRAU. O simples envio de uma mensagem não comprova a sua receção nem substitui as formalidades exigidas por lei.";
    public const string Clause = "O senhorio declara que tem legitimidade para arrendar o imóvel, que os dados prestados são verdadeiros, completos e atuais e que a renda acordada respeita os limites legais aplicáveis, incluindo o artigo 34.º da Lei n.º 56/2023, quando aplicável. Compromete-se a corrigir inexatidões e a apresentar comprovativos quando legalmente exigidos ou justificadamente solicitados. Responde, nos termos da lei, pelas consequências de declarações falsas, inexatas ou incompletas que lhe sejam imputáveis. Mantêm-se todos os direitos legais do arrendatário.";
    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    public static string Version => Hash(Statement + "\n" + PlatformTerms + "\n" + Clause);
}
