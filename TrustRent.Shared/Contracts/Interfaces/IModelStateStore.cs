using TrustRent.Shared.Models.Gemini;

namespace TrustRent.Shared.Contracts.Interfaces;

public interface IModelStateStore
{
    GeminiModelState? Load();
    void Save(GeminiModelState state);
}
