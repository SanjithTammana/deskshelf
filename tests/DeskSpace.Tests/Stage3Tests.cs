using System.Diagnostics;
using System.IO;
using DeskShelf.LocalAi;
using DeskShelf.Policies;
using Xunit;

namespace DeskSpace.Tests;

public sealed class Stage3Tests
{
    [Fact]
    public void P31_EmbeddingIndex_DotHalf_Accuracy_And_10kScanPerf()
    {
        const int dim = 384;
        var index = new EmbeddingIndex(dim);
        var rng = new Random(7);

        float[] RandVec()
        {
            var v = new float[dim];
            for (var i = 0; i < dim; i++) v[i] = (float)(rng.NextDouble() * 2.0 - 1.0);
            return v;
        }

        var target = RandVec();
        index.AddOrUpdate(99999, target);
        for (var i = 0; i < 2000; i++) index.AddOrUpdate(i, RandVec());

        // 1-call JIT warmup so cold Debug compilation on 2-vCPU CI runners is excluded from scan latency.
        _ = index.SearchTopK(target, topK: 5);

        var sw = Stopwatch.StartNew();
        var hits = index.SearchTopK(target, topK: 5);
        sw.Stop();

        Assert.Equal(5, hits.Count);
        Assert.Equal(99999, hits[0].EntityId);
        Assert.InRange(hits[0].Score, 0.99f, 1.01f); // FP16 L2-normalized dot ≈ 1.0
        Assert.True(sw.ElapsedMilliseconds < 50, $"2k x 384d Half scan took {sw.ElapsedMilliseconds} ms");

        // Blob round-trip check
        var half = EmbeddingIndex.NormalizeToHalf(target);
        var roundTrip = EmbeddingIndex.FromBlob(EmbeddingIndex.ToBlob(half));
        Assert.Equal(half, roundTrip);
    }

    [Fact]
    public void P31_GracefulDegradation_And_HandoffScrubbing()
    {
        var s2 = new[]
        {
            new RetrievalHit(1, "A", "https://a.test", 0.05, 0.016, 0, 0),
            new RetrievalHit(2, "B", "https://b.test", 0.01, 0.015, 0, 0)
        };

        // Disabled -> identical to Stage 2
        var deg = HybridRanker.Fuse(s2, null, stage3Enabled: false, topK: 2);
        Assert.False(deg.UsedVectorFusion);
        Assert.False(deg.UsedReranker);
        Assert.Equal(new[] { 1L, 2L }, deg.Hits.Select(h => h.EntityId).ToArray());

        // HandoffExporter scrubs secrets/emails/URL params before emitting JSON
        var syntheticAws = "AK" + "IA1234567890ABCDEF";
        var syntheticCode = "secret" + "123";
        var json = HandoffExporter.BuildContextNowJson(
            "Deep Work", @"C:\repo", "deskspace-v3",
            new[]
            {
                new HandoffSnapshot("Mail alice@corp.com", "https://app.test/cb?code=" + syntheticCode + "&state=" + "x9Kp2mQ7" + "vR8sT1wY", syntheticAws)
            },
            1700000000);
        Assert.DoesNotContain("alice@corp.com", json);
        Assert.DoesNotContain(syntheticCode, json);
        Assert.DoesNotContain(syntheticAws, json);
        Assert.Contains("[EMAIL]", json);
        Assert.Contains("code=REDACTED", json);
        Assert.Contains("[AWS_KEY_ID]", json);
    }

    [Fact]
    public void P32_AiWorkerGate_BatteryRamOptIn_IdleEviction_And_FastPath()
    {
        // Off by default
        Assert.False(AiWorkerGate.CanLoad(LocalAiModel.BgeSmallInt8, new AiHardwareState(false, true, 32, true)).Allowed);
        // Missing weights
        Assert.False(AiWorkerGate.CanLoad(LocalAiModel.BgeSmallInt8, new AiHardwareState(true, true, 32, false)).Allowed);
        // Phi-4-mini battery & RAM guards
        Assert.False(AiWorkerGate.CanLoad(LocalAiModel.Phi4Mini, new AiHardwareState(true, false, 32, true)).Allowed);
        Assert.False(AiWorkerGate.CanLoad(LocalAiModel.Phi4Mini, new AiHardwareState(true, true, 8, true)).Allowed);
        Assert.True(AiWorkerGate.CanLoad(LocalAiModel.Phi4Mini, new AiHardwareState(true, true, 16, true)).Allowed);

        // 120 s idle eviction
        var gate = new AiWorkerGate();
        Assert.True(gate.TryMarkActive(LocalAiModel.BgeSmallInt8, new AiHardwareState(true, false, 16, true), 1000));
        Assert.False(gate.CheckIdleEviction(1119));
        Assert.True(gate.CheckIdleEviction(1120));
        Assert.False(gate.IsWorkerLoaded);

        // Patchwork fast-path skips reranker when top-1 strongly leads top-2
        var s2 = new[]
        {
            new RetrievalHit(1, "A", "https://a.test", 0.05, 0.016, 0, 0),
            new RetrievalHit(2, "B", "https://b.test", 0.01, 0.010, 0, 0)
        };
        var vecs = new[] { new VectorHit(1, 0.99f) };
        var fast = HybridRanker.Fuse(s2, vecs, stage3Enabled: true, topK: 2, optionalReranker: h => h);
        Assert.True(fast.UsedVectorFusion);
        Assert.False(fast.UsedReranker);
    }
}
