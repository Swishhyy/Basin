using System.Text.Json;

namespace Basin;

public record Plan(int Layers, int Context, double Host, double Device, double Shortfall);

public static class MemoryPlanner
{
    public const double GiB = 1073741824;

    // Reserve room for Windows, context and compute buffers. Layer sizes vary.
    public static Plan Estimate(double weights, int blocks, double ram, double budget)
    {
        int layers = (int)Math.Min(blocks, Math.Floor(blocks * budget / weights));
        double device = weights * layers / blocks;
        double host = weights - device;
        const int context = 4096;
        const double reserve = 8;
        return new(layers, context, host, device, Math.Max(0, host + reserve - ram));
    }
}

// Reads GGUF metadata keys, whether they come from Ollama's model_info or from Gguf.ReadMetadata.
public static class ModelInfo
{
    public static int Blocks(JsonElement info)
    {
        if (info.TryGetProperty("general.architecture", out var architecture)
            && info.TryGetProperty(architecture.GetString() + ".block_count", out var count)
            && count.TryGetInt32(out int n)) return n;
        return 0;
    }

    public static bool HasPredictionHead(JsonElement info) => info.EnumerateObject().Any(p =>
        p.Name.EndsWith(".nextn_predict_layers") && p.Value.ValueKind == JsonValueKind.Number && p.Value.GetInt32() > 0);

    public static bool HasExperts(JsonElement info) =>
        info.EnumerateObject().Any(p => p.Name.EndsWith(".expert_count") && p.Value.GetInt32() > 1);
}
