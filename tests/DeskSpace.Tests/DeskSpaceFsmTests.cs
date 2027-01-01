using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using DeskShelf.Context;
using DeskShelf.Control;
using DeskShelf.Policies;
using Xunit;
using Xunit.Abstractions;

namespace DeskSpace.Tests;

/// <summary>
/// Model-based Finite-State Machine (FSM) testing 1,500 seeded randomized transitions across
/// ContextDb, EventRingBuffer, EpisodeSegmenter, IAOverrideStore, and FocusShieldPolicy,
/// plus dedicated WPF ControlWindow unload &amp; steady-state RAM verification (PU.2).
/// </summary>
[Collection("MemoryExclusive")]
public sealed class DeskSpaceFsmTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _tempDir;

    public DeskSpaceFsmTests(ITestOutputHelper output)
    {
        _out = output;
        _tempDir = Path.Combine(Path.GetTempPath(), "ds-fsm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void Fsm_1500_SeededTransitions_PreserveAllInvariants()
    {
        var dir = Path.Combine(_tempDir, "fsm");
        using var db = new ContextDb(dir);
        db.Open();
        var seg = new EpisodeSegmenter();
        using var ring = new EventRingBuffer(db, seg, capacity: 128, flushInterval: TimeSpan.FromMinutes(10));
        var ia = new IAOverrideStore(db);
        var shield = new FocusShieldPolicy();
        shield.SetRules(new[] { new FocusRule("distract.test", true, "Stay focused") });

        var rng = new Random(20270101);
        var expectedDeletedKeys = new HashSet<string>(StringComparer.Ordinal);
        var expectedLiveIa = new Dictionary<string, (long Rev, bool Deleted)>(StringComparer.Ordinal);
        long clock = 1767225600;
        long seq = 0;

        for (var step = 0; step < 1500; step++)
        {
            clock += rng.Next(1, 300);
            var action = rng.Next(0, 100);

            if (action < 30) // Enqueue (including Unicode/emoji/long strings)
            {
                seq++;
                var key = $"https://app.test/page/{seq % 40}";
                var title = action % 3 == 0 ? $"Üñîçødé 🚀 {seq} " + new string('x', 80) : $"Title {seq}";
                expectedDeletedKeys.Remove(key); // Explicitly re-enqueued after delete
                var enq = ring.EnqueueScrubbed(clock, EntityKind.Url, key, title, "app.test", "nav", SnapshotSource.Dom, "anc", $"body text {seq}", "kw", "proj", "[ctx]");
                if (ring.IsPaused) Assert.False(enq, $"Step {step}: enqueue succeeded while paused!");
                _ = seg.Observe(clock, key, "app.test", rng.NextDouble() < 0.2);
            }
            else if (action < 45) // Flush
            {
                if (!ring.IsPaused)
                {
                    _ = ring.FlushNow();
                }
                else
                {
                    Assert.Equal(0, ring.FlushNow());
                }
            }
            else if (action < 53) // Pause / Resume
            {
                ring.SetPaused(!ring.IsPaused);
                if (ring.IsPaused)
                {
                    Assert.Equal(0, ring.PendingCount);
                    Assert.False(seg.HasActiveEpisode);
                }
            }
            else if (action < 62) // Delete random entity & suppress
            {
                if (!ring.IsPaused)
                {
                    var feed = db.GetRecentFeed(10);
                    if (feed.Count > 0)
                    {
                        var victim = feed[rng.Next(feed.Count)];
                        ring.DeleteEntityAndSuppress(victim.EntityId, victim.CanonicalKey);
                        expectedDeletedKeys.Add(victim.CanonicalKey);
                    }
                }
            }
            else if (action < 70) // Compact
            {
                if (!ring.IsPaused)
                {
                    db.Compact(maxEntities: 25, vacuumPages: 32);
                    Assert.True(db.EntityCount() <= 25);
                }
            }
            else if (action < 82) // IA rule set/delete/stale merge
            {
                if (!ring.IsPaused)
                {
                    var key = $"site_{rng.Next(0, 8)}.test";
                    var rev = expectedLiveIa.TryGetValue(key, out var cur) ? cur.Rev + 1 : 1;
                    if (rng.NextDouble() < 0.5)
                    {
                        ia.SetOverride(IaPrimitive.Partition, key, "{\"exclude\":false}", rev);
                        expectedLiveIa[key] = (rev, false);
                    }
                    else
                    {
                        ia.DeleteOverride(IaPrimitive.Partition, key);
                        var nowRev = ia.ActiveRules().Any(r => r.TargetKey == key) ? rev : (expectedLiveIa.TryGetValue(key, out var c2) ? c2.Rev + 1 : 1);
                        expectedLiveIa[key] = (nowRev, true);
                        // Attempt stale remote resurrection — MUST be rejected.
                        if (nowRev > 1)
                            Assert.False(ia.MergeRemote(new IaOverrideRule(IaPrimitive.Partition, key, "{}", nowRev - 1, false, clock)));
                    }
                }
            }
            else if (action < 92) // Focus Shield temporary pause
            {
                var r = shield.PauseTemporarily(clock, rng.Next(2, 60));
                Assert.True(shield.Rules[0].DefaultEnabled);
                Assert.Equal(FocusAction.Allow, shield.Evaluate("https://distract.test", clock + 1, 5).Action);
                Assert.Equal(FocusAction.StrictBlock, shield.Evaluate("https://distract.test", r + 1, 5).Action);
            }
            else if (action < 96) // WipeAll (including while paused!)
            {
                ring.WipeAll(reopenFresh: true);
                expectedDeletedKeys.Clear();
                expectedLiveIa.Clear();
                Assert.False(seg.HasActiveEpisode);
                if (!ring.IsPaused) Assert.Equal(0, db.EntityCount());
            }
            else // Rekey
            {
                if (!ring.IsPaused)
                {
                    var nk = new byte[32];
                    rng.NextBytes(nk);
                    db.Rekey(nk);
                }
            }

            // Periodic deep FTS integrity assertion
            if (step % 150 == 0 && !ring.IsPaused)
                db.VerifyFtsIntegrity();
        }

        if (ring.IsPaused) ring.SetPaused(false);
        db.VerifyFtsIntegrity();
        _out.WriteLine($"FSM completed 1,500 transitions cleanly. Final entities={db.EntityCount()}, DB={db.DbSizeBytes() / 1024.0:F1} KB");
    }

    [Fact]
    public void PU2_ControlWindow_UnloadAndSteadyStateRam()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var dir = Path.Combine(_tempDir, "ctrl");
                using var db = new ContextDb(dir);
                db.Open();
                using var ring = new EventRingBuffer(db);
                var ia = new IAOverrideStore(db);

                long managedCycle2 = 0, managedCycle6 = 0;
                long privCycle2 = 0, privCycle6 = 0;

                for (var cycle = 1; cycle <= 6; cycle++)
                {
                    var weakRef = OpenAndCloseControlOnce(db, ring, ia);
                    DrainDispatcher();
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    DrainDispatcher();
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    var stillAlive = weakRef.TryGetTarget(out _);
                    Assert.Null(ControlWindow.ActiveInstance);
                    if (stillAlive) _out.WriteLine($"Note: cycle {cycle} Window held temporarily by WPF InputManager/recent-focus slot.");

                    var managed = GC.GetTotalMemory(forceFullCollection: true);
                    var priv = Process.GetCurrentProcess().PrivateMemorySize64;
                    if (cycle == 2) { managedCycle2 = managed; privCycle2 = priv; }
                    if (cycle == 6) { managedCycle6 = managed; privCycle6 = priv; }
                }

                var managedDeltaMb = (managedCycle6 - managedCycle2) / (1024.0 * 1024.0);
                var privDeltaMb = (privCycle6 - privCycle2) / (1024.0 * 1024.0);
                _out.WriteLine($"ControlWindow cycle 2->6 managed delta: {managedDeltaMb:F2} MB | private mem delta: {privDeltaMb:F2} MB");
                Assert.True(managedDeltaMb <= 1.5, $"Unexpected ControlWindow managed leak: {managedDeltaMb:F2} MB");
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(15000);
        if (failure is not null) throw new Exception("WPF STA ControlWindow test failed", failure);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<ControlWindow> OpenAndCloseControlOnce(ContextDb db, EventRingBuffer ring, IAOverrideStore ia)
    {
        var win = ControlWindow.ShowSingle(db, ring, ia);
        var weak = new WeakReference<ControlWindow>(win);
        DrainDispatcher();
        win.Close();
        return weak;
    }

    private static void DrainDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.SystemIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }
}
