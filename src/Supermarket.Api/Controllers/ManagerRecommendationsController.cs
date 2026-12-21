using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Supermarket.Application;

namespace Supermarket.Api.Controllers;

[ApiController, Authorize(Roles = AccessRoles.Manager), Route("api/manager/recommendations")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ManagerRecommendationsController(RecommendationWork recommendations) : ControllerBase
{
    [HttpGet("staffing-options")]
    public Task<StaffingOption[]> StaffingOptions(CancellationToken ct) => recommendations.StaffingOptions(ct);

    [HttpPost("{id:guid}/staffing")]
    public Task<Guid> ApproveStaffing(Guid id, StaffingApproval request, CancellationToken ct)
        => recommendations.ApproveStaffing(id, request, ct);

    [HttpPost("generate")]
    public Task<RecommendationGenerationResult> Generate(GenerateRecommendationRequest request, CancellationToken ct)
        => recommendations.Generate(request, ct);

    [HttpPost("generate-historical")]
    public Task<HistoricalRecommendationResult> GenerateHistorical(HistoricalRecommendationQuery query, CancellationToken ct)
        => recommendations.GenerateHistorical(query, ct);

    [HttpPost("analyze")]
    public Task<HistoricalRecommendationResult> Analyze(HistoricalRecommendationQuery query, CancellationToken ct)
        => recommendations.Analyze(query, ct);

    [HttpGet]
    public Task<RecommendationPage> List([FromQuery] RecommendationQuery query, CancellationToken ct) => recommendations.List(query, ct);

    [HttpGet("{id:guid}")]
    public Task<RecommendationView> Get(Guid id, CancellationToken ct) => recommendations.Get(id, ct);

    [HttpPost("{id:guid}/decision")]
    public Task<RecommendationView> Decide(Guid id, RecommendationDecision request, CancellationToken ct) => recommendations.Decide(id, request, ct);
}
