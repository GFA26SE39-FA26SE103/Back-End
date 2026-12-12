using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Supermarket.Infrastructure.Ai;

namespace Supermarket.Api.Controllers;

[ApiController, Authorize(Roles = AccessRoles.Admin), Route("api/admin/settings/recommendations")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class RecommendationSettingsController(RecommendationSettings settings, OpenAiRecommendationModel model) : ControllerBase
{
    [HttpGet]
    public Task<RecommendationSettingsView> Get(CancellationToken ct) => settings.Get(ct);

    [HttpPost("test")]
    public async Task<IActionResult> Test(RecommendationSettingsRequest request, CancellationToken ct)
    {
        await settings.Validate(request, model, false, ct);
        return NoContent();
    }

    [HttpPut]
    public Task<RecommendationSettingsView> Save(RecommendationSettingsRequest request, CancellationToken ct) =>
        settings.Validate(request, model, true, ct);
}
