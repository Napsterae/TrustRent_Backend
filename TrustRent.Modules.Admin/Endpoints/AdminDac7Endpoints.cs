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

// DAC7 (Directive (EU) 2021/1154) annual export: per-landlord reportable dataset of
// rental income collected through the platform and platform fees charged, for the
// calendar year. The platform charges marketplace fees (Stripe Connect application
// fees), so landlord income is reportable.

// DAC7 export DTOs (the Backoffice UI is built against these shapes).
public record Dac7PropertyRow(
    Guid? PropertyId,
    List<Guid> LeaseReferences,
    int LeaseCount,
    int PaymentCount,
    decimal GrossRentalIncome,
    decimal PlatformFees);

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
    List<Dac7LandlordRow> Landlords);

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

            // Gross rental income collected: Succeeded MonthlyRent payments in the calendar year
            // (effective date = PaidAt, falling back to CreatedAt when not set).
            var payments = await ldb.Payments.AsNoTracking()
                .Where(p => p.Type == PaymentType.MonthlyRent
                    && p.Status == PaymentStatus.Succeeded
                    && (p.PaidAt ?? p.CreatedAt).Year == year)
                .Select(p => new { p.Id, p.LeaseId, p.LandlordId, p.Amount, p.PlatformFee })
                .ToListAsync();

            var leaseIds = payments.Select(p => p.LeaseId).Distinct().ToList();
            var leases = await ldb.Leases.AsNoTracking()
                .Where(l => leaseIds.Contains(l.Id))
                .Select(l => new { l.Id, l.PropertyId })
                .ToListAsync();
            var propertyByLease = leases.ToDictionary(l => l.Id, l => l.PropertyId);

            var landlordIds = payments.Select(p => p.LandlordId).Distinct().ToList();
            var landlords = await idb.Users.AsNoTracking()
                .Where(u => landlordIds.Contains(u.Id))
                .Select(u => new { u.Id, u.Name, u.Nif, u.Address, u.PostalCode })
                .ToListAsync();
            var userById = landlords.ToDictionary(u => u.Id);

            Guid PropertyIdFor(Guid leaseId) =>
                propertyByLease.TryGetValue(leaseId, out var pid) ? pid : Guid.Empty;

            var report = new List<Dac7LandlordRow>();
            foreach (var lid in landlordIds)
            {
                var landlordPayments = payments.Where(p => p.LandlordId == lid).ToList();
                userById.TryGetValue(lid, out var user);

                // Accumulate per-property totals for this landlord.
                var propertyIds = new List<Guid>();
                var leaseRefsByProperty = new Dictionary<Guid, List<Guid>>();
                var grossByProperty = new Dictionary<Guid, decimal>();
                var feesByProperty = new Dictionary<Guid, decimal>();
                var countByProperty = new Dictionary<Guid, int>();
                var landlordGross = 0m;
                var landlordFees = 0m;

                foreach (var p in landlordPayments)
                {
                    var propId = PropertyIdFor(p.LeaseId);
                    if (!leaseRefsByProperty.TryGetValue(propId, out var leaseRefs))
                    {
                        leaseRefs = new List<Guid>();
                        propertyIds.Add(propId);
                        leaseRefsByProperty[propId] = leaseRefs;
                        grossByProperty[propId] = 0m;
                        feesByProperty[propId] = 0m;
                        countByProperty[propId] = 0;
                    }
                    if (!leaseRefs.Contains(p.LeaseId)) leaseRefs.Add(p.LeaseId);
                    grossByProperty[propId] += p.Amount;
                    feesByProperty[propId] += p.PlatformFee;
                    countByProperty[propId]++;
                    landlordGross += p.Amount;
                    landlordFees += p.PlatformFee;
                }

                propertyIds.Sort();
                var propertyRows = new List<Dac7PropertyRow>();
                foreach (var propId in propertyIds)
                {
                    var leaseRefs = leaseRefsByProperty[propId];
                    leaseRefs.Sort();
                    propertyRows.Add(new Dac7PropertyRow(
                        propId == Guid.Empty ? (Guid?)null : propId,
                        leaseRefs,
                        leaseRefs.Count,
                        countByProperty[propId],
                        Math.Round(grossByProperty[propId], 2),
                        Math.Round(feesByProperty[propId], 2)));
                }

                var landlordLeaseCount = 0;
                foreach (var pr in propertyRows) landlordLeaseCount += pr.LeaseCount;

                report.Add(new Dac7LandlordRow(
                    lid,
                    user?.Name,
                    user?.Nif,
                    user?.Address,
                    user?.PostalCode,
                    landlordLeaseCount,
                    landlordPayments.Count,
                    Math.Round(landlordGross, 2),
                    Math.Round(landlordFees, 2),
                    propertyRows));
            }
            report.Sort((a, b) => a.LandlordId.CompareTo(b.LandlordId));

            var totalGross = 0m;
            var totalFees = 0m;
            foreach (var r in report)
            {
                totalGross += r.GrossRentalIncome;
                totalFees += r.PlatformFees;
            }

            await audit.WriteAsync(GetAdminId(ctx), "dac7.export", "Dac7Report", year.ToString(), null,
                JsonSerializer.Serialize(new { year, landlordCount = report.Count, totalGrossRentalIncome = totalGross, totalPlatformFees = totalFees }), null, ctx);

            if (string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase))
            {
                var sb = new StringBuilder();
                sb.AppendLine("year,landlord_id,landlord_name,landlord_nif,property_id,lease_count,payment_count,gross_rental_income,platform_fees");
                foreach (var r in report)
                {
                    if (r.Properties.Count == 0)
                    {
                        sb.Append(year).Append(',')
                            .Append(r.LandlordId).Append(',')
                            .Append(CsvEscape(r.Name)).Append(',')
                            .Append(CsvEscape(r.Nif)).Append(',')
                            .Append(string.Empty).Append(',')
                            .Append(r.LeaseCount).Append(',')
                            .Append(r.PaymentCount).Append(',')
                            .Append(r.GrossRentalIncome).Append(',')
                            .Append(r.PlatformFees)
                            .AppendLine();
                        continue;
                    }
                    foreach (var prop in r.Properties)
                    {
                        sb.Append(year).Append(',')
                            .Append(r.LandlordId).Append(',')
                            .Append(CsvEscape(r.Name)).Append(',')
                            .Append(CsvEscape(r.Nif)).Append(',')
                            .Append(prop.PropertyId?.ToString() ?? string.Empty).Append(',')
                            .Append(prop.LeaseCount).Append(',')
                            .Append(prop.PaymentCount).Append(',')
                            .Append(prop.GrossRentalIncome).Append(',')
                            .Append(prop.PlatformFees)
                            .AppendLine();
                    }
                }
                return Results.Text(sb.ToString(), "text/csv", Encoding.UTF8);
            }

            return Results.Ok(new Dac7ExportResult(
                year,
                DateTime.UtcNow,
                report.Count,
                Math.Round(totalGross, 2),
                Math.Round(totalFees, 2),
                report));
        }).RequireAuthorization(AdminAuthorizationExtensions.PolicyName(PermissionCodes.PaymentsDac7Export));
    }

    private static string CsvEscape(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var safe = value[0] is '=' or '+' or '-' or '@' or '\t' or '\r'
            ? "'" + value
            : value;
        if (safe.Contains(',') || safe.Contains('"') || safe.Contains('\n') || safe.Contains('\r'))
            return "\"" + safe.Replace("\"", "\"\"") + "\"";
        return safe;
    }
}
