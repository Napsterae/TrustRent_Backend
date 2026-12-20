using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Text.Json;
using TrustRent.Modules.Identity.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Contracts.Database;
using TrustRent.Modules.Leasing.Contracts.Interfaces;
using TrustRent.Modules.Leasing.Models;
using TrustRent.Modules.Leasing.Services;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models;

using TrustRent.Modules.Catalog.Services;
using TrustRent.Modules.Catalog.Models;

namespace TrustRent.Tests.Leasing;

public class OwnerMandateTests
{
    [Fact]
    public void AuthorityRequiresDistinctCurrentHoldersAndSameScope()
    {
        var p = new Property { Id = Guid.NewGuid(), LandlordId = Guid.NewGuid(), IsPublic = true, ExtractedHolderCount = 3 };
        Assert.True(OwnerAuthority.Apply(p, 0));
        Assert.False(p.IsPublic);
        OwnerMandate Signed(string id) => new()
        {
            PropertyId = p.Id, ManagerId = p.LandlordId, Revision = p.AuthorityRevision,
            SignedAt = DateTime.UtcNow, SignedHash = "hash", SignedLocator = "stored", Nif = id, Email = id
        };
        var first = Signed("a");
        var second = Signed("b");
        OwnerAuthority.Recount(p, [first], DateTime.UtcNow);
        Assert.False(p.AuthorityComplete);
        OwnerAuthority.Recount(p, [first, Signed("a")], DateTime.UtcNow);
        Assert.False(p.AuthorityComplete);
        OwnerAuthority.Recount(p, [first, second], DateTime.UtcNow);
        Assert.True(p.AuthorityComplete);
        Assert.False(p.IsPublic);
        p.IsPublic = true;
        var scope = OwnerAuthority.Scope(p);
        p.Title = "New description";
        Assert.False(OwnerAuthority.Apply(p, 0, scope));
        Assert.True(p.IsPublic);
        second.ClosedAt = DateTime.UtcNow;
        OwnerAuthority.Recount(p, [first, second], DateTime.UtcNow);
        Assert.False(p.IsPublic);
        p.Price++;
        p.ExtractedHolderCount = null;
        OwnerAuthority.Apply(p, 0, scope);
        Assert.Equal(2, p.AdditionalOwners);
        Assert.NotEqual(first.Revision, p.AuthorityRevision);
        OwnerAuthority.Recount(p, [first, Signed("b")], DateTime.UtcNow);
        Assert.False(p.AuthorityComplete);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RejectsStaleOrMissingAuthorityBeforeActivation(bool official)
    {
        var lease = new Lease { RentDeclarationId = Guid.NewGuid(), AuthorityRevision = Guid.NewGuid(),
            DurationMonths = 12, ContractType = official ? "Official" : "Informal" };
        var app = new TrustRent.Shared.Contracts.Interfaces.ApplicationContext { HasOfficialContract = official,
            RentDeclarationId = lease.RentDeclarationId, DurationMonths = 12, AuthorityRevision = lease.AuthorityRevision };
        LeaseValidator.ValidateDeclaration(lease, app);
        app.AuthorityPending = true;
        Assert.Throws<InvalidOperationException>(() => LeaseValidator.ValidateDeclaration(lease, app));
        app.AuthorityPending = false;
        app.AuthorityRevision = Guid.NewGuid();
        Assert.Throws<InvalidOperationException>(() => LeaseValidator.ValidateDeclaration(lease, app));
    }

    [Fact]
    public async Task ConcurrentMandatesKeepExactlyOneSignatureArea()
    {
        await Parallel.ForEachAsync(Enumerable.Range(1, 16), new ParallelOptions { MaxDegreeOfParallelism = 4 }, (i, _) =>
        {
            var owner = new OwnerMandate { Revision = Guid.NewGuid(), Nif = "123456789", Name = $"Titular de teste {i}" };
            var pdf = ContractGenerationService.MandateDocument(owner, "Representante", "Rua de Teste",
                string.Join(" ", Enumerable.Repeat("Habitação permanente. Renda mensal de 750 EUR.", i * 2)));
            var field = Assert.Single(SignaturePlacement.Find(pdf, 1));
            Assert.InRange(field.Y, 0, field.PageHeight - field.Height);
            return ValueTask.CompletedTask;
        });
    }

    [Fact]
    public async Task PrivateDocumentRequiresMatchingConsentAndVerifiedSigner()
    {
        var path = Path.Combine(Path.GetTempPath(), "owner-" + Guid.NewGuid());
        var provider = new Mock<ISigningProvider>();
        provider.SetupGet(p => p.Name).Returns("Documenso");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:ContractPath"] = path }).Build();
        var signing = new OwnerSigning(provider.Object,
            new SignedPdfVerificationService(NullLogger<SignedPdfVerificationService>.Instance), config);
        var r = new OwnerMandate { Revision = Guid.NewGuid(), Nif = "123456789", Email = "person@example.test",
            Name = "Ana Martins", InviteUntil = DateTime.UtcNow.AddDays(14) };
        await signing.PrepareAsync(r, "João Martins, NIF 987654322", "Rua de Exemplo 1, 1000-001 Lisboa · Artigo 147 A",
            "Habitação permanente. Prazo de 12 meses. Renda mensal 750 EUR. Caução 750 EUR. Renovação permitida. Despesas de condomínio a cargo do senhorio. Água, luz e gás a cargo do inquilino. Com minuta da WeKaza.");
        var original = await signing.ReadAsync(r, false);
        if (Environment.GetEnvironmentVariable("WK_RENDER_TEST") is string render)
            await File.WriteAllBytesAsync(Path.Combine(render, "mandate.pdf"), original);
        Assert.Single(SignaturePlacement.Find(original, 1));
        Assert.Throws<InvalidOperationException>(() => SignaturePlacement.Find(original, 2));
        var (signed, seal) = SigningEvidenceTests.Seal(original);
        config["ElectronicSignature:Documenso:SealSha256"] = seal;
        provider.Setup(p => p.InitiateSigningAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<List<SignerInfo>>()))
            .ReturnsAsync(new InitiateSigningResult("doc", DateTime.UtcNow.AddDays(1), new Dictionary<string, string> { [r.Email] = "one" }));
        provider.Setup(p => p.GetEmbeddedUrlAsync("doc", r.Email)).ReturnsAsync(new EmbeddedUrlResult(
            "https://example.test/sign", DateTime.UtcNow.AddMinutes(10), "one", r.TermsHash, null, r.Name));
        var consent = new SigningAcceptance(OwnerSigning.Version, r.TermsHash, true, true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => signing.OpenAsync(r, consent with { ConventionAccepted = false }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => signing.OpenAsync(r, consent with { ContractFileHash = "wrong" }));
        await signing.OpenAsync(r, consent);
        provider.Setup(p => p.DownloadSignedDocumentAsync("doc")).ReturnsAsync(signed);
        void Complete(string email) => provider.Setup(p => p.InspectAsync("doc")).ReturnsAsync(new SigningSnapshot(
            "doc", ProviderSigningStatus.Completed, [new("one", email, 1, DateTime.UtcNow, r.Name)], r.TermsHash));
        Complete("different@example.test");
        await Assert.ThrowsAsync<InvalidOperationException>(() => signing.RefreshAsync(r));
        Assert.Null(r.SignedAt);
        Complete(r.Email);
        await signing.RefreshAsync(r);
        Assert.NotNull(r.SignedAt);
        Assert.Equal(signed, await signing.ReadAsync(r, true));
        Assert.Equal(original, await signing.ReadAsync(r, false));
    }
}
