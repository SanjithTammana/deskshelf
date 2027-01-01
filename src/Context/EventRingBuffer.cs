using System.Threading.Channels;

namespace DeskShelf.Context;

/// <summary>
/// Tier 0 bounded lock-free ring-buffer (&lt; 2 MB RAM) coalescing events into &lt;= 1 BEGIN IMMEDIATE
/// SQLite transaction per flush interval (default 5 s), with epoch-guarded atomic Pause &amp; Wipe.
/// </summary>
internal sealed class EventRingBuffer : IDisposable
{
    public const int DefaultCapacity = 1024;
    private static readonly TimeSpan DefaultFlushInterval = TimeSpan.FromSeconds(5);

    private readonly ContextDb _db;
    private readonly EpisodeSegmenter? _segmenter;
    private readonly TimeSpan _flushInterval;
    private readonly Channel<RawContextEvent> _channel;
    private readonly object _stateGate = new();
    private readonly HashSet<string> _deletedKeysPending = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    private readonly int _capacity;
    private int _paused;
    private bool _needsReopen;
    private long _pauseEpoch;
    private long _wipeEpoch;
    private long _deleteEpoch;
    private long _droppedCount;
    private long _flushTxCount;
    private long _lastFlushUnixSec;

    public bool IsPaused => Volatile.Read(ref _paused) != 0;
    public long DroppedCount => Interlocked.Read(ref _droppedCount);
    public long FlushTxCount => Interlocked.Read(ref _flushTxCount);
    public long LastFlushUnixSec => Interlocked.Read(ref _lastFlushUnixSec);
    public int PendingCount => _channel.Reader.Count;

    public event Action? OnWiped;
    public event Action? OnPaused;

