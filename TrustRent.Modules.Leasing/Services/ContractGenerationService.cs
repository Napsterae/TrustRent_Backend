using System.Globalization;
using Microsoft.Extensions.Configuration;
using QuestPDF.Drawing;
using QuestPDF.Fluent;
using QuestPDF.Infrastructure;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Contracts.DTOs;
using TrustRent.Shared.Models;

using TrustRent.Modules.Leasing.Storage;

namespace TrustRent.Modules.Leasing.Services;

public class ContractGenerationService : IContractGenerationService
{
    private readonly string _storagePath;
    private readonly DocumentArchive? _archive;
    private readonly string _verificationUrl;
    private static readonly CultureInfo Portuguese = CultureInfo.GetCultureInfo("pt-PT");
    private const string Title = "Contrato de arrendamento habitacional";
    private const string Serif = "WeKaza Contract Serif";
    private const string Ink = "#172F35";
    private const string Teal = "#115D59";
    private const string Copper = "#994B1D";
    private const string Muted = "#49626A";
    private const string Rule = "#CBDAD8";
    private const string Tint = "#EFF6F4";

    // Export of the SVG rendered by src/components/layout/WeKazaLogo.jsx on the web.
    // Embed both assets so the worker needs neither a browser nor installed system fonts.
    private static readonly Lazy<byte[]> Logo = new(() =>
    {
        using var font = Asset("SourceSerif4-Semibold.otf");
        FontManager.RegisterFontWithCustomName(Serif, font);
        using var logo = Asset("WeKazaLogo.png");
        using var bytes = new MemoryStream();
        logo.CopyTo(bytes);
        return bytes.ToArray();
    });

    private static Stream Asset(string name) =>
        typeof(ContractGenerationService).Assembly.GetManifestResourceStream("LeaseContract." + name)
        ?? throw new InvalidOperationException($"Missing contract resource: {name}");

    public ContractGenerationService(IConfiguration configuration, DocumentArchive? archive = null)
    {
        _archive = archive;
        _verificationUrl = SigningReceipt.VerificationUrl(configuration);
        _storagePath = configuration["Storage:ContractPath"] ?? "./storage/leases";
        QuestPDF.Settings.License = LicenseType.Community;
    }

    private record Party(string Role, string Capacity, string Name, string Nif, string Address,
        DateTime? SignedAt, string? SignatureReference);

    public static byte[] MandateDocument(OwnerMandate record, string manager, string property, string terms)
    {
        QuestPDF.Settings.License = LicenseType.Community;
        var logo = Logo.Value;
        return Document.Create(document => document.Page(page =>
        {
            page.Size(QuestPDF.Helpers.PageSizes.A4);
            page.Margin(44);
            page.DefaultTextStyle(s => s.FontFamily("Lato").FontSize(10).LineHeight(1.25f).FontColor(Ink)
                .DisableFontFeature(QuestPDF.Helpers.FontFeatures.StandardLigatures));
            page.Header().Row(row =>
            {
                row.ConstantItem(110).Image(logo).FitWidth();
                row.RelativeItem().AlignRight().AlignMiddle().Text("ARRENDAMENTO   /   COMPROPRIEDADE").FontSize(9).Bold().FontColor(Teal);
            });
            page.Content().PaddingVertical(13).Column(col =>
            {
                col.Item().Text("Autorização de arrendamento").FontFamily(Serif).FontSize(21);
                col.Item().PaddingVertical(7).Text($"Emissão {record.IssuedAt:dd/MM/yyyy}   ·   Referência {record.Revision}").FontColor(Muted).FontSize(9);
                col.Item().Background(Tint).Padding(10).Text(property).Bold().FontColor(Teal);
                DrawClause(col, "01   /   Titular e representante",
                    $"Eu, {record.Name}, NIF {record.Nif}, na qualidade de comproprietário do imóvel identificado acima, dou o meu assentimento escrito ao seu arrendamento habitacional e autorizo {manager} a representar-me nos termos seguintes.");
                DrawClause(col, "02   /   Condições autorizadas", terms);
                DrawClause(col, "03   /   Poderes conferidos",
                    "O representante pode publicar o anúncio, organizar visitas, selecionar o arrendatário, celebrar e assinar o arrendamento nas condições acima, receber rendas e caução na conta por si indicada, emitir quitações, gerir reparações e expedir e receber comunicações, observando as formalidades legais. Pode acordar a cessação, receber o imóvel e acertar e restituir a caução. Não pode substabelecer, alienar o imóvel ou renunciar a créditos em meu nome.");
                DrawClause(col, "04   /   Limites e duração",
                    "A autorização produz efeitos com a assinatura, para arrendamentos nestas condições, até revogação ou alteração dos titulares, do representante ou das condições. A revogação deve ser comunicada ao representante e aos interessados, sem prejuízo dos direitos já constituídos. O representante presta contas aos titulares. A WeKaza conserva o documento e não representa as partes.");
                col.Item().PaddingTop(10).ShowEntire().Column(block =>
                {
                    block.Item().Text(SigningConvention.Title).Bold().FontColor(Teal);
                    block.Item().PaddingVertical(5).Text(OwnerSigning.Convention).FontSize(9);
                    Signature(block.Item().Width(240), new Party("TITULAR AUTORIZANTE", "Comproprietário",
                        record.Name, record.Nif, "", null, null));
                });
            });
            page.Footer().BorderTop(1).BorderColor(Rule).PaddingTop(5).Text(text =>
            {
                text.DefaultTextStyle(s => s.FontSize(8).FontColor(Muted));
                text.Span($"WeKaza    ·    {record.Id}      /      ");
                text.CurrentPageNumber();
                text.Span(" de ");
                text.TotalPages();
            });
        })).WithMetadata(new DocumentMetadata { Title = "Autorização de arrendamento", Author = "WeKaza" }).GeneratePdf();
    }

