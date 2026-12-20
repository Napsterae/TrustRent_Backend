using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using TrustRent.Modules.Admin.Authorization;
using TrustRent.Modules.Admin.Contracts;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Contracts.Interfaces;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Modules.Admin.Endpoints;

// Internal reconciliation for Directive (EU) 2021/514. No seller eligibility or filing determination.
public record Dac7Quarter(int Quarter, int Captures, decimal GrossRent, decimal Fees,
    decimal RentRefunds, decimal FeeRefunds, int DatesToVerify);

public record Dac7PropertyRow(
    Guid? PropertyId,
    List<Guid> LeaseReferences,
    int LeaseCount,
    int PaymentCount,
    decimal GrossRentalIncome,
    decimal PlatformFees,
    List<Dac7Quarter> Quarters);

public record Dac7LandlordRow(
    Guid LandlordId,
    string? Name,
    string? Nif,
    string? Address,
    string? PostalCode,
    int LeaseCount,
    int PaymentCount,
    decimal GrossRentalIncome,
    decimal PlatformFees,
    List<Dac7PropertyRow> Properties);

public record Dac7ExportResult(
    int Year,
    DateTime GeneratedAt,
    int LandlordCount,
    decimal TotalGrossRentalIncome,
    decimal TotalPlatformFees,
    List<Dac7LandlordRow> Landlords,
    int ExcludedMovements, int UndatedAllYears, bool FilingReady = false);

public static class AdminDac7Endpoints
{
    private static Guid GetAdminId(HttpContext ctx) =>
        Guid.Parse(ctx.User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                ?? ctx.User.FindFirst("sub")!.Value);

    public static void MapAdminDac7Endpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin/dac7");

