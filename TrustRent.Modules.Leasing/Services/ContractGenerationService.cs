using System.Globalization;
using Microsoft.Extensions.Configuration;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Leasing.Services;

public class ContractGenerationService : IContractGenerationService
{
    private readonly string _storagePath;

    public ContractGenerationService(IConfiguration configuration)
    {
        _storagePath = configuration["Storage:ContractPath"] ?? "./storage/leases";
        QuestPDF.Settings.License = LicenseType.Community;
    }

    public async Task<string> GenerateContractPdfAsync(
        Lease lease,
        string landlordName, string landlordNif, string landlordAddress,
        string tenantName, string tenantNif, string tenantAddress,
        ContractPropertyInfo propertyInfo)
    {
        var leaseDir = Path.Combine(_storagePath, lease.Id.ToString());
        Directory.CreateDirectory(leaseDir);

        var timestamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        var fileName = $"contract_{timestamp}.pdf";
        var filePath = Path.Combine(leaseDir, fileName);

        var ptCulture = new CultureInfo("pt-PT");

        var document = Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(2, Unit.Centimetre);
                page.PageColor(Colors.White);
                page.DefaultTextStyle(x => x.FontSize(10).FontFamily("Helvetica").FontColor(Colors.Black));

                // ── HEADER ──
                page.Header().Element(header =>
                {
                    header.Column(col =>
                    {
                        col.Item().Row(row =>
                        {
                            row.RelativeItem().Column(c =>
                            {
                                c.Item().Text("CONTRATO DE ARRENDAMENTO HABITACIONAL")
                                    .FontSize(16).Bold().FontColor("#1e3a8a");
                                c.Item().Text(lease.ContractType == "Official"
                                    ? (lease.IsOpenEnded ? "Duração Indeterminada (Sem Prazo)" : "Com Prazo Certo")
                                    : "Informal / Proposta")
                                    .FontSize(10).FontColor(Colors.Grey.Darken1);
                            });
                            row.ConstantItem(100).AlignRight().Text("WeKaza")
                                .FontSize(18).Bold().FontColor("#ea580c");
                        });
                        col.Item().PaddingTop(10).LineHorizontal(1.5f).LineColor("#e5e7eb");
                    });
                });

                // ── CONTENT ──
                page.Content().PaddingVertical(15).Column(col =>
                {
                    // === IDENTIFICAÇÃO DAS PARTES ===
                    col.Item().Element(c => SectionHeader(c, "I. IDENTIFICAÇÃO DAS PARTES"));
                    
                    col.Item().PaddingTop(5).Background("#f8fafc").Border(1).BorderColor("#e2e8f0").Padding(10).Column(partes =>
                    {
                        partes.Item().Text("PRIMEIRO OUTORGANTE (Senhorio):").Bold().FontColor("#334155");
                        partes.Item().Text(t =>
                        {
                            t.Span("Nome: ").SemiBold(); t.Span($"{landlordName}\n");
                            t.Span("NIF: ").SemiBold(); t.Span($"{landlordNif}\n");
                            t.Span("Morada: ").SemiBold(); t.Span(landlordAddress);
                        });

                        partes.Item().PaddingTop(10).Text("SEGUNDO OUTORGANTE (Arrendatário):").Bold().FontColor("#334155");
                        partes.Item().Text(t =>
                        {
                            t.Span("Nome: ").SemiBold(); t.Span($"{tenantName}\n");
                            t.Span("NIF: ").SemiBold(); t.Span($"{tenantNif}\n");
                            t.Span("Morada: ").SemiBold(); t.Span(tenantAddress);
                        });
                    });

                    // === IDENTIFICAÇÃO DO IMÓVEL ===
                    col.Item().PaddingTop(15).Element(c => SectionHeader(c, "II. IDENTIFICAÇÃO DO IMÓVEL"));
                    
                    col.Item().PaddingTop(5).Table(table =>
                    {
                        table.ColumnsDefinition(columns =>
                        {
                            columns.ConstantColumn(120);
                            columns.RelativeColumn();
                        });

                        DrawTableRow(table, "Morada:", $"{propertyInfo.Street}, {propertyInfo.DoorNumber}");
                        DrawTableRow(table, "Localidade:", $"{propertyInfo.PostalCode} {propertyInfo.Parish}, {propertyInfo.Municipality}, {propertyInfo.District}");
                        DrawTableRow(table, "Tipologia:", propertyInfo.Typology ?? "");
                        
                        if (!string.IsNullOrEmpty(propertyInfo.MatrixArticle))
                            DrawTableRow(table, "Artigo Matricial:", $"{propertyInfo.MatrixArticle} " + (!string.IsNullOrEmpty(propertyInfo.PropertyFraction) ? $"(Fração: {propertyInfo.PropertyFraction})" : ""));
                        
                        if (!string.IsNullOrEmpty(propertyInfo.UsageLicenseNumber))
                            DrawTableRow(table, "Licença Utilização:", $"{propertyInfo.UsageLicenseNumber} emitida em {propertyInfo.UsageLicenseDate} por {propertyInfo.UsageLicenseIssuer}");
                            
                        if (propertyInfo.UsageLicensePre1951Exempt)
                            DrawTableRow(table, "Licença de utilização:", "Dispensa declarada por construção anterior a 07/08/1951.");
                        if ((lease.HousingPurpose ?? lease.LeaseRegime) == LeaseRegime.NonPermanentHousing)
                            DrawTableRow(table, "Finalidade transitória:", lease.TemporaryPurpose ?? propertyInfo.NonPermanentReason ?? "");
                        if (!string.IsNullOrEmpty(propertyInfo.EnergyCertificateNumber))
                            DrawTableRow(table, "Certificado Energético:", $"{propertyInfo.EnergyCertificateNumber} (Classe {propertyInfo.EnergyClass})");
                    });

                    // === CONDIÇÕES FINANCEIRAS E PRAZOS ===
                    col.Item().PaddingTop(15).Element(c => SectionHeader(c, "III. CONDIÇÕES FINANCEIRAS E PRAZOS"));

                    col.Item().PaddingTop(5).Table(table =>
                    {
                        table.ColumnsDefinition(columns =>
                        {
                            columns.ConstantColumn(120);
                            columns.RelativeColumn();
                        });

                        DrawTableRow(table, "Renda Mensal:", lease.MonthlyRent.ToString("C2", ptCulture), true);
                        if (lease.Deposit.HasValue)
                            DrawTableRow(table, "Caução de Garantia:", lease.Deposit.Value.ToString("C2", ptCulture));
                        if (lease.AdvanceRentMonths > 0)
                            DrawTableRow(table, "Rendas Antecipadas:", $"{lease.AdvanceRentMonths} {(lease.AdvanceRentMonths == 1 ? "mês" : "meses")} ({(lease.MonthlyRent * lease.AdvanceRentMonths).ToString("C2", ptCulture)})");
                            
                        DrawTableRow(table, "Data de Início:", lease.StartDate.ToString("dd 'de' MMMM 'de' yyyy", ptCulture));
                        if (lease.IsOpenEnded)
                        {
                            DrawTableRow(table, "Duração Inicial:", "Duração indeterminada (sem prazo)");
                            DrawTableRow(table, "Renovação:", "Sem renovação automática — denúncia nos termos legais (Arts. 1099.º a 1102.º CC).");
                            var openEndedRegimeLabel = lease.HousingPurpose == LeaseRegime.PermanentHousing
                                ? "Habitação Permanente (Duração Indeterminada)"
                                : "Habitação (Duração Indeterminada)";
                            DrawTableRow(table, "Regime Legal:", openEndedRegimeLabel);
                        }
                        else
                        {
                            DrawTableRow(table, "Duração Inicial:", $"{lease.DurationMonths} meses (Termo: {lease.EndDate.ToString("dd/MM/yyyy", ptCulture)})");
                            DrawTableRow(table, "Renovação:", lease.AllowsRenewal
                                ? $"Automática por períodos de {LeaseValidator.RenewalMonths(lease)} meses, salvo oposição válida."
                                : "Sem renovação automática.");
                            if (lease.LeaseRegime.HasValue)
                                DrawTableRow(table, "Regime Legal:", lease.LeaseRegime == LeaseRegime.PermanentHousing ? "Habitação Permanente" : "Habitação Não Permanente");
                        }
                    });

                    // === DESPESAS E ENCARGOS ===
                    col.Item().PaddingTop(15).Element(c => SectionHeader(c, "IV. DESPESAS E ENCARGOS"));
                    col.Item().PaddingTop(5).Text("Salvo acordo escrito em contrário, os encargos e despesas associados ao imóvel distribuem-se da seguinte forma:").FontSize(9).FontColor("#475569");
                    
                    col.Item().PaddingTop(5).Table(table =>
                    {
                        table.ColumnsDefinition(columns =>
                        {
                            columns.RelativeColumn();
                            columns.RelativeColumn();
                            columns.RelativeColumn();
                            columns.RelativeColumn();
                        });

                        table.Header(header =>
                        {
                            header.Cell().BorderBottom(1).BorderColor("#cbd5e1").PaddingBottom(2).Text("Condomínio").Bold();
                            header.Cell().BorderBottom(1).BorderColor("#cbd5e1").PaddingBottom(2).Text("Água").Bold();
                            header.Cell().BorderBottom(1).BorderColor("#cbd5e1").PaddingBottom(2).Text("Eletricidade").Bold();
                            header.Cell().BorderBottom(1).BorderColor("#cbd5e1").PaddingBottom(2).Text("Gás / Net").Bold();
                        });

                        table.Cell().PaddingTop(2).Text(lease.CondominiumFeesPaidBy);
                        table.Cell().PaddingTop(2).Text(lease.WaterPaidBy);
                        table.Cell().PaddingTop(2).Text(lease.ElectricityPaidBy);
                        table.Cell().PaddingTop(2).Text(lease.GasPaidBy);
                    });

                    // === CLÁUSULAS LEGAIS ===
                    col.Item().PaddingTop(15).Element(c => SectionHeader(c, "V. CLÁUSULAS GERAIS E CONDIÇÕES"));
                    col.Item().PaddingTop(5).Column(clausulas =>
                    {
                        DrawClause(clausulas, "1. Finalidade", "O local arrendado destina-se exclusivamente a habitação do Segundo Outorgante, não lhe podendo ser dado outro fim, nem subarrendar, ceder ou emprestar, no todo ou em parte, sem consentimento expresso e escrito do Primeiro Outorgante.");
                        DrawClause(clausulas, "2. Pagamento da Renda", $"A primeira renda é paga com o pagamento inicial. As seguintes vencem-se no dia {lease.StartDate.Day} do mês a que respeitam ou no último dia desse mês se este for mais curto. Durante a gestão na WeKaza, a renda é paga pelos meios de pagamento disponibilizados na plataforma. As rendas antecipadas são imputadas nos termos da cláusula 4-A, quando aplicável.");
                        DrawClause(clausulas, "2-A. Gestão do arrendamento", "A escolha do arrendatário cabe ao senhorio. A WeKaza não garante o pagamento da renda. O encerramento da gestão não termina o arrendamento. Em caso de encerramento ou indisponibilidade da plataforma, as partes acordam por escrito um meio de pagamento e verificam previamente os pagamentos em curso para evitar duplicações. Mantêm-se os direitos e obrigações legais das partes.");
                        DrawClause(clausulas, "3. Conservação", "As partes registam o estado do imóvel, os equipamentos e os defeitos existentes na entrega das chaves. O arrendatário obriga-se a utilizar o imóvel prudentemente e a restituí-lo no estado em que o recebeu, ressalvado o desgaste decorrente do uso prudente e o disposto na lei.");
                        if (lease.Deposit.HasValue)
                            DrawClause(clausulas, "4. Caução", $"A caução no valor de {lease.Deposit.Value.ToString("C2", ptCulture)} destina-se a garantir a reparação de eventuais danos causados no imóvel ou incumprimento de obrigações contratuais, sendo restituída no termo do contrato caso não se verifiquem tais situações.");
                        if (lease.AdvanceRentMonths > 0)
                            DrawClause(clausulas, "4-A. Rendas Antecipadas", $"No início do contrato, o Segundo Outorgante entregará {lease.AdvanceRentMonths} {(lease.AdvanceRentMonths == 1 ? "renda antecipada" : "rendas antecipadas")}, no valor global de {(lease.MonthlyRent * lease.AdvanceRentMonths).ToString("C2", ptCulture)}, com a seguinte imputação acordada por escrito. {RentSchedule.Allocation(lease)}. Estes meses não voltam a ser cobrados.");
                        if (lease.HandoverDays is int days)
                        {
                            DrawClause(clausulas, "4-B. Entrega do imóvel", HandoverPolicy.Terms(days));
                            DrawClause(clausulas, "4-C. Acerto de valores", "Na cessação, as partes conferem por escrito as rendas devidas, os períodos já pagos e os valores a devolver. A entrega antecipada das chaves, por si só, não fixa a data de cessação. As deduções à caução devem ser discriminadas e fundamentadas. A WeKaza não decide a quem pertencem os valores em litígio.");
                        }
                        DrawClause(clausulas, "5. Benfeitorias", "Salvo nos casos previstos na lei, a realização de obras pelo arrendatário exige autorização prévia e escrita do senhorio. As partes documentam o âmbito das obras e a repartição das despesas, sem prejuízo dos direitos legais aplicáveis.");
                        DrawClause(clausulas, "6. Rescisão", "A denúncia ou oposição à renovação do contrato por qualquer das partes obedece aos prazos e formas previstos na lei em vigor (NRAU).");
                        DrawClause(clausulas, "6-A. Declaração do senhorio", TrustRent.Shared.Contracts.DTOs.RentalDeclaration.Clause
                            + $" Referência da declaração — {lease.RentDeclarationId}.");
                        DrawClause(clausulas, "7. Foro Competente", "A competência para apreciar os litígios relativos a este contrato é determinada nos termos da lei.");
                    });

                    // === COMUNICAÇÕES E NOTIFICAÇÕES ===
                    col.Item().ShowEntire().Column(closing =>
                    {
                        closing.Item().PaddingTop(15).Element(c => SectionHeader(c, "VI. COMUNICAÇÕES E NOTIFICAÇÕES"));
                        closing.Item().PaddingTop(5).Column(comms =>
                        {
                            DrawClause(comms, "1. Comunicações eletrónicas", TrustRent.Shared.Contracts.DTOs.RentalDeclaration.Communications);
                            DrawClause(comms, "2. Comunicações legais",
                                "Sempre que exigida, deve ser utilizada carta registada com aviso de receção ou meio legalmente equivalente. " +
                                "A resolução pelo senhorio está sujeita às formas específicas do artigo 9.º, n.º 7, do NRAU.");
                        });

                        // === ASSINATURAS ===
                        closing.Item().PaddingTop(30).Row(row =>
                        {
                            row.RelativeItem().Column(c =>
                            {
                                c.Item().Text("O PRIMEIRO OUTORGANTE").Bold().FontColor("#1e3a8a");
                                c.Item().PaddingTop(40).LineHorizontal(1).LineColor("#94a3b8");
                                c.Item().Text(landlordName).FontSize(9);
                                c.Item().Text($"Data: {(lease.LandlordSignedAt.HasValue ? lease.LandlordSignedAt.Value.ToString("dd/MM/yyyy") : "___/___/______")}").FontSize(9);
                                if (!string.IsNullOrEmpty(lease.LandlordSignatureRef))
                                {
                                    c.Item().Row(r => {
                                        r.AutoItem().PaddingRight(4).Text("Assinatura CMD:").FontSize(8).Bold().FontColor("#10b981");
                                        r.RelativeItem().Text(lease.LandlordSignatureRef).FontSize(8).FontColor(Colors.Grey.Darken1);
                                    });
                                }
                            });

                            row.ConstantItem(40);

                            row.RelativeItem().Column(c =>
                            {
                                c.Item().Text("O SEGUNDO OUTORGANTE").Bold().FontColor("#1e3a8a");
                                c.Item().PaddingTop(40).LineHorizontal(1).LineColor("#94a3b8");
                                c.Item().Text(tenantName).FontSize(9);
                                c.Item().Text($"Data: {(lease.TenantSignedAt.HasValue ? lease.TenantSignedAt.Value.ToString("dd/MM/yyyy") : "___/___/______")}").FontSize(9);
                                if (!string.IsNullOrEmpty(lease.TenantSignatureRef))
                                {
                                    c.Item().Row(r => {
                                        r.AutoItem().PaddingRight(4).Text("Assinatura CMD:").FontSize(8).Bold().FontColor("#10b981");
                                        r.RelativeItem().Text(lease.TenantSignatureRef).FontSize(8).FontColor(Colors.Grey.Darken1);
                                    });
                                }
                            });
                        });
                    });
                });

                // ── FOOTER ──
                page.Footer().Column(f =>
                {
                    f.Item().LineHorizontal(0.5f).LineColor("#cbd5e1");
                    f.Item().PaddingTop(4).Row(row =>
                    {
                        row.RelativeItem().Text($"Documento gerado automaticamente pelo WeKaza em {DateTime.UtcNow.ToString("dd/MM/yyyy HH:mm 'UTC'", ptCulture)}")
                            .FontSize(7).FontColor(Colors.Grey.Medium);
                        
                        row.RelativeItem().AlignRight().Text(text =>
                        {
                            text.Span("Página ").FontSize(7).FontColor(Colors.Grey.Medium);
                            text.CurrentPageNumber().FontSize(7).FontColor(Colors.Grey.Medium);
                            text.Span(" de ").FontSize(7).FontColor(Colors.Grey.Medium);
                            text.TotalPages().FontSize(7).FontColor(Colors.Grey.Medium);
                        });
                    });
                    f.Item().Text($"Contrato ID: {lease.Id}").FontSize(7).FontColor(Colors.Grey.Lighten1);
                });
            });
        });

        document.GeneratePdf(filePath);

        return await Task.FromResult(filePath);
    }

    public async Task<byte[]> GetContractBytesAsync(string contractFilePath)
    {
        if (!File.Exists(contractFilePath))
            throw new FileNotFoundException("Ficheiro do contrato não encontrado.", contractFilePath);

        return await File.ReadAllBytesAsync(contractFilePath);
    }

    private static void SectionHeader(IContainer container, string title)
    {
        container.Background("#e0f2fe").PaddingVertical(4).PaddingHorizontal(8)
                 .Text(title).Bold().FontSize(11).FontColor("#0f172a");
    }

    private static void DrawTableRow(TableDescriptor table, string label, string value, bool isBoldValue = false)
    {
        table.Cell().BorderBottom(1).BorderColor("#f1f5f9").PaddingVertical(3).Text(label).SemiBold().FontColor("#475569").FontSize(9);
        var textCell = table.Cell().BorderBottom(1).BorderColor("#f1f5f9").PaddingVertical(3).Text(value).FontSize(9).FontColor("#0f172a");
        if (isBoldValue) textCell.Bold();
    }

    private static void DrawClause(ColumnDescriptor column, string title, string content)
    {
        column.Item().PaddingBottom(6).Text(text =>
        {
            text.Span($"{title} - ").Bold().FontSize(9).FontColor("#334155");
            text.Span(content).FontSize(9).FontColor("#475569");
        });
    }
}
