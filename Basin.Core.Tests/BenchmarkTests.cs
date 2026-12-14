using System.Text.Json;
using Basin.Benchmarking;

namespace Basin.Core.Tests;

/// <summary>Scripted engine: each candidate maps to a function (workload, call number) => reply. Records every call.</summary>
sealed class MockBackend(Dictionary<string, Func<Workload, int, Generation>> replies) : IBenchmarkBackend
{
    public List<string> Calls { get; } = [];
    public Func<Candidate, Exception?> LoadFailure { get; init; } = _ => null;
    public Action<int>? OnGenerate { get; init; }
    string? loaded;
    int count;

    public Task LoadAsync(Candidate candidate, CancellationToken token)
    {
        Assert.Null(loaded); // sequential: the previous candidate must be unloaded first
        Calls.Add("load " + candidate.Name);
        if (LoadFailure(candidate) is { } e) throw e;
        (loaded, count) = (candidate.Name, 0);
        return Task.CompletedTask;
    }

    public Task<Generation> GenerateAsync(Workload workload, CancellationToken token)
    {
        Assert.NotNull(loaded);
        Calls.Add($"gen {loaded} {workload.Name}");
        OnGenerate?.Invoke(Calls.Count);
        token.ThrowIfCancellationRequested();
        return Task.FromResult(replies[loaded!](workload, count++));
    }

    public Task UnloadAsync(CancellationToken token)
    {
        Calls.Add("unload " + loaded);
        loaded = null;
        return Task.CompletedTask;
    }
}

public class BenchmarkTests
{
    static readonly Workload Code = new("code", "Write merge_ranges.", 64, MinTokens: 8) { Check = t => t.Contains("def ") ? null : "no function" };
    static readonly Workload Prose = new("prose", "Explain bandwidth.", 64, MinTokens: 8);
    static readonly Workload[] Workloads = [Code, Prose];

    // 32 tokens at the given speed, with the same text the baseline produces.
    static Func<Workload, int, Generation> Steady(double tokensPerSecond, Func<Workload, string>? text = null) =>
        (w, _) => new((text ?? Reference)(w), 32, DecodeSeconds: 32 / tokensPerSecond, FirstOutputSeconds: 0.2);
    static string Reference(Workload w) => w == Code ? "def merge_ranges(x): ..." : "Bandwidth limits speed.";

    static Task<BenchmarkReport> Run(MockBackend backend, BenchmarkOptions? options = null, CancellationToken token = default, params string[] names) =>
        Benchmark.RunAsync(backend, names.Select(n => new Candidate(n)).ToArray(), Workloads, new RunConditions { Model = "mock" }, options, token: token);

    [Fact]
    public async Task FasterMatchingCandidateIsRecommended_WithColdTrialSeparated()
    {
        var backend = new MockBackend(new() { ["standard"] = Steady(10), ["mtp3"] = Steady(25) });
        var report = await Run(backend, null, default, "standard", "mtp3");

        Assert.Equal("mtp3", report.RecommendedName);
        var mtp = report.Candidates[1];
        Assert.True(mtp.Verified);
        Assert.Single(mtp.Trials, t => t.Cold);
        Assert.Equal(3 * Workloads.Length, mtp.Trials.Count(t => !t.Cold));
        Assert.Equal(25, mtp.Speed("code").Median, 6);
        Assert.Equal(3, mtp.Score.Count);
        Assert.NotNull(mtp.LoadSeconds);
        Assert.Equal(0.2, mtp.FirstOutput("prose").Median);
        // Strictly one candidate at a time, each unloaded before the next loads.
        Assert.Equal(["load standard", "gen standard code"], backend.Calls.Take(2));
        Assert.Equal("unload standard", backend.Calls[backend.Calls.IndexOf("load mtp3") - 1]);
        Assert.Equal("unload mtp3", backend.Calls[^1]);
    }

    [Fact]
    public async Task DifferentOutputIsRejected()
    {
        var backend = new MockBackend(new() { ["standard"] = Steady(10), ["fast"] = Steady(40, w => Reference(w) + " Extra.") });
        var report = await Run(backend, null, default, "standard", "fast");

        Assert.False(report.Candidates[1].Verified);
        Assert.Contains("differs from baseline at character", report.Candidates[1].Rejection);
        Assert.Equal("standard", report.RecommendedName);
        // A failed candidate stops at its first bad reply instead of spending more time.
        Assert.Single(report.Candidates[1].Trials);
    }

    [Theory]
    [InlineData("", 32, "empty output")]
    [InlineData("def f(): ...", 3, "truncated")]
    [InlineData("def f(): ...", 99, "exceeded token limit")]
    [InlineData("print(1)", 32, "check failed: no function")]
    public void VerifyRejectsBadReplies(string text, int tokens, string reason) =>
        Assert.StartsWith(reason, Benchmark.Verify(Code, new(text, tokens, 1), tokens, null));

