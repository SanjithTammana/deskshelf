using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("DeskSpace.Tests")]

namespace DeskShelf.Context;

internal static class EntityKind
{
    public const string Url = "url";
    public const string App = "app";
    public const string File = "file";
    public const string Repo = "repo";
    public const string Workspace = "workspace";
    public const string Task = "task";
}

internal static class SnapshotSource
{
    public const string Dom = "dom";
    public const string Uia = "uia";
    public const string Ide = "ide";
    public const string Git = "git";
    public const string Pdf = "pdf";
    public const string Agent = "agent";
}

internal static class BoundarySource
{
    public const string Afk = "afk";
    public const string Bocpd = "bocpd";
    public const string Focus = "focus";
    public const string Workspace = "workspace";
}

internal static class FrictionKind
{
    public const string TabThrash = "tab_thrash";
    public const string ReloadAfterSleep = "reload_after_sleep";
    public const string DistractionHit = "distraction_hit";
    public const string SuggestAccept = "suggest_accept";
    public const string SuggestDismiss = "suggest_dismiss";
    public const string FocusOverride = "focus_override";
    public const string RegimenRelax = "regimen_relax";
    public const string FrictionPauseResume = "friction_pause_resume";
}

internal static class IaPrimitive
{
    public const string Partition = "partition";
    public const string Hierarchy = "hierarchy";
    public const string Order = "order";
    public const string Vocabulary = "vocabulary";
}

internal sealed record ContextEntity(
    long Id,
    string Kind,
    string CanonicalKey,
    string Title,
    string DomainOrExe,
    string OpenerType,
    string TokensJson,
    double DecayWeight,
    long LastSeen,
    byte[]? Embedding = null);

internal sealed record SemanticSnapshot(
    long Id,
    long EntityId,
    long Ts,
    string Source,
    string Anchors,
    string Excerpt,
    string KeywordsCsv,
    string? ProjectHint,
    string PrefixCtx);

internal sealed record Episode(
    long Id,
    long StartedAt,
    long? EndedAt,
    string BoundarySrc,
    long? ContinuedFromId,
    string? ExplicitTaskLabel,
    string MicroSwitchesJson,
    string TokensJson,
    string EntityIdsJson,
    string TransitionSeqJson,
    string Receipt);

internal sealed record WorkflowEdge(
    long SrcId,
    long DstId,
    string Kind,
    double Weight,
    int LastActiveDay,
    byte[] HourHistBlob,
    double WeekdayRatio,
    long TValid,
    long? TInvalid,
    long TCreated,
    long? TExpired,
    long UpdatedAt);

internal sealed record FrictionEvent(
    long Id,
    long Ts,
    string Kind,
    long? EntityId,
    long? EpisodeId,
    string? DiscardReason,
    double? Propensity,
    byte[]? FeaturesBlob);

internal sealed record IaOverrideRule(
    string Primitive,
    string TargetKey,
    string ValueJson,
    long Rev,
    bool Deleted,
    long UpdatedAt);

internal sealed record RawContextEvent(
    long TsUnixSec,
    string Kind,
    string CanonicalKey,
    string Title,
    string DomainOrExe,
    string OpenerType,
    string Source,
    string? Anchors,
    string? Excerpt,
    string? KeywordsCsv,
    string? ProjectHint,
    string? PrefixCtx,
    long PauseEpoch,
    long WipeEpoch);

internal sealed record FeedEntry(
    long EntityId,
    long TsUnixSec,
    string Kind,
    string Source,
    string Title,
    string CanonicalKey,
    string Anchors);

internal static class TextBounds
{
    public const int CanonicalKeyMax = 512;
    public const int TitleMax = 512;
    public const int DomainOrExeMax = 256;
    public const int TokensJsonMax = 4096;
    public const int AnchorsMax = 300;
    public const int ExcerptMax = 1800;
    public const int KeywordsCsvMax = 512;
    public const int ProjectHintMax = 256;
    public const int PrefixCtxMax = 512;
    public const int LabelMax = 256;
    public const int ReceiptMax = 1024;
    public const int IaValueJsonMax = 4096;
    public const int MaxActiveEntities = 10_000;
    public const long MaxDbBytes = 50L * 1024 * 1024;

    public static string Clip(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Length <= maxChars ? text : text[..maxChars];
    }
}
