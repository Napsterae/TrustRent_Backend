using Microsoft.EntityFrameworkCore;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Modules.Leasing.Services;

public record ReviewCommand(string Kind, string Text, bool OnReply, int Version);
public record ReviewCaseView(Guid Id, int Version, bool Authored, int Rating, string? Comment, string? Reply,
    DateTime? PublishedAt, bool Hidden, bool ReplyHidden, bool CanReply, bool CanReport, bool CanAppeal,
    string? ReportState, string? Decision, string? AppealState);

public static class ReviewCases
{
    private static ReviewAction? Last(Review r, bool reply) =>
        r.Actions.Where(a => a.OnReply == reply && a.Kind != "Reply").MaxBy(a => a.Sequence);

    private static bool Pending(ReviewAction? action) => action?.Kind is "Report" or "Appeal";

    private static ReviewCaseView View(Review r, Guid user)
    {
        var author = user == r.ReviewerId;
        var hidden = r.Status == ReviewStatus.Hidden;
        var own = Last(r, !author);
        var other = Last(r, author);
        var reported = r.Actions.Any(a => a.Kind == "Report" && a.ActorId == user);
        var removed = author ? hidden : r.ReplyHidden;
        // Never expose reports or private statements from the other participant.
        return new(r.Id, r.Actions.Count, author, r.Rating, !hidden || author ? r.Comment : null,
            !author || (!hidden && !r.ReplyHidden) ? r.Reply : null, r.PublishedAt, hidden, r.ReplyHidden,
            !author && !hidden && r.Reply == null,
            !reported && !hidden && (!author || (r.Reply != null && !r.ReplyHidden)),
            removed && own?.Kind is "Hide" or "UrgentHide",
            !reported ? null : other?.Kind == "Report" ? "Pending" : "Closed",
            own?.Kind is "Hide" or "UrgentHide" or "Uphold" or "Restore" ? own.Text : null,
            own?.Kind is "Appeal" or "Uphold" or "Restore" ? own.Kind : null);
    }

    public static async Task<List<ReviewCaseView>> MineAsync(LeasingDbContext db, Guid user)
    {
        var rows = await db.Reviews.AsNoTracking().Include(r => r.Actions)
            .Where(r => (r.ReviewedUserId == user || r.ReviewerId == user) &&
                (r.Status == ReviewStatus.Published || r.Status == ReviewStatus.Hidden))
            .OrderByDescending(r => r.PublishedAt).ToListAsync();
        return rows.Select(r => View(r, user)).ToList();
    }

    public static async Task<string?> ApplyAsync(LeasingDbContext db, ITrustScoreService scores,
        Guid id, Guid actor, ReviewCommand command, bool moderator = false)
    {
        var text = command.Text?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > (moderator ? 500 : 1000))
            return "Indique um texto dentro do limite permitido.";
        await using var tx = db.Database.IsNpgsql() && db.Database.CurrentTransaction == null
            ? await db.Database.BeginTransactionAsync() : null;
        if (db.Database.IsNpgsql())
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""SELECT 1 FROM leasing."Reviews" WHERE "Id" = {id} FOR UPDATE""");
        var r = await db.Reviews.Include(x => x.Actions).SingleOrDefaultAsync(x => x.Id == id);
        if (r == null || r.Status is not (ReviewStatus.Published or ReviewStatus.Hidden) ||
            (!moderator && actor != r.ReviewerId && actor != r.ReviewedUserId))
            return "Avaliação indisponível.";
        if (command.Version != r.Actions.Count)
            return "A avaliação mudou. Atualize a página antes de continuar.";

        var reply = command.OnReply;
        var action = command.Kind;
        var last = Last(r, reply);
        if (moderator)
        {
            if (reply && r.Reply == null) return "Não existe resposta.";
            var hidden = reply ? r.ReplyHidden : r.Status == ReviewStatus.Hidden;
            switch (action)
            {
                case "Dismiss" when last?.Kind == "Report":
                case "Uphold" when last?.Kind == "Appeal":
                    break;
                case "Hide" or "UrgentHide" when !hidden:
                    if (reply) r.ReplyHidden = true;
                    else r.Status = ReviewStatus.Hidden;
                    break;
                case "Restore" when hidden && r.PublishedAt != null && r.Rating is >= 1 and <= 5:
                    if (reply) r.ReplyHidden = false;
                    else r.Status = ReviewStatus.Published;
                    break;
                default: return "Transição de moderação inválida.";
            }
        }
        else
        {
            var view = View(r, actor);
            switch (action)
            {
                case "Reply" when reply && view.CanReply:
                    r.Reply = text;
                    break;
                case "Report" when reply == view.Authored && view.CanReport:
                case "Appeal" when reply != view.Authored && view.CanAppeal:
                    break;
                default: return "Ação indisponível ou já registada.";
            }
        }

        r.Actions.Add(new ReviewAction { ReviewId = id, Sequence = command.Version + 1,
            Kind = action, ActorId = actor, OnReply = reply, Text = text });
        r.NeedsModeration = Pending(Last(r, true)) || Pending(Last(r, false));
        if (db.Entry(r).Property(x => x.Status).IsModified) await db.SaveReviewsAsync(scores);
        else await db.SaveChangesAsync();
        if (tx != null) await tx.CommitAsync();
        return null;
    }
}
