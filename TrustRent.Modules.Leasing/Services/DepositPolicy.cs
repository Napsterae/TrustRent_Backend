using System.Text.Json;
using TrustRent.Shared.Models;
using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Modules.Leasing.Services;

public static class DepositPolicy
{
    public static bool Ended(Lease lease) => lease.Status is LeaseStatus.Expired or LeaseStatus.TerminatedEarly;

    public static Task<DepositSettlement?> CurrentAsync(LeasingDbContext db, Guid id) =>
        db.DepositSettlements.SingleOrDefaultAsync(x => x.LeaseId == id && x.SupersededAt == null);

    public static bool Agreed(Lease lease, DepositSettlement proposal) =>
        proposal.TenantId == lease.TenantId && proposal.CoTenantId == lease.CoTenantId &&
        (proposal.Deductions == 0 || (proposal.TenantAcceptedAt.HasValue &&
            (!lease.CoTenantId.HasValue || proposal.CoTenantAcceptedAt.HasValue)));

    public static decimal? AuthorizedAmount(Lease lease, Payment? payment, DepositSettlement? proposal)
    {
        if (!Ended(lease) || payment == null || lease.ManagementEndedAt.HasValue) return null;
        if (proposal == null) return payment.DepositAmount;
        if (proposal.PaymentId != payment.Id || payment.DepositAmount != proposal.Opening ||
            proposal.RetentionConfirmedAt.HasValue || !Agreed(lease, proposal)) return null;
        return proposal.Opening - proposal.Deductions;
    }

    public static async Task<string> ChangeAsync(LeasingDbContext db, Lease lease, Guid actor, string action,
        Guid? proposalId, string? inspection, DepositItem[]? items)
    {
        if (!Ended(lease)) throw new InvalidOperationException("O arrendamento ainda não terminou.");
        var payment = await HandoverPolicy.RefundablePaymentAsync(db, lease.Id)
            ?? throw new InvalidOperationException("Confirma os movimentos da caução antes de avançar.");
        var prior = await CurrentAsync(db, lease.Id);
        if (prior?.Id != proposalId || prior?.RetentionConfirmedAt != null)
            throw new InvalidOperationException("O acerto mudou. Atualiza os dados.");
        if (action == "ProposeDeposit" && actor == lease.LandlordId)
        {
            if (string.IsNullOrWhiteSpace(inspection) || inspection.Length > 2000 ||
                items == null || items.Length > 30 || items.Any(x => x == null ||
                    string.IsNullOrWhiteSpace(x.Description) || x.Description.Length > 300 ||
                    string.IsNullOrWhiteSpace(x.Evidence) || x.Evidence.Length > 1000 ||
                    x.Amount <= 0 || x.Amount > payment.DepositAmount || decimal.Round(x.Amount, 2) != x.Amount) ||
                items.Sum(x => x.Amount) > payment.DepositAmount)
                throw new InvalidOperationException("Confirma a vistoria, as deduções, os valores e os comprovativos.");
            if (prior != null) prior.SupersededAt = DateTime.UtcNow;
            var proposal = new DepositSettlement
            {
                LeaseId = lease.Id, PaymentId = payment.Id, TenantId = lease.TenantId, CoTenantId = lease.CoTenantId,
                Inspection = inspection.Trim(), Opening = payment.DepositAmount, Deductions = items.Sum(x => x.Amount),
                ItemsJson = JsonSerializer.Serialize(items)
            };
            db.Add(proposal);
            return proposal.Deductions == 0
                ? "Vistoria registada sem deduções. A devolução exige autorização do senhorio."
                : $"Proposta de deduções de {proposal.Deductions:F2} €. Todos os inquilinos têm de aceitar este acerto.";
        }
        if (prior != null && prior.PaymentId == payment.Id && prior.Opening == payment.DepositAmount &&
            prior.TenantId == lease.TenantId && prior.CoTenantId == lease.CoTenantId && prior.Deductions > 0)
        {
            if (action == "ConfirmRetention" && actor == lease.LandlordId && AuthorizedAmount(lease, payment, prior) == 0)
            {
                prior.RetentionConfirmedAt = DateTime.UtcNow;
                return "Retenção integral aceite pelos inquilinos e confirmada pelo senhorio. Não há transferência.";
            }
            if (action == "AcceptDeposit")
            {
                if (actor == lease.TenantId && prior.TenantAcceptedAt == null) prior.TenantAcceptedAt = DateTime.UtcNow;
                else if (actor == lease.CoTenantId && prior.CoTenantAcceptedAt == null) prior.CoTenantAcceptedAt = DateTime.UtcNow;
                else throw new InvalidOperationException("Esta aceitação não está disponível.");
                return "Aceitação do acerto registada. A autorização do senhorio é sempre necessária.";
            }
        }
        throw new InvalidOperationException("Ação indisponível para este acerto.");
    }