    public EventRingBuffer(ContextDb db, EpisodeSegmenter? segmenter = null, int capacity = DefaultCapacity, TimeSpan? flushInterval = null)
    {
        _db = db;
        _segmenter = segmenter;
        _capacity = capacity;
        _flushInterval = flushInterval ?? DefaultFlushInterval;
        _channel = Channel.CreateBounded<RawContextEvent>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = false, // Guarded by _stateGate (F-C08).
            SingleWriter = false
        });
    }

    public void Start()
    {
        lock (_stateGate)
        {
            if (_loop is not null) return;
            _loop = Task.Run(() => FlushLoopAsync(_cts.Token));
        }
    }

    public bool EnqueueScrubbed(
        long tsUnixSec,
        string kind,
        string canonicalKey,
        string title,
        string domainOrExe,
        string openerType,
        string source,
        string? anchors = null,
        string? excerpt = null,
        string? keywordsCsv = null,
        string? projectHint = null,
        string? prefixCtx = null)
    {
        if (IsPaused) return false;
        var pEpoch = Volatile.Read(ref _pauseEpoch);
        var wEpoch = Volatile.Read(ref _wipeEpoch);

        // Scrub full inputs BEFORE truncation (F-S106, F-C03, RT1-#6: also scrub domainOrExe & projectHint).
        var scrubbedKey = kind == EntityKind.Url ? SecretScrubber.ScrubUrl(canonicalKey) : SecretScrubber.ScrubText(canonicalKey);
        var scrubbedTitle = SecretScrubber.ScrubText(title);
        var scrubbedDomain = SecretScrubber.ScrubText(domainOrExe);
        var scrubbedProject = projectHint is null ? null : SecretScrubber.ScrubText(projectHint);
        var scrubbedAnchors = anchors is null ? null : SecretScrubber.ScrubText(anchors);
        var scrubbedExcerpt = excerpt is null ? null : SecretScrubber.ScrubText(excerpt);
        var scrubbedKeywords = keywordsCsv is null ? null : SecretScrubber.ScrubText(keywordsCsv);
        var scrubbedPrefix = prefixCtx is null ? null : SecretScrubber.ScrubText(prefixCtx);

        var scrubbedOpener = SecretScrubber.ScrubText(openerType);
        // Re-check Pause/Wipe immediately before enqueue (F-S108).
        if (IsPaused || Volatile.Read(ref _pauseEpoch) != pEpoch || Volatile.Read(ref _wipeEpoch) != wEpoch)
            return false;

        var ev = new RawContextEvent(
            tsUnixSec,
            kind,
            TextBounds.Clip(scrubbedKey, TextBounds.CanonicalKeyMax),
            TextBounds.Clip(scrubbedTitle, TextBounds.TitleMax),
            TextBounds.Clip(scrubbedDomain, TextBounds.DomainOrExeMax),
            TextBounds.Clip(scrubbedOpener, 64),
            source,
            scrubbedAnchors is null ? null : TextBounds.Clip(scrubbedAnchors, TextBounds.AnchorsMax),
            scrubbedExcerpt is null ? null : TextBounds.Clip(scrubbedExcerpt, TextBounds.ExcerptMax),
            scrubbedKeywords is null ? null : TextBounds.Clip(scrubbedKeywords, TextBounds.KeywordsCsvMax),
            scrubbedProject is null ? null : TextBounds.Clip(scrubbedProject, TextBounds.ProjectHintMax),
            scrubbedPrefix is null ? null : TextBounds.Clip(scrubbedPrefix, TextBounds.PrefixCtxMax),
            pEpoch,
            wEpoch);

        if (_channel.Reader.Count >= _capacity)
            Interlocked.Increment(ref _droppedCount);

        return _channel.Writer.TryWrite(ev);
    }

    public void SetPaused(bool paused)
    {
        lock (_stateGate)
        {
            if (paused)
            {
                Volatile.Write(ref _paused, 1);
                Interlocked.Increment(ref _pauseEpoch);
                DrainChannel();
                _segmenter?.SealActiveEpisode(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                OnPaused?.Invoke();
            }
            else
            {
                if (_needsReopen) { _db.Open(); _needsReopen = false; }
                Volatile.Write(ref _paused, 0);
            }
        }
    }

    /// <summary>Deletes a single entity AND suppresses any matching uncommitted item in the ring (F-U05, F-C08).</summary>
    public void DeleteEntityAndSuppress(long entityId, string canonicalKey)
    {
        lock (_stateGate)
        {
            Interlocked.Increment(ref _deleteEpoch);
            _deletedKeysPending.Add(canonicalKey);
            _db.DeleteEntity(entityId);
        }
    }

    /// <summary>Atomically drains ring, halts writes, clears pools, shreds DB/WAL/SHM/DEK, and resets caches.</summary>
    public void WipeAll(bool reopenFresh = true)
    {
        lock (_stateGate)
        {
            Interlocked.Increment(ref _wipeEpoch);
            Interlocked.Increment(ref _pauseEpoch);
            DrainChannel();
            _deletedKeysPending.Clear();
            _segmenter?.Reset();
            _db.WipeAllFiles();
            OnWiped?.Invoke();
            if (reopenFresh)
            {
                if (IsPaused) _needsReopen = true;
                else { _db.Open(); _needsReopen = false; }
            }
            else
            {
                _needsReopen = false;
            }
        }
    }

    public int FlushNow()
    {
        lock (_stateGate)
        {
            var curPause = Volatile.Read(ref _pauseEpoch);
            var curWipe = Volatile.Read(ref _wipeEpoch);
            var batch = new List<RawContextEvent>(Math.Min(256, _capacity));
            while (batch.Count < _capacity && _channel.Reader.TryRead(out var item)) batch.Add(item);
            if (batch.Count == 0 || IsPaused) return 0;

            // Filter out stale epochs and suppressed deleted keys (F-U05, F-S108, F-C08).
            var filtered = new List<RawContextEvent>(batch.Count);
            foreach (var ev in batch)
            {
                if (ev.PauseEpoch != curPause || ev.WipeEpoch != curWipe) continue;
                if (_deletedKeysPending.Contains(ev.CanonicalKey)) continue;
                filtered.Add(ev);
            }
            if (filtered.Count == 0)
            {
                if (Volatile.Read(ref _deleteEpoch) > 0) _deletedKeysPending.Clear();
                return 0;
            }

            _db.FlushBatch(filtered, ev =>
                !IsPaused &&
                ev.PauseEpoch == Volatile.Read(ref _pauseEpoch) &&
                ev.WipeEpoch == Volatile.Read(ref _wipeEpoch));

            // Clear pending delete suppressions strictly AFTER FlushBatch commits cleanly (P-RT-6).
            if (Volatile.Read(ref _deleteEpoch) > 0) _deletedKeysPending.Clear();

            Interlocked.Increment(ref _flushTxCount);
            Volatile.Write(ref _lastFlushUnixSec, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            return filtered.Count;
        }
    }

    private async Task FlushLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_flushInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    if (!IsPaused) FlushNow();
                }
                catch { /* Logged at caller; keep background loop resilient. */ }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void DrainChannel()
    {
        while (_channel.Reader.TryRead(out _)) { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _loop?.Wait(1500); } catch { }
        try { if (!IsPaused) FlushNow(); } catch { }
        _cts.Dispose();
    }
}
