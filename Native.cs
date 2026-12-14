using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text;
using System.Windows;

namespace Basin;

public partial class MainWindow
{
    Process? native;
    HttpClient? inference;
    string? loadedKey;
    bool usingPrediction;
    string lastLog = "";
    static readonly string NativeExe = Path.Combine(
        Path.GetDirectoryName(Environment.GetEnvironmentVariable("OLLAMA_EXE") ??
        Environment.GetEnvironmentVariable("PATH")!.Split(';')
            .Select(dir => Path.Combine(dir.Trim('"'), "ollama.exe")).FirstOrDefault(File.Exists)
            ?? "ollama.exe")!, "lib", "ollama", "llama-server.exe");

    void StopNative()
    {
        inference?.Dispose();
        inference = null;
        if (native is { HasExited: false }) native.Kill(true);
        native?.Dispose();
        native = null;
        loadedKey = null;
    }

    string FindWeights()
    {
        string root = Environment.GetEnvironmentVariable("OLLAMA_MODELS") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ollama", "models");
        string digest = digests[Model].Replace("sha256:", "");
        foreach (string file in Directory.EnumerateFiles(Path.Combine(root, "manifests"), "*", SearchOption.AllDirectories))
        {
            byte[] bytes = File.ReadAllBytes(file);
            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));

