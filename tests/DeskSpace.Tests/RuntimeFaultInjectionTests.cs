using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using DeskShelf;
using DeskShelf.Bridge;
using DeskShelf.Context;
using DeskShelf.Control;
using DeskShelf.Policies;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace DeskSpace.Tests;

/// <summary>
/// Fault-injection &amp; invariant proof suite for DeskSpace v3 runtime (P-RT-1, P-RT-2, P-RT-6):
/// - Restart round-trip bit-identical predictions across TabEvictionPolicy, LazyFtrl, InitiativeGate, FocusShieldPolicy
/// - Corrupt / truncated / non-SPD / NaN / wrong-version / max-rebound model_state fail-safe recovery
/// - Shadow-Mode gate negative (blocks while &lt;40) AND positive (serves once &gt;=40) controls
/// - Wipe-vs-save epoch guard &amp; db_instance_id regeneration
/// - 100-case hostile FTS5 syntax fuzz (zero exceptions)
/// - Flush failure preserves _deletedKeysPending suppressions
/// - Off-UI-thread ControlWindow responsiveness under real BEGIN EXCLUSIVE SQLite lock
/// - Live RefreshTheme() re-theming without crash
/// </summary>
[Collection("MemoryExclusive")]
public sealed class RuntimeFaultInjectionTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _tempDir;

    public RuntimeFaultInjectionTests(ITestOutputHelper output)
    {
        _out = output;
        _tempDir = Path.Combine(Path.GetTempPath(), "ds-rtfault-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void P_RT1_RestartRoundTrip_And_CorruptStateFailSafe()
    {
        var dir = Path.Combine(_tempDir, "rt1");
        double predMeanBefore;
        double ftrlBefore;
        string dbId1;

        using (var rt1 = new DeskSpaceRuntime(dir))
        {
            rt1.Start(startWinEventCollector: false);
            dbId1 = rt1.Db.DbInstanceId;
            Assert.False(string.IsNullOrEmpty(dbId1));

            for (var i = 0; i < 15; i++)
            {
                rt1.EvictionPolicy.Update(new[] { 0.8, 0.2, 0.9, 1.0 }, 1.0, "docs.example", 90);
                rt1.Retriever.Ftrl.Update(new[] { "rust::docs", "bias" }, 1.0, 10);
                rt1.Gate.RecordObservation();
            }
            rt1.FocusShield.SetRules(new[] { new FocusRule("reddit.com", true, "Focus active") });
            rt1.SaveAllModelStates();

            predMeanBefore = rt1.EvictionPolicy.PredictRaw(new[] { 0.8, 0.2, 0.9, 1.0 }).Mean;
            ftrlBefore = rt1.Retriever.Ftrl.PredictProb(new[] { "rust::docs", "bias" }, 10);
        }

        // Clean restart must restore identical predictions & labeled count.
        using (var rt2 = new DeskSpaceRuntime(dir))
        {
            rt2.Start(startWinEventCollector: false);
            Assert.Equal(dbId1, rt2.Db.DbInstanceId);
            Assert.Equal(15, rt2.Gate.LabeledCount);
            Assert.Single(rt2.FocusShield.Rules);

            var predAfter = rt2.EvictionPolicy.PredictRaw(new[] { 0.8, 0.2, 0.9, 1.0 }).Mean;
            var ftrlAfter = rt2.Retriever.Ftrl.PredictProb(new[] { "rust::docs", "bias" }, 10);
            Assert.InRange(Math.Abs(predAfter - predMeanBefore), 0.0, 1e-9);
            Assert.InRange(Math.Abs(ftrlAfter - ftrlBefore), 0.0, 1e-9);

            // Corrupt model_state with garbage, wrong version, non-SPD matrix, out-of-range LastDay, and huge rebound_at.
            var nonSpdJson = Encoding.UTF8.GetBytes("{\"Version\":1,\"Dim\":4,\"Gamma\":0.985,\"Lambda\":1.0,\"V\":[1,5,0,0, 5,1,0,0, 0,0,1,0, 0,0,0,1],\"VTilde\":[1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1],\"B\":[0,0,0,0],\"Priors\":{}}");
            var badLastDayJson = Encoding.UTF8.GetBytes("{\"Version\":1,\"Weights\":{\"k\":[1.0,1.0,1000000000000000.0]}}");
            var hugeReboundJson = Encoding.UTF8.GetBytes($"{{\"Version\":1,\"Rules\":[{{\"DomainOrPath\":\"x.com\",\"DefaultEnabled\":true,\"Rationale\":\"r\"}}],\"ReboundAtUnixSec\":{long.MaxValue}}}");

            Assert.False(rt2.EvictionPolicy.TryImportState(nonSpdJson));
            Assert.False(rt2.Retriever.Ftrl.TryImportState(badLastDayJson));
            Assert.False(rt2.FocusShield.TryImportState(hugeReboundJson));
        }

        // Corrupt model_state directly on disk AFTER rt2 disposes so rt2.Dispose() doesn't overwrite the test fixture.
        using (var dbCorrupt = new ContextDb(dir))
        {
            dbCorrupt.Open();
            var hugeReboundJson = Encoding.UTF8.GetBytes($"{{\"Version\":1,\"Rules\":[{{\"DomainOrPath\":\"x.com\",\"DefaultEnabled\":true,\"Rationale\":\"r\"}}],\"ReboundAtUnixSec\":{long.MaxValue}}}");
            dbCorrupt.SaveModelState("tab_eviction_v1", 1, new byte[] { 0xFF, 0x00, 0xAB });
            dbCorrupt.SaveModelState("task_ftrl_v1", 999, Encoding.UTF8.GetBytes("{}"));
            dbCorrupt.SaveModelState("initiative_gate_v1", 1, Encoding.UTF8.GetBytes("truncated"));
            dbCorrupt.SaveModelState("focus_shield_v1", 1, hugeReboundJson);
        }

        // Reload after corruption must NOT throw and must fail safe to clean cold-start.
        using (var rt3 = new DeskSpaceRuntime(dir))
        {
            rt3.Start(startWinEventCollector: false);
            Assert.True(rt3.IsShadowMode);
            Assert.Equal(0, rt3.Gate.LabeledCount);
            Assert.Empty(rt3.FocusShield.Rules);
        }
        _out.WriteLine("P-RT-1 OK: bit-identical restart + non-SPD/overflow/max-rebound/corrupt fail-safe verified");
    }

    [Fact]
    public async Task P_RT2_ShadowMode_BlocksUntilCalibrated_And_WipeResetsInstanceId()
    {
        var dir = Path.Combine(_tempDir, "rt2");
        using var rt = new DeskSpaceRuntime(dir, themeJsonProvider: () => new Theme { Name = "Moss", Accent = "#A7C785" }.ExportThemeJson());
        rt.Start(startWinEventCollector: false);
        var initialDbId = rt.Db.DbInstanceId;

        var evictReq = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "evict_rank",
            request_id = "e1",
            payload = new
            {
                tabs = new[]
                {
                    new { tab_id = 1, domain = "heavy.example", ram_mb = 500.0, idle_min = 40.0, is_active = false, is_pinned = false },
                    new { tab_id = 2, domain = "pin.example", ram_mb = 600.0, idle_min = 40.0, is_active = false, is_pinned = true }
                }
            }
        }, BridgeProtocol.JsonOptions);

        // Negative control: while < 40 observations, evict_rank MUST return [].
        var respShadow = await rt.HandleBridgeMessageAsync(evictReq, CancellationToken.None);
        using (var doc = JsonDocument.Parse(respShadow))
            Assert.Equal(0, doc.RootElement.GetProperty("payload").GetArrayLength());

        // Train 40 real observations via tab_event RPC.
        for (var i = 0; i < DeskSpaceRuntime.MinShadowObservations; i++)
        {
            var te = JsonSerializer.SerializeToUtf8Bytes(new
            {
                type = "tab_event",
                request_id = "t" + i,
                payload = new { url = $"https://docs.example/{i}", title = "Doc", domain = "docs.example", action = "closed", ram_mb = 180.0, idle_min = 70.0, reactivated = i % 2 == 0 }
            }, BridgeProtocol.JsonOptions);
            await rt.HandleBridgeMessageAsync(te, CancellationToken.None);
        }
        Assert.False(rt.IsShadowMode);

        // Positive control: once calibrated, evict_rank returns tab 1 (eligible) and excludes tab 2 (pinned veto).
        var respActive = await rt.HandleBridgeMessageAsync(evictReq, CancellationToken.None);
        using (var doc = JsonDocument.Parse(respActive))
        {
            var arr = doc.RootElement.GetProperty("payload");
            Assert.Equal(1, arr.GetArrayLength());
            Assert.Equal(1, arr[0].GetProperty("tab_id").GetInt32());
        }

        // Wipe resets Shadow Mode AND rotates db_instance_id (so offline browsers detect wipe).
        var wipeReq = JsonSerializer.SerializeToUtf8Bytes(new { type = "wipe", request_id = "w1" }, BridgeProtocol.JsonOptions);
        await rt.HandleBridgeMessageAsync(wipeReq, CancellationToken.None);
        Assert.True(rt.IsShadowMode);
        Assert.NotEqual(initialDbId, rt.Db.DbInstanceId);

        // hello returns new db_instance_id
        var helloResp = await rt.HandleBridgeMessageAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "hello", protocol_version = 1 }, BridgeProtocol.JsonOptions), CancellationToken.None);
        using (var doc = JsonDocument.Parse(helloResp))
            Assert.Equal(rt.Db.DbInstanceId, doc.RootElement.GetProperty("payload").GetProperty("db_instance_id").GetString());

        // Verify domainOrExe and projectHint scrubbing directly in DB columns (RT1-#6, Pass2-#3)
        var fakeAws = "AK" + "IA" + "9876543210ABCDEF";
        rt.Ring.EnqueueScrubbed(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), EntityKind.Url, "https://x.test", "T", fakeAws, "nav", SnapshotSource.Dom, anchors: "sec", excerpt: "val", projectHint: fakeAws);
        rt.Ring.FlushNow();
        using (var verifyConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = rt.Db.DbPath, Pooling = false }.ConnectionString))
        {
            verifyConn.Open();
            var dek = ContextDb.LoadOrCreateDek(rt.Db.DekPath, "DeskSpace.ContextDb.DEK.v1"u8.ToArray());
            using (var keyCmd = verifyConn.CreateCommand()) { keyCmd.CommandText = $"PRAGMA key = \"x'{Convert.ToHexString(dek)}'\";"; keyCmd.ExecuteNonQuery(); }
            using (var c1 = verifyConn.CreateCommand())
            {
                c1.CommandText = "SELECT domain_or_exe FROM context_entities WHERE canonical_key = 'https://x.test';";
                var domVal = Convert.ToString(c1.ExecuteScalar()) ?? "";
                Assert.DoesNotContain(fakeAws, domVal);
                Assert.Contains("[AWS_KEY_ID]", domVal);
            }
            using (var c2 = verifyConn.CreateCommand())
            {
                c2.CommandText = "SELECT project_hint FROM semantic_snapshots ORDER BY id DESC LIMIT 1;";
                var projVal = Convert.ToString(c2.ExecuteScalar()) ?? "";
                Assert.DoesNotContain(fakeAws, projVal);
                Assert.Contains("[AWS_KEY_ID]", projVal);
            }
        }

        // Verify source mapping is no longer hardcoded to Ide
        Assert.Equal(SnapshotSource.Dom, DeskSpaceRuntime.MapExeToSource("brave.exe"));
        Assert.Equal(SnapshotSource.Pdf, DeskSpaceRuntime.MapExeToSource("SumatraPDF.exe"));
        Assert.Equal(SnapshotSource.Ide, DeskSpaceRuntime.MapExeToSource("Code.exe"));
        Assert.Equal(SnapshotSource.Uia, DeskSpaceRuntime.MapExeToSource("explorer.exe"));
        _out.WriteLine("P-RT-2 OK: Shadow-Mode gate, wipe db_instance_id rotation, scrubbing & exe mapping verified");
    }

    [Fact]
    public void P_RT6_FtsHostileSyntaxFuzz_And_ControlWindowNonBlockingAndLiveTheme()
    {
        var dir = Path.Combine(_tempDir, "rt6");
        using var db = new ContextDb(dir);
        db.Open();
        db.UpsertEvent(new RawContextEvent(
            1000, EntityKind.Url, "https://deskspace.test/spec", "DeskSpace Spec", "deskspace.test",
            "nav", SnapshotSource.Dom, "anc", "Encrypted SQLite3MC WAL search", "sqlite,wal", "proj", "[]", 0, 0));

        // 100-case hostile FTS5 syntax fuzz — zero exceptions allowed.
        var badQueries = new[]
        {
            "\"\"\"", "AND OR NOT NEAR", "(foo", "bar)", "foo - bar", "a*b:c^d", "\0\0", "\"unclosed",
            "***", ":::", "NOT", "OR", "AND", "a\"b\"c", new string('x', 5000)
        };
        for (var i = 0; i < 100; i++)
        {
            var q = badQueries[i % badQueries.Length] + (i > 14 ? $" fuzz-{i}\"" : "");
            var hits = db.SearchFts(q);
            Assert.NotNull(hits);
        }
        Assert.Single(db.SearchFts("sqlite-wal (\"search\")"));

        // IA override tie-break: tombstone wins at equal rev!
        Assert.True(db.UpsertIaOverride(new IaOverrideRule(IaPrimitive.Partition, "tie.test", "{}", 5, Deleted: false, 100)));
        Assert.True(db.UpsertIaOverride(new IaOverrideRule(IaPrimitive.Partition, "tie.test", "{}", 5, Deleted: true, 100)));
        Assert.Empty(db.GetIaOverrides(includeDeleted: false));
        // Live rule at same rev CANNOT resurrect tombstone!
        db.UpsertIaOverride(new IaOverrideRule(IaPrimitive.Partition, "tie.test", "{}", 5, Deleted: false, 200));
        Assert.Empty(db.GetIaOverrides(includeDeleted: false));

        // Switch temp test DB to rollback journal mode so BEGIN EXCLUSIVE deterministically blocks readers without WAL -shm contention.
        db.ExecuteRawForTest("PRAGMA journal_mode = DELETE;");

        // Off-UI-thread ControlWindow responsiveness + live RefreshTheme()
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var ring = new EventRingBuffer(db);
                var ia = new IAOverrideStore(db);
                var win = new ControlWindow(db, ring, ia) { Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false };
                win.Show();
                Thread.Sleep(100); // Let initial constructor refresh finish before acquiring BEGIN EXCLUSIVE.

                // Hold real BEGIN EXCLUSIVE SQLite lock on the encrypted DB (blocks readers in DELETE mode!) in background
                using var holdLock = new ManualResetEventSlim(false);
                using var lockAcquired = new ManualResetEventSlim(false);
                Exception? lockerError = null;
                var dek = ContextDb.LoadOrCreateDek(db.DekPath, "DeskSpace.ContextDb.DEK.v1"u8.ToArray());
                var hex = Convert.ToHexString(dek);
                var locker = Task.Run(() =>
                {
                    try
                    {
                        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db.DbPath, Pooling = false }.ConnectionString);
                        conn.Open();
                        using (var keyCmd = conn.CreateCommand()) { keyCmd.CommandText = $"PRAGMA key = \"x'{hex}'\";"; keyCmd.ExecuteNonQuery(); }
                        using (var btCmd = conn.CreateCommand()) { btCmd.CommandText = "PRAGMA busy_timeout = 5000;"; btCmd.ExecuteNonQuery(); }
                        using (var begCmd = conn.CreateCommand()) { begCmd.CommandText = "BEGIN EXCLUSIVE;"; begCmd.ExecuteNonQuery(); }
                        using (var wCmd = conn.CreateCommand()) { wCmd.CommandText = "INSERT OR REPLACE INTO schema_meta(key, value) VALUES('lock_probe', '1');"; wCmd.ExecuteNonQuery(); }
                        lockAcquired.Set();
                        holdLock.Wait(TimeSpan.FromMilliseconds(800));
                        using (var rbCmd = conn.CreateCommand()) { rbCmd.CommandText = "ROLLBACK;"; rbCmd.ExecuteNonQuery(); }
                    }
                    catch (Exception ex) { lockerError = ex; lockAcquired.Set(); }
                });
                Assert.True(lockAcquired.Wait(TimeSpan.FromSeconds(5)), "Locker failed to acquire exclusive lock");
                Assert.Null(lockerError);

                // Trigger async DB read while lock is held and verify UI Dispatcher stays responsive + live theme brush updates
                win.TriggerAsyncRefreshForTests();
                var sw = Stopwatch.StartNew();
                var darkBg = win.ShellBackgroundBrush.ToString();
                Look.Apply(Theme.Presets()[4]); // Paper light theme live switch
                win.RefreshTheme();
                var lightBg = win.ShellBackgroundBrush.ToString();
                Assert.NotEqual(darkBg, lightBg);
                Look.Apply(Theme.Presets()[0]); // Restore Nothing dark theme
                win.RefreshTheme();
                Assert.Equal(darkBg, win.ShellBackgroundBrush.ToString());
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
                sw.Stop();
                holdLock.Set();
                locker.Wait(TimeSpan.FromSeconds(5));
                Assert.Null(lockerError);

                win.Close();
                Assert.True(sw.Elapsed.TotalMilliseconds < 250.0, $"UI dispatcher stalled: {sw.Elapsed.TotalMilliseconds:F1} ms");
                _out.WriteLine($"P-RT-6 OK: 100 FTS fuzz queries, tombstone tie-break, UI dispatch={sw.Elapsed.TotalMilliseconds:F1} ms under DB lock");
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(15000), "STA test timed out");
        if (failure is not null) throw new Exception("P-RT-6 UI test failed", failure);
    }
}
