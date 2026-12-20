using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Modules.Leasing.Services;

public record ExitAction(string Action, Guid? Version = null, string? Hash = null, bool Confirmed = false,
    DateOnly? Through = null, decimal? AgreedRent = null, string? Pin = null, SigningAcceptance? Consent = null);

public sealed class MutualExitWorkflow(LeasingDbContext db, INotificationService notifications,
    ICatalogAccessService catalog, IServiceProvider services, ILogger<MutualExitWorkflow> logger)
{
    private ExitSigning Signing => services.GetRequiredService<ExitSigning>();
    private static bool Member(Lease lease, Guid actor) =>
        actor == lease.LandlordId || actor == lease.TenantId || actor == lease.CoTenantId;

    private async Task<Lease> Load(Guid id, Guid? actor)
    {
        if (db.Database.IsNpgsql() && db.Database.CurrentTransaction != null)
            await db.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM leasing."Leases" WHERE "Id" = {id} FOR UPDATE""");
        var lease = await db.Leases.SingleOrDefaultAsync(l => l.Id == id) ?? throw new KeyNotFoundException();
        if (actor.HasValue && !Member(lease, actor.Value)) throw new UnauthorizedAccessException();
        return lease;
    }

    private Task<MutualExit?> Current(Guid id) =>
        db.MutualExits.SingleOrDefaultAsync(x => x.LeaseId == id && x.ClosedAt == null);

    public async Task<object> ViewAsync(Guid id, Guid actor)
    {
        var lease = await Load(id, actor);
        var exit = await Current(id);
        var history = await db.MutualExits.AsNoTracking().Where(x => x.LeaseId == id && x.ClosedAt != null)
            .OrderByDescending(x => x.CreatedAt).Select(x => new { x.Through, x.State, x.ClosedAt }).ToListAsync();
        if (exit == null) return new { State = "None", History = history };
        var parties = exit.Parties;
        var me = parties.SingleOrDefault(p => p.UserId == actor) ?? throw new UnauthorizedAccessException();
        var next = parties.FirstOrDefault(x => x.SignedAt == null);
        var owner = lease.LandlordId == actor;
        var blocked = await HandoverPolicy.UnderReviewAsync(db, id);
        var sources = exit.Returns.Select(x => x.PaymentId).ToArray();
        var refunds = await db.Payments.AsNoTracking().Where(p => p.LeaseId == id &&
                (p.ExitOriginalId != null || p.Type == PaymentType.DepositRefund || sources.Contains(p.Id)))
            .OrderByDescending(x => x.CreatedAt).ToListAsync();
        var depositReturned = -refunds.Where(p => p.Type == PaymentType.DepositRefund && p.Status == PaymentStatus.Succeeded)
            .Sum(p => p.Amount);
        var returns = exit.Returns.Where(x => owner || x.PayerId == actor).Select(x =>
        {
            var row = refunds.FirstOrDefault(p => p.ExitOriginalId == x.PaymentId);
            var retry = row?.FailedRefundVerifiedAt != null;
            var ready = lease.Status == LeaseStatus.TerminatedEarly && exit.State == "Completed" &&
                refunds.Any(p => ExitSettlement.Refundable(p, x, id, lease.LandlordId, depositReturned));
            return new
            {
                x.PaymentId, x.Amount, x.Initial, Mine = x.PayerId == actor,
                Status = row?.Status.ToString(), RetryOf = retry && ready ? row!.Id : (Guid?)null,
                Checking = exit.State == "Completed" && !ready && row?.Status != PaymentStatus.Succeeded,
                CanReturn = owner && !blocked && ready && (row == null || retry)
            };
        }).ToArray();
        return new
        {
            exit.Id, exit.State, exit.Version, exit.Through, exit.Terms, exit.TermsHash, exit.Official,
            exit.AgreedAt, exit.SignedHash, History = history, Returns = returns,
            Parties = parties.Select(x => new { x.Role, x.AcceptedAt, x.SignedAt, Mine = x.UserId == actor }),
            CanAccept = exit.State == "Pending" && !blocked && me.AcceptedAt == null,
            CanWithdraw = exit.ProposedBy == actor && CanStop(exit),
            CanDecline = exit.ProposedBy != actor && CanStop(exit),
            CanRefresh = exit.State == "Signing" && exit.EnvelopeId != null,
            CanSign = exit.State == "Signing" && !blocked && next?.UserId == actor,
            Consent = exit.Official ? SigningConvention.Offer(exit.TermsHash) : null,
            Guarantor = lease.GuarantorRecordId != null || lease.GuarantorUserId != null,
            Blocked = blocked
        };
    }

    private static bool CanStop(MutualExit exit) => exit.State == "Pending" ||
        exit.State == "Signing" && exit.EnvelopeId == null;

    public async Task<byte[]> DocumentAsync(Guid id, Guid actor, Guid exitId)
    {
        await Load(id, actor);
        var exit = await Current(id);
        if (exit?.Id != exitId || !exit.Official || !exit.Parties.Any(p => p.UserId == actor))
            throw new KeyNotFoundException();
        return await Signing.ReadAsync(exit, exit.SignedHash != null);
    }

    public async Task<object> ActAsync(Guid id, Guid actor, ExitAction command)
    {
        await using var tx = db.Database.IsNpgsql() ? await db.Database.BeginTransactionAsync() : null;
        var lease = await Load(id, actor);
        var exit = await Current(id);
        if (lease.Status != LeaseStatus.Active || lease.ManagementEndedAt != null || !command.Confirmed ||
            lease.MutualThrough != null || exit?.Version != command.Version)
            throw new InvalidOperationException("Atualiza o arrendamento e confirma a versão atual.");
        string message;
        string? link = null;
        if (command.Action == "Propose" && command.Through is DateOnly day && exit == null)
        {
            var rule = await db.AdvanceRentPolicies.SingleAsync(x => x.Id == 1);
            var charges = await ExitSettlement.ChargesAsync(db, id);
            var quote = MutualExitBilling.Quote(lease, rule, day, command.AgreedRent, charges);
            var fingerprint = ExitSettlement.Fingerprint(lease, quote, charges);
            if (command.Hash != fingerprint || day < DateOnly.FromDateTime(LeaseDecisionPolicy.Today) ||
                lease.ExtensionRequestedBy != null || await HandoverPolicy.UnderReviewAsync(db, id))
                throw new InvalidOperationException("Revê o prazo, os pagamentos e as questões pendentes.");
            var parties = new List<ExitParty> { new(lease.LandlordId, "Landlord"), new(lease.TenantId, "Tenant") };
            if (lease.CoTenantId is Guid co) parties.Add(new(co, "CoTenant"));
            if (parties.Select(x => x.UserId).Distinct().Count() != parties.Count)
                throw new InvalidOperationException("Confirma os intervenientes com o apoio.");
            exit = new MutualExit
            {
                LeaseId = id, ProposedBy = actor, Through = day, Official = lease.ContractType == "Official",
                Terms = ExitSettlement.Terms(lease, quote), FactsHash = fingerprint,
                PartiesJson = JsonSerializer.Serialize(parties), QuoteJson = JsonSerializer.Serialize(quote),
                ReturnsJson = JsonSerializer.Serialize(ExitSettlement.Returns(lease, quote, charges))
            };
            exit.TermsHash = ExitSettlement.Digest($"{exit.Id}|{fingerprint}|{exit.Terms}");
            if (exit.Official) await Signing.PrepareAsync(lease, exit);
            db.MutualExits.Add(exit);
            message = $"Proposta de cessação em {day:dd/MM/yyyy}. Todos devem rever o acerto e confirmar.";
        }
        else
        {
            if (exit == null || command.Hash != exit.TermsHash || !exit.Parties.Any(p => p.UserId == actor))
                throw new InvalidOperationException("Revê o acordo atual.");
            if (CanStop(exit) && (command.Action == "Withdraw" && actor == exit.ProposedBy ||
                command.Action == "Decline" && actor != exit.ProposedBy))
            {
                exit.State = command.Action == "Withdraw" ? "Withdrawn" : "Declined";
                exit.ClosedAt = DateTime.UtcNow;
                message = "Proposta encerrada sem alterar o arrendamento.";
            }
            else if (command.Action == "Refresh" && exit.State == "Signing" && exit.EnvelopeId != null)
            {
                message = await Signing.RefreshAsync(lease, exit);
                if (message.Length == 0) return new { exit.State };
            }
            else
            {
                await ExitSettlement.ValidateAsync(db, lease, exit);
                if (command.Action == "Accept" && exit.State == "Pending")
                {
                    var parties = exit.Parties;
                    var index = Array.FindIndex(parties, x => x.UserId == actor);
                    if (parties[index].AcceptedAt != null) throw new InvalidOperationException("Já confirmaste.");
                    parties[index] = parties[index] with { AcceptedAt = DateTime.UtcNow };
                    exit.PartiesJson = JsonSerializer.Serialize(parties);
                    if (parties.All(x => x.AcceptedAt != null))
                    {
                        if (exit.Official) exit.State = "Signing";
                        else ExitSettlement.Schedule(lease, exit);
                    }
                    message = exit.State == "Signing" ? "Acerto confirmado. Falta a assinatura no Documenso."
                        : "Confirmação do acerto registada.";
                }
                else if (exit.State == "Signing" && command.Action is "Pin" or "Sign")
                {
                    if (exit.Parties.First(x => x.SignedAt == null).UserId != actor) throw new UnauthorizedAccessException();
                    var pins = services.GetRequiredService<DocumentSigningPinService>();
                    if (command.Action == "Pin") return await pins.RequestPinAsync(actor, exit.Id);
                    if (command.Consent?.Matches(exit.TermsHash) != true || string.IsNullOrEmpty(command.Pin) ||
                        !await pins.VerifyPinAsync(actor, exit.Id, command.Pin))
                        throw new InvalidOperationException(SigningConvention.Error);
                    link = await Signing.OpenAsync(lease, exit, actor);
                    message = "Sessão de assinatura do acordo aberta após confirmação do código.";
                }
                else throw new InvalidOperationException("A ação deixou de estar disponível.");
            }
        }
        await SaveAsync(lease, exit, actor, command.Action, message);
        if (tx != null) await tx.CommitAsync();
        if (link == null) await NotifyAsync(lease, exit, message);
        return new { exit.State, SigningUrl = link, ExpiresAt = link == null ? null : exit.Parties.Single(p => p.UserId == actor).ExpiresAt };
    }

    public async Task ProviderEventAsync(string envelope)
    {
        var id = await db.MutualExits.AsNoTracking().Where(e => e.EnvelopeId == envelope && e.State == "Signing")
            .Select(e => (Guid?)e.LeaseId).SingleOrDefaultAsync();
        if (id == null) return;
        await using var tx = db.Database.IsNpgsql() ? await db.Database.BeginTransactionAsync() : null;
        var lease = await Load(id.Value, null);
        var exit = await Current(id.Value);
        if (exit?.State != "Signing" || exit.EnvelopeId != envelope) return;
        var message = await Signing.RefreshAsync(lease, exit);
        if (message.Length == 0) return;
        await SaveAsync(lease, exit, Guid.Empty, "Provider", message);
        if (tx != null) await tx.CommitAsync();
        await NotifyAsync(lease, exit, message);
    }

    private async Task SaveAsync(Lease lease, MutualExit exit, Guid actor, string action, string message)
    {
        exit.Version = Guid.NewGuid();
        db.LeaseHistories.Add(new LeaseHistory
        {
            LeaseId = lease.Id, ActorId = actor, Action = "MutualExit" + action, Message = message,
            EventData = JsonSerializer.Serialize(new { exit.Id, exit.Version, exit.TermsHash, exit.State, exit.Through,
                exit.SignedHash, exit.AuditHash, Consent = action == "Sign" ? SigningConvention.Offer(exit.TermsHash) : null })
        });
        await db.SaveChangesAsync();
    }

    private async Task NotifyAsync(Lease lease, MutualExit exit, string message)
    {
        if (exit.State == "Agreed") message = $"Cessação por mútuo acordo em {exit.Through:dd/MM/yyyy}. Mantêm-se as obrigações anteriores. A entrega e a caução são tratadas em separado.";
        foreach (var party in exit.Parties)
        {
            try { await notifications.SendNotificationAsync(party.UserId, "lease", message, lease.Id); }
            catch (Exception ex) { logger.LogWarning(ex, "Exit notice failed for {Id}", exit.Id); }
        }
        if (exit.State != "Agreed") return;
        try
        {
            if (lease.GuarantorUserId is Guid guarantor)
                await notifications.SendNotificationAsync(guarantor, "lease", message, lease.Id);
            else if (lease.GuarantorRecordId is Guid record)
            {
                var app = await catalog.GetApplicationContextAsync(lease.ApplicationId);
                if (app?.GuarantorRecordId == record && !string.IsNullOrWhiteSpace(app.GuarantorGuestEmail))
                    await services.GetRequiredService<IEmailService>().SendEmailAsync(app.GuarantorGuestEmail,
                        "WeKaza · Cessação por acordo", message);
            }
        }
        catch (Exception ex) { logger.LogWarning(ex, "Guarantor notice failed for {Id}", exit.Id); }
    }
}
