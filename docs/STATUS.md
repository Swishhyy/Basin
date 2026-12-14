# Status

Last audited: December 2026, at commit `1159fde` (version 0.8.1).

This page separates what the code does today from what has only been measured once and what is still a goal. The source is the authority. If this page disagrees with it, the page is stale.

## Builds

| Check | Result |
| --- | --- |
| `dotnet build -c Release` on Windows with the .NET 11 SDK | Checked by the [Build workflow](../.github/workflows/build.yml) on every push to `main` and every pull request |
| Same source compiled against .NET 10 on Linux (`EnableWindowsTargeting`) | 0 errors, 0 warnings. Confirms the C# compiles. Does not run the app |
| Automated tests | None yet |
| Linux, macOS, ARM64, Docker, headless | Not supported. The app uses WPF and Windows APIs (`GlobalMemoryStatusEx`, `ollama.exe`, `;`-separated `PATH`) |

## Working features

These are implemented in the current source. They have been used on the reference PC (i9-12900K, RTX 4070 12 GB, 64 GB RAM), not on other hardware.

| Feature | Where |
| --- | --- |
| Starts a private Ollama server on a random localhost port and stops it on exit | `MainWindow.xaml.cs` `Start` |
| Lists local models (cloud models hidden), streaming chat, stop, new chat, unload | `MainWindow.xaml.cs` |
| Import a GGUF file as an Ollama model | `MainWindow.xaml.cs` `AddFile` |
| Optional "Skip thinking" (`think=false`) | `MainWindow.xaml.cs` |
| NVIDIA GPU detection through `nvidia-smi`, with 1.5 GiB reserved per GPU | `Hardware.cs` |
| RAM/VRAM split estimate for the selected model | `MemoryPlanner.cs` |
| Ollama benchmark: engine auto placement vs one adjusted GPU layer count, 64-token counting test, saved only when outputs match | `Tuning.cs` |
| RAM read bandwidth sample and dense single-stream estimate | `Bandwidth.cs` |
| Native mode: launches the `llama-server.exe` bundled with Ollama, localhost only, random API key | `Native.cs` |
| Native tuning: standard vs MTP 3 and MTP 6 on models with a prediction head, otherwise CPU thread counts. Exact-text match against the standard baseline on a Python and a prose prompt. Harmonic-mean ranking | `NativeTuning.cs` |
| Profiles saved per model digest and hardware/engine key under `Profiles/` | `Tuning.cs`, `NativeTuning.cs` |

## Assumptions to verify on each install

- **Native flags.** Native mode passes `-ngl auto`, `--fit-target`, `-fa auto`, `--reasoning`, `--cpu-moe` and `--spec-type draft-mtp`. These depend on the llama.cpp build that ships with your Ollama version. If the server exits at startup, Basin retries once without MTP and otherwise reports the last log line.
- **Native executable path.** Basin looks for `lib\ollama\llama-server.exe` beside `ollama.exe` (from `OLLAMA_EXE` or `PATH`). The **Native llama.cpp** box stays disabled when it is missing.
- **CUDA.** Native mode loads `lib\ollama\cuda_v12\ggml-cuda.dll` when an NVIDIA GPU is detected. Other GPU vendors run on whatever backend `llama-server` picks.
- **Fixed context.** Both modes use a 4,096-token context.

## Experimental results

Single sessions on the reference PC. Background load and backend versions varied. Reproduce before quoting.

| Model | Mode | Workload | Tokens/s |
| --- | --- | --- | --- |
| Qwen3 8B | Native | Various | about 55–83 |
| Qwen 27B (with prediction head) | Standard | Various | 3.4–5.5 |
| Qwen 27B | MTP 3 | Counting / short Python | 13 / 11.6 |
| Qwen 27B | Standard / MTP 3 / MTP 6 | Longer Python | 3.6 / 10.3 / 7.1 |
| Qwen 27B | Standard / MTP 3 / MTP 6 | Longer prose | 3.4 / 6.8 / 6.3 |

All three 27B modes produced identical text on the longer prompts. The prose contained the same factual error in every mode, so matching text shows consistency, not correctness. Counting is unusually predictable and overstates MTP gains.

## Goals (not implemented)

- 8B above 50 tok/s and 27B above 10 tok/s across ordinary workloads, verified with repeated trials.
- About 48 GiB of weights on a 12 GB GPU at interactive speed. Layer streaming, prefetch and expert placement.
- AMD, Intel and NPU detection. Multi-GPU budgeting beyond summing free memory.
- A portable core separate from the WPF UI, then CLI, headless, Linux, Docker and ARM64 builds.
- Local OpenAI-compatible API.
- Automated tests and a repeatable benchmark harness that records the full protocol.

## Known gaps

- No license file. Add one before inviting outside use or redistribution.
- No tests. The CI job only proves the project compiles.
