using System.Text.Json;
using DeskShelf.Bridge;
using DeskShelf.Collectors;
using DeskShelf.Context;
using DeskShelf.Policies;

namespace DeskShelf;

internal sealed record CollectorStatus(string Name, bool Active, string Detail);

/// <summary>
/// Single live runtime coordinator for DeskSpace v3:
/// - Owns encrypted ContextDb, EventRingBuffer, EpisodeSegmenter, IAOverrideStore, WinEventCollector
/// - Owns Stage 2 learned policies (TabEvictionPolicy, TaskRetriever, InitiativeGate, FocusShieldPolicy)
/// - Persists policy weights atomically in ContextDb.model_state (fail-safe on corrupt blobs, P-RT-1)
/// - Enforces Shadow-Mode gate until minimum real labeled observations clear calibration (P-RT-2)
/// - Routes all Pipe RPC commands (hello, status_get, open_control, theme_get, board_get,
///   tab_event, evict_rank, proposals_get, snapshot_ingest, ia_list/set/delete, focus_get/set/pause, wipe)
/// </summary>
internal sealed class DeskSpaceRuntime : IDisposable
{
    public const int MinShadowObservations = 40;
    private const string ModelEviction = "tab_eviction_v1";
    private const string ModelFtrl = "task_ftrl_v1";
    private const string ModelGate = "initiative_gate_v1";
    private const string ModelFocus = "focus_shield_v1";
    private const string ModelThreads = "multi_project_v1";

    private readonly object _stateLock = new();
    private readonly string _dataDir;
    private readonly ContextDb _db;
    private readonly EpisodeSegmenter _segmenter;
    private readonly EventRingBuffer _ring;
    private readonly IAOverrideStore _iaStore;
    private readonly TabEvictionPolicy _eviction;
    private readonly TaskRetriever _retriever;
    private readonly InitiativeGate _initiativeGate;
    private readonly FocusShieldPolicy _focusShield;
    private readonly MultiProjectTracker _multiProject;
    private readonly Func<string>? _themeJsonProvider;
    private readonly Func<object>? _boardTilesProvider;
    private readonly Action? _openControlAction;
    private readonly Action<string>? _wipeBroadcast;
    private readonly TimeProvider _timeProvider;
    private readonly bool _enableE2eTestRpcs;
    private readonly List<CollectorStatus> _collectors = new();
    private WinEventCollector? _winCollector;
    private CancellationTokenSource? _enrichCts;
    private string? _activeRepoRoot;
    private string? _activeGitBranch;
    private string[] _activeRepoRoots = Array.Empty<string>();
    private string? _lastEntityKey;
    private string? _startupError;
    private long _wipeEpoch;
    private bool _disposed;

    public ContextDb Db => _db;
    public EventRingBuffer Ring => _ring;
    public EpisodeSegmenter Segmenter => _segmenter;
    public IAOverrideStore IaStore => _iaStore;
    public TabEvictionPolicy EvictionPolicy => _eviction;
    public TaskRetriever Retriever => _retriever;
    public InitiativeGate Gate => _initiativeGate;
    public FocusShieldPolicy FocusShield => _focusShield;
    public MultiProjectTracker MultiProject => _multiProject;
    public string? ActiveRepoRoot => Volatile.Read(ref _activeRepoRoot);
    public IReadOnlyList<string> ActiveRepoRoots => Volatile.Read(ref _activeRepoRoots);
    public string? ActiveGitBranch => Volatile.Read(ref _activeGitBranch);
    public string? StartupError => _startupError;
    public bool IsShadowMode => _initiativeGate.LabeledCount < MinShadowObservations;
    public IReadOnlyList<CollectorStatus> CollectorStates { get { lock (_stateLock) return _collectors.ToList(); } }

    public DeskSpaceRuntime(
        string dataDir,
        Func<string>? themeJsonProvider = null,
        Func<object>? boardTilesProvider = null,
        Action? openControlAction = null,
        Action<string>? wipeBroadcast = null,
        TimeProvider? timeProvider = null,
        bool enableE2eTestRpcs = false)
    {
        _dataDir = dataDir;
        _themeJsonProvider = themeJsonProvider;
        _boardTilesProvider = boardTilesProvider;
        _openControlAction = openControlAction;
        _wipeBroadcast = wipeBroadcast;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _enableE2eTestRpcs = enableE2eTestRpcs;

        _db = new ContextDb(dataDir);
        _segmenter = new EpisodeSegmenter();
        _ring = new EventRingBuffer(_db, _segmenter);
        _iaStore = new IAOverrideStore(_db);
        _eviction = new TabEvictionPolicy(dim: 4);
        _retriever = new TaskRetriever();
        _initiativeGate = new InitiativeGate();
        _focusShield = new FocusShieldPolicy(_timeProvider);
        _multiProject = new MultiProjectTracker();
    }

    private static int LocalDayIndex(DateTimeOffset utcNow)
    {
        var local = TimeZoneInfo.ConvertTime(utcNow, TimeZoneInfo.Local);
        return (int)(local.Date - DateTime.UnixEpoch).TotalDays;
    }

