using TrustRent.Modules.Identity.Models;

namespace TrustRent.Modules.Identity.Contracts.Interfaces;

// Only use for new business. A suspended participant can still service an existing rental.
public static class MarketplaceAccess
{
    public const string Unavailable = "Não é possível avançar com este pedido. Contacta o apoio para mais informações.";

    public static bool Restricted(User? user) => user is { IsSuspended: true } || user?.AnonymizedAt != null;

    public static async Task RequireMarketplaceAsync(this IUserService service, params Guid?[] parties)
    {
        foreach (var id in parties.OfType<Guid>().Distinct())
            if (Restricted(await service.GetProfileAsync(id)))
                throw new InvalidOperationException(Unavailable);
    }
}
