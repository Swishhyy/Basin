using System.Text;

namespace Basin.Tests;

public class GgufTests
{
    static void Str(BinaryWriter w, string s) { var b = Encoding.UTF8.GetBytes(s); w.Write((ulong)b.Length); w.Write(b); }

    static MemoryStream Header(Action<BinaryWriter> pairs, ulong count, uint version = 3)
    {
        var stream = new MemoryStream();
        using (var w = new BinaryWriter(stream, Encoding.UTF8, true))
        {
            w.Write(0x46554747u);
            w.Write(version);
            w.Write(0UL);
            w.Write(count);
            pairs(w);
        }
        stream.Position = 0;
        return stream;
    }

    [Fact]
    public void ReadsScalarsAndSkipsArrays()
    {
        using var stream = Header(w =>
        {
            Str(w, "general.architecture"); w.Write(8u); Str(w, "qwen3");
            Str(w, "tokenizer.ggml.tokens"); w.Write(9u); w.Write(8u); w.Write(2UL); Str(w, "a"); Str(w, "bc");
            Str(w, "tokenizer.ggml.scores"); w.Write(9u); w.Write(6u); w.Write(3UL); w.Write(1f); w.Write(2f); w.Write(3f);
            Str(w, "qwen3.block_count"); w.Write(4u); w.Write(36u);
            Str(w, "qwen3.nextn_predict_layers"); w.Write(4u); w.Write(1u);
            Str(w, "qwen3.expert_count"); w.Write(4u); w.Write(1u);
        }, 6);
        var info = Gguf.ReadMetadata(stream);
        Assert.Equal(36, ModelInfo.Blocks(info));
        Assert.True(ModelInfo.HasPredictionHead(info));
        Assert.False(ModelInfo.HasExperts(info));
        Assert.False(info.TryGetProperty("tokenizer.ggml.tokens", out _));
    }

    [Fact]
    public void RejectsNonGguf()
    {
        using var stream = new MemoryStream(new byte[24]);
        Assert.Throws<InvalidDataException>(() => Gguf.ReadMetadata(stream));
        using var old = Header(_ => { }, 0, version: 1);
        Assert.Throws<InvalidDataException>(() => Gguf.ReadMetadata(old));
    }
}

public class PlannerTests
{
    [Fact]
    public void SplitsLayersByBudget()
    {
        // 16 GiB over 40 blocks with 8.5 GiB of VRAM budget: floor(40 * 8.5 / 16) = 21 layers on GPU.
        var plan = MemoryPlanner.Estimate(16, 40, 32, 8.5);
        Assert.Equal(21, plan.Layers);
        Assert.Equal(8.4, plan.Device, 6);
        Assert.Equal(7.6, plan.Host, 6);
        Assert.Equal(0, plan.Shortfall);
        Assert.Equal(40, MemoryPlanner.Estimate(4, 40, 32, 10).Layers);
        Assert.Equal(4.0, MemoryPlanner.Estimate(10, 40, 14, 0).Shortfall, 6);
    }

    [Fact]
    public void ParsesMeminfo()
    {
        var memory = SystemMemory.ParseMeminfo("MemTotal:       65536 kB\nMemFree: 1 kB\nMemAvailable:   32768 kB\n");
        Assert.Equal((65536UL * 1024, 32768UL * 1024), memory);
        Assert.Null(SystemMemory.ParseMeminfo("MemTotal: 1 kB\n"));
    }
}
