using System.Runtime.InteropServices;
using System.Text.Json;

namespace Basin;

public partial class MainWindow
{
    const double GiB = 1073741824;
    record Plan(int Layers, int Context, double Host, double Device, double Shortfall);
    readonly Dictionary<string, Plan> placements = new();

    // Reserve room for Windows, context and compute buffers. Layer sizes vary.
    static Plan Estimate(double weights, int blocks, double ram, double budget)
    {
        int layers = (int)Math.Min(blocks, Math.Floor(blocks * budget / weights));
        double device = weights * layers / blocks;
        double host = weights - device;
        const int context = 4096;
        const double reserve = 8;
        return new(layers, context, host, device, Math.Max(0, host + reserve - ram));
    }

    static async Task<double> FreeGpu(CancellationToken token) =>
        (await Hardware.Detect(token)).Sum(d => d.FreeMiB) / 1024d;

    static async Task<double> GpuBudget(CancellationToken token) =>
        (await Hardware.Detect(token)).Sum(d => d.Budget) / 1024d;

    static int Blocks(JsonElement info)
    {
        if (info.TryGetProperty("general.architecture", out var architecture)
            && info.TryGetProperty(architecture.GetString() + ".block_count", out var count)
            && count.TryGetInt32(out int n)) return n;
        return 0;
    }

    async Task<Plan> Prepare(CancellationToken token)
    {
        if (placements.TryGetValue(Model, out var previous)) return previous;
        var info = (await Post("show", new { model = Model }, token)).GetProperty("model_info");
        int count = Blocks(info);
        string Metadata(string key) => info.TryGetProperty(key, out var value) ? value.ToString() : "unknown";
        var tokenizer = Metadata("tokenizer.ggml.model");
        if (tokenizer == "gpt2") tokenizer = "GPT-2 BPE";
        var pre = Metadata("tokenizer.ggml.pre");
        var devices = await Hardware.Detect(token);
        double free = devices.Sum(d => d.FreeMiB) / 1024d;
        var memory = new MemoryInfo { length = (uint)Marshal.SizeOf<MemoryInfo>() };
        if (!GlobalMemoryStatusEx(ref memory)) return new(-1, 4096, 0, 0, 0);
        double ram = memory.AvailablePhysicalMemory / GiB;
        double weights = sizes[Model] / GiB;
        double budget = devices.Sum(d => d.Budget) / 1024d;
        var estimate = Estimate(weights, Math.Max(1, count), ram, budget);
        var saved = Saved();
        int layers = -1;
        if (count > 0 && free > 0 && weights > budget)
        {
            layers = saved?.Layers == -1 ? -1 : estimate.Layers;
            if (saved is { Layers: >= 0 } && saved.Layers <= layers &&
                weights * (1 - saved.Layers / (double)count) + 8 <= ram) layers = saved.Layers;
        }
        else if (saved != null && free > 0) layers = saved.Layers;
        var plan = estimate with { Layers = layers };
        string split = layers < 0 ? "Engine auto" : $"{layers}/{count} layers requested on GPU";
        Details.Text = $"{tokenizer} / {pre}    •    {split}    •    {plan.Context:N0} context";
        if (free > 0 && count > 0)
        {
            double gpu = layers < 0 ? estimate.Device : weights * layers / count;
            string slack = estimate.Shortfall > 0 ? $"    •    Tight fit by ~{estimate.Shortfall:F1} GiB" : "";
            Placement.Text = $"Estimated weights    RAM {weights - gpu:F1} GiB    /    VRAM {gpu:F1} GiB{slack}";
            Split.Value = 100 * gpu / weights;
        }
        return plan;
    }
}