    public static byte[] ExitDocument(Lease lease, MutualExit agreement, IReadOnlyList<string> names)
    {
        QuestPDF.Settings.License = LicenseType.Community;
        var logo = Logo.Value;
        var parties = names.Select((name, i) => new Party(
            new[] { "PRIMEIRO", "SEGUNDO", "TERCEIRO" }[i] + " OUTORGANTE",
            new[] { "Senhorio", "Inquilino", "Coinquilino" }[i], name, "", "", null, null)).ToList();
        return Document.Create(document => document.Page(page =>
        {
            page.Size(QuestPDF.Helpers.PageSizes.A4);
            page.Margin(44);
            page.DefaultTextStyle(s => s.FontFamily("Lato").FontSize(10).LineHeight(1.25f).FontColor(Ink)
                .DisableFontFeature(QuestPDF.Helpers.FontFeatures.StandardLigatures));
            page.Header().Row(row =>
            {
                row.ConstantItem(110).Image(logo).FitWidth();
                row.RelativeItem().AlignRight().AlignMiddle().Text("ARRENDAMENTO   /   CESSAÇÃO").FontSize(9).Bold().FontColor(Teal);
            });
            page.Content().PaddingVertical(13).Column(col =>
            {
                col.Item().Text("Cessação por mútuo acordo").FontFamily(Serif).FontSize(21);
                col.Item().PaddingVertical(7).Text($"Arrendamento {lease.Id}  ·  {agreement.CreatedAt:dd/MM/yyyy}").FontColor(Muted).FontSize(9);
                col.Item().Background(Tint).Padding(9).Text($"Último dia incluído   ·   {agreement.Through:dd/MM/yyyy}").Bold().FontColor(Teal);
                col.Item().PaddingTop(8).Text($"Contrato original · {lease.ContractFileHash}").FontSize(8).FontColor(Muted);
                foreach (var line in agreement.Terms.Split('\n'))
                    col.Item().PaddingTop(6).Text(line.Trim());
                col.Item().PaddingTop(12).ShowEntire().Column(block =>
                {
                    block.Item().Text(SigningConvention.Title).Bold().FontColor(Teal);
                    block.Item().PaddingVertical(5).Text(SigningConvention.Text).FontSize(9);
                    TwoColumns(block.Item(), c => Signature(c, parties[0]), c => Signature(c, parties[1]));
                    if (parties.Count == 3)
                        TwoColumns(block.Item().PaddingTop(12), c => Signature(c, parties[2]), _ => { });
                });
            });
            page.Footer().BorderTop(1).BorderColor(Rule).PaddingTop(5).Text(text =>
            {
                text.DefaultTextStyle(s => s.FontSize(8).FontColor(Muted));
                text.Span($"WeKaza    ·    {agreement.Id}      /      ");
                text.CurrentPageNumber();
                text.Span(" de ");
                text.TotalPages();
            });
        })).WithMetadata(new DocumentMetadata { Title = "Cessação do arrendamento por mútuo acordo", Author = "WeKaza" }).GeneratePdf();
    }

