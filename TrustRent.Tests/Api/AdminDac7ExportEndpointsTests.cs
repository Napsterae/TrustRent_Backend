using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TrustRent.Modules.Admin;
using TrustRent.Modules.Admin.Authorization;
using TrustRent.Modules.Admin.Contracts;
using TrustRent.Modules.Admin.Contracts.Database;
using TrustRent.Modules.Admin.Contracts.Interfaces;
using TrustRent.Modules.Admin.Endpoints;
using TrustRent.Modules.Admin.Services;
using TrustRent.Modules.Identity.Contracts.Database;
using TrustRent.Modules.Identity.Models;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Models;

namespace TrustRent.Tests.Api;

public class AdminDac7ExportEndpointsTests
{
    [Fact]
    public async Task Export_WithKnownPayments_ReturnsCorrectPerLandlordSums()
    {
        await using var harness = await Dac7Harness.CreateAsync();
        var landlordId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var property1 = Guid.NewGuid();
        var property2 = Guid.NewGuid();
        var lease1 = Guid.NewGuid();
        var lease2 = Guid.NewGuid();

        harness.IdentityDb.Users.Add(new User
        {
            Id = landlordId,
            Name = "Terra Fernandes",
            Email = "terra@example.com",
            PasswordHash = "hash",
            Nif = "123456789",
            Address = "Rua das Flores 12",
            PostalCode = "1000-001"
        });

        harness.LeasingDb.Leases.Add(new Lease
        {
            Id = lease1,
            PropertyId = property1,
            TenantId = tenantId,
            LandlordId = landlordId,
            ApplicationId = Guid.NewGuid()
        });
        harness.LeasingDb.Leases.Add(new Lease
        {
            Id = lease2,
            PropertyId = property2,
            TenantId = tenantId,
            LandlordId = landlordId,
            ApplicationId = Guid.NewGuid()
        });

        // 3 succeeded monthly rents on lease1 (property1) in 2026
        foreach (var month in new[] { 1, 2, 3 })
        {
            harness.LeasingDb.Payments.Add(new Payment
            {
                Id = Guid.NewGuid(),
                LeaseId = lease1,
                TenantId = tenantId,
                LandlordId = landlordId,
                Type = PaymentType.MonthlyRent,
                Status = PaymentStatus.Succeeded,
                Amount = 1000m,
                PlatformFee = 100m,
                LandlordAmount = 900m,
                RentAmount = 1000m,
                PaidAt = new DateTime(2026, month, 15, 0, 0, 0, DateTimeKind.Utc)
            });
        }

        // Undated capture is flagged across years and excluded from all annual totals
        harness.LeasingDb.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = lease1,
            TenantId = tenantId,
            LandlordId = landlordId,
            Type = PaymentType.MonthlyRent,
            Status = PaymentStatus.Succeeded,
            Amount = 700m,
            PlatformFee = 70m,
            LandlordAmount = 630m,
            RentAmount = 700m,
            CreatedAt = new DateTime(2026, 4, 10, 0, 0, 0, DateTimeKind.Utc)
        });

        // 2 succeeded monthly rents on lease2 (property2) in 2026
        foreach (var month in new[] { 5, 6 })
        {
            harness.LeasingDb.Payments.Add(new Payment
            {
                Id = Guid.NewGuid(),
                LeaseId = lease2,
                TenantId = tenantId,
                LandlordId = landlordId,
                Type = PaymentType.MonthlyRent,
                Status = PaymentStatus.Succeeded,
                Amount = 500m,
                PlatformFee = 50m,
                LandlordAmount = 450m,
                RentAmount = 500m,
                PaidAt = new DateTime(2026, month, 20, 0, 0, 0, DateTimeKind.Utc)
            });
        }

        // Noise: failed payment in 2026 (excluded)
        harness.LeasingDb.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = lease1,
            TenantId = tenantId,
            LandlordId = landlordId,
            Type = PaymentType.MonthlyRent,
            Status = PaymentStatus.Failed,
            Amount = 1000m,
            PlatformFee = 100m,
            PaidAt = new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc)
        });

        // Noise: succeeded monthly rent in 2025 (excluded)
        harness.LeasingDb.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = lease1,
            TenantId = tenantId,
            LandlordId = landlordId,
            Type = PaymentType.MonthlyRent,
            Status = PaymentStatus.Succeeded,
            Amount = 1000m,
            PlatformFee = 100m,
            PaidAt = new DateTime(2025, 12, 15, 0, 0, 0, DateTimeKind.Utc)
        });

        // Noise: succeeded deposit refund in 2026 (excluded — not MonthlyRent)
        harness.LeasingDb.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = lease2,
            TenantId = tenantId,
            LandlordId = landlordId,
            Type = PaymentType.DepositRefund,
            Status = PaymentStatus.Succeeded,
            Amount = 500m,
            PlatformFee = 0m,
            PaidAt = new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc)
        });

        await harness.IdentityDb.SaveChangesAsync();
        await harness.LeasingDb.SaveChangesAsync();

        var adminId = Guid.NewGuid();
        var response = await harness.SendAdminAsync(
            "/api/admin/dac7/export?year=2026", adminId, PermissionCodes.PaymentsDac7Export);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2026, payload.GetProperty("year").GetInt32());
        Assert.False(payload.GetProperty("filingReady").GetBoolean());
        Assert.Equal(1, payload.GetProperty("undatedAllYears").GetInt32());
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True(response.Headers.CacheControl?.Private);
        Assert.Equal(1, payload.GetProperty("landlordCount").GetInt32());
        Assert.Equal(4000m, payload.GetProperty("totalGrossRentalIncome").GetDecimal());
        Assert.Equal(400m, payload.GetProperty("totalPlatformFees").GetDecimal());

        var landlord = payload.GetProperty("landlords")[0];
        Assert.Equal(landlordId, landlord.GetProperty("landlordId").GetGuid());
        Assert.Equal("Terra Fernandes", landlord.GetProperty("name").GetString());
        Assert.Equal("123456789", landlord.GetProperty("nif").GetString());
        Assert.Equal("Rua das Flores 12", landlord.GetProperty("address").GetString());
        Assert.Equal(4000m, landlord.GetProperty("grossRentalIncome").GetDecimal());
        Assert.Equal(400m, landlord.GetProperty("platformFees").GetDecimal());
        Assert.Equal(2, landlord.GetProperty("leaseCount").GetInt32());
        Assert.Equal(5, landlord.GetProperty("paymentCount").GetInt32());
        Assert.Equal(2, landlord.GetProperty("properties").GetArrayLength());

        foreach (var prop in landlord.GetProperty("properties").EnumerateArray())
        {
            if (prop.GetProperty("propertyId").GetGuid() == property1)
            {
                Assert.Equal(3000m, prop.GetProperty("grossRentalIncome").GetDecimal());
                Assert.Equal(300m, prop.GetProperty("platformFees").GetDecimal());
                Assert.Equal(1, prop.GetProperty("leaseCount").GetInt32());
                Assert.Equal(3, prop.GetProperty("paymentCount").GetInt32());
                Assert.Equal(lease1, prop.GetProperty("leaseReferences")[0].GetGuid());
            }
            else
            {
                Assert.Equal(property2, prop.GetProperty("propertyId").GetGuid());
                Assert.Equal(1000m, prop.GetProperty("grossRentalIncome").GetDecimal());
                Assert.Equal(100m, prop.GetProperty("platformFees").GetDecimal());
                Assert.Equal(1, prop.GetProperty("leaseCount").GetInt32());
                Assert.Equal(2, prop.GetProperty("paymentCount").GetInt32());
            }
        }

        var audit = await harness.AdminDb.AuditLogs.FirstOrDefaultAsync(a =>
            a.AdminUserId == adminId
            && a.Action == "dac7.export"
            && a.EntityId == "2026");
        Assert.NotNull(audit);
    }

    [Fact]
    public async Task PreviewSeparatesAdvanceDepositAndRefundUsesLisbonQuarterAndFlagsUncertainRows()
    {
        await using var harness = await Dac7Harness.CreateAsync();
        var owner = Guid.NewGuid();
        var lease = new Lease { Id = Guid.NewGuid(), LandlordId = owner, PropertyId = Guid.NewGuid(),
            ApplicationId = Guid.NewGuid(), TenantId = Guid.NewGuid() };
        harness.LeasingDb.Leases.Add(lease);
        Payment Row(PaymentType type, decimal amount, decimal fee)
        {
            var payment = new Payment { Id = Guid.NewGuid(), LeaseId = lease.Id, TenantId = lease.TenantId,
                LandlordId = owner, Type = type, Status = PaymentStatus.Succeeded, Amount = amount, PlatformFee = fee,
                PaidAt = new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc) };
            harness.LeasingDb.Payments.Add(payment);
            return payment;
        }
        var checkout = Row(PaymentType.InitialPayment, 2700.50m, 60m);
        checkout.Status = PaymentStatus.PartiallyRefunded;
        checkout.RentAmount = 900.25m;
        checkout.AdvanceRentAmount = 900.25m;
        checkout.DepositAmount = 900m;
        checkout.ProviderConfirmedAt = new DateTime(2026, 3, 31, 23, 30, 0, DateTimeKind.Utc);
        Row(PaymentType.DepositRefund, -900m, 0m);
        Row(PaymentType.MutualExitRefund, -500m, 0m);
        Row(PaymentType.MonthlyRentRefund, -130m, -10m);
        Row(PaymentType.MonthlyRent, 150m, 10m).RequiresReconciliation = true;
        Row(PaymentType.MonthlyRent, 150m, 10m).LandlordId = Guid.NewGuid();
        Row(PaymentType.InitialPayment, 150m, 10m);
        Row(PaymentType.MonthlyRent, 150m, 10m).AmountReceived = 120m;
        Row(PaymentType.MonthlyRent, 100m, 10m).ProviderConfirmedAt =
            new DateTime(2025, 12, 31, 23, 59, 0, DateTimeKind.Utc);
        await harness.LeasingDb.SaveChangesAsync();

        const string url = "/api/admin/dac7/export?year=2026";
        var response = await harness.SendAdminAsync(url, Guid.NewGuid(), PermissionCodes.PaymentsDac7Export);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1800.50m, payload.GetProperty("totalGrossRentalIncome").GetDecimal());
        Assert.Equal(60m, payload.GetProperty("totalPlatformFees").GetDecimal());
        Assert.Equal(4, payload.GetProperty("excludedMovements").GetInt32());
        var quarters = payload.GetProperty("landlords")[0].GetProperty("properties")[0].GetProperty("quarters");
        Assert.Equal(2, quarters.GetArrayLength());
        Assert.Equal(2, quarters[0].GetProperty("quarter").GetInt32());
        Assert.Equal(0, quarters[0].GetProperty("datesToVerify").GetInt32());
        Assert.Equal(3, quarters[1].GetProperty("quarter").GetInt32());
        Assert.Equal(630m, quarters[1].GetProperty("rentRefunds").GetDecimal());
        Assert.Equal(10m, quarters[1].GetProperty("feeRefunds").GetDecimal());
        Assert.Equal(2, quarters[1].GetProperty("datesToVerify").GetInt32());
        var csv = await harness.SendAdminAsync(url + "&format=csv", Guid.NewGuid(), PermissionCodes.PaymentsDac7Export);
        var lines = (await csv.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.Contains(",1800.50,60,2,", lines[1]);
        Assert.Contains(",3,630,10,2,4,0,false", lines[2]);
    }

    [Fact]
    public async Task Export_EmptyYear_ReturnsEmptyReport()
    {
        await using var harness = await Dac7Harness.CreateAsync();
        var emptyYear = DateTime.UtcNow.Year + 1; // valid range cap, no seeded data

        var response = await harness.SendAdminAsync(
            $"/api/admin/dac7/export?year={emptyYear}", Guid.NewGuid(), PermissionCodes.PaymentsDac7Export);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(emptyYear, payload.GetProperty("year").GetInt32());
        Assert.Equal(0, payload.GetProperty("landlordCount").GetInt32());
        Assert.Equal(0, payload.GetProperty("landlords").GetArrayLength());
        Assert.Equal(0m, payload.GetProperty("totalGrossRentalIncome").GetDecimal());
    }

    [Fact]
    public async Task Export_InvalidYear_ReturnsBadRequest()
    {
        await using var harness = await Dac7Harness.CreateAsync();

        var response = await harness.SendAdminAsync(
            "/api/admin/dac7/export?year=999", Guid.NewGuid(), PermissionCodes.PaymentsDac7Export);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Export_WithoutPermission_ReturnsForbiddenAndWritesNoAudit()
    {
        await using var harness = await Dac7Harness.CreateAsync();

        // Admin authenticated but without the payments.dac7_export permission claim.
        var response = await harness.SendAdminAsync("/api/admin/dac7/export?year=2026", Guid.NewGuid());

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(await harness.AdminDb.AuditLogs
            .Where(a => a.Action == "dac7.export")
            .ToListAsync());
    }

    [Fact]
    public async Task Export_CsvFormat_ReturnsCsvRows()
    {
        await using var harness = await Dac7Harness.CreateAsync();
        var landlordId = Guid.NewGuid();
        var property1 = Guid.NewGuid();
        var lease1 = Guid.NewGuid();

        harness.IdentityDb.Users.Add(new User
        {
            Id = landlordId,
            Name = "Terra Fernandes",
            Email = "terra@example.com",
            PasswordHash = "hash",
            Nif = "123456789"
        });
        harness.LeasingDb.Leases.Add(new Lease
        {
            Id = lease1,
            PropertyId = property1,
            TenantId = Guid.NewGuid(),
            LandlordId = landlordId,
            ApplicationId = Guid.NewGuid()
        });
        harness.LeasingDb.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = lease1,
            TenantId = Guid.NewGuid(),
            LandlordId = landlordId,
            Type = PaymentType.MonthlyRent,
            Status = PaymentStatus.Succeeded,
            Amount = 800m,
            PlatformFee = 80m,
            PaidAt = new DateTime(2026, 3, 15, 0, 0, 0, DateTimeKind.Utc)
        });
        await harness.IdentityDb.SaveChangesAsync();
        await harness.LeasingDb.SaveChangesAsync();

        var response = await harness.SendAdminAsync(
            "/api/admin/dac7/export?year=2026&format=csv", Guid.NewGuid(), PermissionCodes.PaymentsDac7Export);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv", response.Content.Headers.ContentType?.MediaType);

        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("year,landlord_id,landlord_name,landlord_nif,property_id,lease_count,payment_count,gross_rental_income,platform_fees", body);
        Assert.Contains("123456789", body);
        Assert.Contains("800", body);
        Assert.Contains("80", body);
    }

    [Fact]
    public async Task Export_CsvFormat_NeutralizesFormulaInjectionPrefixes()
    {
        await using var harness = await Dac7Harness.CreateAsync();
        var landlordId = Guid.NewGuid();
        var property1 = Guid.NewGuid();
        var lease1 = Guid.NewGuid();

        harness.IdentityDb.Users.Add(new User
        {
            Id = landlordId,
            Name = "=SUM(A1)",
            Email = "formula@example.com",
            PasswordHash = "hash",
            Nif = "+123456789"
        });
        harness.LeasingDb.Leases.Add(new Lease
        {
            Id = lease1,
            PropertyId = property1,
            TenantId = Guid.NewGuid(),
            LandlordId = landlordId,
            ApplicationId = Guid.NewGuid()
        });
        harness.LeasingDb.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(),
            LeaseId = lease1,
            TenantId = Guid.NewGuid(),
            LandlordId = landlordId,
            Type = PaymentType.MonthlyRent,
            Status = PaymentStatus.Succeeded,
            Amount = 500m,
            PlatformFee = 50m,
            PaidAt = new DateTime(2026, 4, 10, 0, 0, 0, DateTimeKind.Utc)
        });
        await harness.IdentityDb.SaveChangesAsync();
        await harness.LeasingDb.SaveChangesAsync();

        var response = await harness.SendAdminAsync(
            "/api/admin/dac7/export?year=2026&format=csv", Guid.NewGuid(), PermissionCodes.PaymentsDac7Export);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        var dataLine = body.Split('\n', StringSplitOptions.RemoveEmptyEntries)[1].TrimEnd('\r');
        var cells = dataLine.Split(',');
        Assert.StartsWith("'=", cells[2]);
        Assert.Equal("'=SUM(A1)", cells[2]);
        Assert.StartsWith("'+", cells[3]);
    }

    private sealed class Dac7Harness : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly IServiceScope _scope;

        private Dac7Harness(WebApplication app, IServiceScope scope)
        {
            _app = app;
            _scope = scope;
            Client = app.GetTestClient();
            IdentityDb = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            LeasingDb = scope.ServiceProvider.GetRequiredService<LeasingDbContext>();
            AdminDb = scope.ServiceProvider.GetRequiredService<AdminDbContext>();
        }

        public HttpClient Client { get; }
        public IdentityDbContext IdentityDb { get; }
        public LeasingDbContext LeasingDb { get; }
        public AdminDbContext AdminDb { get; }

        public Task<HttpResponseMessage> SendAdminAsync(string url, Guid adminId, params string[] grantedPermissions)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add(TestAuthHandler.SchemeHeader, AdminModuleExtensions.AuthScheme);
            request.Headers.Add(TestAuthHandler.UserIdHeader, adminId.ToString());
            if (grantedPermissions.Length != 0)
                request.Headers.Add(TestAuthHandler.PermsHeader, string.Join(",", grantedPermissions));
            return Client.SendAsync(request);
        }

        public static async Task<Dac7Harness> CreateAsync()
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = Environments.Development
            });
            builder.WebHost.UseTestServer();

            var dbSuffix = Guid.NewGuid().ToString();
            builder.Services.AddDbContext<LeasingDbContext>(o => o.UseInMemoryDatabase($"leasing-{dbSuffix}"));
            builder.Services.AddDbContext<AdminDbContext>(o => o.UseInMemoryDatabase($"admin-{dbSuffix}"));
            builder.Services.AddDbContext<IdentityDbContext>(o => o.UseInMemoryDatabase($"identity-{dbSuffix}"));

            builder.Services.AddScoped<IAuditLogService, AuditLogService>();

            builder.Services
                .AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = TestAuthHandler.PublicScheme;
                    options.DefaultChallengeScheme = TestAuthHandler.PublicScheme;
                })
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.PublicScheme, _ => { })
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(AdminModuleExtensions.AuthScheme, _ => { });

            builder.Services.AddAuthorization(options =>
            {
                foreach (var permission in PermissionCodes.Catalog.Select(c => c.Code))
                {
                    options.AddPolicy(
                        AdminAuthorizationExtensions.PolicyName(permission),
                        policy =>
                        {
                            policy.AuthenticationSchemes = new[] { AdminModuleExtensions.AuthScheme };
                            policy.RequireAuthenticatedUser();
                            policy.RequireClaim(TestAuthHandler.PermissionClaimType, permission);
                        });
                }
            });

            var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapAdminDac7Endpoints();
            await app.StartAsync();

            var scope = app.Services.CreateScope();
            return new Dac7Harness(app, scope);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            _scope.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private sealed class TestAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public const string PublicScheme = "TestPublic";
        public const string SchemeHeader = "X-Test-Scheme";
        public const string UserIdHeader = "X-Test-UserId";
        public const string PermsHeader = "X-Test-Perms";
        public const string PermissionClaimType = "permission";

        public TestAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder)
            : base(options, logger, encoder)
        {
        }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(SchemeHeader, out var schemeValues)
                || schemeValues.ToString() != Scheme.Name
                || !Request.Headers.TryGetValue(UserIdHeader, out var userIdValues)
                || !Guid.TryParse(userIdValues.ToString(), out var userId))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = new List<Claim> { new Claim(ClaimTypes.NameIdentifier, userId.ToString()) };
            if (Request.Headers.TryGetValue(PermsHeader, out var permsValues))
            {
                foreach (var code in permsValues.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries))
                    claims.Add(new Claim(PermissionClaimType, code.Trim()));
            }

            var identity = new ClaimsIdentity(claims, Scheme.Name);
            var principal = new ClaimsPrincipal(identity);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }
}