        // GET /api/admin/dac7/export?year=2026 (optional format=csv)
        g.MapGet("/export", async ([FromQuery] int year, [FromQuery] string? format, IdentityDbContext idb, LeasingDbContext ldb, IAuditLogService audit, HttpContext ctx) =>
        {
            var maxYear = DateTime.UtcNow.Year + 1;
            if (!(year >= 2000 && maxYear >= year))
                return Results.BadRequest(new { error = $"Ano inválido. Tem de estar entre 2000 e {maxYear}." });

            ctx.Response.Headers.CacheControl = "private, no-store";
            var ct = ctx.RequestAborted;
            var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Lisbon");
            var from = TimeZoneInfo.ConvertTimeToUtc(new DateTime(year, 1, 1), zone);
            var until = TimeZoneInfo.ConvertTimeToUtc(new DateTime(year + 1, 1, 1), zone);
            var source = ldb.Payments.AsNoTracking().Where(p =>
                ((p.Type == PaymentType.MonthlyRent || p.Type == PaymentType.InitialPayment) &&
                    (p.Status == PaymentStatus.Succeeded || p.Status == PaymentStatus.PartiallyRefunded ||
                     p.Status == PaymentStatus.Refunded)) ||
                ((p.Type == PaymentType.MonthlyRentRefund || p.Type == PaymentType.MutualExitRefund) &&
                    p.Status == PaymentStatus.Succeeded));
            // An undated capture cannot be attributed to a reporting year by checkout creation.
            var undated = await source.CountAsync(p => p.ProviderConfirmedAt == null && p.PaidAt == null, ct);
            var rows = await source.Where(p => (p.ProviderConfirmedAt ?? p.PaidAt) >= from &&
                    (p.ProviderConfirmedAt ?? p.PaidAt) < until)
                .Select(p => new { p.LeaseId, p.LandlordId, p.Type, p.Amount, p.AmountReceived,
                    p.DepositAmount, p.RentAmount, p.AdvanceRentAmount, p.PlatformFee, p.Currency,
                    p.ProviderConfirmedAt, p.PaidAt, p.DisputeStatus, p.DisputedAmount, p.RequiresReconciliation })
                .ToListAsync(ct);
            var leaseIds = rows.Select(p => p.LeaseId).Distinct().ToList();
            var leases = await ldb.Leases.AsNoTracking().Where(l => leaseIds.Contains(l.Id))
                .Select(l => new { l.Id, l.PropertyId, l.LandlordId }).ToDictionaryAsync(l => l.Id, ct);
            var payments = rows.Where(p =>
            {
                if (!leases.TryGetValue(p.LeaseId, out var lease) || lease.LandlordId != p.LandlordId ||
                    lease.PropertyId == Guid.Empty || p.LandlordId == Guid.Empty ||
                    !string.Equals(p.Currency, "eur", StringComparison.OrdinalIgnoreCase) ||
                    p.RequiresReconciliation || p.DisputedAmount > 0 ||
                    p.DisputeStatus is not (null or "won" or "warning_closed")) return false;
                if (p.Type is PaymentType.MonthlyRentRefund or PaymentType.MutualExitRefund)
                    return p.Amount < 0 && p.PlatformFee <= 0 && p.PlatformFee >= p.Amount;
                if (p.Amount <= 0 || p.PlatformFee < 0 || p.PlatformFee > p.Amount - p.DepositAmount ||
                    p.AmountReceived.HasValue && p.AmountReceived != p.Amount) return false;
                return p.Type == PaymentType.InitialPayment
                    ? p.DepositAmount >= 0 && p.RentAmount > 0 && p.AdvanceRentAmount >= 0 &&
                        p.RentAmount + p.AdvanceRentAmount + p.DepositAmount == p.Amount
                    : p.DepositAmount == 0 && p.AdvanceRentAmount == 0 &&
                        (p.RentAmount == 0 || p.RentAmount == p.Amount);
            }).Select(p => new
            {
                p.LandlordId, p.LeaseId, leases[p.LeaseId].PropertyId,
                Quarter = (TimeZoneInfo.ConvertTimeFromUtc((p.ProviderConfirmedAt ?? p.PaidAt)!.Value, zone).Month - 1) / 3 + 1,
                VerifyDate = !p.ProviderConfirmedAt.HasValue,
                Rent = Math.Max(0m, p.Amount - p.DepositAmount), Fee = Math.Max(0m, p.PlatformFee),
                RentRefund = Math.Max(0m, -p.Amount), FeeRefund = Math.Max(0m, -p.PlatformFee)
            }).ToList();
            var excluded = rows.Count - payments.Count;
            var landlordIds = payments.Select(p => p.LandlordId).Distinct().ToList();
            var users = await idb.Users.AsNoTracking().Where(u => landlordIds.Contains(u.Id))
                .Select(u => new { u.Id, u.Name, u.Nif, u.Address, u.PostalCode }).ToDictionaryAsync(u => u.Id, ct);
            var report = payments.GroupBy(p => p.LandlordId).OrderBy(g => g.Key).Select(owner =>
            {
                users.TryGetValue(owner.Key, out var user);
                var properties = owner.GroupBy(p => p.PropertyId).OrderBy(g => g.Key).Select(property =>
                {
                    var refs = property.Select(p => p.LeaseId).Distinct().Order().ToList();
                    var quarters = property.GroupBy(p => p.Quarter).OrderBy(g => g.Key).Select(q =>
                        new Dac7Quarter(q.Key, q.Count(p => p.Rent > 0), q.Sum(p => p.Rent), q.Sum(p => p.Fee),
                            q.Sum(p => p.RentRefund), q.Sum(p => p.FeeRefund), q.Count(p => p.VerifyDate))).ToList();
                    return new Dac7PropertyRow(property.Key, refs, refs.Count, quarters.Sum(q => q.Captures),
                        quarters.Sum(q => q.GrossRent), quarters.Sum(q => q.Fees), quarters);
                }).ToList();
                return new Dac7LandlordRow(owner.Key, user?.Name, user?.Nif, user?.Address, user?.PostalCode,
                    properties.Sum(p => p.LeaseCount), properties.Sum(p => p.PaymentCount),
                    properties.Sum(p => p.GrossRentalIncome), properties.Sum(p => p.PlatformFees), properties);
            }).ToList();
            var totalGross = report.Sum(r => r.GrossRentalIncome);
            var totalFees = report.Sum(r => r.PlatformFees);

            await audit.WriteAsync(GetAdminId(ctx), "dac7.export", "Dac7Report", year.ToString(), null,
                JsonSerializer.Serialize(new { year, excluded, undated, filingReady = false, landlordCount = report.Count, totalGrossRentalIncome = totalGross, totalPlatformFees = totalFees }), null, ctx);

            if (string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase))
            {
                var sb = new StringBuilder();
                sb.AppendLine("year,landlord_id,landlord_name,landlord_nif,property_id,lease_count,payment_count,gross_rental_income,platform_fees,quarter,rent_refunds,fee_refunds,dates_to_verify,excluded_in_year,undated_all_years,filing_ready");
                foreach (var r in report)
                foreach (var prop in r.Properties)
                foreach (var q in prop.Quarters)
                    sb.AppendLine(FormattableString.Invariant($"{year},{r.LandlordId},{CsvEscape(r.Name)},{CsvEscape(r.Nif)},{prop.PropertyId},{prop.LeaseCount},{q.Captures},{q.GrossRent},{q.Fees},{q.Quarter},{q.RentRefunds},{q.FeeRefunds},{q.DatesToVerify},{excluded},{undated},false"));
                if (report.Count == 0)
                    sb.AppendLine(FormattableString.Invariant($"{year},,,,,0,0,0,0,,0,0,0,{excluded},{undated},false"));
                return Results.Text(sb.ToString(), "text/csv", Encoding.UTF8);
            }

            return Results.Ok(new Dac7ExportResult(
                year,
                DateTime.UtcNow,
                report.Count,
                Math.Round(totalGross, 2),
                Math.Round(totalFees, 2),
                report, excluded, undated));
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PaymentsDac7Export));
    }

    private static string CsvEscape(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var safe = value.TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@' ||
                   value[0] is '\t' or '\r' or '\n'
            ? "'" + value
            : value;
        if (safe.Contains(',') || safe.Contains('"') || safe.Contains('\n') || safe.Contains('\r'))
            return "\"" + safe.Replace("\"", "\"\"") + "\"";
        return safe;
    }
}
