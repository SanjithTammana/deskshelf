using System.IO;
using System.Text;
using System.Text.Json;
using DeskShelf;
using DeskShelf.Bridge;
using DeskShelf.Context;
using DeskShelf.Policies;
using Microsoft.Win32;
using Xunit;

namespace DeskSpace.Tests;

/// <summary>
/// Proves smooth v1/v2 -> DeskSpace 3.0.0 upgrades AND end-to-end live Stage 2 algorithm wiring:
/// - Legacy board.json deserialization preserves all tiles, theme, and MatchState
/// - Auto-healing EnsureBridgeRegisteredIfMissing upgrades legacy installs idempotently without touching board.json
/// - Legacy encrypted DB missing model_state / db_instance_id migrates seamlessly with zero data loss
/// - 1-hop workflow_edges expansion, proposal_feedback FTRL+InitiativeGate persistence, and daily nag budget (8/day)
/// - SLEEP tab auto_discard == false partition rules veto tab eviction live (including subdomains)
/// </summary>
public sealed class UpgradeAndAlgorithmTests : IDisposable
{
    private readonly string _tempDir;

    public UpgradeAndAlgorithmTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "ds-upgrade-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void LegacyV2BoardJson_LoadsCleanlyInV3_WithoutDataLoss()
    {
        var boardPath = Path.Combine(_tempDir, "board.json");
        const string legacyJson = """
            {
              "Tiles": [
                {
                  "Id": "abc12345",
                  "Kind": "apps",
                  "Name": "Work",
                  "Apps": ["C:\\Windows\\notepad.exe"],
                  "X": 1, "Y": 2, "W": 2, "H": 1, "Page": 0
                }
              ],
              "Theme": {
                "Name": "Moss",
                "Accent": "#A7C785",
                "Tile": "#111912",
                "Ink": "#E7EEDD",
                "Pattern": "Glow",
                "Glass": 0.42
              },
              "Match": {
                "Applied": true,
                "Startup": false
              }
            }
            """;
        File.WriteAllText(boardPath, legacyJson, new UTF8Encoding(false));

        var loaded = Board.Load(boardPath);
        Assert.NotNull(loaded);
        Assert.Single(loaded!.Tiles);
        Assert.Equal("Work", loaded.Tiles[0].Name);
        Assert.Equal("abc12345", loaded.Tiles[0].Id);
        Assert.Equal("#A7C785", loaded.Theme.Accent);
        Assert.Equal("Moss", loaded.Theme.Name);
        Assert.True(loaded.Match.Applied);
        Assert.False(loaded.Match.Startup);
    }

