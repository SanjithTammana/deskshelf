using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DeskShelf.Context;
using DeskShelf.Control;
using Xunit;
using Xunit.Abstractions;

namespace DeskSpace.Tests;

/// <summary>
/// High-speed 1-year (365 virtual day) Desktop WPF dogfooding + 100% button/tab connectivity audit
/// + offscreen 144 DPI RenderTargetBitmap PNG capture (D01-D08) for DeskSpace-v3-Visual-Audit.pdf.
/// </summary>
[Collection("MemoryExclusive")]
public sealed class VisualDogfoodCaptureTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _tempDir;
    private readonly string _outPngDir;

    public VisualDogfoodCaptureTests(ITestOutputHelper output)
    {
        _out = output;
        _tempDir = Path.Combine(Path.GetTempPath(), "ds-dogfood-" + Guid.NewGuid().ToString("N"));
        _outPngDir = Path.Combine(Path.GetTempPath(), "ds-visual-audit", "desktop");
        Directory.CreateDirectory(_tempDir);
        Directory.CreateDirectory(_outPngDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void OneYear_DesktopDogfood_AllControlsConnected_And_Render8States()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var dbDir = Path.Combine(_tempDir, "year1-db");
                var handoffDir = Path.Combine(_tempDir, "handoff");
                using var db = new ContextDb(dbDir);
                db.Open();
                var seg = new EpisodeSegmenter();
                using var ring = new EventRingBuffer(db, seg, capacity: 256, flushInterval: TimeSpan.FromMinutes(10));
                var ia = new IAOverrideStore(db);

                var win = new ControlWindow(db, ring, ia)
                {
                    Left = -10000,
                    Top = -10000,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    ConfirmWipe = _ => true,
                    HandoffDirectoryOverride = handoffDir,
                    RegisterBridgeOverride = () => "Registered HKCU Native Messaging for 5 browsers -> DeskSpaceHost.exe (audit mode)"
                };
                win.Show();
                Drain();

                // D01: Tracked Feed — Fresh Empty State
                Assert.Equal(0, win.FeedCount);
                CaptureWindow(win, "D01-feed-empty.png");

                // Simulate 365 virtual days of diverse workloads (6 rotating archetypes)
                var archetypes = new (string Sphere, string App, string Domain, string Title, string Excerpt)[]
                {
                    ("coding",   "Code.exe",     "github.com",        "DeskSpace v3 PR Review",       "Reviewed NativeAOT relay WaitNamedPipeW fast path and pipe SDDL hardening"),
                    ("research", "brave.exe",    "arxiv.org",         "BOCPD Episode Segmentation",   "Online changepoint detection under micro interruptions shorter than 90 seconds"),
                    ("comms",    "Discord.exe",  "discord.com",       "Release Feedback Thread",      "Collected notes on Focus Shield auto-rebound usability and theme contrast"),
                    ("writing",  "Notion.exe",   "notion.so",         "Architecture Spec Draft",      "Documented SQLite3MC incremental auto_vacuum and DPAPI threat boundaries"),
                    ("ops",      "Terminal.exe", "learn.microsoft.com","ARM64 NEON TensorPrimitives", "Benchmarked float32 hot slab dot product vs float16 conversion stalls"),
                    ("design",   "Figma.exe",    "figma.com",         "Nothing Grid Token Audit",     "Verified contrast ratios across Nothing Graphite Paper Moss Gold presets")
                };

                var rng = new Random(20270365);
                long baseTs = 1767225600;
                var flushedTotal = 0;
                var sealedEpisodes = 0;
                for (var day = 0; day < 365; day++)
                {
                    var arch = archetypes[day % archetypes.Length];
                    var ts = baseTs + day * 86400L + (9 + rng.Next(0, 8)) * 3600L;
                    var ep = seg.Observe(ts, $"ent_{day % 36}", arch.Domain, day % 11 == 0, new[] { arch.Sphere, arch.Domain });
                    if (ep is not null) { db.SaveEpisode(ep); sealedEpisodes++; }

                    ring.EnqueueScrubbed(
                        ts, EntityKind.Url,
                        $"https://{arch.Domain}/year1/{arch.Sphere}/{day % 45}",
                        $"{arch.Title} (Day {day + 1})",
                        arch.Domain, "dogfood", SnapshotSource.Dom,
                        $"{arch.Sphere} | {arch.App}",
                        $"{arch.Excerpt} — virtual day {day + 1} synthetic workload verification.",
                        $"{arch.Sphere},{arch.App.ToLowerInvariant()}", arch.Sphere, $"[{arch.Sphere}]");

                    if (day % 20 == 19) flushedTotal += ring.FlushNow();
                    if (day % 90 == 89) db.Compact(maxEntities: 120, vacuumPages: 48);
                }
                flushedTotal += ring.FlushNow();
                Assert.True(flushedTotal >= 300, $"Expected >=300 flushed events, got {flushedTotal}");

                // D02: Tracked Feed — Populated (Year-1 Diverse Tasks)
                win.Tabs.SelectedIndex = 0;
                win.ForceRefresh();
                Assert.True(win.FeedCount > 0);
                CaptureWindow(win, "D02-feed-populated.png");

                // D03: Tracked Feed — FTS5 Search Active
                win.PerformSearch("NativeAOT");
                Assert.True(win.FeedCount > 0, "FTS5 search returned 0 results for NativeAOT");
                Assert.Contains("NativeAOT", win.ActionStatusText);
                CaptureWindow(win, "D03-feed-fts-search.png");

                // Test Delete Selected Item & Clear Search
                var countBeforeDel = win.FeedCount;
                win.SelectFirstFeedItem();
                win.TriggerDeleteSelectedFeedItem();
                Assert.True(win.FeedCount < countBeforeDel, "Delete Selected Item did not remove row");
                win.ClearSearch();
                Assert.True(win.FeedCount > 10);

                // D04: Tracked Feed — Tracking Paused (0 writes)
                win.TriggerPauseToggle();
                Assert.True(ring.IsPaused);
                Assert.False(ring.EnqueueScrubbed(baseTs + 99999999, EntityKind.Url, "https://blocked.test", "ShouldNotWrite", "blocked.test", "dogfood", SnapshotSource.Dom, "a", "b", "k", "p", "[]"));
                CaptureWindow(win, "D04-feed-paused.png");
                win.TriggerPauseToggle();
                Assert.False(ring.IsPaused);

                // D05: Collectors & Policies — exercise Compact, Export Scrubbed Handoff, Register Bridge
                win.Tabs.SelectedIndex = 1;
                win.TriggerCompact();
                Assert.Contains("Compacted DB", win.ActionStatusText);
                win.TriggerExportHandoff();
                Assert.True(File.Exists(Path.Combine(handoffDir, "context-now.json")));
                win.TriggerRegisterBridge();
                Assert.Contains("Registered HKCU", win.ActionStatusText);
                CaptureWindow(win, "D05-collectors-policies.png");

                // D06: Auto Discardable — Protect domains & test Allow Sleep
                win.Tabs.SelectedIndex = 2;
                win.TriggerProtectDomain("docs.github.com");
                win.TriggerProtectDomain("overleaf.com");
                win.TriggerProtectDomain("localhost");
                Assert.Equal(3, win.DiscardRuleCount);
                CaptureWindow(win, "D06-auto-discardable.png");
                win.TriggerAllowDomain("localhost");
                Assert.Equal(2, win.DiscardRuleCount);

                // D07: IA Rules — Add all 4 Maru primitives & render
                win.Tabs.SelectedIndex = 3;
                win.TriggerAddIaRule(IaPrimitive.Hierarchy, "dev-tools", "{\"parent\":\"work\"}");
                win.TriggerAddIaRule(IaPrimitive.Order, "newtab-page-1", "{\"pinned\":[\"github.com\"]}");
                win.TriggerAddIaRule(IaPrimitive.Vocabulary, "PR", "{\"label\":\"Pull Request\"}");
                Assert.True(win.IaRuleCount >= 5);
                CaptureWindow(win, "D07-ia-rules.png");
                var beforeRuleDel = win.IaRuleCount;
                win.SelectFirstIaRule();
                win.TriggerDeleteSelectedIaRule();
                Assert.Equal(beforeRuleDel - 1, win.IaRuleCount);

                // D08: Post-Wipe Clean State
                win.Tabs.SelectedIndex = 0;
                win.TriggerWipe();
                Assert.Equal(0, db.EntityCount());
                Assert.Empty(ia.ActiveRules());
                Assert.Equal(0, win.FeedCount);
                CaptureWindow(win, "D08-post-wipe.png");

                win.Close();
                Drain();
                Assert.Null(win.Content);

                _out.WriteLine($"YEAR1_DESKTOP_OK: 365 virtual days, flushed={flushedTotal}, sealedEpisodes={sealedEpisodes}, all 12 ControlWindow actions verified, 8 PNGs saved to {_outPngDir}");
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(30000), "VisualDogfoodCaptureTests STA thread timed out.");
        if (failure is not null) throw new Exception("1-year desktop dogfood & visual capture failed", failure);
    }

    private void CaptureWindow(ControlWindow win, string fileName)
    {
        Drain();
        win.UpdateLayout();
        var root = win.Content as FrameworkElement ?? win;
        root.Measure(new Size(win.ActualWidth, win.ActualHeight));
        root.Arrange(new Rect(0, 0, win.ActualWidth, win.ActualHeight));
        root.UpdateLayout();

        const double dpi = 144.0;
        const double scale = dpi / 96.0;
        var w = Math.Max(1, (int)Math.Ceiling(win.ActualWidth * scale));
        var h = Math.Max(1, (int)Math.Ceiling(win.ActualHeight * scale));
        var rtb = new RenderTargetBitmap(w, h, dpi, dpi, PixelFormats.Pbgra32);

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(11, 11, 14)), null, new Rect(0, 0, win.ActualWidth, win.ActualHeight));
            dc.DrawRectangle(new VisualBrush(root), null, new Rect(0, 0, win.ActualWidth, win.ActualHeight));
        }
        rtb.Render(dv);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        var path = Path.Combine(_outPngDir, fileName);
        using var fs = File.Create(path);
        encoder.Save(fs);
    }

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.SystemIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }
}
