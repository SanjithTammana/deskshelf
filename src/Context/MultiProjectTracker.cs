using System.Text.Json;

namespace DeskShelf.Context;

internal sealed record ProjectThreadView(
    string ThreadId,
    string Label,
    IReadOnlyList<string> Domains,
    IReadOnlyList<string> Repos,
    int SwitchCount,
    double TotalActiveSec,
    long LastActiveUnixSec,
    int RecentUrlCount);

/// <summary>
/// Concurrent working-set tracker for simultaneous multi-project multitasking.
/// Keeps up to MaxActiveThreads parallel project threads alive across rapid context switches
/// (without forcing a single-focus episode) so switching between Project A, B, and C
/// preserves each project's domain set, repos, and tab-eviction protection.
/// </summary>
internal sealed class MultiProjectTracker
{
    public const int MaxActiveThreads = 6;
    public const int MaxRecentUrls = 12;
    public const int MaxDomainsPerThread = 24;
    public const int MaxReposPerThread = 8;
    public const int MaxTokensPerThread = 48;
    public const double AttachThreshold = 0.28;
    public const int StateVersion = 1;

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "with", "that", "this", "from", "are", "was", "were",
        "not", "but", "you", "your", "have", "has", "had", "new", "tab", "page",
        "home", "app", "com", "org", "net", "http", "https", "www"
    };

    private readonly object _gate = new();
    private readonly List<ThreadState> _threads = new();
    private string? _lastThreadId;
    private int _nextSeq = 1;

    private sealed class ThreadState
    {
        public required string ThreadId { get; init; }
        public required string Label { get; set; }
        public HashSet<string> Domains { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Repos { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Tokens { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> RecentUrls { get; } = new();
        public long LastActiveUnixSec { get; set; }
        public int SwitchCount { get; set; }
        public double TotalActiveSec { get; set; }
    }

    private sealed record ThreadStateDto(
        string ThreadId,
        string Label,
        List<string> Domains,
        List<string> Repos,
        List<string> Tokens,
        List<string> RecentUrls,
        long LastActiveUnixSec,
        int SwitchCount,
        double TotalActiveSec);

    private sealed record TrackerStateDto(
        int Version,
        int NextSeq,
        string? LastThreadId,
        List<ThreadStateDto> Threads);

    public int ThreadCount
    {
        get { lock (_gate) return _threads.Count; }
    }

    public static string NormalizeDomain(string raw)
    {
        var s = (raw ?? "").Trim().ToLowerInvariant();
        if (s.StartsWith("www.", StringComparison.Ordinal)) s = s[4..];
        return s.TrimEnd('.');
    }

    private static bool IsGenericIdeExe(string exe) =>
        exe is "code.exe" or "cursor.exe" or "windsurf.exe" or "devenv.exe"
            or "pycharm64.exe" or "idea64.exe" or "rider64.exe" or "studio64.exe";

    private static string CleanLabel(string raw)
    {
        var trimmed = (raw ?? "").Trim();
        if (trimmed.Length == 0) return "project";
        return trimmed.Length <= 40 ? trimmed : trimmed[..40];
    }

    private static string RepoLabel(string repoPath)
    {
        var cleaned = repoPath.TrimEnd('\\', '/');
        var name = Path.GetFileName(cleaned);
        return CleanLabel(string.IsNullOrEmpty(name) ? cleaned : name);
    }

    public static HashSet<string> ExtractTokens(string title, IEnumerable<string>? extraTokens = null)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddWords(set, title);
        if (extraTokens is not null)
        {
            foreach (var tok in extraTokens)
                AddWords(set, tok);
        }
        return set;
    }

    private static void AddWords(HashSet<string> target, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || target.Count >= MaxTokensPerThread) return;
        var span = raw.AsSpan();
        var start = -1;
        for (var i = 0; i <= span.Length; i++)
        {
            var isWord = i < span.Length && (char.IsLetterOrDigit(span[i]) || span[i] is '_' or '-');
            if (isWord)
            {
                if (start < 0) start = i;
            }
            else if (start >= 0)
            {
                var len = i - start;
                if (len >= 3 && len <= 32)
                {
                    var word = span.Slice(start, len).ToString().ToLowerInvariant();
                    if (!StopWords.Contains(word))
                    {
                        target.Add(word);
                        if (target.Count >= MaxTokensPerThread) return;
                    }
                }
                start = -1;
            }
        }
    }

    private static double Jaccard(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0.0;
        var inter = 0;
        foreach (var item in a)
            if (b.Contains(item)) inter++;
        if (inter == 0) return 0.0;
        var union = a.Count + b.Count - inter;
        return union > 0 ? (double)inter / union : 0.0;
    }

    private static void AddBounded(HashSet<string> set, string value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        if (set.Contains(value) || set.Count < max)
            set.Add(value);
    }

    /// <summary>
    /// Routes an observation (browser tab or non-DOM desktop app event) to its highest-affinity
    /// concurrent project thread, or opens a new thread if affinity falls below AttachThreshold.
    /// Returns the ThreadId assigned.
    /// </summary>
    public string Observe(
        long nowUnixSec,
        string key,
        string domainOrExe,
        string title,
        IEnumerable<string>? tokens = null,
        string? matchedRepo = null)
    {
        var normDom = NormalizeDomain(domainOrExe);
        var normRepo = string.IsNullOrWhiteSpace(matchedRepo) ? null : matchedRepo.Trim();
        var recordDomain = normDom.Length > 0 && !(normRepo is not null && IsGenericIdeExe(normDom));

        var obsTokens = ExtractTokens(title, tokens);
        if (normRepo is not null)
            AddWords(obsTokens, RepoLabel(normRepo));

        if (!recordDomain && normRepo is null && obsTokens.Count == 0)
            return "";

        lock (_gate)
        {
            ThreadState? best = null;
            var bestScore = 0.0;

            foreach (var t in _threads)
            {
                var repoScore = normRepo is not null && t.Repos.Contains(normRepo) ? 0.60 : 0.0;
                var domScore = recordDomain && t.Domains.Contains(normDom) ? 0.40 : 0.0;
                var jaccard = Jaccard(obsTokens, t.Tokens);
                var raw = repoScore + domScore + 0.40 * jaccard;
                if (raw <= 0.0) continue;

                var ageSec = Math.Max(0.0, (double)(nowUnixSec - t.LastActiveUnixSec));
                var recency = Math.Exp(-ageSec / 7200.0);
                var score = raw * (0.65 + 0.35 * recency);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = t;
                }
            }

            if (best is null || bestScore < AttachThreshold)
            {
                if (_threads.Count >= MaxActiveThreads)
                {
                    var stalestIdx = 0;
                    for (var i = 1; i < _threads.Count; i++)
                    {
                        if (_threads[i].LastActiveUnixSec < _threads[stalestIdx].LastActiveUnixSec)
                            stalestIdx = i;
                    }
                    _threads.RemoveAt(stalestIdx);
                }

                var label = normRepo is not null
                    ? RepoLabel(normRepo)
                    : (recordDomain ? CleanLabel(normDom) : CleanLabel(title));

                best = new ThreadState
                {
                    ThreadId = $"t{_nextSeq++}",
                    Label = label,
                    LastActiveUnixSec = nowUnixSec,
                    SwitchCount = 1,
                    TotalActiveSec = 15.0
                };
                _threads.Add(best);
            }
            else
            {
                if (!string.Equals(_lastThreadId, best.ThreadId, StringComparison.Ordinal))
                {
                    best.SwitchCount++;
                    best.TotalActiveSec += 15.0;
                }
                else
                {
                    var delta = nowUnixSec - best.LastActiveUnixSec;
                    if (delta > 0) best.TotalActiveSec += Math.Min(delta, 300L);
                }
                if (nowUnixSec > best.LastActiveUnixSec)
                    best.LastActiveUnixSec = nowUnixSec;
                if (normRepo is not null && best.Repos.Count == 0)
                    best.Label = RepoLabel(normRepo);
            }

            if (recordDomain) AddBounded(best.Domains, normDom, MaxDomainsPerThread);
            if (normRepo is not null) AddBounded(best.Repos, normRepo, MaxReposPerThread);
            foreach (var tok in obsTokens)
                AddBounded(best.Tokens, tok, MaxTokensPerThread);

            if (!string.IsNullOrWhiteSpace(key))
            {
                best.RecentUrls.Remove(key);
                best.RecentUrls.Add(key);
                if (best.RecentUrls.Count > MaxRecentUrls)
                    best.RecentUrls.RemoveAt(0);
            }

            _lastThreadId = best.ThreadId;
            return best.ThreadId;
        }
    }

    public bool IsHotParallelDomain(string domain, long nowUnixSec, long hotWindowSec = 1800)
    {
        var normDom = NormalizeDomain(domain);
        if (normDom.Length == 0) return false;
        lock (_gate)
        {
            foreach (var t in _threads)
            {
                if (nowUnixSec - t.LastActiveUnixSec > hotWindowSec) continue;
                foreach (var d in t.Domains)
                {
                    if (normDom == d || normDom.EndsWith("." + d, StringComparison.Ordinal))
                        return true;
                }
            }
        }
        return false;
    }

    public IReadOnlyList<ProjectThreadView> GetActiveThreads(long nowUnixSec, long? activeWindowSec = null)
    {
        lock (_gate)
        {
            return _threads
                .Where(t => !activeWindowSec.HasValue || (nowUnixSec - t.LastActiveUnixSec) <= activeWindowSec.Value)
                .OrderByDescending(t => t.LastActiveUnixSec)
                .Select(t => new ProjectThreadView(
                    t.ThreadId,
                    t.Label,
                    t.Domains.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray(),
                    t.Repos.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray(),
                    t.SwitchCount,
                    Math.Round(t.TotalActiveSec, 1),
                    t.LastActiveUnixSec,
                    t.RecentUrls.Count))
                .ToArray();
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _threads.Clear();
            _lastThreadId = null;
            _nextSeq = 1;
        }
    }

    public byte[] ExportState()
    {
        lock (_gate)
        {
            var list = _threads.Select(t => new ThreadStateDto(
                t.ThreadId,
                t.Label,
                t.Domains.ToList(),
                t.Repos.ToList(),
                t.Tokens.ToList(),
                t.RecentUrls.ToList(),
                t.LastActiveUnixSec,
                t.SwitchCount,
                t.TotalActiveSec)).ToList();
            var dto = new TrackerStateDto(StateVersion, _nextSeq, _lastThreadId, list);
            return JsonSerializer.SerializeToUtf8Bytes(dto);
        }
    }

    public bool TryImportState(ReadOnlySpan<byte> blob)
    {
        try
        {
            var dto = JsonSerializer.Deserialize<TrackerStateDto>(blob);
            if (dto is null || dto.Version != StateVersion || dto.Threads is null) return false;
            if (dto.NextSeq < 1 || dto.Threads.Count > MaxActiveThreads) return false;

            var restored = new List<ThreadState>(dto.Threads.Count);
            foreach (var td in dto.Threads)
            {
                if (td is null || string.IsNullOrWhiteSpace(td.ThreadId) || string.IsNullOrWhiteSpace(td.Label))
                    return false;
                if (!double.IsFinite(td.TotalActiveSec) || td.TotalActiveSec < 0 || td.SwitchCount < 0)
                    return false;

                var st = new ThreadState
                {
                    ThreadId = td.ThreadId,
                    Label = CleanLabel(td.Label),
                    LastActiveUnixSec = td.LastActiveUnixSec,
                    SwitchCount = td.SwitchCount,
                    TotalActiveSec = td.TotalActiveSec
                };
                if (td.Domains is not null)
                    foreach (var d in td.Domains.Take(MaxDomainsPerThread))
                        AddBounded(st.Domains, NormalizeDomain(d), MaxDomainsPerThread);
                if (td.Repos is not null)
                    foreach (var r in td.Repos.Take(MaxReposPerThread))
                        AddBounded(st.Repos, r.Trim(), MaxReposPerThread);
                if (td.Tokens is not null)
                    foreach (var tok in td.Tokens.Take(MaxTokensPerThread))
                        AddBounded(st.Tokens, tok.Trim().ToLowerInvariant(), MaxTokensPerThread);
                if (td.RecentUrls is not null)
                    foreach (var u in td.RecentUrls.Take(MaxRecentUrls))
                        if (!string.IsNullOrWhiteSpace(u)) st.RecentUrls.Add(u);
                restored.Add(st);
            }

            lock (_gate)
            {
                _threads.Clear();
                _threads.AddRange(restored);
                _nextSeq = dto.NextSeq;
                _lastThreadId = dto.LastThreadId;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }
}
