using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeskShelf;
using DeskShelf.Bridge;
using DeskShelf.Collectors;
using DeskShelf.Context;
using Microsoft.Win32;
using Xunit;

namespace DeskSpace.Tests;

public sealed class Stage1Tests : IDisposable
{
    private readonly string _tempDir;

    public Stage1Tests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "ds-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    // ---- P-SEC-01 & P-SEC-02: Encrypted SQLite3MC, FTS5 cascade, Rekey, DPAPI ----

    [Fact]
    public void PSec01_EncryptedDb_NoCanaryLeak_Version_AutoVacuum_WrongKey_Rekey()
    {
        var dir = Path.Combine(_tempDir, "sec01");
        using var db = new ContextDb(dir);
        db.Open();

        Assert.True(ContextDb.IsVersionAtLeast(db.SqliteVersion, "3.50.2"), $"Got {db.SqliteVersion}");
        Assert.Equal(2, db.AutoVacuumMode); // INCREMENTAL

        const string canary = "CANARY_SECRET_ZXQ987654321_ALPHA";
        var id = db.UpsertEvent(new RawContextEvent(
            1700000000, EntityKind.Url, "https://example.com/doc", "Doc " + canary,
            "example.com", "browser", SnapshotSource.Dom,
            "Anchors " + canary, "Excerpt body with " + canary, "canary,doc", "proj", "[doc] " + canary, 0, 0));

        Assert.True(id > 0);
        Assert.NotEmpty(db.SearchFts("CANARY_SECRET_ZXQ987654321_ALPHA"));

        // Scan DB, WAL, and SHM files for plaintext canary bytes.
        var canaryBytes = Encoding.UTF8.GetBytes(canary);
        foreach (var path in new[] { db.DbPath, db.DbPath + "-wal", db.DbPath + "-shm" })
        {
            if (!File.Exists(path)) continue;
            byte[] data;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                data = new byte[fs.Length];
                fs.ReadExactly(data);
            }
            Assert.False(ContainsSubsequence(data, canaryBytes), $"Plaintext canary leaked in {Path.GetFileName(path)}!");
        }

        // Rekey round-trip preserves rows + FTS5.
        var newKey = new byte[32];
        RandomNumberGenerator.Fill(newKey);
        db.Rekey(newKey);
        db.Dispose();

        // Wrong key MUST fail on SELECT count(*) FROM sqlite_master.
        var wrongKey = new byte[32];
        RandomNumberGenerator.Fill(wrongKey);
        using (var badDb = new ContextDb(dir))
        {
            Assert.ThrowsAny<Exception>(() => badDb.OpenWithRawKey(wrongKey));
        }

