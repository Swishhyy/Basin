# Benchmark harness

`Basin.Core` contains a backend-independent benchmark harness (`Basin.Benchmarking`). It follows the benchmark protocol: candidates run one at a time, every reply is checked, and a setting is only recommended when it is faster beyond run-to-run noise *and* produces the same output as the baseline.

It has no UI, GPU or engine dependency, so the same code can serve the desktop app, a future CLI, headless servers and tests.

## What a run does

For each candidate, in order (the first candidate is the **baseline**):

1. **Load** the model with the candidate's settings. The harness times this as the cold start.
2. **Cold trial**: one reply to the first workload right after loading. It is verified, but kept out of the warm statistics.
3. **Warm trials**: `WarmTrials` rounds (default 3) of every workload.
4. **Unload**, also after a failure or cancellation, before the next candidate loads.

```
standard: load → code(cold) → code, prose → code, prose → code, prose → unload
mtp3:     load → code(cold) → code, prose → ...                        → unload
```

## Output checks

Every reply, cold or warm, is rejected if it is:

| Check | Example failure |
|---|---|
| Empty or whitespace | `empty output` |
| Shorter than `Workload.MinTokens` | `truncated: 3 tokens, expected at least 8` |
| Longer than `Workload.MaxTokens` | `exceeded token limit: 99 > 64` |
| Zero, negative or infinite speed | `invalid timing` |
| Rejected by `Workload.Check` (your own correctness test) | `check failed: no function` |
| Different from the baseline's text (deterministic mode) | `differs from baseline at character 41` |

The baseline's first reply to each workload becomes the reference. The baseline's own later replies are compared to it too, so a backend that is not deterministic at temperature 0 is caught instead of silently rejecting every candidate.

A candidate stops at its first failed check, which saves time on a PC that is also in use. If the baseline fails, the run stops: nothing can be verified without it, and `Recommended` is `null`.

Matching the baseline only shows consistency on those prompts. The baseline can be wrong too, so add a `Check` where an independent test is possible.

Set `Deterministic: false` for sampled (temperature above 0) generation. Exact text comparison is then skipped, while the other checks still apply. Judging the quality of sampled output across repeats is not built in yet.

## How the recommendation is chosen

Each warm round gets a **score**: the harmonic mean of decode speed across workloads. For a 10 tok/s code reply and a 30 tok/s prose reply:

```
score = 2 / (1/10 + 1/30) = 15 tok/s    (an ordinary average would say 20)
```

The harmonic mean reflects time per token, so a slow workload is not hidden by a fast one.

A candidate replaces the baseline only if it is verified and its **slowest** round beats the baseline's **fastest** round. Example:

| | Round scores | Median | Result |
|---|---|---|---|
| baseline | 11, 9, 11 | 11 | |
| tweak | 12, 10, 12 | 12 | kept baseline: 10 < 11, gain is within noise |
| mtp3 | 24, 25, 26 | 25 | recommended: 24 > 11 |

Among qualifying candidates the highest median wins. With a single warm round this rule compares single runs, so use at least 3.

## Measurements

Per candidate and workload, `CandidateResult` gives `Stats` (count, median, min, max, sample standard deviation) for:

- `Speed(workload)`: decode tokens/s. Uses the engine's decode time when the backend reports it, otherwise wall-clock time.
- `Wall(workload)`: wall-clock seconds per reply as seen by Basin, including prompt processing and request overhead.
- `FirstOutput(workload)`: time to first output, when the backend reports it.
- `LoadSeconds` and `Cold` for the cold start, reported separately.

`RunConditions` records hardware, memory, drivers, engine, model digest, quantization, context, template, seed, sampling, reasoning and background load as you supply them, plus OS, architecture, runtime and core count automatically. Leave unknown fields `null` rather than guessing.

Not measured yet: peak RAM and VRAM, paging, CPU/GPU utilization, transfer traffic and power.

## Usage

Implement `IBenchmarkBackend` for an engine:

```csharp
sealed class LlamaServerBackend : IBenchmarkBackend
{
    public Task LoadAsync(Candidate c, CancellationToken token) { /* start server with c.Settings */ }
    public Task<Generation> GenerateAsync(Workload w, CancellationToken token)
    {
        // POST w.Prompt with temperature 0, max_tokens = w.MaxTokens, cache_prompt = false.
        // return new Generation(text, predictedTokens, DecodeSeconds: predictedMs / 1000, PromptSeconds: promptMs / 1000);
    }
    public Task UnloadAsync(CancellationToken token) { /* stop the server Basin started */ }
}
```

Then run it:

```csharp
using Basin.Benchmarking;

var workloads = new[]
{
    new Workload("python", "Write only a Python function merge_ranges(intervals)...", MaxTokens: 192, MinTokens: 32)
        { Check = text => text.Contains("def merge_ranges") ? null : "no merge_ranges function" },
    new Workload("prose", "In about 100 words, explain...", MaxTokens: 192, MinTokens: 32),
};
var candidates = new[]
{
    new Candidate("standard"),
    new Candidate("mtp3", new Dictionary<string, string> { ["drafts"] = "3" }),
};
var conditions = new RunConditions { Model = "qwen3:8b", ModelDigest = digest, Engine = engineVersion, Context = 4096, Seed = 0, Sampling = "temperature 0" };

var report = await Benchmark.RunAsync(backend, candidates, workloads, conditions,
    new BenchmarkOptions(WarmTrials: 3), new Progress<string>(Console.WriteLine), token);

Console.WriteLine(report);                        // human-readable summary
File.WriteAllText("bench.json", JsonSerializer.Serialize(report));   // full record, including every reply
```

Cancelling the token unloads the current model and returns the partial report with `Cancelled = true`. Callers should keep their previous profile when `Recommended` is `null` or the run was cancelled.

## Tests

The tests use a scripted mock backend, so they need no GPU, model or engine:

```
dotnet test Basin.Core.Tests
```

The core and tests target .NET 10 and roll forward to newer runtimes.
