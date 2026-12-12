using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using AppError = Supermarket.Application.ApplicationException;

namespace Supermarket.Infrastructure.Ai;

public sealed class ModelListRequest
{
    public string? ApiKey { get; init; }
    public bool UseDefaultKey { get; init; }
}

public sealed class RecommendationModelCatalog(HttpClient http, IMemoryCache cache, RecommendationSettings settings)
{
    // /models exposes IDs, not capabilities. The structured Responses probe remains authoritative.
    private static readonly string[] Excluded = ["audio", "realtime", "transcribe", "tts", "image",
        "embedding", "moderation", "search", "deep-research", "codex", "computer-use", "instruct"];

    internal static bool IsTextModel(string id) =>
        id.Length is > 0 and <= 160 &&
        Regex.IsMatch(id, @"\A(?:gpt-[4-9][0-9]*|o[1-9][0-9]*)[a-z0-9._-]*\z", RegexOptions.CultureInvariant) &&
        !Excluded.Any(part => id.Contains(part, StringComparison.Ordinal));

    public async Task<string[]> List(ModelListRequest input, CancellationToken ct)
    {
        var key = await settings.CatalogKey(input, ct);
        var cacheKey = "recommendation-models:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        if (cache.TryGetValue(cacheKey, out string[]? models) && models != null) return models;

        using var request = new HttpRequestMessage(HttpMethod.Get, "models");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                throw new AppError("AI_KEY_INVALID", "OpenAI rejected the API key.", 422);
            if (!response.IsSuccessStatusCode) throw Offline();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                throw Offline();
            var ids = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var item in data.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("id", out var id)
                    && id.ValueKind == JsonValueKind.String && id.GetString() is { } name && IsTextModel(name))
                    ids.Add(name);
            if (ids.Count == 0) throw new AppError("AI_NO_MODELS", "No supported text models found for this key.", 422);
            return cache.Set(cacheKey, ids.ToArray(), TimeSpan.FromMinutes(15));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw Offline(); }
        catch (Exception e) when (e is HttpRequestException or JsonException or IOException) { throw Offline(); }
    }

    private static AppError Offline() => new("AI_MODEL_LIST_UNAVAILABLE", "Could not load OpenAI models.", 503);
}