    [Fact]
    public void VerifyAcceptsMatchingReplyAndRejectsZeroSpeed()
    {
        Assert.Null(Benchmark.Verify(Code, new("def f(): ...", 32), 10, "def f(): ..."));
        Assert.Equal("invalid timing", Benchmark.Verify(Code, new("def f(): ...", 32), double.PositiveInfinity, null));
    }

    [Fact]
    public async Task GainWithinNoiseKeepsBaseline()
    {
        // Baseline repeats alternate 11/9 tok/s, candidate 12/10: higher median but overlapping ranges.
        Func<Workload, int, Generation> Noisy(double low, double high) => (w, n) => Steady((n + 1) / 2 % 2 == 0 ? low : high)(w, n); // varies per repeat
        var backend = new MockBackend(new() { ["standard"] = Noisy(9, 11), ["tweak"] = Noisy(10, 12) });
        var report = await Run(backend, null, default, "standard", "tweak");

        Assert.True(report.Candidates[1].Verified);
        Assert.True(report.Candidates[1].Score.Median > report.Candidates[0].Score.Median);
        Assert.Equal("standard", report.RecommendedName);
    }

    [Fact]
    public async Task FailedBaselineStopsTheRun()
    {
        var backend = new MockBackend(new() { ["standard"] = (_, _) => new("", 0, 1), ["mtp3"] = Steady(25) });
        var report = await Run(backend, null, default, "standard", "mtp3");

        Assert.Single(report.Candidates);
        Assert.Null(report.Recommended);
        Assert.DoesNotContain("load mtp3", backend.Calls);
    }

    [Fact]
    public async Task NondeterministicBaselineIsRejected()
    {
        var backend = new MockBackend(new() { ["standard"] = (w, n) => new(Reference(w) + n, 32, 1) });
        var report = await Run(backend, null, default, "standard");
        Assert.Null(report.Recommended);
        Assert.Contains("differs from baseline", report.Candidates[0].Rejection);
    }

    [Fact]
    public async Task LoadFailureIsRecordedAndModelIsStillUnloaded()
    {
        var backend = new MockBackend(new() { ["standard"] = Steady(10), ["broken"] = Steady(50), ["mtp3"] = Steady(20) })
        {
            LoadFailure = c => c.Name == "broken" ? new InvalidOperationException("out of VRAM") : null
        };
        var report = await Run(backend, null, default, "standard", "broken", "mtp3");

        Assert.Equal("out of VRAM", report.Candidates[1].Error);
        Assert.Contains("unload ", backend.Calls[backend.Calls.IndexOf("load broken") + 1]);
        Assert.Equal("mtp3", report.RecommendedName);
    }

    [Fact]
    public async Task CancellationUnloadsAndReturnsPartialReport()
    {
        using var cancel = new CancellationTokenSource();
        var backend = new MockBackend(new() { ["standard"] = Steady(10), ["mtp3"] = Steady(25) }) { OnGenerate = n => { if (n == 4) cancel.Cancel(); } };
        var report = await Run(backend, null, cancel.Token, "standard", "mtp3");

        Assert.True(report.Cancelled);
        Assert.Single(report.Candidates);
        Assert.Equal("unload standard", backend.Calls[^1]);
    }

    [Fact]
    public async Task StochasticModeSkipsExactTextComparison()
    {
        var backend = new MockBackend(new() { ["standard"] = Steady(10), ["sampled"] = Steady(30, w => Reference(w) + "!") });
        var report = await Run(backend, new BenchmarkOptions(WarmTrials: 2, Deterministic: false), default, "standard", "sampled");

        Assert.True(report.Candidates[1].Verified);
        Assert.Equal(2, report.Candidates[1].Score.Count);
    }

    [Fact]
    public async Task ReportSerializesWithConditions()
    {
        var report = await Run(new MockBackend(new() { ["standard"] = Steady(10) }), null, default, "standard");
        var json = JsonSerializer.Serialize(report);

        Assert.Contains("\"Model\":\"mock\"", json);
        Assert.Contains("\"RecommendedName\":\"standard\"", json);
        Assert.Contains("\"LogicalCores\"", json);
        Assert.Contains("Recommended: standard", report.ToString());
    }

    [Fact]
    public async Task InvalidArgumentsAreRejected()
    {
        var backend = new MockBackend(new());
        await Assert.ThrowsAsync<ArgumentException>(() => Run(backend));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Run(backend, new BenchmarkOptions(WarmTrials: 0), default, "standard"));
    }
}

public class StatsTests
{
    [Fact]
    public void MedianAndSpread()
    {
        var odd = Stats.Of([5, 1, 3]);
        Assert.Equal((3, 3, 1, 5, 2), (odd.Count, odd.Median, odd.Min, odd.Max, odd.StdDev));
        Assert.Equal(2.5, Stats.Of([4, 1, 3, 2]).Median);
        Assert.Equal(0, Stats.Of([7]).StdDev);
        Assert.Equal(0, Stats.Of([]).Count);
    }
}
