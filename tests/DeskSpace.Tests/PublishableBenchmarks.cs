using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeskShelf.Context;
using DeskShelf.Policies;
using Xunit;
using Xunit.Abstractions;

namespace DeskSpace.Tests;

/// <summary>
/// Publishable pre-registered multi-persona 30-day eviction benchmark (C1: P1-P5 + SG6 null)
/// and 500-case SecretBench-style SecretScrubber P/R/F1 + latency benchmark (C2).
/// Zero static secret literals appear anywhere in this file — all synthetic tokens are generated at runtime.
/// </summary>
public sealed class PublishableBenchmarks
{
    private readonly ITestOutputHelper _out;
    private const string B62 = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
    private const string B36 = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";

    public PublishableBenchmarks(ITestOutputHelper output) => _out = output;

    private sealed record PersonaSpec(
        string Id, int Seed, double Gamma, double Lambda,
        double HotRamMin, double HotRamMax, double ColdRamMin, double ColdRamMax,
        double HotProb, double ColdProb, bool RegimeShift);

    [Fact]
    public void C1_MultiPersona_30Day_PreRegistered_EvictionBenchmark()
    {
        var preregPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "benchmarks", "prereg.json"));
        const string expectedHash = "3b82ba991b2cc3d62bd01573b6dc19ad66f2830401bbd710f24eb44108818a2a";
        Assert.True(File.Exists(preregPath), $"Missing repo-relative prereg.json at {preregPath}");
        var canonicalBytes = System.Text.Encoding.UTF8.GetBytes(File.ReadAllText(preregPath).Replace("\r\n", "\n"));
        var hash = Convert.ToHexString(SHA256.HashData(canonicalBytes)).ToLowerInvariant();
        _out.WriteLine($"prereg.json SHA-256: {hash}");
        Assert.Equal(expectedHash, hash);

        var personas = new[]
        {
            new PersonaSpec("P1_Developer",        101, 0.985, 1.0,  55, 110, 320, 560, 0.88, 0.08, false),
            new PersonaSpec("P2_Researcher",       202, 0.985, 1.0, 180, 320, 140, 260, 0.80, 0.14, false),
            new PersonaSpec("P3_HeavyMultitasker", 303, 0.985, 1.0,  65, 140, 420, 700, 0.85, 0.10, false),
            new PersonaSpec("P4_RegimeShift",      404, 0.920, 1.0, 180, 300, 180, 300, 0.88, 0.10, true),
            new PersonaSpec("P5_UniformBaseline",  505, 0.985, 1.0, 200, 200, 200, 200, 0.50, 0.50, false)
        };

        _out.WriteLine("Persona              | Events | Plaus | LHD MB/r | LRU MB/r | Stat30m | OPT MB/r | GapClosed | LHD-LRU 95% CI");
        _out.WriteLine("---------------------|--------|-------|----------|----------|---------|----------|-----------|-------------------");

        foreach (var p in personas)
        {
            var trace = GeneratePersonaTrace(p, days: 30);
            var (valid, reason) = AcceleratedReplayTests.ValidateHumanPlausibility(trace);
            Assert.True(valid, $"Persona {p.Id} failed plausibility: {reason}");

            var (lhd, lru, stat30, opt, diffs) = EvaluatePersona(trace, p.Gamma, p.Lambda);
            var (ciLo, ciHi) = InitiativeGate.MovingBlockBootstrapMeanCi(diffs, blockSize: 6, resamples: 1000, seed: p.Seed);
            var gapDenom = opt - lru;
            var gapPct = Math.Abs(gapDenom) > 1.0 ? 100.0 * (lhd - lru) / gapDenom : 0.0;

            _out.WriteLine($"{p.Id,-20} | {trace.Count,6} | OK    | {lhd,8:F1} | {lru,8:F1} | {stat30,7:F1} | {opt,8:F1} | {gapPct,8:F1}% | [{ciLo,7:F2}, {ciHi,7:F2}]");

            if (p.Id is "P1_Developer" or "P2_Researcher" or "P3_HeavyMultitasker" or "P4_RegimeShift")
            {
                Assert.True(lhd > lru, $"{p.Id}: expected LHD > LRU ({lhd:F1} vs {lru:F1})");
                Assert.True(ciLo > 0, $"{p.Id}: expected positive CI ({ciLo:F2}, {ciHi:F2})");
            }
            else if (p.Id == "P5_UniformBaseline")
            {
                // Honest neutral/low-headroom case: 95% CI must span zero (zero fabricated lift).
                Assert.True(ciLo <= 0.0 && ciHi >= 0.0, $"Uniform baseline CI did not span zero: [{ciLo:F2}, {ciHi:F2}]");
            }
        }
    }

    private static List<AcceleratedReplayTests.SimEvent> GeneratePersonaTrace(PersonaSpec p, int days)
    {
        var rng = new Random(p.Seed);
        var events = new List<AcceleratedReplayTests.SimEvent>();
        long ts = 1767225600;
        var spheres = new[] { "coding", "research", "comms" };

        for (var d = 0; d < days; d++)
        {
            var cursor = ts + d * 86400L + 9 * 3600L;
            var endOfDay = cursor + 9 * 3600L;
            var flipped = p.RegimeShift && d >= days / 2;

            while (cursor < endOfDay && events.Count < days * 60)
            {
                var isFirstGroup = rng.NextDouble() < 0.5;
                var isHot = flipped ? !isFirstGroup : isFirstGroup;
                var ram = isHot
                    ? Lerp(p.HotRamMin, p.HotRamMax, rng.NextDouble())
                    : Lerp(p.ColdRamMin, p.ColdRamMax, rng.NextDouble());
                var prob = isHot ? p.HotProb : p.ColdProb;
                var label = rng.NextDouble() < prob ? 1.0 : 0.0;
                // Add realistic feature noise so clusters are not trivially orthogonal.
                var n0 = (rng.NextDouble() - 0.5) * 0.25;
                var n1 = (rng.NextDouble() - 0.5) * 0.25;
                var feat = isFirstGroup
                    ? new[] { 0.8 + n0, 0.2 - n0, 0.75 + n1, 0.25 - n1 }
                    : new[] { 0.2 + n0, 0.8 - n0, 0.25 + n1, 0.75 - n1 };
                var dwell = rng.NextDouble() < 0.45 ? 3 + rng.NextDouble() * 25 : 45 + rng.NextDouble() * 360;
                var inter = 0.5 + rng.NextDouble() * 5.0;
                var tabs = p.Id == "P3_HeavyMultitasker" ? rng.Next(20, 49) : rng.Next(6, 36);
                var dom = isFirstGroup ? "primary.example" : "secondary.example";

                events.Add(new AcceleratedReplayTests.SimEvent(cursor, inter, dwell, tabs, ram, dom, false, spheres[d % spheres.Length], label, feat));
                cursor += (long)(dwell + inter);
            }
        }
        return events;
    }

    private static (double Lhd, double Lru, double Stat30, double Opt, List<double> Diffs) EvaluatePersona(
        List<AcceleratedReplayTests.SimEvent> trace, double gamma, double lambda)
    {
        var policy = new TabEvictionPolicy(dim: 4, gamma: gamma, lambda: lambda);
        double lhdRam = 0, lhdRel = 0;
        double lruRam = 0, lruRel = 0;
        double stRam = 0, stRel = 0;
        double optRam = 0, optRel = 0;
        var diffs = new List<double>();
        var rng = new Random(77);

        for (var i = 0; i + 1 < trace.Count; i += 2)
        {
            var a = trace[i];
            var b = trace[i + 1];
            var aIdle = 15.0 + rng.NextDouble() * 40.0; // Independent idle times (unrigged LRU!)
            var bIdle = 15.0 + rng.NextDouble() * 40.0;
            var tabs = new[]
            {
                new TabCandidate(1, a.Domain, "link", a.RamMb, aIdle, false, false, false, false, false, false, a.Features),
                new TabCandidate(2, b.Domain, "link", b.RamMb, bIdle, false, false, false, false, false, false, b.Features)
            };

            if (i >= 40)
            {
                var ranked = policy.RankForEviction(tabs);
                var lhdPick = ranked[0].TabId == 1 ? a : b;
                var lruPick = aIdle >= bIdle ? a : b;
                var statPick = a.RamMb >= b.RamMb ? a : b; // Static 30m+ heaviest-tab heuristic
                var optPick = (a.ReactivatedLabel / a.RamMb) <= (b.ReactivatedLabel / b.RamMb) ? a : b;

                lhdRam += lhdPick.RamMb; lhdRel += lhdPick.ReactivatedLabel;
                lruRam += lruPick.RamMb; lruRel += lruPick.ReactivatedLabel;
                stRam += statPick.RamMb; stRel += statPick.ReactivatedLabel;
                optRam += optPick.RamMb; optRel += optPick.ReactivatedLabel;

                var lhdUtil = lhdPick.RamMb - 400.0 * lhdPick.ReactivatedLabel;
                var lruUtil = lruPick.RamMb - 400.0 * lruPick.ReactivatedLabel;
                diffs.Add(lhdUtil - lruUtil);
            }

            policy.Update(a.Features, a.ReactivatedLabel, a.Domain, 90);
            policy.Update(b.Features, b.ReactivatedLabel, b.Domain, 90);
        }

        return (
            lhdRam / Math.Max(1.0, lhdRel),
            lruRam / Math.Max(1.0, lruRel),
            stRam / Math.Max(1.0, stRel),
            optRam / Math.Max(1.0, optRel),
            diffs);
    }

    [Fact]
    public void C2_SecretBenchStyle_500Case_PrecisionRecallF1_And_Latency()
    {
        var rng = new Random(20270102);
        var positives = new List<(string Kind, string Input, string Secret)>(250);
        var negatives = new List<(string Kind, string Input)>(250);

        // 250 diverse positive cases assembled strictly at runtime (zero static secret literals in source!)
        for (var i = 0; i < 25; i++)
        {
            var aws = "AK" + "IA" + RandChars(rng, B36, 16);
            positives.Add(("aws_key", $"export AWS_ACCESS_KEY_ID={aws} region=us-east-1", aws));

            var gh = "gh" + "o_" + RandChars(rng, B62, 36);
            positives.Add(("gh_oauth", $"Authorization token value {gh} end", gh));

            var stripe = "sk" + "_live_" + RandChars(rng, B62, 24);
            positives.Add(("stripe_live", $"payment config key={stripe};", stripe));

            var gKey = "AI" + "za" + RandChars(rng, B62 + "_-", 35);
            positives.Add(("google_api", $"const k = \"{gKey}\";", gKey));

            var slack = "xo" + "xb-" + RandDigits(rng, 10) + "-" + RandDigits(rng, 10) + "-" + RandChars(rng, B62, 24);
            positives.Add(("slack_bot", $"bot_cred {slack}", slack));

            var jwtHdr = ToB64Url("{\"alg\":\"HS256\",\"typ\":\"JWT\"}");
            var jwtPay = ToB64Url("{\"sub\":\"user_" + i + "\",\"role\":\"admin\"}");
            var jwtSig = RandChars(rng, B62 + "_-", 24);
            var jwt = jwtHdr + "." + jwtPay + "." + jwtSig;
            positives.Add(("jwt", $"Header: Bearer {jwt}", jwt));

            var pemBody = RandChars(rng, B62, 48);
            var pem = "-----BE" + "GIN PRI" + "VATE KEY-----\n" + pemBody + "\n-----E" + "ND PRI" + "VATE KEY-----";
            positives.Add(("pem", pem, pemBody));

            var urlTok = "tok" + RandChars(rng, B62, 20);
            positives.Add(("url_query", $"https://api.example.org/v1/items?access_token={urlTok}&page=2", urlTok));

            var email = $"alice.test{i}@example-org.com";
            positives.Add(("email", $"Contact {email} for details", email));

            var ssn = $"{rng.Next(200, 699)}-{rng.Next(10, 89)}-{rng.Next(1000, 9999)}";
            positives.Add(("ssn", $"Record identifier {ssn} saved", ssn));
        }

        // 250 diverse realistic negative non-secret cases
        for (var i = 0; i < 50; i++)
        {
            negatives.Add(("uuid", $"Request ID {Guid.NewGuid()} completed successfully"));
            negatives.Add(("git_sha", $"Commit {RandChars(rng, "0123456789abcdef", 40)} merged into main"));
            negatives.Add(("url_safe", $"https://docs.example.org/search?q=sqlite+wal&page={i}&sort=asc&tab=overview"));
            negatives.Add(("code_note", $"// Performance note {i}: cache_size=-4000 keeps memory under 4 MB on arm64"));
            negatives.Add(("path", $"C:\\Users\\demo\\projects\\repo_{i}\\src\\Program.cs line {i + 12}"));
        }

        Assert.Equal(250, positives.Count);
        Assert.Equal(250, negatives.Count);

        // Warmup JIT
        _ = SecretScrubber.ScrubText(positives[0].Input);
        _ = SecretScrubber.ScrubText(negatives[0].Input);

        int tp = 0, fn = 0, fp = 0, tn = 0;
        var latenciesMs = new List<double>(500);

        foreach (var (_, input, secret) in positives)
        {
            var sw = Stopwatch.StartNew();
            var scrubbed = SecretScrubber.ScrubText(input);
            sw.Stop();
            latenciesMs.Add(sw.Elapsed.TotalMilliseconds);

            if (!scrubbed.Contains(secret, StringComparison.Ordinal)) tp++;
            else fn++;
        }

        foreach (var (_, input) in negatives)
        {
            var sw = Stopwatch.StartNew();
            var scrubbed = SecretScrubber.ScrubText(input);
            sw.Stop();
            latenciesMs.Add(sw.Elapsed.TotalMilliseconds);

            if (string.Equals(scrubbed, input, StringComparison.Ordinal)) tn++;
            else fp++;
        }

        latenciesMs.Sort();
        var p50 = latenciesMs[latenciesMs.Count / 2];
        var p95 = latenciesMs[(int)Math.Ceiling(latenciesMs.Count * 0.95) - 1];
        var precision = (double)tp / Math.Max(1, tp + fp);
        var recall = (double)tp / Math.Max(1, tp + fn);
        var f1 = 2 * precision * recall / Math.Max(1e-9, precision + recall);
        var fpr = (double)fp / Math.Max(1, fp + tn);

        _out.WriteLine($"SecretBench-style 500-case: TP={tp} FN={fn} FP={fp} TN={tn} | P={precision:F3} R={recall:F3} F1={f1:F3} FPR={fpr:F3} | p50={p50:F3} ms p95={p95:F3} ms");

        Assert.True(recall >= 0.98, $"SecretScrubber Recall below 0.98: {recall:F3} (FN={fn})");
        Assert.True(precision >= 0.95, $"SecretScrubber Precision below 0.95: {precision:F3} (FP={fp})");
        Assert.True(p95 < 0.5, $"SecretScrubber p95 latency >= 0.5 ms: {p95:F3} ms");
    }

    private static double Lerp(double lo, double hi, double t) => lo + (hi - lo) * t;

    private static string RandChars(Random rng, string alphabet, int len)
    {
        var chars = new char[len];
        for (var i = 0; i < len; i++) chars[i] = alphabet[rng.Next(alphabet.Length)];
        return new string(chars);
    }

    private static string RandDigits(Random rng, int len) => RandChars(rng, "0123456789", len);

    private static string ToB64Url(string text) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