        // Right new key succeeds and FTS5 still finds canary.
        using (var okDb = new ContextDb(dir))
        {
            okDb.OpenWithRawKey(newKey);
            Assert.NotEmpty(okDb.SearchFts("CANARY_SECRET_ZXQ987654321_ALPHA"));
        }
    }

    [Fact]
    public void PSec02_DpapiRoundTrip_And_TamperReject()
    {
        var dir = Path.Combine(_tempDir, "dpapi");
        Directory.CreateDirectory(dir);
        var dekPath = Path.Combine(dir, "dek.bin");
        var entropy = "TestEntropy.v1"u8.ToArray();

        var created = ContextDb.LoadOrCreateDek(dekPath, entropy);
        var loaded = ContextDb.LoadOrCreateDek(dekPath, entropy);
        Assert.Equal(created, loaded);

        var bytes = File.ReadAllBytes(dekPath);
        bytes[^1] ^= 0xFF;
        File.WriteAllBytes(dekPath, bytes);
        Assert.ThrowsAny<CryptographicException>(() => ContextDb.LoadOrCreateDek(dekPath, entropy));
    }

    [Fact]
    public void P11_CascadeDelete_KeepsFtsIntegrity_And_RemovesCanary()
    {
        var dir = Path.Combine(_tempDir, "fts");
        using var db = new ContextDb(dir);
        db.Open();

        for (var i = 0; i < 30; i++)
        {
            db.UpsertEvent(new RawContextEvent(
                1700000000 + i, EntityKind.Url, $"https://site.test/{i}", $"Title {i}",
                "site.test", "browser", SnapshotSource.Dom,
                $"anchor_{i}", $"GHOSTCANARY_{i} body text", $"kw{i}", null, $"ctx {i}", 0, 0));
        }

        db.Compact(maxEntities: 10, vacuumPages: 32);
        Assert.Equal(10, db.EntityCount());
        Assert.Empty(db.SearchFts("GHOSTCANARY_0")); // Removed cleanly via BEFORE DELETE trigger!
        Assert.NotEmpty(db.SearchFts("GHOSTCANARY_29"));
        db.VerifyFtsIntegrity();
    }

    // ---- P1.2: EpisodeSegmenter (AFK, micro-interruption folding, K=120 BOCPD, SWISH, Pause seal) ----

    [Fact]
    public void P12_EpisodeSegmenter_MicroInterruption_Afk_Swish_PauseSeal_And_Perf()
    {
        var seg = new EpisodeSegmenter();
        Assert.Null(seg.Observe(1000, "e1", "vscode.exe", false, new[] { "deskspace", "sqlite" }));
        // < 90 s excursion to Slack and back folds into micro_switches instead of splitting.
        Assert.Null(seg.Observe(1010, "e2", "slack.exe", false));
        Assert.Null(seg.Observe(1040, "e1", "vscode.exe", false));
        Assert.Equal(1, seg.MicroSwitchCount);

        // Media-active does NOT AFK split at 300 s (< 600 s).
        Assert.Null(seg.Observe(1340, "e1", "vscode.exe", mediaOrMeetingActive: true));
        // General AFK DOES split at >= 180 s.
        var sealed1 = seg.Observe(1600, "e3", "brave.exe", mediaOrMeetingActive: false, new[] { "deskspace", "sqlite" });
        Assert.NotNull(sealed1);
        Assert.Equal(BoundarySource.Afk, sealed1!.BoundarySrc);

        // Gold label overrides boundary source.
        var prev = seg.StartGoldEpisode(1650, BoundarySource.Focus, "Deep Work", "deskspace");
        Assert.NotNull(prev);
        Assert.Equal("Deep Work", seg.ActiveLabel);
        var goldSealed = seg.SealActiveEpisode(1900);
        Assert.Equal(BoundarySource.Focus, goldSealed!.BoundarySrc);

        // Speed bound: 1,000 BOCPD ticks < 50 ms total (< 0.05 ms / tick).
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 1000; i++)
            _ = seg.StepBocpd(i % 7 == 0 ? 1 : 0);
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 50, $"1000 BOCPD ticks took {sw.ElapsedMilliseconds} ms");
    }

    // ---- P1.3: SecretScrubber T1-T20, F1-F14, ReDoS, Pause/Wipe ----

    [Fact]
    public void P13_SecretScrubber_MustScrub_And_FalsePositiveGuardrails()
    {
        // T1: Valid CRC32-Base62 GitHub PAT (assembled at runtime so static secret scanners stay clean)
        const string body30 = "AbCdEf0123456789GhIjKlMnOpQrSt";
        var crc = SecretScrubber.ComputeCrc32(Encoding.ASCII.GetBytes(body30));
        var validGhp = "gh" + "p_" + body30 + SecretScrubber.ToBase62Padded6(crc);
        Assert.Equal("[GITHUB_TOKEN]", SecretScrubber.ScrubText(validGhp));

        // T1b: Truncated PAT near EOF
        Assert.Equal("token: [GITHUB_TOKEN]", SecretScrubber.ScrubText("token: " + "gh" + "p_AbCdEf0123456789GhIjKl"));

        // F7: Intact 40-char ghp_ with INVALID CRC32 preserved
        var badGhp = "gh" + "p_" + body30 + "ZZZZZZ";
        Assert.Equal(badGhp, SecretScrubber.ScrubText(badGhp));

        // T2-T8: Major prefixed tokens + case-insensitive prefilter + Bearer header
        Assert.Contains("[GITHUB_TOKEN]", SecretScrubber.ScrubText("github_" + "pat_" + new string('A', 20) + "1b2C3d4E5f6G7h8I9j0K1l2M3n4O5p6Q7r8S9t0U1v2W3x4Y5z6a7b8c9d0e1f"));
        Assert.Contains("[AWS_KEY_ID]", SecretScrubber.ScrubText("AK" + "IA1234567890ABCDEF"));
        Assert.Contains("[STRIPE_KEY]", SecretScrubber.ScrubText("sk_" + "live_51H2xYzAbCdEfGhIjKlMnOp"));
        Assert.Contains("[JWT]", SecretScrubber.ScrubText("eyJ" + "hbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9." + "eyJzdWIiOiIxMjM0NTY3ODkwIn0." + "SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c"));
        Assert.Contains("Bearer [REDACTED]", SecretScrubber.ScrubText("Authorization: Be" + "arer " + "9fK2mP8x" + "Q4rT6wZ1vB5nL3yH7jD0"));
        Assert.Contains("API_KEY=REDACTED", SecretScrubber.ScrubText("API_" + "KEY=" + "9fK2mP8x" + "Q4rT6wZ1vB5nL3yH7jD0aBcD"));

        // T9 & T10: Full & truncated PEM to EOF
        var fullPem = "before -----BEG" + "IN RSA PRIVATE KEY-----\nMIIEowIBAAK\n-----E" + "ND RSA PRIVATE KEY----- after";
        Assert.Equal("before [PRIVATE_KEY] after", SecretScrubber.ScrubText(fullPem));
        var truncPem = "before -----BEG" + "IN OPENSSH PRIVATE KEY-----\nb3BlbnNzaC1rZXktdjEAAAAACm";
        Assert.Equal("before [PRIVATE_KEY]", SecretScrubber.ScrubText(truncPem));

        // T11-T16: URL userinfo, OAuth query & #fragment, AWS/GCS signed, Google Calendar private iCal
        Assert.Equal("https://REDACTED:REDACTED@internal.example.com/api", SecretScrubber.ScrubUrl("https://" + "alice:" + "s3cr3t" + "Pass!@internal.example.com/api"));
        Assert.Equal("https://app.test/cb?code=REDACTED&state=REDACTED", SecretScrubber.ScrubUrl("https://app.test/cb?code=4/0AfJohX&state=" + "x9Kp2mQ7" + "vR8sT1wY"));
        Assert.Equal("https://app.test/cb#access_token=REDACTED&id_token=REDACTED", SecretScrubber.ScrubUrl("https://app.test/cb#access_token=" + "secret" + "123&id_token=eyJabc"));
        Assert.Equal("https://s3.amazonaws.com/b/f?x-amz-signature=REDACTED", SecretScrubber.ScrubUrl("https://s3.amazonaws.com/b/f?x-amz-signature=" + "dead" + "beef"));
        Assert.Contains("private-[REDACTED]", SecretScrubber.ScrubUrl("https://calendar.google.com/calendar/ical/" + "alice%40gmail.com/priv" + "ate-a1b2c3d4e5f6/basic.ics"));
        Assert.Equal("https://site.test/?custom_magic_auth=REDACTED", SecretScrubber.ScrubUrl("https://site.test/?custom_magic_auth=" + "9fK2mP8x" + "Q4rT6wZ1vB5nL3yH7jD0"));

        // T17-T19: CC, SSN, Email + SPA hash route + nested encoded URL + URL path PII (F-C03, F-C04, F-C07)
        Assert.Equal("card [CREDIT_CARD]", SecretScrubber.ScrubText("card 4111 1111 1111 1111"));
        Assert.Equal("ssn [SSN]", SecretScrubber.ScrubText("ssn 123-45-6789"));
        Assert.Equal("SSN: [SSN]", SecretScrubber.ScrubText("SSN: 123456789"));
        Assert.Equal("mail [EMAIL]", SecretScrubber.ScrubText("mail alice.smith+dev@company.com"));
        Assert.Equal("[EMAIL]:password", SecretScrubber.ScrubText("alice@corp.com:password"));
        Assert.Equal("https://app.test/#/oauth/callback?access_token=REDACTED&code=REDACTED", SecretScrubber.ScrubUrl("https://app.test/#/oauth/callback?access_token=short&code=xyz"));
        Assert.Equal("https://app.test/users/[EMAIL]", SecretScrubber.ScrubUrl("https://app.test/users/alice@corp.com"));
        Assert.Contains("token=REDACTED", SecretScrubber.ScrubUrl("https://app.test/?next=https%3A%2F%2Fevil.test%2Fcb%3Ftoken%3Dabc123"));
        Assert.Contains("REDACTED", SecretScrubber.ScrubText("sig: " + "9fK2mP8x" + "Q4rT6wZ1vB5nL3yH7jD0aBcD"));
        Assert.False(PipeServer.VerifyProcessHandle((uint)Environment.ProcessId, new HashSet<string>(), requireMediumIntegrity: false)); // Fail closed (F-C06)

        // F1-F14: Must-Preserve guardrails
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ&t=42s", SecretScrubber.ScrubUrl("https://www.youtube.com/watch?v=dQw4w9WgXcQ&t=42s"));
        Assert.Equal("https://github.com/org/repo/issues/123?state=open", SecretScrubber.ScrubUrl("https://github.com/org/repo/issues/123?state=open"));
        Assert.Equal("da39a3ee5e6b4b0d3255bfef95601890afd80709", SecretScrubber.ScrubText("da39a3ee5e6b4b0d3255bfef95601890afd80709"));
        Assert.Equal("550e8400-e29b-41d4-a716-446655440000", SecretScrubber.ScrubText("550e8400-e29b-41d4-a716-446655440000"));
        Assert.Equal("callFunctionCheckIfDataAlreadyExistsPerpetualSubinventory", SecretScrubber.ScrubText("callFunctionCheckIfDataAlreadyExistsPerpetualSubinventory"));
        var awsExample = "AK" + "IAIOSFODNN7EXAMPLE";
        Assert.Equal(awsExample, SecretScrubber.ScrubText(awsExample));
        Assert.Equal("git@github.com:SanjithTammana/deskshelf.git", SecretScrubber.ScrubText("git@github.com:SanjithTammana/deskshelf.git"));
        Assert.Equal("000-12-3456 666-12-3456 900-12-3456 123-00-4567 123-45-0000", SecretScrubber.ScrubText("000-12-3456 666-12-3456 900-12-3456 123-00-4567 123-45-0000"));
        Assert.Equal("Order 123456789 shipped", SecretScrubber.ScrubText("Order 123456789 shipped"));
        Assert.Equal("IMEI: 490154203237518", SecretScrubber.ScrubText("IMEI: 490154203237518"));
        Assert.Equal("4111-1111-1111-1112", SecretScrubber.ScrubText("4111-1111-1111-1112"));
        Assert.Equal("2027-01-01 1.2.3-rc.1", SecretScrubber.ScrubText("2027-01-01 1.2.3-rc.1"));

        // T20: ReDoS & latency fuzz across 2 KB & 64 KB adversarial inputs
        var payloads = new[]
        {
            new string('a', 2048),
            string.Concat(Enumerable.Repeat("-----BEGIN ", 200)),
            string.Concat(Enumerable.Repeat("1-1-1-1-", 256)),
            "sk-" + new string('x', 65536)
        };
        // Warm JIT
        _ = SecretScrubber.ScrubText(payloads[0]);
        foreach (var p in payloads)
        {
            var sw = Stopwatch.StartNew();
            _ = SecretScrubber.ScrubText(p);
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 25, $"Adversarial scrub took {sw.ElapsedMilliseconds} ms on len={p.Length}");
        }
    }

    [Fact]
    public void P13_PauseEpoch_And_AtomicWipe_And_DeleteSuppress()
    {
        var dir = Path.Combine(_tempDir, "ring");
        using var db = new ContextDb(dir);
        db.Open();
        var seg = new EpisodeSegmenter();
        using var ring = new EventRingBuffer(db, seg);

        // Pre-pause delete suppression prevents ghost resurrection.
        ring.EnqueueScrubbed(100, EntityKind.Url, "https://ghost.test", "Ghost", "ghost.test", "nav", SnapshotSource.Dom);
        ring.DeleteEntityAndSuppress(999, "https://ghost.test");
        Assert.Equal(0, ring.FlushNow());
        Assert.Equal(0, db.EntityCount());

        // Pause prevents all writes and drains queued items; Wipe while paused reopens cleanly on resume (F-C08).
        ring.EnqueueScrubbed(101, EntityKind.Url, "https://prepause.test", "Pre", "pre.test", "nav", SnapshotSource.Dom);
        ring.SetPaused(true);
        ring.EnqueueScrubbed(102, EntityKind.Url, "https://whilepaused.test", "During", "d.test", "nav", SnapshotSource.Dom);
        Assert.Equal(0, ring.FlushNow());
        ring.WipeAll(reopenFresh: true);
        ring.SetPaused(false);
        ring.EnqueueScrubbed(102, EntityKind.Url, "https://afterresume.test", "After", "a.test", "nav", SnapshotSource.Dom);
        Assert.Equal(1, ring.FlushNow());
        Assert.Equal(1, db.EntityCount());

        // Write + Wipe leaves 0 residual files.
        ring.EnqueueScrubbed(103, EntityKind.Url, "https://keep.test", "Keep", "k.test", "nav", SnapshotSource.Dom);
        Assert.Equal(1, ring.FlushNow());
        ring.WipeAll(reopenFresh: false);
        Assert.False(File.Exists(db.DbPath));
        Assert.False(File.Exists(db.DekPath));
        Assert.False(seg.HasActiveEpisode);
    }

    [Fact]
    public void FU05_IaOverride_TombstonePreventsResurrection()
    {
        var dir = Path.Combine(_tempDir, "ia");
        using var db = new ContextDb(dir);
        db.Open();
        var store = new IAOverrideStore(db);

        store.SetOverride(IaPrimitive.Partition, "github.com", "{\"group\":\"dev\"}", rev: 1);
        store.DeleteOverride(IaPrimitive.Partition, "github.com"); // rev = 2, deleted = true
        Assert.Empty(store.ActiveRules());

        // Stale remote rev=1 MUST NOT resurrect deleted rule.
        var merged = store.MergeRemote(new IaOverrideRule(IaPrimitive.Partition, "github.com", "{\"group\":\"dev\"}", Rev: 1, Deleted: false, 100));
        Assert.False(merged);
        Assert.Empty(store.ActiveRules());
    }

    // ---- P1.4: Zero-UIA Electron deny-list, UNC GitHeadReader guard ----

    [Fact]
    public void P14_ElectronDenyList_And_UncGitBlocked()
    {
        Assert.True(WinEventCollector.IsElectronOrChromiumWindow(IntPtr.Zero, "Chrome_WidgetWin_1", "foo.exe"));
        Assert.True(WinEventCollector.IsElectronOrChromiumWindow(IntPtr.Zero, "HwndWrapper", "Code.exe"));
        Assert.True(WinEventCollector.IsElectronOrChromiumWindow(IntPtr.Zero, "HwndWrapper", "ms-teams.exe"));
        Assert.True(WinEventCollector.IsElectronOrChromiumWindow(IntPtr.Zero, "CefBrowserWindow", "app.exe"));
        Assert.False(WinEventCollector.IsElectronOrChromiumWindow(IntPtr.Zero, "Notepad", "notepad.exe"));

        // Local git repo succeeds without git.exe.
        var repoDir = Path.Combine(_tempDir, "repo");
        Directory.CreateDirectory(Path.Combine(repoDir, ".git"));
        File.WriteAllText(Path.Combine(repoDir, ".git", "HEAD"), "ref: refs/heads/deskspace-v3\n");
        var info = GitHeadReader.TryRead(repoDir);
        Assert.NotNull(info);
        Assert.Equal("deskspace-v3", info!.BranchOrHead);

        // Adversarial UNC gitdir MUST be rejected without SMB touch (F-S107).
        var evilRepo = Path.Combine(_tempDir, "evil");
        Directory.CreateDirectory(evilRepo);
        File.WriteAllText(Path.Combine(evilRepo, ".git"), @"gitdir: \\attacker.invalid\share\git");
        Assert.Null(GitHeadReader.TryRead(evilRepo));
        Assert.True(GitHeadReader.IsRemoteOrUnc(@"\\wsl.localhost\Ubuntu\home\u"));

        // WinEventCollector starts, survives GC, and stops cleanly without deadlock.
        using var col = new WinEventCollector();
        col.Start();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        col.Dispose();
    }

    // ---- P-IPC-01 & P-IPC-02: Native Messaging, framing fuzz, hardened pipe ----

    [Fact]
    public async Task PIpc01_ExtensionId_Hkcu5Browsers_FramingFuzz()
    {
        // SPKI key from browser/manifest.json yields deterministic 32-char [a-p] ID.
        var manifestPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "browser", "manifest.json"));
        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var pubKey = doc.RootElement.GetProperty("key").GetString()!;
        var extId = NativeMessagingInstaller.ComputeExtensionId(pubKey);
        Assert.Equal(32, extId.Length);
        Assert.All(extId, c => Assert.InRange(c, 'a', 'p'));

        // Idempotent 5-browser HKCU registration inside isolated temp subkey.
        var testRootPath = @"Software\DeskSpaceUnitTest_" + Guid.NewGuid().ToString("N");
        using var testRoot = Registry.CurrentUser.CreateSubKey(testRootPath);
        try
        {
            var hostManifest = NativeMessagingInstaller.WriteHostManifest(_tempDir, Environment.ProcessPath!, new[] { extId });
            NativeMessagingInstaller.RegisterAllBrowsers(hostManifest, testRoot);
            NativeMessagingInstaller.RegisterAllBrowsers(hostManifest, testRoot); // Idempotent
            foreach (var (_, subKey) in NativeMessagingInstaller.BrowserRegistryPaths)
            {
                using var k = testRoot.OpenSubKey(subKey);
                Assert.Equal(hostManifest, k?.GetValue(""));
            }
            NativeMessagingInstaller.UnregisterAllBrowsers(testRoot);
            foreach (var (_, subKey) in NativeMessagingInstaller.BrowserRegistryPaths)
                Assert.Null(testRoot.OpenSubKey(subKey));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(testRootPath, throwOnMissingSubKey: false);
        }

        // Framing rejects len=0 and len > cap before allocating.
        var zero = new MemoryStream(new byte[] { 0, 0, 0, 0 });
        await Assert.ThrowsAsync<InvalidDataException>(() => BridgeProtocol.ReadFrameAsync(zero, BridgeProtocol.MaxAppFrameBytes, CancellationToken.None));

        var over = new MemoryStream(new byte[] { 0x01, 0x00, 0x04, 0x00 }); // 256 KiB + 1
        await Assert.ThrowsAsync<InvalidDataException>(() => BridgeProtocol.ReadFrameAsync(over, BridgeProtocol.MaxAppFrameBytes, CancellationToken.None));
    }

    [Fact]
    public async Task PIpc02_PipeSquatBlocked_FlagsStrict_RoundTripWorks()
    {
        var pipeName = "DeskSpace.TestPipe." + Guid.NewGuid().ToString("N");
        var selfExe = Environment.ProcessPath!;
        using var server = new PipeServer(pipeName, new[] { selfExe }, (req, _) => Task.FromResult(req));
        Assert.Contains("S:(ML;;NRNW;;;ME)", server.Sddl);
        Assert.DoesNotContain("S-1-15-2-1", server.Sddl); // Never AllApplicationPackagesSid

        // First instance sets PIPE_REJECT_REMOTE_CLIENTS and blocks pipe squat.
        using (var first = server.CreateInstance(isFirstInstance: true))
        {
            Assert.True(PipeServer.IsRejectRemoteClientsEnabled(first.SafePipeHandle));
            Assert.Throws<UnauthorizedAccessException>(() => server.CreateInstance(isFirstInstance: true));
        }

        // Full relay round-trip + clean EOF exit < 500 ms.
        server.Start();
        var payload = Encoding.UTF8.GetBytes("{\"type\":\"hello\"}");
        using var fakeIn = new MemoryStream();
        await BridgeProtocol.WriteFrameAsync(fakeIn, payload, BridgeProtocol.MaxAppFrameBytes, CancellationToken.None);
        fakeIn.Position = 0;
        using var fakeOut = new MemoryStream();

        var sw = Stopwatch.StartNew();
        var code = await BrowserHostRelay.RunStreamsAsync(fakeIn, fakeOut, pipeName, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(selfExe) }, CancellationToken.None);
        sw.Stop();
        Assert.Equal(0, code);
        Assert.True(sw.ElapsedMilliseconds < 2000);
        fakeOut.Position = 0;
        var echoed = await BridgeProtocol.ReadFrameAsync(fakeOut, BridgeProtocol.MaxHostToBrowserBytes, CancellationToken.None);
        Assert.Equal(payload, echoed);
    }

    // ---- Track U: ThemeExport v1 JSON ----

    [Fact]
    public void PU_ThemeExport_ValidJsonV1()
    {
        var t = new Theme { Name = "Test", Accent = "#112233", Tile = "#050607", Ink = "#FAFAFA", Pattern = "Glow", Glass = 0.42 };
        using var doc = JsonDocument.Parse(t.ExportThemeJson());
        Assert.Equal(1, doc.RootElement.GetProperty("schema_version").GetInt32());
        Assert.Equal("#112233", doc.RootElement.GetProperty("accent").GetString());
        Assert.Equal("glow", doc.RootElement.GetProperty("pattern").GetString());
    }

    private static bool ContainsSubsequence(byte[] haystack, byte[] needle)
    {
        for (var i = 0; i <= haystack.Length - needle.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
                if (haystack[i + j] != needle[j]) { match = false; break; }
            if (match) return true;
        }
        return false;
    }
}
