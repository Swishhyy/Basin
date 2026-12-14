using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using System.Runtime.InteropServices;

namespace Basin;

public partial class MainWindow : Window
{

    [StructLayout(LayoutKind.Sequential)]
    struct MemoryInfo
    {
        public uint length, load;
        public ulong TotalPhysicalMemory, AvailablePhysicalMemory, pageTotal, pageFree, virtualTotal, virtualFree, extended;
    }
    [DllImport("kernel32.dll")]
    static extern bool GlobalMemoryStatusEx(ref MemoryInfo info);

    [STAThread]
    public static void Main() => new Application().Run(new MainWindow());

    readonly HttpClient client = new(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromMinutes(20) };
    readonly List<object> history = new();
    readonly List<string> names = new();
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    Process? server;
    CancellationTokenSource? operation;
    readonly Stopwatch elapsed = new();
    string hardwareKey = "";
    bool ready;
    bool closing;
    string Model => names[Models.SelectedIndex];

    public MainWindow()
    {
        InitializeComponent();
        Busy(true);
        Loaded += Start;
        Closed += (_, _) =>
        {
            closing = true;
            StopNative();
            timer.Stop();
            operation?.Cancel();
            client.Dispose();
            if (server is { HasExited: false }) server.Kill(true);
            server?.Dispose();
        };
        timer.Tick += (_, _) =>
        {
            var info = new MemoryInfo { length = (uint)Marshal.SizeOf<MemoryInfo>() };
            if (!GlobalMemoryStatusEx(ref info)) return;
            Memory.Text = (operation == null ? "" : $"{elapsed.Elapsed:mm\\:ss}    /    ") + $"{info.AvailablePhysicalMemory / 1073741824d:F1} / {info.TotalPhysicalMemory / 1073741824d:F0} GiB RAM free";
        };
        timer.Start();
    }

    void Busy(bool value)
    {
        if (value) elapsed.Restart();
        NativeMode.IsEnabled = !value && File.Exists(NativeExe);
        Prediction.IsEnabled = !value && NativeMode.IsChecked == true;
        Direct.IsEnabled = !value;
        Models.IsEnabled = Clear.IsEnabled = Import.IsEnabled = ready && !value;
        Benchmark.IsEnabled = Release.IsEnabled = ready && !value && Models.SelectedIndex >= 0;
        Optimize.IsEnabled = Release.IsEnabled && NativeMode.IsChecked == true;
        Send.IsEnabled = operation != null || Release.IsEnabled;
        Send.Content = operation == null ? "Send" : "Stop";
    }

    async void Start(object sender, RoutedEventArgs args)
    {
        try
        {
            var devices = await Hardware.Detect(CancellationToken.None);
            var build = File.Exists(NativeExe) ? File.GetLastWriteTimeUtc(NativeExe).Ticks.ToString() : "ollama";
            hardwareKey = Hardware.ProfileKey(devices, build);
            if (closing) return;
            int port = Random.Shared.Next(20000, 48000);
            client.BaseAddress = new Uri($"http://127.0.0.1:{port}/");
            var start = new ProcessStartInfo("ollama.exe", "serve") { UseShellExecute = false, CreateNoWindow = true };
            start.Environment["OLLAMA_HOST"] = $"127.0.0.1:{port}";
            start.Environment["OLLAMA_NO_CLOUD"] = "1";
            start.Environment["OLLAMA_MAX_LOADED_MODELS"] = "1";
            start.Environment["OLLAMA_NUM_PARALLEL"] = "1";
            start.Environment["OLLAMA_NOPRUNE"] = "1";
            server = Process.Start(start)!;
            for (int attempt = 0; attempt < 30; attempt++)
            {
                await Task.Delay(500);
                if (closing) return;
                if (server.HasExited) throw new Exception("Ollama exited during startup. Reopen Basin to retry.");
                try { await RefreshModels(); break; }
                catch (HttpRequestException) when (attempt < 29) { }
            }
            ready = true;
            Busy(false);
            Prompt.Focus();
        }
        catch (Exception e)
        {
            Status.Text = "Could not start local engine. Check Ollama installation. " + e.Message;
        }
    }

