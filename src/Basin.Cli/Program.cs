using System.Runtime.InteropServices;
using Basin;

const double GiB = MemoryPlanner.GiB;
var arguments = args.ToList();
bool measure = arguments.Remove("--bandwidth");
if (arguments.Count > 1 || arguments.Any(a => a.StartsWith('-')))
{
    Console.Error.WriteLine("Usage: basin [--bandwidth] [model.gguf]");
    return 2;
}

Console.WriteLine($"OS        {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
Console.WriteLine($"CPU       {Environment.ProcessorCount} logical processors");
var memory = SystemMemory.Read();
Console.WriteLine(memory is { } m
    ? $"RAM       {m.Available / GiB:F1} GiB available of {m.Total / GiB:F1} GiB"
    : "RAM       unavailable on this OS");
var devices = await Hardware.Detect(CancellationToken.None);
if (devices.Length == 0) Console.WriteLine("GPU       none detected (nvidia-smi unavailable or no NVIDIA GPU)");
for (int i = 0; i < devices.Length; i++)
    Console.WriteLine($"GPU {i}     {devices[i].Name}   {devices[i].FreeMiB / 1024d:F1} GiB free of {devices[i].TotalMiB / 1024d:F1} GiB   budget {devices[i].Budget / 1024d:F1} GiB");
double bandwidth = 0;
if (measure)
{
    bandwidth = Bandwidth.Sample(CancellationToken.None);
    Console.WriteLine($"RAM scan  {bandwidth:F1} GiB/s");
}

if (arguments.Count == 0) return 0;
string path = arguments[0];
System.Text.Json.JsonElement info;
try { info = Gguf.ReadMetadata(path); }
catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
{
    Console.Error.WriteLine($"Cannot read {path}: {e.Message}");
    return 1;
}
string architecture = info.TryGetProperty("general.architecture", out var a) ? a.GetString() ?? "unknown" : "unknown";
int blocks = ModelInfo.Blocks(info);
double weights = new FileInfo(path).Length / GiB;
Console.WriteLine();
Console.WriteLine($"Model     {Path.GetFileName(path)}   {architecture}   {blocks} blocks   {weights:F1} GiB file");
Console.WriteLine($"Features  MTP head: {(ModelInfo.HasPredictionHead(info) ? "yes" : "no")}   Experts: {(ModelInfo.HasExperts(info) ? "yes" : "no")}");
if (blocks <= 0)
{
    Console.WriteLine("Plan      block count unavailable, placement left to the engine");
    return 0;
}
double budget = devices.Sum(d => d.Budget) / 1024d;
var plan = MemoryPlanner.Estimate(weights, blocks, (memory?.Available ?? 0) / GiB, budget);
Console.WriteLine($"Plan      {plan.Layers}/{blocks} layers on GPU   VRAM {plan.Device:F1} GiB   RAM {plan.Host:F1} GiB   {plan.Context:N0} context");
if (memory == null) Console.WriteLine("          RAM fit not checked");
else if (plan.Shortfall > 0) Console.WriteLine($"          Tight fit by ~{plan.Shortfall:F1} GiB (8 GiB reserved for the OS and buffers)");
if (measure) Console.WriteLine("          " + Bandwidth.Describe(bandwidth, plan.Host));
Console.WriteLine("          Estimate from file size. The engine makes the final placement.");
return 0;
