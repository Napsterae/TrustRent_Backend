using System.Text;
using System.Text.RegularExpressions;
using Docnet.Core;
using Docnet.Core.Models;
using Microsoft.Extensions.Configuration;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Models;

namespace TrustRent.Tests.Leasing;

public class ContractGenerationServiceTests
{
    [Fact]
    public async Task GenerateContractPdfAsync_OpenEndedLease_OmitsSentinelAndPrintsIndeterminateLabels()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"trustrent-contract-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Storage:ContractPath"] = tempDir
                })
                .Build();

            var service = new ContractGenerationService(config);
            var lease = new Lease
            {
                Id = Guid.NewGuid(),
                PropertyId = Guid.NewGuid(),
                TenantId = Guid.NewGuid(),
                LandlordId = Guid.NewGuid(),
                ApplicationId = Guid.NewGuid(),
                StartDate = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
                EndDate = Lease.OpenEndedSentinelEndDate,
                DurationMonths = 0,
                AllowsRenewal = false,
                MonthlyRent = 950m,
                Deposit = 1900m,
                AdvanceRentMonths = 1,
                LeaseRegime = LeaseRegime.OpenEnded,
                HousingPurpose = LeaseRegime.PermanentHousing,
                ContractType = "Official",
                Status = LeaseStatus.GeneratingContract
            };

            var propertyInfo = new ContractPropertyInfo
            {
                Street = "Rua da Liberdade",
                DoorNumber = "10",
                PostalCode = "1250-096",
                Parish = "Santo António",
                Municipality = "Lisboa",
                District = "Lisboa",
                Typology = "T2"
            };

            var pdfPath = await service.GenerateContractPdfAsync(
                lease,
                "João Senhorio", "123456789", "Rua A, Lisboa",
                "Maria Inquilina", "234567899", "Rua B, Lisboa",
                propertyInfo);

            var pdfBytes = await File.ReadAllBytesAsync(pdfPath);
            var text = ExtractAllPdfText(pdfBytes);

            Assert.Contains("O encerramento da gestão não termina o arrendamento", text);
            Assert.Contains("A escolha do arrendatário cabe ao senhorio", text);
            Assert.DoesNotContain("em perfeito funcionamento", text);
            Assert.DoesNotContain("taxa de ativação", text);
            Assert.DoesNotContain("9999", text);
            Assert.DoesNotContain("0 meses", text);
            Assert.DoesNotContain("Habitação Não Permanente", text);
            Assert.DoesNotContain("Automática por regra legal", text);
            Assert.Contains("Duração Indeterminada (Sem Prazo)", text);
            Assert.Contains("Duração indeterminada (sem prazo)", text);
            Assert.Contains("Sem renovação", text);
            Assert.Contains("— denúncia nos termos legais (Arts. 1099.º a 1102.º CC).", text);
            Assert.Contains("Habitação Permanente (Duração Indeterminada)", text);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(true, 3, 2, "Segundo e terceiro meses do arrendamento")]
    [InlineData(false, 12, 1, "Segundo mês do arrendamento")]
    public async Task FixedTermPdf_RecordsTheAgreedTermsAndSeparatesLandlordPricing(
        bool temporary, int months, int advances, string allocation)
    {
        var path = Directory.CreateTempSubdirectory("wk-contract-");
        try
        {
            var service = new ContractGenerationService(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Storage:ContractPath"] = path.FullName }).Build());
            var start = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var lease = new Lease
            {
                Id = Guid.NewGuid(), StartDate = start, EndDate = start.AddMonths(months),
                ContractType = "Official", HandoverDays = 14, DurationMonths = months, AllowsRenewal = !temporary,
                MonthlyRent = 950m, Deposit = 1900m, AdvanceRentMonths = advances, AdvanceAtStart = true,
                RentDeclarationId = Guid.Parse("12001001-1200-1200-1200-120012001200"),
                TemporaryPurpose = temporary ? "Formação académica" : null,
                LeaseRegime = temporary ? LeaseRegime.NonPermanentHousing : LeaseRegime.PermanentHousing
            };
            var file = await service.GenerateContractPdfAsync(lease, "Senhorio", "000000000", "Lisboa",
                "Inquilina", "000000000", "Lisboa", new ContractPropertyInfo
                {
                    Street = "Rua de Exemplo", DoorNumber = "10", PostalCode = "1250-096", Municipality = "Lisboa",
                    NonPermanentReason = "Obras na residência habitual"
                });
            var pdf = await File.ReadAllBytesAsync(file);
            using (var doc = DocLib.Instance.GetDocReader(pdf, new PageDimensions(1)))
            {
                using var signatures = doc.GetPageReader(doc.GetPageCount() - 1);
                var lastPage = signatures.GetText();
                Assert.Contains("O PRIMEIRO OUTORGANTE", lastPage);
                Assert.Contains("O SEGUNDO OUTORGANTE", lastPage);
                Assert.Contains("Senhorio", lastPage);
                Assert.Contains("Inquilina", lastPage);
            }
            var text = ExtractAllPdfText(pdf);
            Assert.Contains(temporary ? "Formação académica" : "Habitação Permanente", text);
            Assert.DoesNotContain("Obras na residência habitual", text);
            Assert.Contains(temporary ? "Sem renovação" : "por períodos de 36 meses, salvo oposição válida", text);
            Assert.Contains(temporary ? "01/04/2027" : "01/01/2028", text);
            Assert.Contains("4. Caução", text);
            Assert.Contains("4-A. Rendas Antecipadas", text);
            Assert.Contains(allocation, text);
            Assert.Contains("14 dias seguidos", text);
            Assert.Contains("4-C. Acerto de valores", text);
            Assert.Contains("não autoriza pagamentos", text);
            Assert.Contains("Estes meses não voltam a ser cobrados", text);
            Assert.Contains(lease.RentDeclarationId.Value.ToString(), text.Replace(" ", ""));
            Assert.Contains("Comunicações legais", text);
            Assert.DoesNotContain("descontos previstos", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("taxa de ativação", text, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            path.Delete(recursive: true);
        }
    }

    private static string ExtractAllPdfText(byte[] pdfBytes)
    {
        var lib = DocLib.Instance;
        using var docReader = lib.GetDocReader(pdfBytes, new PageDimensions(1));
        var sb = new StringBuilder();
        for (var i = 0; i < docReader.GetPageCount(); i++)
        {
            using var pageReader = docReader.GetPageReader(i);
            sb.Append(' ').Append(pageReader.GetText());
        }

        return Regex.Replace(sb.ToString(), @"\s+", " ");
    }
}