    private void OnPausedClearTransient()
    {
        if (_ring.IsPaused)
        {
            Volatile.Write(ref _activeRepoRoot, null);
            Volatile.Write(ref _activeGitBranch, null);
            Volatile.Write(ref _activeRepoRoots, Array.Empty<string>());
        }
    }

    public void Start(bool startWinEventCollector = true)
    {
        try
        {
            _db.Open();
            LoadAllModelStates();
            _ring.OnWiped += OnWipedReset;
            _ring.OnPaused += OnPausedClearTransient;
            _ring.Start();

            var winActive = false;
            if (startWinEventCollector)
            {
                try
                {
                    _winCollector = new WinEventCollector();
                    _winCollector.OnWindowChanged += HandleWindowChanged;
                    _winCollector.Start();
                    winActive = true;
                }
                catch (Exception ex)
                {
                    _startupError = $"WinEventCollector: {ex.Message}";
                }
            }

            lock (_stateLock)
            {
                _collectors.Clear();
                _collectors.Add(new CollectorStatus("WINEVENT HOOK", winActive, winActive ? "0% idle polling" : "not started"));
                _collectors.Add(new CollectorStatus("EPISODE SEGMENTER", true, "BOCPD + <90s folding"));
                _collectors.Add(new CollectorStatus("IDE / GIT / OFFICE", startWinEventCollector, "debounced async enrichment"));
                _collectors.Add(new CollectorStatus("TAB EVICTION (LHD)", true, IsShadowMode ? $"SHADOW ({_initiativeGate.LabeledCount}/{MinShadowObservations})" : "ACTIVE"));
                _collectors.Add(new CollectorStatus("TASK RETRIEVER (FTRL)", true, IsShadowMode ? $"SHADOW ({_initiativeGate.LabeledCount}/{MinShadowObservations})" : "ACTIVE"));
                _collectors.Add(new CollectorStatus("STAGE 3 LOCAL AI", false, "OFF · ONNX runtime not bundled"));
            }
        }
        catch (Exception ex)
        {
            _startupError = $"{ex.GetType().Name}: {ex.Message}";
            Log.Write($"deskspace runtime init: {_startupError}");
        }
    }

    internal static string MapExeToSource(string exeName)
    {
        var lower = (exeName ?? "").ToLowerInvariant();
        if (lower.Contains("code") || lower.Contains("cursor") || lower.Contains("windsurf") ||
            lower.Contains("idea") || lower.Contains("pycharm") || lower.Contains("devenv") ||
            lower.Contains("rider") || lower.Contains("studio64"))
            return SnapshotSource.Ide;
        if (lower.Contains("chrome") || lower.Contains("brave") || lower.Contains("msedge") ||
            lower.Contains("vivaldi") || lower.Contains("opera") || lower.Contains("firefox"))
            return SnapshotSource.Dom;
        if (lower.Contains("acrobat") || lower.Contains("acrord") || lower.Contains("sumatra") ||
            lower.Contains("foxit"))
            return SnapshotSource.Pdf;
        return SnapshotSource.Uia;
    }

    internal static bool IsMediaOrMeeting(string exeOrDomain)
    {
        var lower = (exeOrDomain ?? "").ToLowerInvariant();
        return lower.Contains("zoom") || lower.Contains("teams") || lower.Contains("discord") ||
               lower.Contains("meet.google") || lower.Contains("spotify") || lower.Contains("vlc") ||
               lower.Contains("obs");
    }

    private void HandleWindowChanged(WindowEventInfo info)
    {
        var source = MapExeToSource(info.ExeName);
        var key = info.ExePath.Length > 0 ? info.ExePath : info.ClassName;
        var scrubbedKey = SecretScrubber.ScrubText(key);
        var scrubbedExe = SecretScrubber.ScrubText(info.ExeName);
        var scrubbedTitle = SecretScrubber.ScrubText(info.Title);
        _ring.EnqueueScrubbed(
            info.TsUnixSec, EntityKind.App, key,
            info.Title, info.ExeName, "win_event", source);

        // Avoid BOCPD cross-source poisoning: browser DOM domains arrive via HandleTabEvent.
        if (source != SnapshotSource.Dom)
        {
            var isMedia = IsMediaOrMeeting(scrubbedExe) || IsMediaOrMeeting(scrubbedTitle);
            var ep = _segmenter.Observe(info.TsUnixSec, scrubbedKey, scrubbedExe, isMedia, new[] { source, scrubbedExe });
            if (ep is not null && !_ring.IsPaused)
            {
                try { _db.SaveEpisode(ep); } catch { }
            }
            if (!_ring.IsPaused)
            {
                var matchedRepo = source == SnapshotSource.Ide
                    ? MatchRepoFromTitle(scrubbedTitle, ActiveRepoRoots)
                    : null;
                _multiProject.Observe(info.TsUnixSec, scrubbedKey, scrubbedExe, scrubbedTitle, new[] { source }, matchedRepo);
            }
        }
        if (!_ring.IsPaused)
            RecordTransitionEdge(scrubbedKey, info.TsUnixSec);

        if (source == SnapshotSource.Ide && !_ring.IsPaused)
            ScheduleSecondaryEnrichment();
    }

