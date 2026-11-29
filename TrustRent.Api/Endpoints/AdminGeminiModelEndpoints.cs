using Microsoft.AspNetCore.Mvc;
using TrustRent.Api.Services;
using TrustRent.Modules.Admin.Authorization;
using TrustRent.Modules.Admin.Contracts;
using TrustRent.Shared.Contracts.Interfaces;
using TrustRent.Shared.Models.Gemini;

namespace TrustRent.Api.Endpoints;

public static class AdminGeminiModelEndpoints
{
    public sealed record ActivateGeminiModelRequest(string? Model);
    public sealed record UpdateGeminiCandidatesRequest(IReadOnlyList<string>? Models);
    public sealed record TriggerGeminiEvaluationResponse(
        bool Started,
        bool IsRunning,
        GeminiEvaluationScorecard? LastEvaluation);

    public static void MapAdminGeminiModelEndpoints(this IEndpointRouteBuilder app)
    {
        var readPolicy = AdminAuthorizationExtensions.PolicyName(PermissionCodes.SettingsRead);
        var editPolicy = AdminAuthorizationExtensions.PolicyName(PermissionCodes.SettingsEdit);

        static IResult GetStatus(IGeminiModelSelector selector)
            => Results.Ok(selector.GetStatus());

        static IResult ActivateModel(
            [FromBody] ActivateGeminiModelRequest request,
            IGeminiModelSelector selector)
        {
            if (string.IsNullOrWhiteSpace(request.Model))
                return Results.BadRequest(new { error = "O nome do modelo Gemini é obrigatório." });

            selector.Promote(request.Model, manualOverride: true);
            return Results.Ok(selector.GetStatus());
        }

        static IResult UpdateCandidates(
            [FromBody] UpdateGeminiCandidatesRequest request,
            IGeminiModelSelector selector)
        {
            if (request.Models is null || request.Models.Count == 0)
                return Results.BadRequest(new { error = "A lista de modelos candidatos deve conter pelo menos um modelo válido." });

            try
            {
                selector.UpdateCandidates(request.Models);
                return Results.Ok(selector.GetStatus());
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }

        static IResult TriggerEvaluation(
            IGeminiEvaluationCoordinator coordinator,
            IGeminiModelSelector selector)
        {
            var trigger = coordinator.TriggerEvaluation();
            var status = selector.GetStatus();
            return Results.Accepted(
                uri: (string?)null,
                value: new TriggerGeminiEvaluationResponse(
                    trigger.Started,
                    trigger.IsRunning,
                    status.LastEvaluation));
        }

        foreach (var prefix in new[] { "/admin/gemini-model", "/api/admin/gemini-model" })
        {
            var group = app.MapGroup(prefix);

            group.MapGet("/status", GetStatus)
                .RequireAuthorization(readPolicy);

            group.MapPost("/activate", ActivateModel)
                .RequireAuthorization(editPolicy);

            group.MapPut("/candidates", UpdateCandidates)
                .RequireAuthorization(editPolicy);

            group.MapPost("/evaluate", TriggerEvaluation)
                .RequireAuthorization(editPolicy);
        }
    }
}