    public async Task<string> GenerateContractPdfAsync(
        Lease lease,
        string landlordName, string landlordNif, string landlordAddress,
        string tenantName, string tenantNif, string tenantAddress,
        ContractPropertyInfo propertyInfo)
    {
        var issued = DateTime.UtcNow;
        var owner = new Party("PRIMEIRO OUTORGANTE", "Senhorio", landlordName, landlordNif, landlordAddress,
            lease.LandlordSignedAt, lease.LandlordSignatureRef);
        var tenant = new Party("SEGUNDO OUTORGANTE", "Arrendatário", tenantName, tenantNif, tenantAddress,
            lease.TenantSignedAt, lease.TenantSignatureRef);
        ContractParticipants.CheckLimit(lease, lease.GuaranteeLimit, lease.GuaranteeThrough);
        if (lease.CoTenantId.HasValue != (propertyInfo.CoTenant != null) ||
            ContractParticipants.NeedsGuarantee(lease) != (propertyInfo.Guarantor != null))
            throw new InvalidOperationException("Identificação incompleta dos outorgantes.");
        var owners = propertyInfo.Owners;
        if (owners.Count > 0 && (lease.ContractType != "Official" ||
            owners.Any(p => p.ParticipantId == Guid.Empty || string.IsNullOrWhiteSpace(p.Name) ||
                string.IsNullOrWhiteSpace(p.Nif) || !p.ConsentOnly && string.IsNullOrWhiteSpace(p.Address)) ||
            owners.Select(p => p.ParticipantId).Distinct().Count() != owners.Count ||
            owners.Select(p => p.Nif.Trim()).Append(landlordNif.Trim()).Distinct().Count() != owners.Count + 1 ||
            owners.Any(p => p.ParticipantId == lease.TenantId || p.ParticipantId == lease.CoTenantId ||
                p.ParticipantId == lease.GuarantorUserId || p.ParticipantId == lease.LandlordId)))
            throw new InvalidOperationException("Confirma a identificação e a qualidade de cada titular.");
        var additional = new List<Party>();
        if (propertyInfo.CoTenant is { } co)
            additional.Add(new("TERCEIRO OUTORGANTE", "Coarrendatário", co.Name, co.Nif!, co.Address, null, null));
        if (propertyInfo.Guarantor is { } guarantor)
            additional.Add(new(additional.Count > 0 ? "QUARTO OUTORGANTE" : "TERCEIRO OUTORGANTE", "Fiador",
                guarantor.Name, guarantor.Nif ?? "", guarantor.Address, null, null));
        var logo = Logo.Value;
        var qr = QRCoder.PngByteQRCodeHelper.GetQRCode(_verificationUrl, QRCoder.QRCodeGenerator.ECCLevel.M, 8);
        var document = Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(QuestPDF.Helpers.PageSizes.A4);
                page.MarginHorizontal(49);
                page.MarginTop(30);
                page.MarginBottom(27);
                // Keep words such as "últimos" searchable in readers that cannot extract Lato ligatures.
                page.DefaultTextStyle(s => s.FontFamily("Lato").FontSize(10.3f).FontColor(Ink).LineHeight(1.3f)
                    .DisableFontFeature(QuestPDF.Helpers.FontFeatures.StandardLigatures));
                page.Header().Element(c => Masthead(c, logo, lease.Id, qr));
                page.Footer().Element(c => Footer(c, lease.Id, issued));
                page.Content().PaddingTop(14).PaddingBottom(10).Column(col =>
                {
                    Particulars(col, lease, propertyInfo, owner, tenant);
                    if (lease.AuthorityRevision is Guid reference)
                        col.Item().PaddingTop(6).Text($"O primeiro outorgante intervém em nome próprio e em representação dos demais comproprietários. Autorizações arquivadas · {reference}").FontSize(9);
                    if (owners.Count > 0)
                    {
                        col.Item().PageBreak();
                        col.Item().Text("IV-A    Titularidade e intervenção no arrendamento").FontFamily(Serif).FontSize(18);
                        col.Item().PaddingVertical(8).Text(
                            "As referências ao senhorio abrangem os titulares identificados como senhorios. O assentimento de um comproprietário não confere, por si só, poderes de representação ou de recebimento de rendas.");
                        foreach (var (person, index) in owners.Select((value, i) => (value, i + 1)))
                        {
                            col.Item().ShowEntire().PaddingVertical(8).Column(item =>
                            {
                                Label(item.Item(), $"Titular {index} · " + (person.ConsentOnly ? "Assentimento" : "Senhorio"), Teal);
                                item.Item().PaddingTop(4).Text(person.Name).SemiBold();
                                item.Item().Text("NIF " + person.Nif);
                                if (!person.ConsentOnly) item.Item().Text(person.Address!);
                                item.Item().PaddingTop(6).Text(person.ConsentOnly
                                    ? "Na qualidade de comproprietário, dou o meu assentimento escrito ao arrendamento do imóvel identificado neste contrato, nas condições aqui descritas. Intervenho exclusivamente para esse efeito."
                                    : "Intervenho como senhorio e aceito os direitos e obrigações definidos neste contrato.");
                            });
                        }
                    }
                    col.Item().PageBreak();
                    Heading(col, "V", "Cláusulas gerais", first: true);
                    Obligations(col, lease, owners.Any(p => !p.ConsentOnly));
                    col.Item().PageBreak();
                    Heading(col, "V", "Cláusulas gerais", first: true, continued: true);
                    RemainingTerms(col, lease);
                    Heading(col, "VI", "Comunicações e notificações");
                    Notices(col);
                    if (additional.Count != 0)
                    {
                        col.Item().PageBreak();
                        Heading(col, "VII", "Outros intervenientes", first: true);
                        if (additional.Count == 2)
                            TwoColumns(col.Item(), c => Identity(c, additional[0]), c => Identity(c, additional[1]));
                        else Identity(col.Item(), additional[0]);
                        col.Item().Height(12);
                        if (lease.CoTenantId.HasValue)
                            DrawClause(col, "Coarrendamento", "Ambos os arrendatários destinam o imóvel à sua habitação. As referências ao arrendatário aplicam-se a ambos. A renda e a caução indicadas são os totais do arrendamento. A repartição dos pagamentos na plataforma não altera, por si só, a responsabilidade de cada um.");
                        if (lease.GuaranteeLimit is decimal cap)
                        {
                            col.Item().PaddingBottom(12).Background(Tint).Padding(12).Row(row =>
                            {
                                Expense(row.RelativeItem(), "LIMITE TOTAL DA FIANÇA", cap.ToString("C2", Portuguese));
                                Expense(row.RelativeItem(), "COBERTURA ATÉ, INCLUSIVE", $"{lease.GuaranteeThrough:dd/MM/yyyy}");
                            });
                            DrawClause(col, "Declaração expressa de fiança limitada",
                                $"Ao assinar como fiador, declaro expressamente que garanto ao senhorio apenas o pagamento das rendas deste arrendamento vencidas e não pagas de {lease.StartDate:dd/MM/yyyy} a {lease.GuaranteeThrough:dd/MM/yyyy}, inclusive, até ao limite total acumulado de {cap.ToString("C2", Portuguese)}. " +
                                "A fiança não abrange caução, danos, despesas, juros, penalizações, renovações ou prorrogações. Não renuncio ao benefício da excussão prévia. O limite é único para todo o período indicado. Cada pagamento efetuado pelo fiador reduz o saldo disponível. A assinatura não autoriza débitos automáticos ao fiador.");
                        }
                    }
                    col.Item().ShowEntire().Column(block =>
                    {
                        Heading(block, additional.Count == 0 ? "VII" : "VIII", "Assinaturas", first: true);
                        block.Item().PaddingBottom(3).Text(SigningConvention.Title).FontSize(10).Bold().FontColor(Teal);
                        block.Item().PaddingBottom(5).Text(SigningConvention.Text).FontSize(9.5f).LineHeight(1.2f);
                        block.Item().PaddingBottom(6).Text(
                            "Quem assina via Documenso aceita esta versão e mantém, quanto aos registos, o direito de os contestar. Pode guardar o PDF e o comprovativo. O selo não constitui uma assinatura eletrónica qualificada pessoal.")
                            .FontSize(9).LineHeight(1.2f).FontColor(Muted);
                        TwoColumns(block.Item(), c => Signature(c, owner), c => Signature(c, tenant));
                        if (additional.Count > 0)
                            TwoColumns(block.Item().PaddingTop(12), c => Signature(c, additional[0]), c =>
                            {
                                if (additional.Count == 2) Signature(c, additional[1]);
                            });
                    });
                    var extra = owners.Select((person, i) => new Party($"TITULAR {i + 1} DO IMÓVEL",
                        person.ConsentOnly ? "Assentimento do comproprietário" : "Senhorio",
                        person.Name, "", "", null, null)).ToList();
                    if (extra.Count > 0) col.Item().PageBreak();
                    foreach (var pair in extra.Chunk(2))
                    {
                        col.Item().ShowEntire().PaddingTop(12).Column(item =>
                        {
                            if (pair[0] == extra[0])
                            {
                                item.Item().Text("Assinaturas dos demais titulares").FontFamily(Serif).FontSize(18);
                                item.Item().PaddingVertical(8).Text(
                                    "Cada titular assina este contrato na qualidade indicada na secção de titularidade, nos termos da convenção sobre assinatura eletrónica.");
                            }
                            TwoColumns(item.Item(), c => Signature(c, pair[0]), c =>
                            {
                                if (pair.Length > 1) Signature(c, pair[1]);
                            });
                        });
                    }
                });
            });
        }).WithMetadata(new DocumentMetadata { Title = Title, Author = "WeKaza", Subject = $"Arrendamento · {lease.Id}" });

        var bytes = document.GeneratePdf();
        if (_archive != null)
            return (await _archive.SaveAsync(lease.Id, Purpose.Original, bytes)).Locator;

        var leaseDir = Path.Combine(_storagePath, lease.Id.ToString());
        Directory.CreateDirectory(leaseDir);
        var path = Path.Combine(leaseDir, $"contract_{issued:yyyyMMddHHmmss}_{Guid.NewGuid():N}.pdf");
        await File.WriteAllBytesAsync(path, bytes);
        return path;
    }

    public async Task<byte[]> GetContractBytesAsync(Guid leaseId, string contractFilePath)
    {
        if (DocumentArchive.IsStored(contractFilePath))
            return await (_archive ?? throw new InvalidOperationException("Arquivo indisponível."))
                .ReadContractAsync(leaseId, contractFilePath);
        if (!File.Exists(contractFilePath))
            throw new FileNotFoundException("Ficheiro do contrato não encontrado.");
        return await File.ReadAllBytesAsync(contractFilePath);
    }

    private static void Masthead(IContainer container, byte[] logo, Guid leaseId, byte[] qr)
    {
        container.Column(header =>
        {
            header.Item().Row(row =>
            {
                row.ConstantItem(124).Image(logo).FitWidth().WithCompressionQuality(ImageCompressionQuality.Best);
                row.RelativeItem().AlignMiddle().AlignRight().Column(reference =>
                {
                    Label(reference.Item().AlignRight(), "ARRENDAMENTO HABITACIONAL");
                    reference.Item().AlignRight().PaddingTop(3).Text($"Ref. WK-{leaseId.ToString("N")[..10].ToUpperInvariant()}")
                        .FontSize(10).SemiBold().FontColor(Teal);
                    reference.Item().AlignRight().Text("Verificar PDF final").FontSize(8).FontColor(Muted);
                });
                row.ConstantItem(53).PaddingLeft(6).Image(qr).FitWidth().WithCompressionQuality(ImageCompressionQuality.Best);
            });
            header.Item().PaddingTop(9).Row(row =>
            {
                row.ConstantItem(55).LineHorizontal(1.6f).LineColor(Copper);
                row.RelativeItem().LineHorizontal(1.6f).LineColor(Teal);
            });
        });
    }

    private static void Footer(IContainer container, Guid leaseId, DateTime issued)
    {
        container.BorderTop(0.7f).BorderColor(Rule).PaddingTop(8).Row(row =>
        {
            row.RelativeItem().Column(info =>
            {
                info.Item().Text($"Identificador do contrato   ·   {leaseId}").FontSize(8.3f).FontColor(Muted).SemiBold();
                info.Item().Text($"Gerado pela WeKaza em {issued:dd/MM/yyyy} às {issued:HH:mm} UTC")
                    .FontSize(8).FontColor(Muted);
            });
            row.AutoItem().AlignMiddle().Text(text =>
            {
                text.DefaultTextStyle(s => s.FontSize(9).SemiBold().FontColor(Teal));
                text.Span("Página ");
                text.CurrentPageNumber();
                text.Span(" de ");
                text.TotalPages();
            });
        });
    }

    private static void Label(IContainer container, string label, string color = Muted) =>
        container.Text(label).FontColor(color).FontSize(8).Bold().LetterSpacing(0.09f);

    private static void Heading(ColumnDescriptor column, string number, string title, bool first = false, bool continued = false)
    {
        column.Item().EnsureSpace(65).PaddingTop(first ? 0 : 12).PaddingBottom(7).Row(row =>
        {
            row.ConstantItem(30).AlignMiddle().Text(number).FontFamily(Serif).FontSize(13).FontColor(Copper);
            row.AutoItem().Text(title).FontFamily(Serif).FontSize(16).FontColor(Teal);
            row.RelativeItem().PaddingLeft(12).AlignMiddle().LineHorizontal(0.6f).LineColor(Rule);
            if (continued) Label(row.AutoItem().PaddingLeft(10).AlignMiddle(), "CONTINUAÇÃO");
        });
    }

    private static void TwoColumns(IContainer container, Action<IContainer> left, Action<IContainer> right)
    {
        container.Row(row =>
        {
            row.RelativeItem().Element(left);
            row.ConstantItem(28);
            row.RelativeItem().Element(right);
        });
    }

    private static void Identity(IContainer container, Party party)
    {
        container.Column(col =>
        {
            Label(col.Item(), party.Capacity.ToUpperInvariant() + "   /   " + party.Role, Teal);
            col.Item().PaddingTop(4).Text(party.Name).FontSize(11).Bold();
            if (!string.IsNullOrWhiteSpace(party.Nif)) col.Item().PaddingVertical(2).Text($"NIF {party.Nif}").FontSize(9.5f).FontColor(Muted);
            col.Item().Text(party.Address);
        });
    }

    private static void Detail(ColumnDescriptor column, string label, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        column.Item().PaddingVertical(1.5f).Row(row =>
        {
            row.ConstantItem(131).Text(label).FontColor(Muted).SemiBold().FontSize(9.6f);
            row.RelativeItem().Text(value);
        });
    }

    private static string Join(string separator, params string?[] parts) =>
        string.Join(separator, parts.Where(p => !string.IsNullOrWhiteSpace(p)));

    // Legacy open-ended drafts can refer to the end of the tenancy but have no fixed initial term.
    private static string PrepaidPeriod(Lease lease) =>
        lease.IsOpenEnded && lease.AdvanceAtStart != true
            ? lease.AdvanceRentMonths == 1 ? "Último mês do arrendamento" : "Últimos dois meses do arrendamento"
            : RentSchedule.Allocation(lease)!;

    private static void Particulars(ColumnDescriptor col, Lease lease, ContractPropertyInfo property, Party owner, Party tenant)
    {
        var term = lease.ContractType != "Official" ? "Informal / Proposta"
            : lease.IsOpenEnded ? "Duração Indeterminada (Sem Prazo)" : "Com prazo certo";
        var purpose = lease.HousingPurpose ?? lease.LeaseRegime;
        var regime = purpose switch
        {
            LeaseRegime.PermanentHousing => lease.IsOpenEnded ? "Habitação Permanente (Duração Indeterminada)" : "Habitação Permanente",
            LeaseRegime.NonPermanentHousing => "Habitação Não Permanente",
            _ => null
        };
        col.Item().Text(Title).FontFamily(Serif).FontSize(24).LineHeight(1.1f);
        col.Item().PaddingTop(5).Text(lease.IsOpenEnded ? term : Join("    /    ", term, regime)).FontSize(11).FontColor(Teal).SemiBold();
        if (lease.ContractType == "Official")
            col.Item().PaddingTop(10).Text(property.Owners.Count > 0
                ? "As partes e os demais titulares intervêm nas qualidades indicadas neste contrato, incluindo na secção IV-A."
                : property.CoTenant == null && property.Guarantor == null
                ? "Os outorgantes abaixo identificados celebram o presente contrato nos termos seguintes."
                : "Os outorgantes identificados nas secções I e VII celebram o presente contrato nos termos seguintes.");
        Heading(col, "I", "Outorgantes");
        TwoColumns(col.Item(), c => Identity(c, owner), c => Identity(c, tenant));

        Heading(col, "II", "Imóvel");
        Detail(col, "Morada", Join(", ", property.Street, property.DoorNumber));
        Detail(col, "Localidade", Join(", ", Join(" ", property.PostalCode, property.Parish), property.Municipality, property.District));
        Detail(col, "Tipologia", property.Typology);
        if (lease.IsOpenEnded) Detail(col, "Regime", regime);
        Detail(col, "Artigo matricial", Join("   ·   ", property.MatrixArticle,
            string.IsNullOrWhiteSpace(property.PropertyFraction) ? null : $"Fração {property.PropertyFraction}"));
        if (!string.IsNullOrWhiteSpace(property.UsageLicenseNumber))
            Detail(col, "Licença de utilização", Join("   ·   ", property.UsageLicenseNumber, property.UsageLicenseDate, property.UsageLicenseIssuer));
        if (property.UsageLicensePre1951Exempt)
            Detail(col, "Licença de utilização", "Dispensa declarada por construção anterior a 07/08/1951.");
        if (!string.IsNullOrWhiteSpace(property.EnergyCertificateNumber))
            Detail(col, "Certificado energético", Join("   ·   ", property.EnergyCertificateNumber,
                string.IsNullOrWhiteSpace(property.EnergyClass) ? null : $"Classe {property.EnergyClass}"));
        if (purpose == LeaseRegime.NonPermanentHousing)
            Detail(col, "Finalidade transitória", lease.TemporaryPurpose ?? property.NonPermanentReason);

        Heading(col, "III", "Prazo e condições financeiras");
        var advances = lease.AdvanceRentMonths * lease.MonthlyRent;
        var deposit = lease.Deposit ?? 0;
        col.Item().PaddingBottom(9).ShowEntire().Background(Tint).PaddingVertical(11).Row(row =>
        {
            Amount(row.RelativeItem(), "RENDA MENSAL", lease.MonthlyRent);
            Amount(row.RelativeItem(), "CAUÇÃO", deposit);
            Amount(row.RelativeItem(), "ADIANTAMENTO", advances);
            Amount(row.RelativeItem(1.15f).BorderLeft(0.7f).BorderColor("#A9C6C1"), "TOTAL INICIAL",
                lease.MonthlyRent + advances + deposit);
        });
        Detail(col, "Início", lease.StartDate.ToString("dd 'de' MMMM 'de' yyyy", Portuguese));
        Detail(col, "Duração inicial", lease.IsOpenEnded ? "Duração indeterminada (sem prazo)"
            : $"{lease.DurationMonths} {(lease.DurationMonths == 1 ? "mês" : "meses")}   ·   Até {lease.EndDate.AddDays(-1):dd/MM/yyyy}, inclusive");
        Detail(col, "Renovação", lease.IsOpenEnded
            ? "Sem renovação automática — denúncia nos termos legais (Arts. 1099.º a 1102.º CC)."
            : lease.AllowsRenewal
                ? $"Automática por períodos de {LeaseValidator.RenewalMonths(lease)} meses, salvo oposição válida."
                : "Sem renovação automática.");
        if (lease.AdvanceRentMonths > 0)
            Detail(col, "Rendas antecipadas", $"{lease.AdvanceRentMonths} {(lease.AdvanceRentMonths == 1 ? "mês" : "meses")}   ·   {PrepaidPeriod(lease)}");

        var firstRegular = lease.StartDate.AddMonths(RentSchedule.FirstRegularIndex(lease));
        Detail(col, "Próxima renda", RentSchedule.IsBillable(lease, firstRegular)
            ? $"{RentSchedule.DueDate(lease, firstRegular):dd/MM/yyyy}   ·   Após o pagamento inicial"
            : "O pagamento inicial cobre todas as rendas do prazo inicial.");

        col.Item().ShowEntire().Column(expenses =>
        {
            Heading(expenses, "IV", "Despesas e encargos");
            expenses.Item().Text("Salvo acordo escrito em contrário, os encargos e despesas associados ao imóvel distribuem-se da seguinte forma.").FontSize(9.6f);
            expenses.Item().PaddingTop(8).Row(row =>
            {
                Expense(row.RelativeItem(), "CONDOMÍNIO", lease.CondominiumFeesPaidBy);
                Expense(row.RelativeItem(), "ÁGUA", lease.WaterPaidBy);
                Expense(row.RelativeItem(), "ELETRICIDADE", lease.ElectricityPaidBy);
                Expense(row.RelativeItem(), "GÁS / NET", lease.GasPaidBy);
            });
        });
    }

    private static void Amount(IContainer cell, string label, decimal amount)
    {
        cell.PaddingHorizontal(9).Column(col =>
        {
            Label(col.Item(), label, Teal);
            col.Item().PaddingTop(3).Text(amount.ToString("C2", Portuguese)).FontSize(13).Bold();
        });
    }

    private static void Expense(IContainer cell, string label, string value)
    {
        cell.Column(col =>
        {
            Label(col.Item(), label);
            col.Item().PaddingTop(2).Text(value).SemiBold();
        });
    }

    private static void DrawClause(ColumnDescriptor column, string title, string content)
    {
        column.Item().ShowEntire().PaddingBottom(5).Column(clause =>
        {
            clause.Item().Text(title).Bold().FontColor(Teal).FontSize(11.5f);
            clause.Item().PaddingTop(2).Text(content).FontSize(10).LineHeight(1.22f);
        });
    }

    private static void Signature(IContainer container, Party party)
    {
        container.Column(col =>
        {
            Label(col.Item(), "O " + party.Role, Teal);
            col.Item().PaddingTop(3).Text(party.Capacity).FontSize(10).FontColor(Muted);
            col.Item().PaddingTop(48).LineHorizontal(0.8f).LineColor(Muted);
            col.Item().PaddingTop(5).Text(party.Name).SemiBold().FontSize(9.8f).LineHeight(1.16f);
            col.Item().PaddingTop(2).Text(party.SignedAt is { } signedAt
                ? $"Assinado em {signedAt:dd/MM/yyyy}" : "Data e hora no registo de assinaturas")
                .FontSize(9).FontColor(Muted);
            if (!string.IsNullOrWhiteSpace(party.SignatureReference))
                col.Item().PaddingTop(3).Text($"Referência de assinatura: {party.SignatureReference}").FontSize(8).FontColor(Muted);
        });
    }

    private static void Obligations(ColumnDescriptor clauses, Lease lease, bool jointOwners)
    {
        var occupants = lease.CoTenantId.HasValue ? "dos dois arrendatários" : "do Segundo Outorgante";
        DrawClause(clauses, "1. Finalidade", $"O local arrendado destina-se exclusivamente a habitação {occupants}, não lhe podendo ser dado outro fim, nem subarrendar, ceder ou emprestar, no todo ou em parte, sem consentimento expresso e escrito {(jointOwners ? "dos senhorios" : "do Primeiro Outorgante")}.");
        DrawClause(clauses, "2. Pagamento da renda",
            $"A primeira renda integra o pagamento inicial. As seguintes vencem-se no dia {lease.StartDate.Day} do mês a que respeitam. Se o mês não tiver esse dia, vencem-se no último dia do mês. " +
            "Durante a gestão na WeKaza, o arrendatário paga a renda pelos meios disponibilizados na plataforma." +
            (lease.AdvanceRentMonths > 0 ? " Às rendas antecipadas aplica-se a cláusula 4-A." : ""));
        DrawClause(clauses, "2-A. Gestão do arrendamento", "A escolha do arrendatário cabe ao senhorio. A WeKaza não garante o pagamento da renda. O encerramento da gestão não termina o arrendamento. Em caso de encerramento ou indisponibilidade da plataforma, as partes acordam por escrito um meio de pagamento e verificam previamente os pagamentos em curso para evitar duplicações. Mantêm-se os direitos e obrigações legais das partes.");
        DrawClause(clauses, "3. Conservação", "As partes registam o estado do imóvel, os equipamentos e os defeitos existentes na entrega das chaves. O arrendatário obriga-se a utilizar o imóvel prudentemente e a restituí-lo no estado em que o recebeu, ressalvado o desgaste decorrente do uso prudente e o disposto na lei.");
        if (lease.Deposit is > 0)
            DrawClause(clauses, "4. Caução", $"A caução de {lease.Deposit.Value.ToString("C2", Portuguese)} garante o cumprimento das obrigações contratuais, incluindo a reparação de eventuais danos causados no imóvel. Na ausência de danos ou de outras obrigações por cumprir, o senhorio restitui a caução no termo do contrato.");
        else
            DrawClause(clauses, "4. Caução", "Não é exigida caução.");
        if (lease.AdvanceRentMonths > 0)
        {
            var prepaid = (lease.MonthlyRent * lease.AdvanceRentMonths).ToString("C2", Portuguese);
            var count = lease.AdvanceRentMonths == 1 ? "uma renda antecipada" : "duas rendas antecipadas";
            var period = PrepaidPeriod(lease).ToLower(Portuguese);
            DrawClause(clauses, "4-A. Rendas Antecipadas",
                $"No início do contrato, o arrendatário paga {count}, no valor total de {prepaid}. " +
                $"As partes acordam por escrito que este valor cobre {(lease.AdvanceRentMonths == 1 ? "o" : "os")} {period}. " +
                (lease.AdvanceRentMonths == 1 ? "Este mês não volta a ser cobrado." : "Estes meses não voltam a ser cobrados."));
        }
        if (lease.HandoverDays is int days)
        {
            DrawClause(clauses, "4-B. Entrega do imóvel", HandoverPolicy.Terms(days));
            DrawClause(clauses, "4-C. Acerto de valores", "Na cessação, as partes conferem por escrito as rendas devidas, os períodos já pagos e os valores a devolver. A entrega antecipada das chaves, por si só, não fixa a data de cessação. As deduções à caução devem ser discriminadas e fundamentadas. A WeKaza não decide a quem pertencem os valores em litígio.");
        }
    }

    private static void RemainingTerms(ColumnDescriptor clauses, Lease lease)
    {
        DrawClause(clauses, "5. Benfeitorias", "Salvo nos casos previstos na lei, a realização de obras pelo arrendatário exige autorização prévia e escrita do senhorio. As partes documentam o âmbito das obras e a repartição das despesas, sem prejuízo dos direitos legais aplicáveis.");
        DrawClause(clauses, "6. Cessação do contrato", "A denúncia, a oposição à renovação e a resolução obedecem aos fundamentos, prazos e formas aplicáveis. Quando a lei permite a cessação por iniciativa de uma das partes, esta não depende da aceitação da outra. O registo de um pedido na WeKaza não substitui a comunicação exigida por lei.");
        DrawClause(clauses, "6-A. Declaração do senhorio", RentalDeclaration.Clause
            + (lease.RentDeclarationId is Guid id ? $" Referência da declaração — {id}." : ""));
        DrawClause(clauses, "7. Foro competente", "A competência para apreciar os litígios relativos a este contrato é determinada nos termos da lei.");
    }

    private static void Notices(ColumnDescriptor comms)
    {
        DrawClause(comms, "1. Comunicações eletrónicas", RentalDeclaration.Communications);
        DrawClause(comms, "2. Comunicações legais",
            "Sempre que exigida, deve ser utilizada carta registada com aviso de receção ou meio legalmente equivalente. " +
            "A resolução pelo senhorio está sujeita às formas específicas do artigo 9.º, n.º 7, do NRAU.");
    }
}