    [Fact]
    public void LegacyInstall_UpgradesToV3_AutoRegistersBridge_And_PreservesBoard()
    {
        var appDir = Path.Combine(_tempDir, "app");
        var dataDir = Path.Combine(_tempDir, "data");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(dataDir);

        var fakeExe = Path.Combine(appDir, "DeskSpace.exe");
        var fakeHost = Path.Combine(appDir, "DeskSpaceHost.exe");
        File.WriteAllBytes(fakeExe, new byte[] { 1, 2, 3 });
        File.WriteAllBytes(fakeHost, new byte[] { 4, 5, 6 });

        var boardPath = Path.Combine(dataDir, "board.json");
        var originalBoard = "{\"Tiles\":[],\"Theme\":{\"Accent\":\"#00AA88\"}}";
        File.WriteAllText(boardPath, originalBoard, new UTF8Encoding(false));

        var regRootPath = $@"Software\DeskSpaceUpgradeTest\{Guid.NewGuid():N}";
        using var testRoot = Registry.CurrentUser.CreateSubKey(regRootPath, writable: true);
        try
        {
            // First launch after upgrade from v2: bridge missing -> must auto-register.
            Assert.True(Installer.EnsureBridgeRegisteredIfMissing(appDir, dataDir, testRoot));

            var manifestPath = Path.Combine(dataDir, "deskspace", BridgeProtocol.HostName + ".json");
            Assert.True(File.Exists(manifestPath));
            var raw = File.ReadAllBytes(manifestPath);
            Assert.False(raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF); // Zero UTF-8 BOM
            using (var doc = JsonDocument.Parse(raw))
                Assert.Equal(Path.GetFullPath(fakeHost), doc.RootElement.GetProperty("path").GetString());

            // Second launch: already healthy -> must be a no-op (returns false).
            Assert.False(Installer.EnsureBridgeRegisteredIfMissing(appDir, dataDir, testRoot));

            // Simulate deleted manifest (corrupted upgrade) -> must self-heal.
            File.Delete(manifestPath);
            Assert.True(Installer.EnsureBridgeRegisteredIfMissing(appDir, dataDir, testRoot));
            Assert.True(File.Exists(manifestPath));

            // Legacy board.json must remain byte-for-byte intact.
            Assert.Equal(originalBoard, File.ReadAllText(boardPath));
        }
        finally
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(regRootPath, throwOnMissingSubKey: false); } catch { }
        }
    }

    [Fact]
    public void LegacyDbWithoutModelState_MigratesCleanly_PreservesAllRows()
    {
        var dbDir = Path.Combine(_tempDir, "legacy-db");
        using (var db1 = new ContextDb(dbDir))
        {
            db1.Open();
            db1.UpsertEvent(new RawContextEvent(
                1000, EntityKind.Url, "https://legacy.example/doc", "Legacy Doc", "legacy.example",
                "nav", SnapshotSource.Dom, "anchor", "Legacy context row survives upgrade", "legacy", null, "[]", 0, 0));
            db1.UpsertIaOverride(new IaOverrideRule(IaPrimitive.Partition, "legacy.example", "{\"auto_discard\":false}", 3, false, 1000));
            // Simulate pre-v3 schema missing model_state and db_instance_id.
            db1.ExecuteRawForTest("DROP TABLE IF EXISTS model_state; DELETE FROM schema_meta WHERE key = 'db_instance_id';");
        }

        using var db2 = new ContextDb(dbDir);
        db2.Open();
        Assert.False(string.IsNullOrEmpty(db2.DbInstanceId));
        Assert.Equal(1, db2.EntityCount());
        Assert.Single(db2.GetIaOverrides());
        db2.SaveModelState("test_model", 1, new byte[] { 1, 2, 3 });
        var loaded = db2.LoadModelState("test_model");
        Assert.NotNull(loaded);
        Assert.Equal(new byte[] { 1, 2, 3 }, loaded!.Value.Blob);
    }

    [Fact]
    public async Task Algorithms_WorkflowEdges1Hop_LiveFtrlFeedback_And_InitiativeGateNagCap()
    {
        var dir = Path.Combine(_tempDir, "algos");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var day = (int)(now / 86400L);

        double alphaAfterFeedback;
        using (var rt = new DeskSpaceRuntime(dir))
        {
            rt.Start(startWinEventCollector: false);
            var idA = rt.Db.UpsertEvent(new RawContextEvent(now, EntityKind.Url, "https://alpha.example/rust", "Rust Alpha", "alpha.example", "nav", SnapshotSource.Dom, "rust", "rust systems guide", "rust", null, "[]", 0, 0));
            var idB = rt.Db.UpsertEvent(new RawContextEvent(now, EntityKind.Url, "https://beta.example/rust", "Rust Beta", "beta.example", "nav", SnapshotSource.Dom, "rust", "rust systems guide", "rust", null, "[]", 0, 0));

            // Baseline score without workflow edge.
            var before = rt.Retriever.Retrieve(rt.Db, "rust guide", day, topK: 5, rt.IaStore);
            var betaBefore = before.First(h => h.EntityId == idB);
            Assert.Equal(0.0, betaBefore.EdgeBoost);

            // Add 1-hop transition edge A -> B and verify EdgeBoost lifts Beta.
            rt.Db.UpsertWorkflowEdge(new WorkflowEdge(idA, idB, "transition", 2.0, day, new byte[24], 1.0, now, null, now, null, now));
            var after = rt.Retriever.Retrieve(rt.Db, "rust guide", day, topK: 5, rt.IaStore);
            var betaAfter = after.First(h => h.EntityId == idB);
            Assert.True(betaAfter.EdgeBoost > 0.0, "Expected 1-hop workflow edge boost");
            Assert.True(betaAfter.Score > betaBefore.Score);

            // Pin Beta so proposals_get clears Chow cutoff reliably, then calibrate past Shadow Mode.
            rt.IaStore.SetOverride(IaPrimitive.Order, "https://beta.example/rust", "{\"pin\":true}");
            for (var i = 0; i < DeskSpaceRuntime.MinShadowObservations; i++)
                rt.Gate.RecordObservation();

            // Send proposal_feedback RPC (accepted: false -> increases adaptive alpha & persists FTRL weight).
            var fbReq = JsonSerializer.SerializeToUtf8Bytes(new
            {
                type = "proposal_feedback",
                request_id = "fb1",
                payload = new { query = "rust guide", url = "https://beta.example/rust", accepted = false }
            }, BridgeProtocol.JsonOptions);
            await rt.HandleBridgeMessageAsync(fbReq, CancellationToken.None);
            alphaAfterFeedback = rt.Gate.AdaptiveAlpha;
            Assert.True(rt.Retriever.Ftrl.TrackedFeatureCount > 0);
            Assert.True(alphaAfterFeedback < 0.10, "Expected AdaptiveAlpha to tighten (decrease) after miss feedback");

            // proposals_get enforces InitiativeGate daily nag budget (8/day).
            var propReq = JsonSerializer.SerializeToUtf8Bytes(new
            {
                type = "proposals_get",
                request_id = "pg1",
                payload = new { query = "rust guide" }
            }, BridgeProtocol.JsonOptions);
            var surfaced = 0;
            for (var i = 0; i < 12; i++)
            {
                var resp = await rt.HandleBridgeMessageAsync(propReq, CancellationToken.None);
                using var doc = JsonDocument.Parse(resp);
                if (doc.RootElement.GetProperty("payload").GetArrayLength() > 0) surfaced++;
            }
            Assert.Equal(8, surfaced);
        }

        // Verify FTRL & InitiativeGate state persisted across restart.
        using (var rt2 = new DeskSpaceRuntime(dir))
        {
            rt2.Start(startWinEventCollector: false);
            Assert.Equal(alphaAfterFeedback, rt2.Gate.AdaptiveAlpha, precision: 6);
            Assert.True(rt2.Retriever.Ftrl.TrackedFeatureCount > 0);
        }
    }

    [Fact]
    public async Task Algorithms_SleepTabProtection_VetoesTabEvictionLive()
    {
        var dir = Path.Combine(_tempDir, "sleep-veto");
        using var rt = new DeskSpaceRuntime(dir);
        rt.Start(startWinEventCollector: false);
        for (var i = 0; i < DeskSpaceRuntime.MinShadowObservations; i++)
            rt.Gate.RecordObservation();

        // Protect docs.github.com via ia_set RPC (same command SLEEP tab issues).
        var setReq = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "ia_set",
            request_id = "ia1",
            payload = new { primitive = "partition", target_key = "docs.github.com", value_json = "{\"auto_discard\":false}" }
        }, BridgeProtocol.JsonOptions);
        await rt.HandleBridgeMessageAsync(setReq, CancellationToken.None);

        var rankReq = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "evict_rank",
            request_id = "er1",
            payload = new
            {
                tabs = new[]
                {
                    new { tab_id = 10, domain = "docs.github.com", ram_mb = 500.0, idle_min = 60.0 },
                    new { tab_id = 11, domain = "api.docs.github.com", ram_mb = 500.0, idle_min = 60.0 },
                    new { tab_id = 12, domain = "other.example", ram_mb = 500.0, idle_min = 60.0 }
                }
            }
        }, BridgeProtocol.JsonOptions);

        var resp1 = await rt.HandleBridgeMessageAsync(rankReq, CancellationToken.None);
        using (var doc = JsonDocument.Parse(resp1))
        {
            var arr = doc.RootElement.GetProperty("payload");
            Assert.Equal(1, arr.GetArrayLength());
            Assert.Equal(12, arr[0].GetProperty("tab_id").GetInt32());
        }

        // Removing the protection re-enables eviction immediately.
        var delReq = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "ia_delete",
            request_id = "ia2",
            payload = new { primitive = "partition", target_key = "docs.github.com" }
        }, BridgeProtocol.JsonOptions);
        await rt.HandleBridgeMessageAsync(delReq, CancellationToken.None);

        var resp2 = await rt.HandleBridgeMessageAsync(rankReq, CancellationToken.None);
        using (var doc = JsonDocument.Parse(resp2))
            Assert.Equal(3, doc.RootElement.GetProperty("payload").GetArrayLength());
    }

    [Fact]
    public void LogScrubsSecrets_And_NormalizeDomainInput_StripsUrls()
    {
        // ControlWindow.NormalizeDomainInput handles pasted URLs, www., ports, paths, and leading dots.
        Assert.Equal("docs.example.com", DeskShelf.Control.ControlWindow.NormalizeDomainInput("https://www.Docs.Example.com:8443/guide?x=1"));
        Assert.Equal("example.org", DeskShelf.Control.ControlWindow.NormalizeDomainInput(".example.org/path"));
        Assert.Equal("", DeskShelf.Control.ControlWindow.NormalizeDomainInput("   "));

        // Log.Write must scrub accidental secrets before appending to deskshelf.log.
        var logDir = Path.Combine(_tempDir, "log-scrub");
        Directory.CreateDirectory(logDir);
        var prevData = Paths.Data;
        try
        {
            Paths.Use(logDir);
            var fakeAws = "AK" + "IA" + "1234567890ABCDEF";
            Log.Write($"probe token={fakeAws} email=alice@example.com");
            var logText = File.ReadAllText(Path.Combine(logDir, "deskspace.log"));
            Assert.DoesNotContain(fakeAws, logText);
            Assert.Contains("[AWS_KEY_ID]", logText);
            Assert.DoesNotContain("alice@example.com", logText);
            Assert.Contains("[EMAIL]", logText);
        }
        finally
        {
            Paths.Use(prevData);
        }
    }

    [Fact]
    public void LegacyDeskShelfData_MigratesToDeskSpace_WithZeroDataLossAndDbDecrypts()
    {
        var oldDir = Path.Combine(_tempDir, "legacy-deskshelf");
        var newDir = Path.Combine(_tempDir, "unified-deskspace");
        Directory.CreateDirectory(oldDir);
        Directory.CreateDirectory(Path.Combine(oldDir, "widgets"));
        Directory.CreateDirectory(Path.Combine(oldDir, "pins"));
        Directory.CreateDirectory(Path.Combine(oldDir, "running-icons"));
        File.WriteAllText(Path.Combine(oldDir, "old-wallpaper.jpg"), "wall");
        File.WriteAllText(Path.Combine(oldDir, "widgets", "custom.json"), "{\"name\":\"test\"}");
        File.WriteAllText(Path.Combine(oldDir, "pins", "g.ico"), "ico");
        File.WriteAllText(Path.Combine(oldDir, "running-icons", "before.json"), "{}");

        // Create a real encrypted DeskSpace SQLite3MC DB inside legacy <oldDir>\deskspace\
        var oldDsDir = Path.Combine(oldDir, "deskspace");
        using (var db = new ContextDb(oldDsDir))
        {
            db.Open();
            db.UpsertEvent(new RawContextEvent(
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                EntityKind.Url,
                "https://migrated.example.com/doc",
                "Migrated Doc",
                "migrated.example.com",
                "visit",
                SnapshotSource.Dom,
                null,
                "zero loss migration check",
                "migrated",
                null,
                null,
                0,
                0));
        }

        var oldWallPath = Path.Combine(oldDir, "old-wallpaper.jpg");
        var legacyBoard = new Board();
        legacyBoard.Match.OldWallpaper = oldWallPath;
        legacyBoard.Match.Applied = true;
        legacyBoard.Tiles.Add(new Tile { Id = "tile1234", Name = "KeepMe", Kind = "clock" });
        legacyBoard.Save(Path.Combine(oldDir, "board.json"));

        Assert.True(Installer.MigrateFrom(oldDir, newDir));
        Assert.False(Installer.MigrateFrom(oldDir, newDir)); // Idempotent second call

        var migratedBoard = Board.Load(Path.Combine(newDir, "board.json"));
        Assert.NotNull(migratedBoard);
        Assert.Equal("KeepMe", migratedBoard!.Tiles[0].Name);
        Assert.Equal(Path.Combine(newDir, "old-wallpaper.jpg"), migratedBoard.Match.OldWallpaper);
        Assert.True(File.Exists(Path.Combine(newDir, "widgets", "custom.json")));
        Assert.True(File.Exists(Path.Combine(newDir, "pins", "g.ico")));
        Assert.True(File.Exists(Path.Combine(newDir, "running-icons", "before.json")));

        // Encrypted DB & DPAPI DEK copied to newDir must open and decrypt with all rows intact.
        using (var migratedDb = new ContextDb(Path.Combine(newDir, "deskspace")))
        {
            migratedDb.Open();
            Assert.Equal(1, migratedDb.EntityCount());
            Assert.NotEmpty(migratedDb.SearchFts("migrated"));
        }
    }
}
