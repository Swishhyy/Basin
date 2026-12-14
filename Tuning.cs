using System.Diagnostics;
using System.IO;
using System.Net.Http.Json;
using System.Text.Json;
using System.Windows;

namespace Basin;

public partial class MainWindow
{
    readonly Dictionary<string, string> digests = new();
    readonly Dictionary<string, long> sizes = new();
    readonly string profiles = Path.Combine(AppContext.BaseDirectory, "Profiles");
    record Profile(int Layers, double Seconds, string Summary, string OutputHash);
    string ProfilePath => Path.Combine(profiles, digests[Model] + "-" + hardwareKey + "-verified64.json");

    Profile? Saved()
    {
        try { return JsonSerializer.Deserialize<Profile>(File.ReadAllText(ProfilePath)); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    static Dictionary<string, int> Options(int layers)
    {
        var options = new Dictionary<string, int> { ["num_ctx"] = 4096 };
        if (layers >= 0) options["num_gpu"] = layers;
        return options;
    }

    async Task<JsonElement> Post(string route, object payload, CancellationToken token)
    {
        using var response = await client.PostAsJsonAsync("api/" + route, payload, token);
        if (!response.IsSuccessStatusCode) throw new IOException(await response.Content.ReadAsStringAsync(token));
        return await response.Content.ReadFromJsonAsync<JsonElement>(token);
    }

    async Task<int> Candidate(CancellationToken token)
    {
        var meta = await Post("show", new { model = Model }, token);
        int count = ModelInfo.Blocks(meta.GetProperty("model_info"));
        if (count <= 0) throw new Exception("Model layer count unavailable.");
        double free = await GpuBudget(token);
        return free > 0 ? Math.Min(MemoryPlanner.Estimate(sizes[Model] / GiB, count, 64, free).Layers, count * 3 / 4) : count / 4;
    }

    async Task ResetRunner(CancellationToken token)
    {
        placements.Clear();
        Details.Text = "";
        if (server == null || closing) throw new OperationCanceledException();
        var start = server.StartInfo;
        if (!server.HasExited) server.Kill(true);
        await server.WaitForExitAsync();
        if (closing) throw new OperationCanceledException();
        server.Dispose();
        server = Process.Start(start)!;
        for (int i = 0; i < 30; i++)
        {
            await Task.Delay(500, token);
            if (server.HasExited) throw new IOException("Engine stopped. Restart Basin.");
            try
            {
                using var response = await client.GetAsync("api/version", token);
                if (response.IsSuccessStatusCode) return;
            }
            catch (System.Net.Http.HttpRequestException) { }
        }
        throw new IOException("Engine startup timed out.");
    }

    static double Seconds(JsonElement data, string field) =>
        data.TryGetProperty(field, out var duration) ? duration.GetDouble() / 1e9 : 0;

    async Task<Profile> Measure(int layers, CancellationToken token)
    {
        string name = layers < 0 ? "Auto" : $"{layers} GPU layers";
        Status.Text = $"{name}  /  Loading model…";
        var options = Options(layers);
        var clock = Stopwatch.StartNew();
        await Post("generate", new { model = Model, stream = false, options, keep_alive = -1 }, token);
        double load = clock.Elapsed.TotalSeconds;
        Status.Text = $"{name}  /  Loaded in {load:F1}s. Testing generation…";
        options["temperature"] = 0;
        options["num_predict"] = 64;
        var result = await Post("chat", new
        {
            model = Model,
            stream = false,
            think = false,
            options,
            keep_alive = -1,
            messages = new[] { new { role = "user", content = "List the numbers from 1 to 100 in ascending order, separated by commas. Start directly with 1." } }
        }, token);
        string answer = result.GetProperty("message").GetProperty("content").GetString()!.Trim();
        if (result.GetProperty("eval_count").GetInt32() != 64 || !answer.Replace(" ", "").StartsWith("1,2,3,4,5,6,7,8,9,10,")) throw new InvalidDataException($"{name} failed the output check.");
        double prompt = Seconds(result, "prompt_eval_duration");
        double generation = Seconds(result, "eval_duration");
        if (generation <= 0) throw new InvalidDataException("No timing data returned.");
        double rate = result.GetProperty("eval_count").GetDouble() / generation;
        var running = await client.GetFromJsonAsync<JsonElement>("api/ps", token);
        var gpu = running.GetProperty("models")[0].GetProperty("size_vram").GetDouble() / 1e9;
        string summary = $"{name}   •   {gpu:F1} GB VRAM   •   Load {load:F1}s   •   Prompt {prompt:F2}s   •   64 tokens in {generation:F2}s   •   {rate:F1} tok/s";
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            result.GetProperty("message").GetProperty("content").GetString()!));
        return new Profile(layers, generation, summary, Convert.ToHexString(hash));
    }

    async void TuneClick(object sender, RoutedEventArgs args)
    {
        if (NativeMode.IsChecked == true) await NativeBenchmark();
        else await Tune();
    }

    async Task Tune()
    {
        operation = new();
        var token = operation.Token;
        Busy(true);
        Placement.Text = "Comparing sustained speed over 64 tokens per placement";
        Split.Value = 0;
        Report.Text = "";
        try
        {
            await ResetRunner(token);
            Status.Text = "Measuring RAM read bandwidth…";
            double measured = await Task.Run(() => Bandwidth.Sample(token), token);
            double free = await GpuBudget(token);
            double host = Math.Max(0, sizes[Model] / GiB - free);
            Rate.Text = Bandwidth.Describe(measured, host);
            int candidate = await Candidate(token);
            var trials = new List<Profile>();
            foreach (int layers in new[] { -1, candidate })
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(TimeSpan.FromMinutes(3));
                try
                {
                    var result = await Measure(layers, limit.Token);
                    trials.Add(result);
                    Report.Text += result.Summary + "\n";
                }
                catch (Exception e) when (!token.IsCancellationRequested)
                {
                    Report.Text += (layers < 0 ? "Auto" : "Adjusted") + "  /  " + (e is OperationCanceledException ? "Timed out" : e.Message) + "\n";
                }
                await ResetRunner(token);
            }
            if (trials.Count != 2) throw new Exception("Comparison incomplete. Existing placement retained.");
            bool matched = trials[0].OutputHash == trials[1].OutputHash;
            var best = matched ? trials.MinBy(p => p.Seconds)! : trials[0];
            Directory.CreateDirectory(profiles);
            var temp = ProfilePath + Guid.NewGuid().ToString("N");
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(best), token);
            File.Move(temp, ProfilePath, true);
            Status.Text = matched ? "Saved fastest matching 64-token decode." : "Different output. Saved engine auto placement.";
        }
        catch (Exception e)
        {
            Status.Text = e is OperationCanceledException ? "Benchmark stopped. Previous placement retained." : e.Message;
        }
        finally
        {
            operation.Dispose();
            operation = null;
            Placement.Text = Saved()?.Summary ?? "Automatic CPU + GPU placement";
            Busy(false);
        }
    }
}
