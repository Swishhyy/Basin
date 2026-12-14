using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;

namespace Basin.Benchmarking;

/// <summary>
/// A prompt to measure. MinTokens rejects replies that stop early. Check is an optional independent
/// correctness test: return null when the reply is acceptable, otherwise the reason it is not.
/// </summary>
public sealed record Workload(string Name, string Prompt, int MaxTokens, int MinTokens = 1)
{
    [JsonIgnore] public Func<string, string?>? Check { get; init; }
}

/// <summary>A configuration to compare. The backend interprets Settings, for example "drafts" = "3".</summary>
public sealed record Candidate(string Name, IReadOnlyDictionary<string, string>? Settings = null);

/// <summary>
/// One reply as reported by the engine. Leave a timing null when the engine does not report it;
/// the harness then falls back to its own wall-clock measurement.
/// </summary>
public sealed record Generation(string Text, int OutputTokens, double? DecodeSeconds = null,
    double? PromptSeconds = null, double? FirstOutputSeconds = null);

/// <summary>Adapter between the harness and an engine (Ollama, llama-server, a mock in tests).</summary>
public interface IBenchmarkBackend
{
    /// <summary>Load the model with this candidate's settings. Timed by the harness as the cold start.</summary>
    Task LoadAsync(Candidate candidate, CancellationToken token);
    /// <summary>Generate one reply. Keep cache conditions comparable, e.g. disable prompt caching.</summary>
    Task<Generation> GenerateAsync(Workload workload, CancellationToken token);
    /// <summary>Release the model. Called after every candidate, also after failure or cancellation.</summary>
    Task UnloadAsync(CancellationToken token);
}

/// <summary>
/// Conditions recorded with each run (benchmark protocol step 1). Fill in what is known and leave the
/// rest null rather than guessing. OS, architecture, runtime and core count are recorded automatically.
/// </summary>
public sealed record RunConditions
{
    public string? Hardware { get; init; }
    public string? AvailableMemory { get; init; }
    public string? Drivers { get; init; }
    public string? Engine { get; init; }
    public string? Model { get; init; }
    public string? ModelDigest { get; init; }
    public string? Quantization { get; init; }
    public int? Context { get; init; }
    public string? Template { get; init; }
    public long? Seed { get; init; }
    public string? Sampling { get; init; }
    public string? Reasoning { get; init; }
    public string? BackgroundLoad { get; init; }
    public string Os { get; init; } = RuntimeInformation.OSDescription;
    public string Architecture { get; init; } = RuntimeInformation.OSArchitecture.ToString();
    public string Runtime { get; init; } = RuntimeInformation.FrameworkDescription;
    public int LogicalCores { get; init; } = Environment.ProcessorCount;
}

/// <summary>
/// WarmTrials is the number of measured repeats of every workload after the cold trial.
/// Deterministic means greedy decoding (temperature 0): every reply must equal the baseline's exactly.
/// </summary>
public sealed record BenchmarkOptions(int WarmTrials = 3, bool Deterministic = true);

/// <summary>One measured reply. Repeat 0 is the cold trial: the first reply after loading.</summary>
public sealed record Trial(string Workload, int Repeat, bool Cold, double WallSeconds, int OutputTokens,
    double TokensPerSecond, double? FirstOutputSeconds, string Text, string? Failure);

public sealed class CandidateResult(Candidate candidate)
{
    public Candidate Candidate { get; } = candidate;
    public double? LoadSeconds { get; set; }
    public List<Trial> Trials { get; } = [];
    /// <summary>Backend error, load failure or failed cleanup. Output failures are on the trial.</summary>
    public string? Error { get; set; }

    public bool Verified => Error == null && Trials.Count > 0 && Trials.All(t => t.Failure == null);
    public string? Rejection => Error ??
        (Trials.FirstOrDefault(t => t.Failure != null) is { } t ? $"{t.Workload} trial {t.Repeat}: {t.Failure}" : null);
    public Trial? Cold => Trials.FirstOrDefault(t => t.Cold);

