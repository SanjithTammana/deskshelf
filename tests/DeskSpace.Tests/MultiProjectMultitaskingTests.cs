using System.Text;
using DeskShelf;
using DeskShelf.Context;
using DeskShelf.Policies;
using Xunit;

namespace DeskSpace.Tests;

public sealed class MultiProjectMultitaskingTests
{
    [Fact]
    public void InterleavedThreeProjects_FormThreeDistinctThreads_WithHighPurity()
    {
        var tracker = new MultiProjectTracker();
        var t0 = 1_770_000_000L;

        var events = new (string Proj, string Url, string Dom, string Title, string? Repo)[]
        {
            ("A", "https://github.com/org/alpha/pull/1", "alpha.dev", "Alpha API shader pipeline", @"C:\src\alpha"),
            ("B", "https://linear.app/team/beta/issue/42", "beta.app", "Beta billing invoice webhooks", @"C:\src\beta"),
            ("C", "https://arxiv.org/abs/2601.12345", "arxiv.org", "Gamma sparse attention paper", null),
            ("A", "https://alpha.dev/docs/render", "alpha.dev", "Alpha shader compile guide", @"C:\src\alpha"),
            ("B", "https://beta.app/stripe/events", "beta.app", "Beta billing retry policy", @"C:\src\beta"),
            ("C", "https://arxiv.org/pdf/2601.12345", "arxiv.org", "Gamma sparse attention notes", null),
            ("A", "code.exe", "code.exe", "shader.hlsl - alpha - Visual Studio Code", @"C:\src\alpha"),
            ("B", "code.exe", "code.exe", "webhooks.cs - beta - Visual Studio Code", @"C:\src\beta"),
            ("C", "https://arxiv.org/abs/2601.99999", "arxiv.org", "Gamma attention benchmark", null),
            ("A", "https://alpha.dev/bench", "alpha.dev", "Alpha render latency", @"C:\src\alpha"),
            ("B", "https://beta.app/dashboard", "beta.app", "Beta invoice queue", @"C:\src\beta"),
            ("C", "https://arxiv.org/list/cs.LG", "arxiv.org", "Gamma attention papers", null),
        };

        var assigned = new Dictionary<string, List<string>>();
        for (var i = 0; i < events.Length; i++)
        {
            var e = events[i];
            var tid = tracker.Observe(t0 + i * 45, e.Url, e.Dom, e.Title, matchedRepo: e.Repo);
            if (!assigned.TryGetValue(e.Proj, out var list))
                assigned[e.Proj] = list = new List<string>();
            list.Add(tid);
        }

        Assert.Equal(3, tracker.ThreadCount);
        var distinctPrimaryThreads = assigned.Values
            .Select(list => list.GroupBy(x => x).OrderByDescending(g => g.Count()).First().Key)
            .Distinct()
            .Count();
        Assert.Equal(3, distinctPrimaryThreads);

        var pureCount = assigned.Values.Sum(list => list.GroupBy(x => x).Max(g => g.Count()));
        var purity = (double)pureCount / events.Length;
        Assert.True(purity >= 0.85, $"Expected thread purity >= 0.85, got {purity:F2}");
    }

    [Fact]
    public void HotParallelProjectTab_IsProtectedOverColdJunk()
    {
        var tracker = new MultiProjectTracker();
        var now = 1_770_000_000L;
        tracker.Observe(now - 300, "https://alpha.dev/docs", "alpha.dev", "Alpha docs");
        tracker.Observe(now - 240, "https://beta.app/issues", "beta.app", "Beta issues");

        Assert.True(tracker.IsHotParallelDomain("alpha.dev", now));
        Assert.True(tracker.IsHotParallelDomain("api.beta.app", now));
        Assert.False(tracker.IsHotParallelDomain("alpha.dev", now + 3600));
        Assert.False(tracker.IsHotParallelDomain("random-junk.example", now));

        var policy = new TabEvictionPolicy(dim: 4);
        var feat = DeskSpaceRuntime.BuildEvictionFeatures(250, 45, 0.35);
        var ranked = policy.RankForEviction(new[]
        {
            new TabCandidate(1, "alpha.dev", "browser", 250, 45, false, false, false, false, false, false, feat, InHotParallelThread: true),
            new TabCandidate(2, "random-junk.example", "browser", 250, 45, false, false, false, false, false, false, feat, InHotParallelThread: false)
        });

        Assert.Equal(2, ranked.Count);
        Assert.Equal(2, ranked[0].TabId); // Cold junk evicted FIRST
        Assert.True(ranked[1].PredictedReactivate > ranked[0].PredictedReactivate + 0.15);
    }

    [Fact]
    public void MultiRepoIdeTracking_SeparatesReposAndDetectsMedia()
    {
        var tracker = new MultiProjectTracker();
        var now = 1_770_000_000L;
        var tidA = tracker.Observe(now, @"C:\src\repo-one", "code.exe", "Program.cs - repo-one", matchedRepo: @"C:\src\repo-one");
        var tidB = tracker.Observe(now + 20, @"C:\src\repo-two", "code.exe", "main.py - repo-two", matchedRepo: @"C:\src\repo-two");

        Assert.NotEqual(tidA, tidB);
        var views = tracker.GetActiveThreads(now + 20);
        Assert.Equal(2, views.Count);
        Assert.Equal("repo-two", views[0].Label);
        Assert.Equal("repo-one", views[1].Label);
        Assert.DoesNotContain("code.exe", views[0].Domains);

        Assert.True(DeskSpaceRuntime.IsMediaOrMeeting("Zoom.exe"));
        Assert.True(DeskSpaceRuntime.IsMediaOrMeeting("meet.google.com"));
        Assert.True(DeskSpaceRuntime.IsMediaOrMeeting("Spotify.exe"));
        Assert.False(DeskSpaceRuntime.IsMediaOrMeeting("code.exe"));
    }

    [Fact]
    public void StatePersistence_RoundTrips_RejectsCorruption_AndWipesCleanly()
    {
        var tracker = new MultiProjectTracker();
        var now = 1_770_000_000L;
        tracker.Observe(now, "https://docs.python.org/3/", "docs.python.org", "Python asyncio docs");
        tracker.Observe(now + 30, "https://rust-lang.org/", "rust-lang.org", "Rust ownership book");

        var blob = tracker.ExportState();
        var restored = new MultiProjectTracker();
        Assert.True(restored.TryImportState(blob));
        Assert.Equal(2, restored.ThreadCount);
        Assert.True(restored.IsHotParallelDomain("docs.python.org", now + 30));

        // Corrupt JSON must fail safely without mutating live state.
        Assert.False(restored.TryImportState(Encoding.UTF8.GetBytes("{\"Version\":99,\"Threads\":[]}")));
        Assert.Equal(2, restored.ThreadCount);

        Assert.False(restored.TryImportState(Encoding.UTF8.GetBytes("{not-json")));
        Assert.Equal(2, restored.ThreadCount);

        restored.Reset();
        Assert.Equal(0, restored.ThreadCount);
        Assert.False(restored.IsHotParallelDomain("docs.python.org", now + 30));
    }
}
