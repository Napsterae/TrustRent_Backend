using TrustRent.Modules.Identity.Models;

namespace TrustRent.Modules.Identity.Contracts.Interfaces;

public interface ITrustScoreService
{
    Task SaveVerificationAsync(User user);
    Task RecalculateAsync(Guid userId);
}