    async Task RefreshModels(string? selected = null)
    {
        var tags = await client.GetFromJsonAsync<JsonElement>("api/tags");
        Models.Items.Clear();
        names.Clear();
        foreach (var item in tags.GetProperty("models").EnumerateArray())
        {
            string name = item.GetProperty("name").GetString()!;
            if (item.TryGetProperty("remote_host", out _) || name.EndsWith(":cloud")) continue;
            digests[name] = item.GetProperty("digest").GetString()!;
            sizes[name] = item.GetProperty("size").GetInt64();
            names.Add(name);
            Models.Items.Add($"{name}     {item.GetProperty("size").GetInt64() / 1e9:F1} GB");
        }
        if (names.Count > 0) Models.SelectedIndex = Math.Max(0, names.IndexOf(selected ?? ""));
        else Status.Text = "Import a local GGUF model to begin.";
    }

    void Reset(object sender, RoutedEventArgs args)
    {
        history.Clear();
        Transcript.Clear();
        Prompt.Clear();
        Status.Text = "Enter to send  ·  Shift + Enter for a new line";
    }

    void Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs args)
    {
        StopNative();
        Reset(sender, args);
        Placement.Text = "Automatic CPU + GPU placement  ·  Allocation appears after generation";
        Split.Value = 0;
        Report.Text = "";
        Rate.Text = "";
        Details.Text = "";
        placements.Clear();
        if (NativeMode.IsChecked != true && Models.SelectedIndex >= 0 && Saved() is Profile saved) Placement.Text = saved.Summary;
        Busy(!ready || operation != null);
    }

    async void AddFile(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFileDialog { Filter = "GGUF model|*.gguf" };
        if (picker.ShowDialog() != true) return;
        if (MessageBox.Show("Importing creates a local Ollama model and may use an additional copy of the file on disk. Continue?", "Import GGUF", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        Busy(true);
        Status.Text = "Importing model…";
        string folder = Directory.CreateTempSubdirectory("Basin").FullName;
        try
        {
            string name = "basin-" + System.Text.RegularExpressions.Regex.Replace(Path.GetFileNameWithoutExtension(picker.FileName).ToLowerInvariant(), "[^a-z0-9_-]", "-") + "-" + Guid.NewGuid().ToString("N")[..6];
            File.WriteAllText(Path.Combine(folder, "Modelfile"), $"FROM \"{picker.FileName}\"");
            var start = new ProcessStartInfo("ollama.exe", "create " + name + " -f Modelfile")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = folder,
                RedirectStandardError = true
            };
            start.Environment["OLLAMA_HOST"] = client.BaseAddress!.Authority;
            using var process = Process.Start(start)!;
            string error = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) throw new Exception(error.Length > 300 ? error[^300..] : error);
            await RefreshModels(name + ":latest");
        }
        catch (Exception e) { Status.Text = e.Message; }
        finally { File.Delete(Path.Combine(folder, "Modelfile")); Directory.Delete(folder); Busy(false); }
    }

    async void Unload(object sender, RoutedEventArgs args)
    {
        Busy(true);
        try
        {
            StopNative();
            using var response = await client.PostAsJsonAsync("api/generate", new { model = Model, keep_alive = 0 });
            response.EnsureSuccessStatusCode();
            placements.Clear();
            Rate.Text = "";
            Details.Text = "";
            Placement.Text = "Model unloaded";
            Split.Value = 0;
            Status.Text = "Send a message to reload.";
        }
        catch (Exception e) { Status.Text = e.Message; }
        finally { Busy(false); }
    }

    void Key(object sender, KeyEventArgs args)
    {
        if (args.Key == System.Windows.Input.Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            args.Handled = true;
            if (operation == null && Send.IsEnabled) Submit(sender, args);
        }
    }

    async void Submit(object sender, RoutedEventArgs args)
    {
        if (operation != null) { operation.Cancel(); return; }
        await Generate();
    }

    async Task Generate()
    {
        string question = Prompt.Text.Trim();
        if (question.Length == 0) return;
        var watch = Stopwatch.StartNew();
        operation = new();
        var token = operation.Token;
        Busy(true);
        Prompt.Clear();
        Transcript.AppendText($"YOU\n{question}\n\nBASIN\n");
        Status.Text = "Loading model and processing prompt…";
        try
        {
            if (NativeMode.IsChecked == true)
            {
                await NativeReply(question, token, false);
                return;
            }
            var plan = await Prepare(token);
            var options = Options(plan.Layers);
            options["num_ctx"] = plan.Context;
            var user = new { role = "user", content = question };
            var body = new Dictionary<string, object>
            {
                ["model"] = Model,
                ["messages"] = history.Append(user),
                ["stream"] = true,
                ["keep_alive"] = -1,
                ["options"] = options
            };
            if (Direct.IsChecked == true) body["think"] = false;
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/chat") { Content = JsonContent.Create(body) };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode) throw new Exception(await response.Content.ReadAsStringAsync(token));
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(token));
            var answer = new System.Text.StringBuilder();
            double first = 0;
            bool done = false;
            while (await reader.ReadLineAsync(token) is string line)
            {
                using var doc = JsonDocument.Parse(line);
                var data = doc.RootElement;
                if (data.TryGetProperty("error", out var error)) throw new Exception(error.GetString());
                string content = data.GetProperty("message").GetProperty("content").GetString() ?? "";
                if (content.Length > 0)
                {
                    if (answer.Length == 0) first = watch.Elapsed.TotalSeconds;
                    answer.Append(content);
                    Transcript.AppendText(content);
                    Transcript.ScrollToEnd();
                    Status.Text = "Generating…";
                }
                else if (answer.Length == 0) Status.Text = "Thinking…";
                if (!data.GetProperty("done").GetBoolean()) continue;
                if (answer.Length == 0) throw new Exception("The model returned an empty reply.");
                placements[Model] = plan;
                history.Add(user);
                history.Add(new { role = "assistant", content = answer.ToString() });
                double speed = data.GetProperty("eval_count").GetDouble() * 1e9 / Math.Max(1, data.GetProperty("eval_duration").GetDouble());
                Status.Text = $"Load {Seconds(data, "load_duration"):F1}s  /  Prompt {Seconds(data, "prompt_eval_duration"):F1}s  /  {speed:F1} tokens/s   ·   First text {first:F1}s   ·   Total {watch.Elapsed.TotalSeconds:F1}s   ·   {data.GetProperty("prompt_eval_count")} prompt tokens";
                done = true;
                break;
            }
            if (!done) throw new Exception("Engine disconnected during generation.");
            try
            {
                var state = await client.GetFromJsonAsync<JsonElement>("api/ps", token);
                var active = state.GetProperty("models")[0];
                double total = active.GetProperty("size").GetDouble();
                double gpu = active.GetProperty("size_vram").GetDouble();
                Placement.Text = $"VRAM  {gpu / 1e9:F1} GB     /     RAM  {Math.Max(0, total - gpu) / 1e9:F1} GB     ·     Engine estimate";
                Split.Value = 100 * gpu / Math.Max(1, total);
            }
            catch { Placement.Text = "Allocation unavailable"; }
        }
        catch (Exception e)
        {
            Status.Text = e is OperationCanceledException ? "Stopped" : e.Message;
            if (NativeMode.IsChecked == true) StopNative();
            if (Prompt.Text.Length == 0) Prompt.Text = question;
        }
        finally
        {
            Transcript.AppendText("\n\n");
            operation.Dispose();
            operation = null;
            Busy(false);
        }
    }
}