    public static async Task<object> ViewAsync(LeasingDbContext db, Lease lease, Guid actor, bool hold)
    {
        var proposals = await db.DepositSettlements.AsNoTracking().Where(x => x.LeaseId == lease.Id)
            .OrderByDescending(x => x.ProposedAt).ToListAsync();
        var current = proposals.SingleOrDefault(x => x.SupersededAt == null);
        var transfers = await db.Payments.AsNoTracking()
            .Where(p => p.LeaseId == lease.Id && p.Type == PaymentType.DepositRefund)
            .OrderByDescending(p => p.CreatedAt).ToListAsync();
        var source = await HandoverPolicy.RefundablePaymentAsync(db, lease.Id);
        var opening = current?.Opening ?? source?.DepositAmount;
        if (opening == null)
        {
            var paid = await db.Payments.AsNoTracking().Where(p => p.LeaseId == lease.Id && p.Type == PaymentType.InitialPayment &&
                (p.Status == PaymentStatus.Succeeded || p.Status == PaymentStatus.PartiallyRefunded || p.Status == PaymentStatus.Refunded))
                .Select(p => p.DepositAmount).Take(2).ToListAsync();
            if (paid.Count == 1) opening = paid[0];
        }
        var paidBack = -transfers.Where(p => p.Status == PaymentStatus.Succeeded).Sum(p => p.Amount);
        var agreed = current != null && Agreed(lease, current);
        var authorized = hold ? null : AuthorizedAmount(lease, source, current);
        var owner = actor == lease.LandlordId;
        var available = !hold && source != null && current?.RetentionConfirmedAt == null && !lease.ManagementEndedAt.HasValue;
        return new
        {
            Opening = opening, PaidBack = paidBack, Agreed = agreed, CurrentId = current?.Id,
            Outstanding = opening - paidBack - (agreed ? current!.Deductions : 0),
            ProposedReturn = current?.Opening - current?.Deductions,
            CanPropose = owner && source != null && current?.RetentionConfirmedAt == null && !lease.ManagementEndedAt.HasValue,
            CanAccept = available && current?.Deductions > 0 &&
                ((actor == lease.TenantId && current.TenantAcceptedAt == null) ||
                 (actor == lease.CoTenantId && current.CoTenantAcceptedAt == null)),
            CanConfirmRetention = owner && authorized == 0,
            Refundable = owner && authorized > 0 ? authorized : null,
            RetryOf = transfers.FirstOrDefault(x => x.FailedRefundVerifiedAt.HasValue)?.Id,
            RequiresReview = !hold && source == null && paidBack == 0 && current?.RetentionConfirmedAt == null &&
                (opening > 0 || lease.Deposit > 0),
            Proposals = proposals.Select(x => new
            {
                x.Id, x.Inspection, x.ProposedAt, x.Deductions, x.TenantAcceptedAt, x.CoTenantAcceptedAt,
                CoTenant = x.CoTenantId.HasValue, x.SupersededAt, x.RetentionConfirmedAt,
                Items = JsonSerializer.Deserialize<DepositItem[]>(x.ItemsJson)
            }),
            Transfers = transfers.Select(x => new { x.Id, x.Status, x.CreatedAt, x.PaidAt, Amount = -x.Amount, x.FailedRefundVerifiedAt })
        };
    }
}