    private static string? MatchRepoFromTitle(string title, IReadOnlyList<string> repos)
    {
        if (string.IsNullOrWhiteSpace(title) || repos.Count == 0) return null;
        foreach (var repo in repos)
        {
            var name = Path.GetFileName(repo.TrimEnd('\\', '/'));
            if (name.Length >= 3 && title.Contains(name, StringComparison.OrdinalIgnoreCase))
                return repo;
        }
        return repos[0];
    }

    private void ScheduleSecondaryEnrichment()
    {
        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _enrichCts, cts);
        try { prev?.Cancel(); prev?.Dispose(); } catch { }
        var epochAtStart = Volatile.Read(ref _wipeEpoch);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2000, cts.Token).ConfigureAwait(false);
                if (_ring.IsPaused || cts.IsCancellationRequested || Volatile.Read(ref _wipeEpoch) != epochAtStart) return;
                var allRepos = IdeStateAdapter.ReadVsCodeWorkspaces()
                    .Concat(IdeStateAdapter.ReadJetBrainsProjects())
                    .Select(w => w.FolderPath)
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(8)
                    .ToArray();
                if (allRepos.Length > 0 && Volatile.Read(ref _wipeEpoch) == epochAtStart)
                {
                    Volatile.Write(ref _activeRepoRoots, allRepos);
                    Volatile.Write(ref _activeRepoRoot, allRepos[0]);
                    var git = GitHeadReader.TryRead(allRepos[0]);
                    if (Volatile.Read(ref _wipeEpoch) == epochAtStart)
                        Volatile.Write(ref _activeGitBranch, git?.BranchOrHead);
                }
            }
            catch (OperationCanceledException) { }
            catch { }
        }, cts.Token);
    }

    private void OnWipedReset()
    {
        lock (_stateLock)
        {
            Interlocked.Increment(ref _wipeEpoch);
            var prev = Interlocked.Exchange(ref _enrichCts, null);
            try { prev?.Cancel(); prev?.Dispose(); } catch { }
            _winCollector?.Reset();
            _eviction.Reset();
            _retriever.Ftrl.Reset();
            _initiativeGate.Reset();
            _focusShield.Reset();
            _multiProject.Reset();
            Volatile.Write(ref _activeRepoRoot, null);
            Volatile.Write(ref _activeGitBranch, null);
            Volatile.Write(ref _activeRepoRoots, Array.Empty<string>());
            _lastEntityKey = null;
        }
        UpdateShadowStatusLabels();
    }

    private void RecordTransitionEdge(string currentKey, long nowUnixSec)
    {
        if (string.IsNullOrWhiteSpace(currentKey) || _ring.IsPaused) return;
        string? prevKey;
        lock (_stateLock)
        {
            prevKey = _lastEntityKey;
            _lastEntityKey = currentKey;
        }
        if (string.IsNullOrWhiteSpace(prevKey) || string.Equals(prevKey, currentKey, StringComparison.Ordinal))
            return;
        try
        {
            var srcId = _db.TryGetEntityIdByKey(prevKey);
            var dstId = _db.TryGetEntityIdByKey(currentKey);
            if (srcId is null || dstId is null || srcId.Value == dstId.Value) return;
            var day = (int)(nowUnixSec / 86400L);
            var hour = (int)((nowUnixSec / 3600L) % 24);
            var hist = new byte[24];
            if (hour >= 0 && hour < 24) hist[hour] = 1;
            var isWeekday = DateTimeOffset.FromUnixTimeSeconds(nowUnixSec).DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
            _db.UpsertWorkflowEdge(new WorkflowEdge(
                srcId.Value, dstId.Value, "transition", 1.0, day, hist,
                isWeekday ? 1.0 : 0.0, nowUnixSec, null, nowUnixSec, null, nowUnixSec));
        }
        catch { }
    }

    private void UpdateShadowStatusLabels()
    {
        var label = IsShadowMode ? $"SHADOW ({_initiativeGate.LabeledCount}/{MinShadowObservations})" : "ACTIVE";
        lock (_stateLock)
        {
            for (var i = 0; i < _collectors.Count; i++)
            {
                if (_collectors[i].Name is "TAB EVICTION (LHD)" or "TASK RETRIEVER (FTRL)")
                    _collectors[i] = _collectors[i] with { Detail = label };
            }
        }
    }

    public void SaveAllModelStates(long? expectedWipeEpoch = null)
    {
        lock (_stateLock)
        {
            if (_ring.IsPaused) return;
            if (expectedWipeEpoch.HasValue && Volatile.Read(ref _wipeEpoch) != expectedWipeEpoch.Value) return;
            try
            {
                _db.SaveModelState(ModelEviction, TabEvictionPolicy.StateVersion, _eviction.ExportState());
                _db.SaveModelState(ModelFtrl, LazyFtrl.StateVersion, _retriever.Ftrl.ExportState());
                _db.SaveModelState(ModelGate, InitiativeGate.StateVersion, _initiativeGate.ExportState());
                _db.SaveModelState(ModelFocus, FocusShieldPolicy.StateVersion, _focusShield.ExportState());
                _db.SaveModelState(ModelThreads, MultiProjectTracker.StateVersion, _multiProject.ExportState());
            }
            catch (Exception ex) { Log.Write($"deskspace save model_state: {ex.Message}"); }
        }
    }

    public void LoadAllModelStates()
    {
        LoadOne(ModelEviction, TabEvictionPolicy.StateVersion, b => _eviction.TryImportState(b), _eviction.Reset);
        LoadOne(ModelFtrl, LazyFtrl.StateVersion, b => _retriever.Ftrl.TryImportState(b), _retriever.Ftrl.Reset);
        LoadOne(ModelGate, InitiativeGate.StateVersion, b => _initiativeGate.TryImportState(b), _initiativeGate.Reset);
        LoadOne(ModelFocus, FocusShieldPolicy.StateVersion, b => _focusShield.TryImportState(b), _focusShield.Reset);
        LoadOne(ModelThreads, MultiProjectTracker.StateVersion, b => _multiProject.TryImportState(b), _multiProject.Reset);
        UpdateShadowStatusLabels();
    }

    private void LoadOne(string name, int expectedVersion, Func<byte[], bool> import, Action reset)
    {
        try
        {
            var row = _db.LoadModelState(name);
            if (row is not { } st) return;
            if (st.Version != expectedVersion || !import(st.Blob))
                reset();
        }
        catch { reset(); }
    }

    public async Task<byte[]> HandleBridgeMessageAsync(byte[] reqBytes, CancellationToken ct)
    {
        try
        {
            var msg = JsonSerializer.Deserialize<BridgeMessage>(reqBytes, BridgeProtocol.JsonOptions);
            if (msg is null || string.IsNullOrWhiteSpace(msg.Type))
                return SerializeError(null, "bad_request");

            switch (msg.Type)
            {
                case "hello":
                    if (msg.ProtocolVersion.HasValue && msg.ProtocolVersion.Value != BridgeProtocol.ProtocolVersion)
                        return SerializeError(msg.RequestId, "protocol_mismatch");
                    return SerializePayload("ack", msg.RequestId, new
                    {
                        deskspace_version = Installer.Version,
                        db_instance_id = _db.DbInstanceId,
                        shadow_mode = IsShadowMode
                    }, _ring.IsPaused);

                case "status_get":
                    return SerializePayload("status", msg.RequestId, new
                    {
                        entities = SafeEntityCount(),
                        db_bytes = _db.DbSizeBytes(),
                        pending = _ring.PendingCount,
                        paused = _ring.IsPaused,
                        db_instance_id = _db.DbInstanceId,
                        shadow_mode = IsShadowMode,
                        labeled_count = _initiativeGate.LabeledCount,
                        startup_error = _startupError is null ? null : _startupError[..Math.Min(160, _startupError.Length)],
                        collectors = CollectorStates.Select(c => new { name = c.Name, active = c.Active, detail = c.Detail })
                    }, _ring.IsPaused);

                case "open_control":
                    _openControlAction?.Invoke();
                    return SerializeOk("ack", msg.RequestId, paused: _ring.IsPaused);

                case "theme_get":
                    var themeJson = _themeJsonProvider?.Invoke() ?? new Theme().ExportThemeJson();
                    using (var tdoc = JsonDocument.Parse(themeJson))
                        return JsonSerializer.SerializeToUtf8Bytes(
                            new BridgeMessage("theme_sync", msg.RequestId, Ok: true, Payload: tdoc.RootElement.Clone()),
                            BridgeProtocol.JsonOptions);

                case "board_get":
                    var boardObj = _boardTilesProvider?.Invoke() ?? Array.Empty<object>();
                    return SerializePayload("board", msg.RequestId, boardObj, _ring.IsPaused);

                case "tab_event":
                    HandleTabEvent(msg.Payload);
                    return SerializeOk("ack", msg.RequestId, paused: _ring.IsPaused);

                case "evict_rank":
                    return SerializePayload("evict_ranked", msg.RequestId, HandleEvictRank(msg.Payload), _ring.IsPaused);

                case "proposals_get":
                    return SerializePayload("proposals", msg.RequestId, HandleProposalsGet(msg.Payload), _ring.IsPaused);

                case "proposal_feedback":
                    HandleProposalFeedback(msg.Payload);
                    return SerializeOk("ack", msg.RequestId, paused: _ring.IsPaused);

                case "snapshot_ingest":
                    HandleSnapshotIngest(msg.Payload);
                    return SerializeOk("ack", msg.RequestId, paused: _ring.IsPaused);

                case "ia_list":
                    return SerializePayload("ia_rules", msg.RequestId, _iaStore.ActiveRules(), _ring.IsPaused);

                case "ia_set":
                    return HandleIaSet(msg.RequestId, msg.Payload);

                case "ia_delete":
                    return HandleIaDelete(msg.RequestId, msg.Payload);

                case "focus_get":
                    return SerializePayload("focus_state", msg.RequestId, new
                    {
                        rebound_at = _focusShield.ReboundAtUnixSec,
                        rules = _focusShield.Rules.Select(r => new { domain = r.DomainOrPath, default_enabled = r.DefaultEnabled, rationale = r.Rationale })
                    }, _ring.IsPaused);

                case "focus_set":
                    HandleFocusSet(msg.Payload);
                    return SerializeOk("ack", msg.RequestId, paused: _ring.IsPaused);

                case "sync_snapshot":
                    if (msg.ProtocolVersion.HasValue && msg.ProtocolVersion.Value != BridgeProtocol.ProtocolVersion)
                        return SerializeError(msg.RequestId, "protocol_mismatch");
                    var snapThemeJson = _themeJsonProvider?.Invoke() ?? new Theme().ExportThemeJson();
                    using (var snapTdoc = JsonDocument.Parse(snapThemeJson))
                    {
                        var syncObj = new
                        {
                            deskspace_version = Installer.Version,
                            db_instance_id = _db.DbInstanceId,
                            shadow_mode = IsShadowMode,
                            paused = _ring.IsPaused,
                            labeled_count = _initiativeGate.LabeledCount,
                            nags_today = _initiativeGate.NagsUsedToday,
                            adaptive_alpha = _initiativeGate.AdaptiveAlpha,
                            effective_cutoff = _initiativeGate.EffectiveConfidenceCutoff,
                            theme = snapTdoc.RootElement.Clone(),
                            focus = new
                            {
                                rebound_at = _focusShield.ReboundAtUnixSec,
                                rules = _focusShield.Rules.Select(r => new { domain = r.DomainOrPath, default_enabled = r.DefaultEnabled, rationale = r.Rationale })
                            },
                            ia_rules = _iaStore.ActiveRules()
                        };
                        return SerializePayload("sync_snapshot", msg.RequestId, syncObj, _ring.IsPaused);
                    }

                case "focus_eval":
                    return SerializePayload("focus_decision", msg.RequestId, HandleFocusEval(msg.Payload), _ring.IsPaused);

                case "threads_get":
                    var threadNow = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
                    return SerializePayload("threads", msg.RequestId, _multiProject.GetActiveThreads(threadNow).Select(t => new
                    {
                        thread_id = t.ThreadId,
                        label = t.Label,
                        domains = t.Domains,
                        repos = t.Repos,
                        switch_count = t.SwitchCount,
                        total_active_sec = t.TotalActiveSec,
                        last_active_unix_sec = t.LastActiveUnixSec,
                        recent_url_count = t.RecentUrlCount
                    }).ToArray(), _ring.IsPaused);

                case "clock_advance":
                    if (!_enableE2eTestRpcs) return SerializeError(msg.RequestId, "forbidden");
                    if (_timeProvider is Program.ManualTimeProvider manualClock &&
                        msg.Payload is { ValueKind: JsonValueKind.Object } cp &&
                        cp.TryGetProperty("seconds", out var secEl) && secEl.TryGetInt64(out var secs) &&
                        secs >= 0 && secs <= 86400L * 365L)
                    {
                        manualClock.Advance(secs);
                    }
                    return SerializePayload("clock_state", msg.RequestId, new { utc_unix_sec = _timeProvider.GetUtcNow().ToUnixTimeSeconds(), local_day = LocalDayIndex(_timeProvider.GetUtcNow()) }, _ring.IsPaused);

                case "debug_eval_snapshot":
                    if (!_enableE2eTestRpcs) return SerializeError(msg.RequestId, "forbidden");
                    return SerializePayload("debug_eval", msg.RequestId, new
                    {
                        labeled_count = _initiativeGate.LabeledCount,
                        shadow_mode = IsShadowMode,
                        adaptive_alpha = _initiativeGate.AdaptiveAlpha,
                        effective_cutoff = _initiativeGate.EffectiveConfidenceCutoff,
                        nags_today = _initiativeGate.NagsUsedToday,
                        entity_count = SafeEntityCount(),
                        db_bytes = _db.DbSizeBytes(),
                        ftrl_features = _retriever.Ftrl.TrackedFeatureCount,
                        micro_switches = _segmenter.MicroSwitchCount,
                        active_episode = _segmenter.HasActiveEpisode,
                        db_instance_id = _db.DbInstanceId,
                        utc_unix_sec = _timeProvider.GetUtcNow().ToUnixTimeSeconds(),
                        local_day = LocalDayIndex(_timeProvider.GetUtcNow())
                    }, _ring.IsPaused);

                case "focus_pause":
                    var mins = 25;
                    if (msg.Payload is { ValueKind: JsonValueKind.Object } fp && fp.TryGetProperty("minutes", out var mEl) && mEl.TryGetInt32(out var mv))
                        mins = mv;
                    var pauseEpoch = Volatile.Read(ref _wipeEpoch);
                    var rebound = _focusShield.PauseTemporarily(_timeProvider.GetUtcNow().ToUnixTimeSeconds(), mins);
                    SaveAllModelStates(pauseEpoch);
                    return SerializePayload("focus_paused", msg.RequestId, new { rebound_at = rebound }, _ring.IsPaused);

                case "wipe":
                    _ring.WipeAll(reopenFresh: true);
                    _wipeBroadcast?.Invoke("wipe");
                    return SerializeOk("ack", msg.RequestId, paused: _ring.IsPaused);

                default:
                    return SerializeOk("ack", msg.RequestId, paused: _ring.IsPaused);
            }
        }
        catch
        {
            return SerializeError(null, "bad_request");
        }
    }

    /// <summary>Single shared feature builder for BOTH train and serve — structurally eliminates train-serve skew.</summary>
    internal static double[] BuildEvictionFeatures(double ramMb, double idleMin, double domainPrior) =>
        new[]
        {
            Math.Min(1.0, Math.Clamp(ramMb, 10.0, 2000.0) / 500.0),
            Math.Min(1.0, Math.Clamp(idleMin, 0.0, 1440.0) / 120.0),
            Math.Clamp(domainPrior, 0.0, 1.0),
            1.0
        };

    private void HandleTabEvent(JsonElement? payload)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } p || _ring.IsPaused) return;
        var url = p.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
        var title = p.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
        var domain = p.TryGetProperty("domain", out var d) ? d.GetString() ?? "" : "";
        var action = p.TryGetProperty("action", out var a) ? a.GetString() ?? "activated" : "activated";
        var now = _timeProvider.GetUtcNow().ToUnixTimeSeconds();

        var epoch = Volatile.Read(ref _wipeEpoch);
        if (!string.IsNullOrWhiteSpace(url))
        {
            var scrubbedUrl = SecretScrubber.ScrubUrl(url);
            var scrubbedDom = SecretScrubber.ScrubText(domain);
            var scrubbedTitle = SecretScrubber.ScrubText(title);
            // Pass scrubbed tab title as anchor so visited tabs are FTS5-searchable without manual snapshot clicks.
            _ring.EnqueueScrubbed(now, EntityKind.Url, url, title, domain, action, SnapshotSource.Dom,
                anchors: string.IsNullOrWhiteSpace(title) ? null : title);
            var isMedia = IsMediaOrMeeting(scrubbedDom) || IsMediaOrMeeting(scrubbedTitle);
            var ep = _segmenter.Observe(now, scrubbedUrl, scrubbedDom, isMedia, new[] { "browser", scrubbedDom });
            if (ep is not null && Volatile.Read(ref _wipeEpoch) == epoch)
            {
                try { _db.SaveEpisode(ep); } catch { }
            }
            if (Volatile.Read(ref _wipeEpoch) == epoch)
            {
                var matchedRepo = MatchRepoFromTitle($"{scrubbedDom} {scrubbedTitle}", ActiveRepoRoots);
                _multiProject.Observe(now, scrubbedUrl, scrubbedDom, scrubbedTitle, new[] { "browser" }, matchedRepo);
                RecordTransitionEdge(scrubbedUrl, now);
            }
        }

        if (p.TryGetProperty("reactivated", out var rEl) && (rEl.ValueKind is JsonValueKind.True or JsonValueKind.False))
        {
            var label = rEl.GetBoolean() ? 1.0 : 0.0;
            var scrubbedDom = SecretScrubber.ScrubText(domain);
            var ram = p.TryGetProperty("ram_mb", out var rm) && rm.TryGetDouble(out var rmd) ? Math.Clamp(rmd, 10, 2000) : 180.0;
            var idle = p.TryGetProperty("idle_min", out var im) && im.TryGetDouble(out var imd) ? Math.Clamp(imd, 0, 1440) : 60.0;
            // Zero label leakage & zero train-serve skew: use shared BuildEvictionFeatures identically in train and serve.
            var feat = BuildEvictionFeatures(ram, idle, _eviction.GetGroupPrior(scrubbedDom));
            if (Volatile.Read(ref _wipeEpoch) == epoch && _eviction.Update(feat, label, scrubbedDom, idle))
            {
                _initiativeGate.RecordObservation();
                UpdateShadowStatusLabels();
                if (_initiativeGate.LabeledCount % 10 == 0) SaveAllModelStates(epoch);
            }
        }
    }

    private object HandleFocusEval(JsonElement? payload)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } p)
            return new { action = "Allow", rationale = (string?)null, rebound_at = (long?)null };
        var url = p.TryGetProperty("url", out var uEl) ? uEl.GetString() ?? "" : "";
        var priorVisits = p.TryGetProperty("prior_visits", out var vEl) && vEl.TryGetInt32(out var pv) ? Math.Max(0, pv) : 0;
        var dec = _focusShield.Evaluate(url, _timeProvider.GetUtcNow().ToUnixTimeSeconds(), priorVisits);
        return new { action = dec.Action.ToString(), rationale = dec.Rationale, rebound_at = dec.ReboundAtUnixSec };
    }

    private object HandleEvictRank(JsonElement? payload)
    {
        // P-RT-2: Hard Shadow-Mode gate — return empty list until calibrated.
        if (IsShadowMode || payload is not { ValueKind: JsonValueKind.Object } p)
            return Array.Empty<object>();
        if (!p.TryGetProperty("tabs", out var tabsEl) || tabsEl.ValueKind != JsonValueKind.Array)
            return Array.Empty<object>();

        var protectedDomains = new List<string>();
        foreach (var rule in _iaStore.ActiveRules())
        {
            if (rule.Primitive == IaPrimitive.Partition && IsAutoDiscardFalse(rule.ValueJson))
                protectedDomains.Add(rule.TargetKey.Trim().ToLowerInvariant().TrimStart('.'));
        }

        var now = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        var repoNames = ActiveRepoRoots
            .Select(r => Path.GetFileName(r.TrimEnd('\\', '/')).ToLowerInvariant())
            .Where(n => n.Length >= 3)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var candidates = new List<TabCandidate>();
        foreach (var el in tabsEl.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var id = el.TryGetProperty("tab_id", out var idEl) && idEl.TryGetInt32(out var iv) ? iv : 0;
            var dom = el.TryGetProperty("domain", out var dEl) ? dEl.GetString() ?? "" : "";
            var title = el.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "" : "";
            var normDom = dom.Trim().ToLowerInvariant();
            if (protectedDomains.Any(pd => normDom == pd || normDom.EndsWith("." + pd, StringComparison.Ordinal)))
                continue;
            var ram = el.TryGetProperty("ram_mb", out var rm) && rm.TryGetDouble(out var rmd) ? rmd : 120.0;
            var idle = el.TryGetProperty("idle_min", out var im) && im.TryGetDouble(out var imd) ? imd : 15.0;
            var active = el.TryGetProperty("is_active", out var ac) && ac.ValueKind == JsonValueKind.True;
            var pinned = el.TryGetProperty("is_pinned", out var pi) && pi.ValueKind == JsonValueKind.True;
            var audio = el.TryGetProperty("is_audible", out var au) && au.ValueKind == JsonValueKind.True;
            var dirty = el.TryGetProperty("has_dirty_form", out var di) && di.ValueKind == JsonValueKind.True;
            var challenge = el.TryGetProperty("is_challenge", out var ch) && ch.ValueKind == JsonValueKind.True;
            var matchesIde = repoNames.Any(rn => normDom.Contains(rn, StringComparison.Ordinal) || title.Contains(rn, StringComparison.OrdinalIgnoreCase));
            var inHotParallel = _multiProject.IsHotParallelDomain(normDom, now);
            candidates.Add(new TabCandidate(
                id, dom, "browser", ram, idle, active, pinned, audio, dirty, challenge, matchesIde,
                BuildEvictionFeatures(ram, idle, _eviction.GetGroupPrior(normDom)),
                InHotParallelThread: inHotParallel));
        }
        return _eviction.RankForEviction(candidates)
            .Where(r => r.Eligible)
            .Select(r => new { tab_id = r.TabId, lhd = r.LhdDensity, p_react = r.PredictedReactivate })
            .ToArray();
    }

    private static bool IsAutoDiscardFalse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("auto_discard", out var prop) &&
                   prop.ValueKind == JsonValueKind.False;
        }
        catch { return false; }
    }

    private object HandleProposalsGet(JsonElement? payload)
    {
        if (IsShadowMode) return Array.Empty<object>();
        var query = payload is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty("query", out var qEl)
            ? qEl.GetString() ?? ""
            : "";
        if (string.IsNullOrWhiteSpace(query)) return Array.Empty<object>();
        var utcNow = _timeProvider.GetUtcNow();
        var day = LocalDayIndex(utcNow);
        var hits = _retriever.Retrieve(_db, query, day, topK: 3, _iaStore)
            .Where(h => h.CanonicalKey.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                        h.CanonicalKey.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (hits.Length == 0) return Array.Empty<object>();
        // Calibrated relevance confidence so rank-#1 RRF hits can clear 0.65 post-shadow while backing off as adaptiveAlpha tightens.
        var confidence = Math.Clamp(
            hits[0].Bm25RankScore * 40.0 + 0.25 * hits[0].FtrlBoost + 0.20 * hits[0].EdgeBoost + (hits[0].Score >= 0.5 ? 0.30 : 0.0),
            0.0, 0.99);
        if (!_initiativeGate.ShouldSurface(confidence, day))
            return Array.Empty<object>();
        return hits.Select(h => new { label = h.Title, url = h.CanonicalKey }).ToArray();
    }

    private void HandleProposalFeedback(JsonElement? payload)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } p || _ring.IsPaused) return;
        var query = p.TryGetProperty("query", out var qEl) ? qEl.GetString() ?? "" : "";
        var url = p.TryGetProperty("url", out var uEl) ? uEl.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(query) ||
            (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
             !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))) return;
        var accepted = p.TryGetProperty("accepted", out var aEl) && aEl.ValueKind == JsonValueKind.True;
        var epoch = Volatile.Read(ref _wipeEpoch);
        var utcNow = _timeProvider.GetUtcNow();
        var now = utcNow.ToUnixTimeSeconds();
        var day = LocalDayIndex(utcNow);
        var tokens = TaskRetriever.Tokenize(query);
        if (tokens.Count > 0 && Volatile.Read(ref _wipeEpoch) == epoch)
        {
            _retriever.Ftrl.Update(TaskRetriever.BuildFeatures(tokens, url), accepted ? 1.0 : 0.0, day);
            _initiativeGate.UpdateCoverage(miscovered: !accepted);
            _initiativeGate.RecordObservation();
            UpdateShadowStatusLabels();
            try
            {
                _db.RecordFriction(new FrictionEvent(
                    0, now, accepted ? FrictionKind.SuggestAccept : FrictionKind.SuggestDismiss,
                    _db.TryGetEntityIdByKey(SecretScrubber.ScrubUrl(url)), null, null, null, null));
            }
            catch { }
            SaveAllModelStates(epoch);
        }
    }

    private void HandleSnapshotIngest(JsonElement? payload)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } p || _ring.IsPaused) return;
        var url = p.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
        var title = p.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
        var anchors = p.TryGetProperty("anchors", out var an) ? an.GetString() : null;
        var excerpt = p.TryGetProperty("excerpt", out var ex) ? ex.GetString() : null;
        var kw = p.TryGetProperty("keywords", out var kEl) && kEl.ValueKind == JsonValueKind.Array
            ? string.Join(",", kEl.EnumerateArray().Take(20).Select(x => x.GetString()).Where(x => !string.IsNullOrEmpty(x)))
            : null;
        var dom = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "";
        _ring.EnqueueScrubbed(_timeProvider.GetUtcNow().ToUnixTimeSeconds(), EntityKind.Url, url, title, dom, "snapshot", SnapshotSource.Dom, anchors, excerpt, kw);
    }

    private byte[] HandleIaSet(string? reqId, JsonElement? payload)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } p) return SerializeError(reqId, "bad_ia_rule");
        var prim = p.TryGetProperty("primitive", out var pr) ? pr.GetString() ?? "" : "";
        var key = p.TryGetProperty("target_key", out var k) ? k.GetString() ?? "" : "";
        var val = p.TryGetProperty("value_json", out var v) ? v.GetString() ?? "{}" : "{}";
        long? rev = p.TryGetProperty("rev", out var rEl) && rEl.TryGetInt64(out var rv) ? rv : null;
        var rule = _iaStore.SetOverride(prim, key, val, rev);
        return SerializePayload("ia_rule", reqId, rule, _ring.IsPaused);
    }

    private byte[] HandleIaDelete(string? reqId, JsonElement? payload)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } p) return SerializeError(reqId, "bad_ia_rule");
        var prim = p.TryGetProperty("primitive", out var pr) ? pr.GetString() ?? "" : "";
        var key = p.TryGetProperty("target_key", out var k) ? k.GetString() ?? "" : "";
        var tombstone = _iaStore.DeleteOverride(prim, key);
        return SerializePayload("ia_tombstone", reqId, tombstone, _ring.IsPaused);
    }

    private void HandleFocusSet(JsonElement? payload)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } p) return;
        if (!p.TryGetProperty("blocklist", out var bl) || bl.ValueKind != JsonValueKind.Array) return;
        var rules = new List<FocusRule>();
        foreach (var el in bl.EnumerateArray().Take(50))
        {
            var dom = el.GetString()?.Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(dom))
                rules.Add(new FocusRule(dom, DefaultEnabled: true, "Focus Shield active"));
        }
        var epoch = Volatile.Read(ref _wipeEpoch);
        _focusShield.SetRules(rules);
        SaveAllModelStates(epoch);
    }

    private long SafeEntityCount()
    {
        try { return _db.EntityCount(); } catch { return 0; }
    }

    private static byte[] SerializeOk(string type, string? reqId, bool paused, string? version = null) =>
        JsonSerializer.SerializeToUtf8Bytes(
            new BridgeMessage(type, reqId, BridgeProtocol.ProtocolVersion, Ok: true, Paused: paused, DeskspaceVersion: version),
            BridgeProtocol.JsonOptions);

    private static byte[] SerializeError(string? reqId, string code) =>
        JsonSerializer.SerializeToUtf8Bytes(
            new BridgeMessage("error", reqId, BridgeProtocol.ProtocolVersion, Ok: false, Error: code),
            BridgeProtocol.JsonOptions);

    private static byte[] SerializePayload(string type, string? reqId, object payload, bool paused)
    {
        var json = JsonSerializer.Serialize(payload);
        using var doc = JsonDocument.Parse(json);
        return JsonSerializer.SerializeToUtf8Bytes(
            new BridgeMessage(type, reqId, Ok: true, Paused: paused, Payload: doc.RootElement.Clone()),
            BridgeProtocol.JsonOptions);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _winCollector?.Dispose(); } catch { }
        var prev = Interlocked.Exchange(ref _enrichCts, null);
        try { prev?.Cancel(); prev?.Dispose(); } catch { }
        try { _ring.Dispose(); } catch { }
        try { SaveAllModelStates(); } catch { }
        try { _db.Dispose(); } catch { }
    }
}
