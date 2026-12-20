using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using TrustRent.Api.Services;
using TrustRent.Modules.Catalog.Contracts.DTOs;

namespace TrustRent.Tests.Api;

public class OwnershipReceiptTests
{
    [Fact]
    public void ReadIsPrivateBoundToUserAndPropertyAndCannotBeEdited()
    {
        var service = new OwnershipReceipts(new EphemeralDataProtectionProvider());
        var id = Guid.NewGuid();
        var result = service.Issue(id, new DocumentExtractionResultDto(MatrixArticle: "19",
            PropertyFraction: "A", Holders: [new("Maria", "123456789", "1/2"), new("Rui", null)]));
        var json = JsonSerializer.Serialize(result);
        Assert.DoesNotContain("Maria", json);
        Assert.DoesNotContain("123456789", json);
        Assert.Equal(2, result.HolderCount);
        var dto = new CreatePropertyDto { MatrixArticle = "19", PropertyFraction = "A" };
        Assert.Throws<InvalidOperationException>(() => service.Read(Guid.NewGuid(), result.OwnershipReceipt, dto));
        Assert.Throws<InvalidOperationException>(() => service.Read(id, "bad", dto));
        service.Read(id, result.OwnershipReceipt, dto);
        Assert.Equal("1/2", dto.ExtractedHolders![0].Share);
        dto.PropertyFraction = "B";
        service.Read(id, result.OwnershipReceipt, dto);
        Assert.Empty(dto.ExtractedHolders!);
    }
}
