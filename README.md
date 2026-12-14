# Basin

Basin is a Windows app for running local language models across system RAM and GPU memory. It benchmarks settings on your PC and saves the fastest one that reproduces the baseline replies.

## Quick start

Install [Ollama for Windows](https://ollama.com/download/windows) and the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0). Open PowerShell in the downloaded or cloned Basin folder.

```powershell
ollama pull qwen3:8b
dotnet run -c Release
```

Already have a model? Skip the pull. Select your model or choose **Import GGUF**, type a message and press **Enter**.

For native tuning, enable **Native llama.cpp** and click **Tune native**. Allow a few minutes for model reloads. Leave **Use tuned profile** checked to apply the winner on the next load. Native mode requires a compatible `llama-server.exe` bundled with Ollama and uses the GGUF's embedded chat template.

## Headless CLI

The `basin` command line tool runs without a desktop on Windows or Linux. It prints detected RAM and NVIDIA GPUs, and with a GGUF file, the model's layer count and an estimated CPU/GPU split. Add `--bandwidth` to measure RAM read speed.

```powershell
dotnet run -c Release --project src/Basin.Cli -- --bandwidth path\to\model.gguf
```

## Project layout

| Folder | Contents |
|---|---|
| `src/Basin.Core` | Portable library: hardware detection, memory planning, GGUF metadata, bandwidth, tuning strategies |
| `src/Basin.Cli` | Headless `basin` command |
| `tests/Basin.Core.Tests` | Unit tests for the core library (`dotnet test tests/Basin.Core.Tests`) |
| repository root | Windows WPF app (`dotnet run -c Release`) |

## How it works

```mermaid
flowchart TD
    A[Read model and hardware] --> B[Run standard decoding]
    B --> C{Prediction head available?}
    C -->|Yes| D[Test 3 and 6 draft tokens]
    C -->|No| E[Test CPU thread counts]
    D --> F{Both replies match baseline?}
    E --> F
    F -->|Yes| G[Compare generation speeds]
    F -->|No| H[Exclude that setting]
    G --> I[Save best profile for this PC and model]
```

**Memory.** Basin reserves 1.5 GiB of headroom per detected NVIDIA GPU when estimating capacity. With 10 GiB free on one card, about 8.5 GiB is available for weights. A 16 GiB model would leave roughly 7.5 GiB in system RAM. The engine handles actual placement, including room for context and working buffers.

**Speed.** A dense model typically reads most active weights for each token. At 38 GiB/s of RAM bandwidth, reading 7.5 GiB per token gives a rough ceiling of **38 ÷ 7.5 ≈ 5 tokens/s** before other work. Multi-token prediction can improve this by checking several proposed tokens in one pass. Rejected guesses cost time.

**Tuning.** Native mode measures a Python task and a short explanation. It compares the exact text at temperature zero and ranks matching runs using the harmonic mean, `2 / (1/code_speed + 1/prose_speed)`. This gives slower workloads more influence. Matching two samples checks for regressions on those prompts only.

**Benchmark** in native mode runs a quick 64-token counting test. In Ollama mode it compares automatic and adjusted GPU placement. Profiles are stored under `Profiles/` beside the executable.

**Benchmark harness.** `Basin.Core` holds a portable benchmark harness with repeated trials, cold/warm separation and output verification. See [docs/benchmarking.md](docs/benchmarking.md). Run its tests with `dotnet test Basin.Core.Tests`.