            using var doc = JsonDocument.Parse(bytes);
            var layers = doc.RootElement.GetProperty("layers").EnumerateArray().ToArray();
            if (!hash.Equals(digest, StringComparison.OrdinalIgnoreCase) &&
                !layers.Any(x => x.GetProperty("mediaType").GetString() == "application/vnd.docker.distribution.manifest.v2+json" &&
                    x.GetProperty("digest").GetString() == "sha256:" + digest)) continue;
            if (layers.Any(x => x.GetProperty("mediaType").GetString()!.EndsWith(".adapter")))
                throw new IOException("Use Ollama mode for models with adapters.");
            var weights = layers.Single(x => x.GetProperty("mediaType").GetString() == "application/vnd.ollama.image.model");
            string blob = weights.GetProperty("digest").GetString()!;
            if (!System.Text.RegularExpressions.Regex.IsMatch(blob, "^sha256:[a-f0-9]{64}$")) break;
            string path = Path.Combine(root, "blobs", blob.Replace(':', '-'));
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream);
            if (reader.ReadUInt32() == 0x46554747) return path;
        }
        throw new IOException("Native mode requires a local GGUF. Switch to Ollama for this model.");
    }

    async Task LoadNative(CancellationToken token, bool fallback = false, Strategy? trial = null)
    {
        var selected = trial ?? SavedStrategy();
        int depth = selected.Drafts;
        string key = Model + "|" + Direct.IsChecked + "|" + selected.Label;
        if (native is { HasExited: false } && loadedKey == key) return;
        StopNative();
        await ResetRunner(token);
        string file = FindWeights();
        var devices = await Hardware.Detect(token);
        double free = devices.Sum(d => d.FreeMiB) / 1024d;
        double usable = devices.Sum(d => d.Budget) / 1024d;
        var info = (await Post("show", new { model = Model }, token)).GetProperty("model_info");
        bool experts = info.EnumerateObject().Any(p => p.Name.EndsWith(".expert_count") && p.Value.GetInt32() > 1);
        bool hostExperts = experts && free > 0 && new FileInfo(file).Length / GiB > usable;
        bool predict = !fallback && depth > 0 && info.EnumerateObject().Any(p =>
            p.Name.EndsWith(".nextn_predict_layers") && p.Value.ValueKind == JsonValueKind.Number && p.Value.GetInt32() > 0);
        int port = Random.Shared.Next(48001, 60000);
        var start = new ProcessStartInfo(NativeExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        var cuda = Path.Combine(Path.GetDirectoryName(NativeExe)!, "cuda_v12");
        if (free > 0 && File.Exists(Path.Combine(cuda, "ggml-cuda.dll")))
        {
            start.Environment["PATH"] = cuda + ";" + start.Environment["PATH"];
            start.Environment["GGML_BACKEND_PATH"] = Path.Combine(cuda, "ggml-cuda.dll");
        }
        foreach (string item in new[]{"-m",file,"--host","127.0.0.1","--port",port.ToString(),
            "--no-webui","--no-mmproj","--no-warmup","-np","1","-c","4096","-ngl","auto",
            "--fit-target","1536","-fa","auto","--reasoning",Direct.IsChecked==true?"off":"auto"})
            start.ArgumentList.Add(item);
        if (selected.Threads > 0)
        {
            start.ArgumentList.Add("--threads");
            start.ArgumentList.Add(selected.Threads.ToString());
        }
        if (hostExperts) start.ArgumentList.Add("--cpu-moe");
        if (predict)
        {
            foreach (string arg in new[] { "--spec-type", "draft-mtp", "--spec-draft-n-max", depth.ToString() })
                start.ArgumentList.Add(arg);
        }
        lastLog = "";
        var keyBytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var apiKey = Convert.ToHexString(keyBytes);
        start.Environment["LLAMA_API_KEY"] = apiKey;
        native = new Process { StartInfo = start };
        native.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) lastLog = e.Data;
        };
        native.Start();
        native.BeginErrorReadLine();
        inference = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
            Timeout = TimeSpan.FromMinutes(10)
        };
        inference.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(5));
        while (true)
        {
            await Task.Delay(300, limit.Token);
            if (native.HasExited && predict)
            {
                Status.Text = "Retrying with standard decoding…";
                await LoadNative(token, true, trial);
                return;
            }
            if (native.HasExited) throw new IOException("Native engine exited. " + lastLog);
            try
            {
                using var response = await inference.GetAsync("health", limit.Token);
                if (response.IsSuccessStatusCode) break;
            }
            catch (HttpRequestException) { }
        }
        usingPrediction = predict;
        loadedKey = key;
        double used = free - await FreeGpu(token);
        Placement.Text = $"llama.cpp   /   {(hostExperts ? "Experts in RAM" : "Automatic layer placement")}   /   4,096 context";
        string mode = predict ? $"MTP ({depth} drafts)" : fallback ? "Standard (MTP unavailable)" : selected.Label;
        Details.Text = devices.Length == 0 ? $"{mode}   /   Backend-managed devices" :
            $"{mode}   /   VRAM change {used:+0.0;-0.0;0} GiB   /   GPU budgets in GiB: " +
            string.Join(", ", devices.Select((d, i) => $"{i} = {d.Budget / 1024d:F1}"));
        Split.Value = 100 * Math.Clamp(used / Math.Max(1, free), 0, 1);
    }

    const string SpeedPrompt = "List the numbers from 1 to 100 in ascending order, separated by commas. Start directly with 1.";
    async Task NativeReply(string question, CancellationToken token, bool benchmark)
    {
        var clock = Stopwatch.StartNew();
        await LoadNative(token);
        double load = clock.Elapsed.TotalSeconds;
        var user = new { role = "user", content = question };
        var messages = benchmark ? new object[] { user } : history.Append(user).ToArray();
        var body = new { messages, stream = true, temperature = benchmark ? 0 : 0.7, max_tokens = benchmark ? 64 : 2048, cache_prompt = true };
        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/chat/completions") { Content = JsonContent.Create(body) };
        using var response = await inference!.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (!response.IsSuccessStatusCode) throw new IOException(await response.Content.ReadAsStringAsync(token));
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(token));
        var answer = new StringBuilder();
        double first = 0, rate = 0;
        int count = 0;
        string acceptance = "";
        bool finished = false;
        while (await reader.ReadLineAsync(token) is string line)
        {
            if (line == "data: [DONE]") { finished = true; break; }
            if (!line.StartsWith("data: ")) continue;
            using var doc = JsonDocument.Parse(line[6..]);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var error)) throw new IOException(error.ToString());
            if (root.TryGetProperty("timings", out var timing))
            {
                rate = timing.GetProperty("predicted_per_second").GetDouble();
                count = timing.GetProperty("predicted_n").GetInt32();
                if (timing.TryGetProperty("draft_n", out var drafts) && drafts.GetInt32() > 0 &&
                    timing.TryGetProperty("draft_n_accepted", out var accepted))
                    acceptance = $"   /   {accepted}/{drafts} drafts accepted";
            }
            var choices = root.GetProperty("choices");
            if (choices.GetArrayLength() == 0) continue;
            var delta = choices[0].GetProperty("delta");
            if (!delta.TryGetProperty("content", out var value) || string.IsNullOrEmpty(value.GetString())) continue;
            if (answer.Length == 0) first = clock.Elapsed.TotalSeconds;
            answer.Append(value.GetString());
            Status.Text = benchmark ? "Measuring 64 tokens…" : "Generating…";
            if (!benchmark)
            {
                Transcript.AppendText(value.GetString());
                Transcript.ScrollToEnd();
            }
        }
        if (!finished || answer.Length == 0) throw new IOException("Incomplete native reply.");
        if (benchmark)
        {
            if (count != 64 || !answer.ToString().Replace(" ", "").StartsWith("1,2,3,4,5,6,7,8,9,10,"))
                throw new IOException($"Unexpected benchmark output ({count} tokens).");
        }
        else
        {
            history.Add(user);
            history.Add(new { role = "assistant", content = answer.ToString() });
        }
        Status.Text = $"Setup {load:F1}s   /   First text {first:F1}s   /   {count} tokens   /   {rate:F1} tok/s   /   Total {clock.Elapsed.TotalSeconds:F1}s{acceptance}";
    }

    async Task NativeBenchmark()
    {
        operation = new();
        Busy(true);
        bool? old = Direct.IsChecked;
        Direct.IsChecked = true;
        try
        {
            Status.Text = "Starting native benchmark…";
            await NativeReply(SpeedPrompt, operation.Token, true);
            Report.Text = Status.Text;
        }
        catch (Exception e)
        {
            Status.Text = e is OperationCanceledException ? "Stopped" : e.Message;
            StopNative();
        }
        finally
        {
            Direct.IsChecked = old;
            operation.Dispose();
            operation = null;
            Busy(false);
        }
    }

    void EngineChanged(object sender, RoutedEventArgs args)
    {
        StopNative();
        Changed(sender, null!);
    }
}