    IEnumerable<Trial> Warm(string workload) => Trials.Where(t => !t.Cold && t.Workload == workload);
    public Stats Speed(string workload) => Stats.Of(Warm(workload).Select(t => t.TokensPerSecond));
    public Stats Wall(string workload) => Stats.Of(Warm(workload).Select(t => t.WallSeconds));
    public Stats FirstOutput(string workload) =>
        Stats.Of(Warm(workload).Where(t => t.FirstOutputSeconds != null).Select(t => t.FirstOutputSeconds!.Value));

    /// <summary>
    /// Harmonic mean of decode speed across workloads, one value per complete warm repeat.
    /// The harmonic mean weights each workload by time per token, so a slow workload is not hidden by a fast one.
    /// </summary>
    public Stats Score => Stats.Of(Trials.Where(t => !t.Cold).GroupBy(t => t.Repeat)
        .Select(g => g.Count() / g.Sum(t => 1 / t.TokensPerSecond)));
}

public sealed class BenchmarkReport(RunConditions conditions, BenchmarkOptions options, IReadOnlyList<Workload> workloads)
{
    public DateTimeOffset Started { get; } = DateTimeOffset.UtcNow;
    public RunConditions Conditions { get; } = conditions;
    public BenchmarkOptions Options { get; } = options;
    public IReadOnlyList<Workload> Workloads { get; } = workloads;
    /// <summary>In run order. The first entry is the baseline every other candidate is compared against.</summary>
    public List<CandidateResult> Candidates { get; } = [];
    public bool Cancelled { get; set; }

    /// <summary>
    /// The baseline, unless a verified candidate is faster beyond run-to-run noise: its slowest repeat must
    /// beat the baseline's fastest. Null when the baseline itself failed, since nothing can then be verified.
    /// </summary>
    [JsonIgnore]
    public CandidateResult? Recommended
    {
        get
        {
            var baseline = Candidates.FirstOrDefault();
            if (baseline is not { Verified: true }) return null;
            return Candidates.Skip(1).Where(c => c.Verified && c.Score.Min > baseline.Score.Max)
                .MaxBy(c => c.Score.Median) ?? baseline;
        }
    }

    public string? RecommendedName => Recommended?.Candidate.Name;

    public override string ToString()
    {
        var text = new StringBuilder();
        foreach (var c in Candidates)
        {
            text.Append(c.Candidate.Name).Append(c == Candidates[0] ? " (baseline)" : "")
                .Append(c.Verified ? "" : "  REJECTED: " + c.Rejection).AppendLine();
            if (c.LoadSeconds is { } load)
                text.AppendLine($"  cold: load {load:F2}s, first reply {c.Cold?.WallSeconds:F2}s");
            foreach (var w in Workloads.Where(w => c.Trials.Any(t => !t.Cold && t.Workload == w.Name)))
                text.AppendLine($"  {w.Name}: {c.Speed(w.Name)} tok/s; wall {c.Wall(w.Name).Median:F2}s");
        }
        text.Append(Cancelled ? "Cancelled. " : "").Append("Recommended: ").Append(RecommendedName ?? "none, baseline failed");
        return text.ToString();
    }
}

