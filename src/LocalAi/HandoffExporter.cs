using System.Text.Json;
using DeskShelf.Context;

namespace DeskShelf.LocalAi;

internal sealed record HandoffSnapshot(string Title, string UrlOrPath, string Anchors);

/// <summary>
/// Exports scrubbed context-now.json handoff for coding agents (Claude Code / Codex / Antigravity).
/// Passes EVERY field through SecretScrubber before serialization.
/// </summary>
internal static class HandoffExporter
{
    public static string BuildContextNowJson(
        string? activeEpisodeLabel,
        string? activeRepoRoot,
        string? activeGitBranch,
        IEnumerable<HandoffSnapshot> recentItems,
        long generatedAtUnixSec)
    {
        var safeItems = recentItems
            .Take(20)
            .Select(i => new
            {
                title = SecretScrubber.ScrubText(TextBounds.Clip(i.Title, TextBounds.TitleMax)),
                target = i.UrlOrPath.Contains("://", StringComparison.Ordinal)
                    ? SecretScrubber.ScrubUrl(i.UrlOrPath)
                    : SecretScrubber.ScrubText(i.UrlOrPath),
                anchors = SecretScrubber.ScrubText(TextBounds.Clip(i.Anchors, TextBounds.AnchorsMax))
            })
            .ToArray();

        var payload = new
        {
            schema_version = 1,
            generated_at_utc = DateTimeOffset.FromUnixTimeSeconds(generatedAtUnixSec).ToString("O"),
            episode_label = SecretScrubber.ScrubText(activeEpisodeLabel),
            repo_root = SecretScrubber.ScrubText(activeRepoRoot),
            git_branch = SecretScrubber.ScrubText(activeGitBranch),
            recent = safeItems
        };
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
    }
}
