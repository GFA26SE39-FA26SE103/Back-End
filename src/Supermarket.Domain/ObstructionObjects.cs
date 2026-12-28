namespace Supermarket.Domain;

/// <summary>An object the open-vocabulary AI looks for in pathway obstruction monitoring; the list is maintained by Admin.</summary>
public sealed class ObstructionObject : TrackedEntity
{
    public Guid ObstructionObjectId { get; set; }
    public string Name { get; set; } = "";
    /// <summary>English object description sent to the AI, for example "cardboard box".</summary>
    public string Prompt { get; set; } = "";
    public string Status { get; set; } = "ACTIVE";
}

public static class ObstructionObjectPolicy
{
    // Mirrors the AI-Service contract for hazard_detection.obstruction.prompts; the AI rejects anything larger.
    public const int MaxActive = 16;
    public const int MaxPromptLength = 40;

    /// <summary>The AI compares prompts trimmed and lowercase, so store them that way to keep them unique.</summary>
    public static string NormalizePrompt(string? value) =>
        string.Join(' ', Rules.Text(value, MaxPromptLength, "Detection prompt").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
}
