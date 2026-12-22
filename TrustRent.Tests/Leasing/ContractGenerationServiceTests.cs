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
    private static string ExtractText(byte[] bytes)
    {
        using var document = new iText.Kernel.Pdf.PdfDocument(new iText.Kernel.Pdf.PdfReader(new MemoryStream(bytes)));
        return Regex.Replace(string.Join(" ", Enumerable.Range(1, document.GetNumberOfPages())
            .Select(i => iText.Kernel.Pdf.Canvas.Parser.PdfTextExtractor.GetTextFromPage(document.GetPage(i)))), @"\s+", " ");
    }

    [Fact]
    public async Task ConcurrentMandatesAndExitsPreserveExtractableTextAndSignatureAreas()
    {
        var documents = new byte[32][];
        await Parallel.ForEachAsync(Enumerable.Range(0, documents.Length),
            new ParallelOptions { MaxDegreeOfParallelism = 4 }, (i, _) =>
            {
                var name = $"João Martins {i:D2}";
                var terms = $"Condições do arrendamento {i:D2}";
                documents[i] = i % 2 == 0
                    ? ContractGenerationService.MandateDocument(
                        new OwnerMandate { Name = name, Nif = "123456789", Revision = Guid.NewGuid() },
                        "Representante", "Rua de Teste", terms)
                    : ContractGenerationService.ExitDocument(new Lease { ContractFileHash = "original" },
                        new MutualExit { Terms = terms, Through = new DateOnly(2027, 1, 31) },
                        [name, "Ana Costa", "Rita Silva"]);
                return ValueTask.CompletedTask;
            });

        // Read sequentially to isolate concurrent rendering from PDF parsing.
        for (var i = 0; i < documents.Length; i++)
        {
            var text = ExtractText(documents[i]);
            Assert.DoesNotContain('\0', text);
            Assert.Contains($"João Martins {i:D2}", text);
            Assert.Contains($"Condições do arrendamento {i:D2}", text);
            var expected = i % 2 == 0 ? 1 : 3;
            Assert.Equal(expected, SignaturePlacement.Find(documents[i], expected).Count);
        }
    }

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
                AdvanceAtStart = true,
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
            var fields = SignaturePlacement.Find(pdfBytes, 2);
            Assert.True(fields[0].X < fields[1].X);
            await ProviderProtocolTests.ExerciseDocumensoAsync(pdfBytes);

            Assert.Contains("O encerramento da gestão não termina o arrendamento", text);
            Assert.Contains("A escolha do arrendatário cabe ao senhorio", text);
            Assert.DoesNotContain("em perfeito funcionamento", text);
            Assert.DoesNotContain("taxa de ativação", text);
            Assert.DoesNotContain("9999", text);
            Assert.Contains("Segundo mês do arrendamento", text);
            Assert.Contains("01/02/2027", text);
            Assert.DoesNotContain("Último mês do prazo inicial", text);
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
            if (Environment.GetEnvironmentVariable("WK_RENDER_TEST") is string render)
                File.WriteAllBytes(Path.Combine(render, $"lease-{temporary}.pdf"), pdf);
            using (var doc = DocLib.Instance.GetDocReader(pdf, new PageDimensions(1)))
            {
                Assert.Equal(3, doc.GetPageCount());
                using var cover = doc.GetPageReader(0);
                var overview = Regex.Replace(cover.GetText(), @"\s+", "");
                Assert.Contains("TOTALINICIAL", overview);
                Assert.Contains("VerificarPDFfinal", overview);
                Assert.Contains(temporary ? "4750,00€" : "3800,00€", overview);
                using var signatures = doc.GetPageReader(doc.GetPageCount() - 1);
                var lastPage = signatures.GetText();
                Assert.Contains("O PRIMEIRO OUTORGANTE", lastPage);
                Assert.Contains("O SEGUNDO OUTORGANTE", lastPage);
                Assert.Contains("Senhorio", lastPage);
                Assert.Contains("Inquilina", lastPage);
                Assert.Contains("Documenso", lastPage);
                Assert.Contains(SigningConvention.Title, Regex.Replace(lastPage, @"\s+", " "));
                Assert.Contains(SigningConvention.Text, Regex.Replace(lastPage, @"\s+", " "));
                Assert.Contains("direito de os contestar", Regex.Replace(lastPage, @"\s+", " "));
                Assert.Contains("não constitui uma assinatura", Regex.Replace(lastPage, @"\s+", " "));
                Assert.Contains("Data e hora no registo de assinaturas", lastPage);
            }
            var text = ExtractAllPdfText(pdf);
            Assert.Contains(temporary ? "Formação académica" : "Habitação Permanente", text);
            Assert.DoesNotContain("Obras na residência habitual", text);
            Assert.Contains(temporary ? "Sem renovação" : "por períodos de 36 meses, salvo oposição válida", text);
            Assert.Contains(temporary ? "31/03/2027, inclusive" : "31/12/2027, inclusive", text);
            Assert.Contains("6. Cessação do contrato", text);
            Assert.Contains("4. Caução", text);
            Assert.Contains("4-A. Rendas Antecipadas", text);
            Assert.Contains(allocation, text);
            Assert.Contains("14 dias seguidos", text);
            Assert.Contains("4-C. Acerto de valores", text);
            Assert.Contains("não autoriza pagamentos", text);
            Assert.Contains(advances == 1 ? "Este mês não volta a ser cobrado" : "Estes meses não voltam a ser cobrados", text);
            Assert.Contains(temporary ? "cobre todas as rendas" : "01/03/2027", text);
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

    [Theory]
    [InlineData(2027, "28/02/2027")]
    [InlineData(2028, "29/02/2028")]
    public async Task ContractSummary_HandlesLongIdentitiesAndShortMonths(int year, string due)
    {
        var path = Directory.CreateTempSubdirectory("wk-layout-");
        try
        {
            var service = new ContractGenerationService(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Storage:ContractPath"] = path.FullName }).Build());
            var start = new DateTime(year, 1, 31, 0, 0, 0, DateTimeKind.Utc);
            var lease = new Lease
            {
                Id = Guid.NewGuid(), StartDate = start, EndDate = start.AddYears(1), DurationMonths = 12,
                ContractType = "Official", LeaseRegime = LeaseRegime.PermanentHousing, AllowsRenewal = true,
                AdvanceAtStart = false, AdvanceRentMonths = 2, MonthlyRent = 1234.56m, HandoverDays = 14
            };
            const string address = "Avenida dos Descobrimentos e das Comunidades Portuguesas, lote 12, 4.º esquerdo, 1000-001 Lisboa";
            var file = await service.GenerateContractPdfAsync(lease,
                "Francisco Manuel de Castro e Albuquerque da Silva Martins", "000000000", address,
                "Rita Maria de Sousa e Albuquerque da Costa Rodrigues", "000000000", address,
                new ContractPropertyInfo
                {
                    Street = address, MatrixArticle = "12345", PropertyFraction = "AB",
                    PostalCode = "1000-001", Parish = "Santa Maria Maior", Municipality = "Lisboa",
                    Typology = "T3", UsageLicenseNumber = "1234", UsageLicenseDate = "01/01/2021",
                    UsageLicenseIssuer = "Câmara Municipal de Lisboa", EnergyCertificateNumber = "SCE-000001", EnergyClass = "A+"
                });
            var pdf = await File.ReadAllBytesAsync(file);
            var text = ExtractAllPdfText(pdf);
            if (Environment.GetEnvironmentVariable("WK_RENDER_TEST") is string render)
                File.WriteAllBytes(Path.Combine(render, $"lease-long-{year}.pdf"), pdf);
            Assert.Contains(due, text);
            Assert.Contains("Últimos dois meses do prazo inicial", text);
            Assert.Contains("Não é exigida caução", text);
            Assert.DoesNotContain("declaração — .", text);
            Assert.DoesNotContain("Referência de assinatura", text);
            using var doc = DocLib.Instance.GetDocReader(pdf, new PageDimensions(1));
            using var last = doc.GetPageReader(doc.GetPageCount() - 1);
            Assert.Contains("Rodrigues", last.GetText());
            Assert.Contains("Martins", last.GetText());
            Assert.Equal(3, doc.GetPageCount());
        }
        finally
        {
            path.Delete(recursive: true);
        }
    }

    [Fact]
    public void ExtendedReceiptNeedsDistinctOrderedParticipantsAndEverySignature()
    {
        var now = DateTime.UtcNow;
        var lease = new Lease
        {
            ContractType = "Official", SignatureProvider = "Documenso", RequiredSignaturesCount = 5,
            LandlordId = Guid.NewGuid(), TenantId = Guid.NewGuid(), CoTenantId = Guid.NewGuid(),
            ContractFilePath = "private", ContractSignedAt = now, ProviderSealCheckedAt = now,
            ProviderSealSha256 = new string('a', 64)
        };
        void Add(Guid id, LeaseSignatoryRole role) => lease.Signatures.Add(new LeaseSignature
        {
            UserId = id, Role = role, SequenceOrder = lease.Signatures.Count + 1,
            SignedFileHash = "expected", SignedFilePath = "private", SignedAt = now, Signed = true
        });
        Add(lease.LandlordId, LeaseSignatoryRole.Landlord);
        Add(lease.TenantId, LeaseSignatoryRole.Tenant);
        Add(lease.CoTenantId.Value, LeaseSignatoryRole.CoTenant);
        Add(Guid.NewGuid(), LeaseSignatoryRole.CoLandlord);
        Add(Guid.NewGuid(), LeaseSignatoryRole.ConsentingOwner);
        Assert.True(SigningReceipt.IsCompleted(lease, "expected"));
        var last = lease.Signatures.Last();
        last.Signed = false;
        Assert.False(SigningReceipt.IsCompleted(lease, "expected"));
        last.Signed = true;
        last.SequenceOrder = 4;
        Assert.False(SigningReceipt.IsCompleted(lease, "expected"));
        last.SequenceOrder = 5;
        last.UserId = lease.LandlordId;
        Assert.False(SigningReceipt.IsCompleted(lease, "expected"));
    }

    [Fact]
    public async Task MoreThanFourParticipantsHaveOrderedFieldsAcrossPagesAndSeparateAssent()
    {
        var path = Directory.CreateTempSubdirectory("wk-owners-");
        try
        {
            var service = new ContractGenerationService(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Storage:ContractPath"] = path.FullName }).Build());
            var start = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var lease = new Lease
            {
                Id = Guid.NewGuid(), StartDate = start, EndDate = start.AddYears(1), ContractType = "Official",
                MonthlyRent = 900, DurationMonths = 12, HandoverDays = 14, AdvanceAtStart = true,
                CoTenantId = Guid.NewGuid(), GuarantorRecordId = Guid.NewGuid(),
                GuaranteeThrough = new DateOnly(2027, 12, 31), GuaranteeLimit = 1800
            };
            var file = await service.GenerateContractPdfAsync(lease, "Alice", "000000000", "Lisboa", "Bruno", "000000000", "Faro",
                new ContractPropertyInfo
                {
                    CoTenant = new("Carla", "000000000", "Porto"),
                    Guarantor = new("Diogo", null, "Coimbra"),
                    Street = "Rua do Exemplo", DoorNumber = "12", PostalCode = "1000-001", Municipality = "Lisboa",
                    Owners = Enumerable.Range(1, 6).Select(i => new OwnerParticipant(Guid.NewGuid(),
                        "Titular de teste " + i, i.ToString("D9"), i == 1 ? null : "Braga", i == 1)).ToList()
                });
            var bytes = await File.ReadAllBytesAsync(file);
            var text = ExtractText(bytes);
            if (Environment.GetEnvironmentVariable("WK_RENDER_TEST") is string render)
                File.WriteAllBytes(Path.Combine(render, "lease-extra-owners.pdf"), bytes);
            Assert.Contains("assentimento escrito", text);
            Assert.Contains("dos senhorios", text);
            Assert.Contains("Intervenho como senhorio", text);
            var fields = SignaturePlacement.Find(bytes, 10);
            Assert.Equal(10, fields.Distinct().Count());
            Assert.True(fields.Last().Page > fields.First().Page);
            Assert.All(fields, area => Assert.True(area.Y + area.Height <= area.PageHeight));
            Assert.Throws<InvalidOperationException>(() => SignaturePlacement.Find(bytes, 4));
            Assert.Throws<InvalidOperationException>(() => SignaturePlacement.Find(bytes, 11));
        }
        finally { path.Delete(true); }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ExtraSignersHaveExplicitRolesAndOnlyAgreedGuarantee(bool joint, bool guest)
    {
        var path = Directory.CreateTempSubdirectory("wk-parties-");
        try
        {
            var service = new ContractGenerationService(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Storage:ContractPath"] = path.FullName }).Build());
            var start = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var lease = new Lease
            {
                Id = Guid.NewGuid(), StartDate = start, EndDate = start.AddYears(1), ContractType = "Official",
                MonthlyRent = 900, DurationMonths = 12, HandoverDays = 14, AdvanceAtStart = true,
                CoTenantId = joint ? Guid.NewGuid() : null, GuarantorRecordId = guest ? Guid.NewGuid() : null
            };
            if (guest)
            {
                Assert.Throws<ArgumentException>(() => ContractParticipants.CheckLimit(lease, 0, new DateOnly(2027, 12, 31)));
                Assert.Throws<ArgumentException>(() => ContractParticipants.CheckLimit(lease, 1800, new DateOnly(2028, 1, 1)));
                lease.GuaranteeThrough = new DateOnly(2027, 12, 31);
                lease.GuaranteeLimit = 1800;
                Assert.Throws<InvalidOperationException>(() => ContractParticipants.CheckLimit(lease, 1900, lease.GuaranteeThrough));
            }
            var file = await service.GenerateContractPdfAsync(lease, "Alice", "000000000", "Lisboa", "Bruno", "000000000", "Faro",
                new ContractPropertyInfo
                {
                    CoTenant = joint ? new("Carla", "000000000", "Porto") : null,
                    Guarantor = guest ? new("Diogo", null, "Coimbra") : null
                });
            var bytes = await File.ReadAllBytesAsync(file);
            if (Environment.GetEnvironmentVariable("WK_RENDER_TEST") is string render)
                File.WriteAllBytes(Path.Combine(render, $"lease-{joint}-{guest}.pdf"), bytes);
            var text = ExtractAllPdfText(bytes);
            Assert.Equal(guest, text.Contains("O limite é único"));
            Assert.Contains("31/12/2027", text);
            Assert.Equal(guest, text.Contains("limite total acumulado"));
            Assert.Equal(joint, text.Contains("dos dois arrendatários"));
            using var doc = DocLib.Instance.GetDocReader(bytes, new PageDimensions(1));
            using var page = doc.GetPageReader(doc.GetPageCount() - 1);
            Assert.Contains("direito de os contestar", Regex.Replace(page.GetText(), @"\s+", " "));
            Assert.Contains(SigningConvention.Text, Regex.Replace(page.GetText(), @"\s+", " "));
            Assert.Contains("Alice", page.GetText());
            Assert.Contains("Bruno", page.GetText());
            Assert.Equal(guest, page.GetText().Contains("Diogo"));
            Assert.Equal(joint, page.GetText().Contains("Carla"));
        }
        finally { path.Delete(true); }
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