public static class Benchmark
{
    /// <summary>
    /// Runs candidates one at a time on the same backend: load (cold), one cold reply to the first workload,
    /// then WarmTrials rounds of every workload. A candidate stops at its first failed check. Cancellation
    /// stops the run, unloads the model and returns the partial report with Cancelled set.
    /// </summary>
    public static async Task<BenchmarkReport> RunAsync(IBenchmarkBackend backend, IReadOnlyList<Candidate> candidates,
        IReadOnlyList<Workload> workloads, RunConditions conditions, BenchmarkOptions? options = null,
        IProgress<string>? progress = null, CancellationToken token = default)
    {
        options ??= new();
        if (candidates.Count == 0) throw new ArgumentException("At least one candidate (the baseline) is required.", nameof(candidates));
        if (workloads.Count == 0) throw new ArgumentException("At least one workload is required.", nameof(workloads));
        if (workloads.Select(w => w.Name).Distinct().Count() != workloads.Count) throw new ArgumentException("Workload names must be unique.", nameof(workloads));
        if (workloads.Any(w => w.MinTokens < 1 || w.MaxTokens < w.MinTokens)) throw new ArgumentException("Each workload needs 1 <= MinTokens <= MaxTokens.", nameof(workloads));
        if (options.WarmTrials < 1) throw new ArgumentOutOfRangeException(nameof(options), "WarmTrials must be at least 1.");

        var report = new BenchmarkReport(conditions, options, workloads);
        var expected = new Dictionary<string, string>();
        foreach (var candidate in candidates)
        {
            var result = new CandidateResult(candidate);
            report.Candidates.Add(result);
            bool isBaseline = result == report.Candidates[0];
            try
            {
                progress?.Report($"{candidate.Name}: loading");
                var clock = Stopwatch.StartNew();
                await backend.LoadAsync(candidate, token);
                result.LoadSeconds = clock.Elapsed.TotalSeconds;

                bool ok = await Measure(workloads[0], 0);
                for (int repeat = 1; ok && repeat <= options.WarmTrials; repeat++)
                    foreach (var workload in workloads)
                        if (!(ok = await Measure(workload, repeat))) break;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                report.Cancelled = true;
            }
            catch (Exception e)
            {
                result.Error = e.Message;
            }
            finally
            {
                try { await backend.UnloadAsync(CancellationToken.None); }
                catch (Exception e) { result.Error ??= "Unload failed: " + e.Message; }
            }
            progress?.Report($"{candidate.Name}: {(result.Verified ? "verified" : "rejected: " + result.Rejection)}");
            // Without a verified baseline no candidate can be checked, so stop instead of spending more time.
            if (report.Cancelled || (isBaseline && !result.Verified)) break;

            async Task<bool> Measure(Workload workload, int repeat)
            {
                progress?.Report($"{candidate.Name}: {workload.Name} {(repeat == 0 ? "cold" : $"trial {repeat}/{options.WarmTrials}")}");
                var clock = Stopwatch.StartNew();
                var reply = await backend.GenerateAsync(workload, token);
                double wall = clock.Elapsed.TotalSeconds;
                double seconds = reply.DecodeSeconds is > 0 ? reply.DecodeSeconds.Value : wall;
                double speed = reply.OutputTokens / seconds;
                // The baseline's first reply to each workload becomes the reference for everything after it.
                if (isBaseline && options.Deterministic) expected.TryAdd(workload.Name, reply.Text);
                string? failure = Verify(workload, reply, speed, options.Deterministic ? expected.GetValueOrDefault(workload.Name) : null);
                result.Trials.Add(new(workload.Name, repeat, repeat == 0, wall, reply.OutputTokens, speed,
                    reply.FirstOutputSeconds, reply.Text, failure));
                return failure == null;
            }
        }
        return report;
    }

    /// <summary>Returns why a reply is unacceptable, or null when it passes every check.</summary>
    public static string? Verify(Workload workload, Generation reply, double tokensPerSecond, string? expected)
    {
        if (string.IsNullOrWhiteSpace(reply.Text)) return "empty output";
        if (reply.OutputTokens < workload.MinTokens) return $"truncated: {reply.OutputTokens} tokens, expected at least {workload.MinTokens}";
        if (reply.OutputTokens > workload.MaxTokens) return $"exceeded token limit: {reply.OutputTokens} > {workload.MaxTokens}";
        if (!double.IsFinite(tokensPerSecond) || tokensPerSecond <= 0) return "invalid timing";
        if (workload.Check?.Invoke(reply.Text) is { } reason) return "check failed: " + reason;
        if (expected != null && reply.Text != expected) return $"differs from baseline at character {Divergence(expected, reply.Text)}";
        return null;
    }

    static int Divergence(string a, string b)
    {
        int i = 0;
        while (i < a.Length && i < b.Length && a[i] == b[i]) i++;
        return i;
    }
}
