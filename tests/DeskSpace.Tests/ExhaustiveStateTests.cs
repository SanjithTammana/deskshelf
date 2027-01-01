using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Security.Principal;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DeskShelf.Bridge;
using DeskShelf.Collectors;
using DeskShelf.Context;
using DeskShelf.Control;
using DeskShelf.LocalAi;
using DeskShelf.Policies;
using Xunit;
using Xunit.Abstractions;

namespace DeskSpace.Tests;

/// <summary>
/// Exhaustive DeskSpace desktop state-transition matrix (Workstream B1):
/// - Data/Lifecycle: Active &lt;-&gt; Paused, Wipe active/paused, Rekey, DeleteItem queued/flushed, Compact 0/1/5k, corrupt files
/// - Bridge/IPC: 1/3/16 concurrent + 17th ERROR_PIPE_BUSY survival, pipe-squat, len=0, len=256KiB+1, mid-frame EOF, bad JSON/UTF-8
/// - Clock/Power: +8h sleep/wake jump, -3600s backwards clock skew, AC &lt;-&gt; Battery AiWorkerGate
/// - ControlWindow: all 4 tabs navigation, ShowSingle re-focus, 6-cycle unload &amp; steady RAM
/// - Hostile inputs: 100 KB titles, RTL/emoji/combining Unicode, NaN/Inf features, UNC/junction .git
/// </summary>
[Collection("MemoryExclusive")]
public sealed class ExhaustiveStateTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _tempDir;

    public ExhaustiveStateTests(ITestOutputHelper output)
    {
        _out = output;
        _tempDir = Path.Combine(Path.GetTempPath(), "ds-exh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void Lifecycle_PauseResume_WipeFromActiveAndPaused_Rekey_DeleteQueuedAndFlushed_Compact()
    {
        var dir = Path.Combine(_tempDir, "lifecycle");
        using var db = new ContextDb(dir);
        db.Open();
        var seg = new EpisodeSegmenter();
        using var ring = new EventRingBuffer(db, seg, capacity: 256, flushInterval: TimeSpan.FromMinutes(10));

        // Compact on empty (0 rows)
        db.Compact(maxEntities: 100, vacuumPages: 32);
        Assert.Equal(0, db.EntityCount());

        // Single row compact (1 row)
        Assert.True(ring.EnqueueScrubbed(1000, EntityKind.Url, "https://one.test", "One", "one.test", "nav", SnapshotSource.Dom, "a", "alpha beta gamma", "alpha", "proj", "[]"));
        Assert.Equal(1, ring.FlushNow());
        db.Compact(maxEntities: 100, vacuumPages: 32);
        Assert.Equal(1, db.EntityCount());

        // Delete queued (unflushed) item — must not materialize on flush
        Assert.True(ring.EnqueueScrubbed(1010, EntityKind.Url, "https://queued.test", "Queued", "queued.test", "nav", SnapshotSource.Dom, "a", "queued secret body", "queued", "proj", "[]"));
        ring.DeleteEntityAndSuppress(999999, "https://queued.test");
        ring.FlushNow();
        Assert.DoesNotContain(db.GetRecentFeed(50), f => f.CanonicalKey == "https://queued.test");

        // Delete flushed item — must vanish from both entity table and FTS5
        var one = db.GetRecentFeed(10).Single(f => f.CanonicalKey == "https://one.test");
        ring.DeleteEntityAndSuppress(one.EntityId, one.CanonicalKey);
        Assert.Empty(db.SearchFts("alpha"));
        db.VerifyFtsIntegrity();

        // Active -> Paused -> Active
        ring.SetPaused(true);
        Assert.False(ring.EnqueueScrubbed(1020, EntityKind.Url, "https://paused.test", "Paused", "paused.test", "nav", SnapshotSource.Dom, "a", "body", "k", "p", "[]"));
        Assert.Equal(0, ring.PendingCount);
        Assert.Equal(0, ring.FlushNow());

        // Wipe while PAUSED must succeed without throwing and clear state
        ring.WipeAll(reopenFresh: true);
        Assert.False(seg.HasActiveEpisode);
        Assert.True(ring.IsPaused);

        // Resume, insert batch, Rekey, verify old key fails & new key reads
        ring.SetPaused(false);
        var oldDek = File.ReadAllBytes(db.DekPath);
        Assert.True(ring.EnqueueScrubbed(2000, EntityKind.Url, "https://rekey.test", "RekeyItem", "rekey.test", "nav", SnapshotSource.Dom, "a", "rekey unique token xyzzy", "xyzzy", "proj", "[]"));
        Assert.Equal(1, ring.FlushNow());

        var newKey = new byte[32];
        new Random(77).NextBytes(newKey);
        db.Rekey(newKey);
        Assert.False(File.Exists(db.DekPath + ".rekey"));
        Assert.Single(db.SearchFts("xyzzy"));

        // Verify wrong raw key cannot open DB
        var wrongDek = new byte[32];
        new Random(88).NextBytes(wrongDek);
        Assert.ThrowsAny<Exception>(() =>
        {
            using var checkDb = new ContextDb(dir);
            checkDb.OpenWithRawKey(wrongDek);
        });
        using (var reopened = new ContextDb(dir))
        {
            reopened.Open();
            Assert.Single(reopened.SearchFts("xyzzy"));
        }

        // Wipe while ACTIVE clears rows + FTS5
        ring.WipeAll(reopenFresh: true);
        Assert.Equal(0, db.EntityCount());
        Assert.Empty(db.SearchFts("xyzzy"));
        db.VerifyFtsIntegrity();

        // Compact 5,000 rows bounded cleanly
        for (var i = 0; i < 5000; i++)
        {
            db.UpsertEvent(new RawContextEvent(
                3000 + i, EntityKind.Url, $"https://bulk.test/{i}", $"Bulk {i}", "bulk.test", "nav",
                SnapshotSource.Dom, "anc", $"excerpt payload item {i}", "bulk", "proj", "[]", 0, 0));
        }
        db.Compact(maxEntities: 250, vacuumPages: 128);
        db.VerifyFtsIntegrity();
        Assert.True(db.EntityCount() <= 250);
        _out.WriteLine($"Lifecycle matrix passed (5k->compacted {db.EntityCount()} entities, oldDek={oldDek.Length}B)");
    }

    [Fact]
    public void CorruptFiles_Dek_StorageJson_RecentProjectsXml_FailSafely()
    {
        // Corrupt dek.bin fails closed without overwriting user data with random plaintext
        var corruptDir = Path.Combine(_tempDir, "corrupt-dek");
        Directory.CreateDirectory(corruptDir);
        File.WriteAllBytes(Path.Combine(corruptDir, "dek.bin"), new byte[] { 1, 2, 3, 4, 5 });
        using (var db = new ContextDb(corruptDir))
        {
            Assert.ThrowsAny<Exception>(() => db.Open());
        }

        // Corrupt/truncated storage.json returns empty list cleanly
        var codeDir = Path.Combine(_tempDir, "vscode");
        var storagePath = Path.Combine(codeDir, "User", "globalStorage", "storage.json");
        Directory.CreateDirectory(Path.GetDirectoryName(storagePath)!);
        File.WriteAllText(storagePath, "{\"windowsState\": {\"lastActiveWindow\": {");
        Assert.Empty(IdeStateAdapter.ReadVsCodeWorkspaces(codeDir));

        // Corrupt recentProjects.xml returns empty list cleanly
        var jbXml = Path.Combine(_tempDir, "recentProjects.xml");
        File.WriteAllText(jbXml, "<application><component name=\"RecentProjectsManager\"><broken");
        Assert.Empty(IdeStateAdapter.ReadJetBrainsProjects(jbXml));

        // Empty/garbage JSON theme or zero-length/corrupt frame in BridgeProtocol
        Assert.Throws<InvalidDataException>(() =>
            BridgeProtocol.ReadFrameAsync(new MemoryStream(new byte[] { 0, 0, 0, 0 }), BridgeProtocol.MaxAppFrameBytes, CancellationToken.None).GetAwaiter().GetResult());
    }

    [Fact]
    public async Task BridgeIpc_Concurrency_1_3_16_Burst_Squat_Framing_And_MalformedPayloads()
    {
        var pipeName = "DeskSpace.ExhIpc." + Guid.NewGuid().ToString("N");
        var selfExe = Environment.ProcessPath!;
        var served = 0;

        using var server = new PipeServer(pipeName, new[] { selfExe }, (req, _) =>
        {
            Interlocked.Increment(ref served);
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(req);
                var okResp = "{\"type\":\"ack\",\"ok\":true}"u8.ToArray();
                return Task.FromResult(okResp);
            }
            catch
            {
                return Task.FromResult("{\"type\":\"error\",\"ok\":false,\"error\":\"bad_json\"}"u8.ToArray());
            }
        });
        server.Start();

        // Squatting second server with FILE_FLAG_FIRST_PIPE_INSTANCE must throw UnauthorizedAccessException
        using (var squatter = new PipeServer(pipeName, new[] { selfExe }, (req, _) => Task.FromResult(req)))
        {
            Assert.Throws<UnauthorizedAccessException>(() => squatter.CreateInstance(isFirstInstance: true));
        }

        // Helper for one valid IPC ping
        async Task<string> SendOneAsync(byte[] payload)
        {
            using var c = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
            await c.ConnectAsync(2000);
            await BridgeProtocol.WriteFrameAsync(c, payload, BridgeProtocol.MaxAppFrameBytes, CancellationToken.None);
            var resp = await BridgeProtocol.ReadFrameAsync(c, BridgeProtocol.MaxHostToBrowserBytes, CancellationToken.None);
            return resp is null ? "" : Encoding.UTF8.GetString(resp);
        }

        // 1 client
        Assert.Contains("\"ok\":true", await SendOneAsync("{\"type\":\"hello\"}"u8.ToArray()));
        // 3 concurrent clients
        var r3 = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => SendOneAsync("{\"type\":\"hello\"}"u8.ToArray())));
        Assert.All(r3, r => Assert.Contains("\"ok\":true", r));
        // 16 concurrent clients holding connections briefly + 17th burst
        var heldClients = new List<NamedPipeClientStream>();
        try
        {
            for (var i = 0; i < 16; i++)
            {
                var c = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
                await c.ConnectAsync(1000);
                heldClients.Add(c);
            }
            Assert.Equal(16, heldClients.Count);
            // 17th connection must fail with TimeoutException or IOException without killing the server
            using var c17 = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
            await Assert.ThrowsAnyAsync<Exception>(() => c17.ConnectAsync(250));
        }
        finally
        {
            foreach (var c in heldClients) c.Dispose();
        }
        await Task.Delay(120);
        // Server must remain alive & healthy after saturation burst
        Assert.Contains("\"ok\":true", await SendOneAsync("{\"type\":\"hello\"}"u8.ToArray()));

        // Malformed UTF-8 / invalid JSON gets clean error response
        var badJson = await SendOneAsync(new byte[] { 0xFF, 0xFE, 0x7B });
        Assert.Contains("bad_json", badJson);
        Assert.True(served >= 6, $"Expected >= 6 served IPC requests, got {served}");

        // Pre-alloc rejection of oversized frame (len = MaxAppFrameBytes + 1)
        var hdr = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(hdr, BridgeProtocol.MaxAppFrameBytes + 1u);
        Assert.Throws<InvalidDataException>(() =>
            BridgeProtocol.ReadFrameAsync(new MemoryStream(hdr), BridgeProtocol.MaxAppFrameBytes, CancellationToken.None).GetAwaiter().GetResult());

        // Mid-frame EOF throws EndOfStreamException
        var truncated = new byte[] { 10, 0, 0, 0, (byte)'a', (byte)'b' };
        Assert.Throws<EndOfStreamException>(() =>
            BridgeProtocol.ReadFrameAsync(new MemoryStream(truncated), BridgeProtocol.MaxAppFrameBytes, CancellationToken.None).GetAwaiter().GetResult());

        _out.WriteLine($"Bridge IPC matrix passed (served={served} requests, 16-client saturation survived)");
    }

    [Fact]
    public void ClockSkew_SleepWake_And_PowerTransitions_HandledGracefully()
    {
        var seg = new EpisodeSegmenter();
        long t0 = 1767225600;
        Assert.Null(seg.Observe(t0, "ent_1", "code.test", false, new[] { "coding" }));

        // +8h sleep/wake jump MUST seal active episode cleanly
        var sealedEp = seg.Observe(t0 + 8 * 3600, "ent_2", "docs.test", false, new[] { "research" });
        Assert.NotNull(sealedEp);

        // -3600s backwards clock skew MUST NOT throw or produce negative duration
        var skewEp = seg.Observe(t0 + 8 * 3600 - 3600, "ent_3", "docs.test", false, new[] { "research" });
        if (skewEp is not null && skewEp.EndedAt.HasValue)
            Assert.True(skewEp.EndedAt.Value >= skewEp.StartedAt, "Episode had negative duration on backwards skew!");

        // AiWorkerGate AC <-> Battery transitions + 120s idle eviction
        var gate = new AiWorkerGate();
        var acHw = new AiHardwareState(OptInEnabled: true, OnAcPower: true, TotalRamGb: 32, WeightsPresent: true);
        var batHw = acHw with { OnAcPower = false };
        Assert.True(AiWorkerGate.CanLoad(LocalAiModel.Phi4Mini, acHw).Allowed);
        Assert.False(AiWorkerGate.CanLoad(LocalAiModel.Phi4Mini, batHw).Allowed);
        Assert.True(gate.TryMarkActive(LocalAiModel.Phi4Mini, acHw, 1000));
        Assert.True(gate.IsWorkerLoaded);
        Assert.False(gate.CheckIdleEviction(1119));
        Assert.True(gate.CheckIdleEviction(1120));
        Assert.False(gate.IsWorkerLoaded);
    }

    [Fact]
    public void HostileInputs_100KbTitle_RtlEmoji_NaNInf_UncAndReparseGit()
    {
        var dir = Path.Combine(_tempDir, "hostile");
        using var db = new ContextDb(dir);
        db.Open();

        // 100 KB title + RTL + emoji + combining accents
        var rtlEmoji = "مرحبا بالعالم 🚀👩🏽‍💻 e\u0301 " + new string('A', 100_000);
        db.UpsertEvent(new RawContextEvent(
            5000, EntityKind.Url, "https://rtl.test/" + new string('z', 2000), rtlEmoji,
            "rtl.test", "nav", SnapshotSource.Dom, "anc", rtlEmoji[..4000], "kw", "proj", "[]", 0, 0));
        var feed = db.GetRecentFeed(1);
        Assert.Single(feed);
        Assert.True(feed[0].Title.Length <= TextBounds.TitleMax);
        db.VerifyFtsIntegrity();

        // NaN / Infinity in TabEvictionPolicy & EmbeddingIndex
        var policy = new TabEvictionPolicy(dim: 4);
        var nanVec = new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, 1.0 };
        var pred = policy.PredictRaw(nanVec);
        Assert.True(double.IsFinite(pred.Mean));
        policy.Update(nanVec, double.NaN, "bad.test", 60);
        Assert.True(double.IsFinite(policy.PredictRaw(new[] { 1.0, 0.0, 0.0, 1.0 }).Mean));

        var idx = new EmbeddingIndex(dim: 4);
        idx.AddOrUpdate(1, new[] { float.NaN, 1f, 0f, 0f });
        idx.AddOrUpdate(2, new[] { float.PositiveInfinity, 0f, 1f, 0f });
        var hits = idx.SearchTopK(new[] { float.NaN, 0f, 0f, 1f }, 5);
        Assert.Empty(hits);

        // UNC / WSL paths blocked by GitHeadReader (fail closed)
        Assert.Null(GitHeadReader.TryRead(@"\\server\share\repo"));
        Assert.Null(GitHeadReader.TryRead(@"\\wsl.localhost\Ubuntu\home\user\repo"));
        Assert.Null(GitHeadReader.TryRead(@"//evil-host/share/repo"));
        Assert.True(GitHeadReader.IsRemoteOrUnc(@"\\server\share"));
    }

    [Fact]
    public void ControlWindow_All4Tabs_ShowSingleRefocus_And_6CycleUnload()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var dir = Path.Combine(_tempDir, "ctrl-exh");
                using var db = new ContextDb(dir);
                db.Open();
                db.UpsertEvent(new RawContextEvent(
                    1000, EntityKind.App, "code.exe", "DeskSpace", "code.exe", "app",
                    SnapshotSource.Ide, "anc", "sample excerpt", "kw", "proj", "[]", 0, 0));
                using var ring = new EventRingBuffer(db);
                var ia = new IAOverrideStore(db);

                // Navigate all 4 tabs + verify ShowSingle re-focus returns exact same instance
                var win = ControlWindow.ShowSingle(db, ring, ia);
                var same = ControlWindow.ShowSingle(db, ring, ia);
                Assert.Same(win, same);
                DrainDispatcher();

                var tabControl = FindTabControl(win);
                Assert.NotNull(tabControl);
                Assert.Equal(4, tabControl!.Items.Count);
                for (var i = 0; i < 4; i++)
                {
                    tabControl.SelectedIndex = i;
                    DrainDispatcher();
                }
                win.Close();
                DrainDispatcher();
                Assert.Null(ControlWindow.ActiveInstance);
                Assert.Null(win.Content);

                // 6-cycle unload memory stability check
                long mem2 = 0, mem6 = 0;
                for (var c = 1; c <= 6; c++)
                {
                    CycleOnce(db, ring, ia);
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    DrainDispatcher();
                    Assert.Null(ControlWindow.ActiveInstance);
                    var mem = Process.GetCurrentProcess().PrivateMemorySize64;
                    if (c == 2) mem2 = mem;
                    if (c == 6) mem6 = mem;
                }
                var deltaMb = (mem6 - mem2) / (1024.0 * 1024.0);
                _out.WriteLine($"ControlWindow 4-tab + 6-cycle delta={deltaMb:F2} MB");
                Assert.True(deltaMb <= 6.0, $"ControlWindow memory grew {deltaMb:F2} MB");
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(20000), "ControlWindow STA thread timed out.");
        if (failure is not null) throw new Exception("ControlWindow exhaustive test failed", failure);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CycleOnce(ContextDb db, EventRingBuffer ring, IAOverrideStore ia)
    {
        var w = ControlWindow.ShowSingle(db, ring, ia);
        DrainDispatcher();
        w.Close();
    }

    private static TabControl? FindTabControl(DependencyObject root)
    {
        if (root is TabControl tc) return tc;
        foreach (var child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is DependencyObject dep)
            {
                var found = FindTabControl(dep);
                if (found is not null) return found;
            }
        }
        return null;
    }

    private static void DrainDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.SystemIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }
}
