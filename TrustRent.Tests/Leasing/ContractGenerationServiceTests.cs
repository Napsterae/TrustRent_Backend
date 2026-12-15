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
