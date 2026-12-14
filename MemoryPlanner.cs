using System.Text.Json;

namespace Basin;

public partial class MainWindow
{
    const double GiB = MemoryPlanner.GiB;
    readonly Dictionary<string, Plan> placements = new();

    static async Task<double> FreeGpu(CancellationToken token) =>
        (await Hardware.Detect(token)).Sum(d => d.FreeMiB) / 1024d;

    static async Task<double> GpuBudget(CancellationToken token) =>
        (await Hardware.Detect(token)).Sum(d => d.Budget) / 1024d;

    async Task<Plan> Prepare(CancellationToken token)
    {
        if (placements.TryGetValue(Model, out var previous)) return previous;
        var info = (await Post("show", new { model = Model }, token)).GetProperty("model_info");
        int count = ModelInfo.Blocks(info);
        string Metadata(string key) => info.TryGetProperty(key, out var value) ? value.ToString() : "unknown";
        var tokenizer = Metadata("tokenizer.ggml.model");
        if (tokenizer == "gpt2") tokenizer = "GPT-2 BPE";
        var pre = Metadata("tokenizer.ggml.pre");
        var devices = await Hardware.Detect(token);
        double free = devices.Sum(d => d.FreeMiB) / 1024d;
        if (SystemMemory.Read() is not { } memory) return new(-1, 4096, 0, 0, 0);
        double ram = memory.Available / GiB;
        double weights = sizes[Model] / GiB;
        double budget = devices.Sum(d => d.Budget) / 1024d;
        var estimate = MemoryPlanner.Estimate(weights, Math.Max(1, count), ram, budget);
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
