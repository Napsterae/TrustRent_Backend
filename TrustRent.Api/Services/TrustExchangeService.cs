using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Models;
using TrustRent.Modules.Catalog.Contracts.Database;
using TrustRent.Modules.Catalog.Models;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

namespace TrustRent.Api.Services;

public sealed record ExchangeCommand(string Action, string? Preview);
public sealed record ExchangeView(string State, TrustSummary? Preview, string? Token,
    TrustSummary? Shared, DateTime? ExpiresAt, int DurationDays, DateTime? AsOf = null, DateTime? CheckedAt = null);

public sealed class TrustExchangeService(CatalogDbContext db, AdminDbContext admin, TrustProfileService profiles,
    INotificationService notifications, ILogger<TrustExchangeService> logger)
{
    private static string Digest(object data) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(data))));

    public async Task<ExchangeView?> HandleAsync(Guid id, Guid actor, bool coTenant, ExchangeCommand? command, DateTime now, bool statusOnly = false)
    {
        if (actor == Guid.Empty) return null;
        var app = await db.Applications.AsNoTracking().Include(a => a.Property).SingleOrDefaultAsync(a => a.Id == id);
        if (app?.Property == null || app.LeaseId != null || app.DataPurgedAt != null || app.Property.IsBlocked ||
            app.Status is not (ApplicationStatus.Pending or ApplicationStatus.VisitCounterProposed or
                ApplicationStatus.VisitAccepted or ApplicationStatus.InterestConfirmed or
                ApplicationStatus.IncomeValidationRequested or ApplicationStatus.GuarantorRequested or
                ApplicationStatus.GuarantorReview or ApplicationStatus.GuarantorRejected or ApplicationStatus.Accepted))
            return null;
        var owner = app.Property.LandlordId;
        var applicant = coTenant ? app.CoTenantUserId.GetValueOrDefault() : app.TenantId;
        if (applicant == Guid.Empty || applicant == owner || (actor != owner && actor != applicant) ||
            (coTenant && (app.CoTenantJoinedAt == null || applicant == app.TenantId))) return null;

        var byOwner = actor == owner;
        var recipient = byOwner ? applicant : owner;
        var participants = TrustExchange.Audience(id, app.PropertyId, owner, applicant, coTenant);
        var exchange = await db.TrustExchanges.SingleOrDefaultAsync(e => e.ApplicationId == id && e.CoTenant == coTenant);
        var policy = await TrustPolicy.LoadAsync(admin);
        var closed = new ExchangeView("closed", null, null, null, null, 0);
        if (exchange != null && (exchange.ClosedAt != null || exchange.ExpiresAt <= now ||
            exchange.Participants != participants)) return closed;
        var action = command?.Action;
        if (action == "withdraw" && exchange != null)
        {
            await CloseAsync("withdraw");
            return closed;
        }
        if (await profiles.SharingRestrictedAsync(owner, applicant))
        {
            if (exchange != null) await CloseAsync("changed");
            return closed;
        }
        if (!policy.Exchange || !policy.PrivateProfiles)
            return exchange != null && command == null
                ? new("paused", null, null, null, exchange.ExpiresAt, 0) : null;

        if (statusOnly && command == null)
        {
            var invited = exchange != null && (byOwner ? exchange.OwnerGrant : exchange.ApplicantGrant) == null;
            return new(invited ? "invited" : "enabled", null, null, null, null, 0);
        }
        var asOf = exchange?.RequestedAt ?? now;
        var mine = await profiles.BuildAsync(actor, byOwner, policy, asOf, now);
        if (mine == null) return null;
        var mineHash = Digest(new { participants, mine, version = 1 });
        var granted = byOwner ? exchange?.OwnerGrant : exchange?.ApplicantGrant;
        var partnerGrant = byOwner ? exchange?.ApplicantGrant : exchange?.OwnerGrant;
        var token = Digest(new { mineHash, requestedAt = exchange?.RequestedAt, policy.ExchangeDays });
        if (action == "decline" && exchange != null && granted == null)
        {
            await CloseAsync("decline");
            return closed;
        }
        if (granted != null && granted != mineHash)
        {
            if (command != null) await CloseAsync("changed");
            return new("changed", null, null, null, exchange!.ExpiresAt, 0);
        }
        TrustSummary? shared = null;
        if (action != null)
        {
            if (command!.Preview != token) return null;
            if (action == "request" && exchange == null)
            {
                exchange = new TrustExchange { ApplicationId = id, CoTenant = coTenant, Participants = participants,
                    RequestedAt = now, ExpiresAt = now.AddDays(policy.ExchangeDays) };
                db.TrustExchanges.Add(exchange);
            }
            else if (exchange == null || !((action == "accept" && granted == null && partnerGrant != null) ||
                     (action == "view" && granted != null && partnerGrant != null))) return null;

            if (partnerGrant != null)
            {
                var other = await profiles.BuildAsync(recipient, !byOwner, policy, asOf, now);
                if (other == null || Digest(new { participants, mine = other, version = 1 }) != partnerGrant)
                {
                    await CloseAsync("changed");
                    return closed;
                }
                shared = other;
            }
            if (byOwner) exchange.OwnerGrant = mineHash;
            else exchange.ApplicantGrant = mineHash;
            // Bind an access event to both grants, so concurrent withdrawal wins over stale reads.
            exchange.Version = Guid.NewGuid();
            Record(action, action == "view" ? partnerGrant : mineHash);
            if (action == "accept") Record("view", partnerGrant);
            await db.SaveChangesAsync();
            if (action != "view") await NotifyAsync(action == "request"
                ? "Recebeste um pedido de troca de perfis de confiança. A participação é opcional."
                : "A troca de perfis de confiança foi aceite.");
            granted = mineHash;
        }

        var state = exchange == null ? "available" : granted == null ? "invited" :
            partnerGrant == null ? "waiting" : "approved";
        return new(state, mine, Digest(new { mineHash, requestedAt = exchange?.RequestedAt, policy.ExchangeDays }),
            shared, exchange?.ExpiresAt, policy.ExchangeDays, asOf, now);

        void Record(string kind, string? digest) => db.TrustExchangeEvents.Add(new TrustExchangeEvent
        {
            Id = Guid.NewGuid(), ApplicationId = id, CoTenant = coTenant, ByOwner = byOwner,
            RecordedAt = now, Action = kind, Digest = digest
        });

        async Task CloseAsync(string reason)
        {
            exchange!.ClosedAt = now;
            exchange.Version = Guid.NewGuid();
            exchange.OwnerGrant = exchange.ApplicantGrant = null;
            Record(reason, null);
            await db.SaveChangesAsync();
            await NotifyAsync("A troca de perfis de confiança ficou encerrada.");
        }

        async Task NotifyAsync(string text)
        {
            try { await notifications.SendNotificationAsync(recipient, "application", text, id); }
            catch (Exception ex) { logger.LogWarning(ex, "Could not notify trust exchange participant"); }
        }
    }
}
