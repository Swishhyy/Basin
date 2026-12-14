using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Basin;

internal record DeviceMemory(string Name, int TotalMiB, int FreeMiB)
{
    public int Budget => Math.Max(0, FreeMiB - 1536);
}

internal static class Hardware
{
    public static async Task<DeviceMemory[]> Detect(CancellationToken token)
    {
        try
        {
            var start = new ProcessStartInfo("nvidia-smi", "--query-gpu=name,memory.total,memory.free --format=csv,noheader,nounits")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            };
            using var probe = Process.Start(start)!;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(4000);
            string text;
            try
            {
                text = await probe.StandardOutput.ReadToEndAsync(timeout.Token);
                await probe.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                if (!probe.HasExited) probe.Kill();
                throw;
            }
            if (probe.ExitCode != 0) return [];
            var devices = new List<DeviceMemory>();
            foreach (string row in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var fields = row.Split(',', StringSplitOptions.TrimEntries);
                if (fields.Length != 3 || !int.TryParse(fields[1], out int total) ||
                    !int.TryParse(fields[2], out int free) || free < 0 || total < free) return [];
                devices.Add(new(fields[0], total, free));
            }
            return devices.ToArray();
        }
        catch (Exception e) when (!token.IsCancellationRequested &&
            e is System.ComponentModel.Win32Exception or OperationCanceledException or System.IO.IOException)
        {
            return [];
        }
    }

    public static string ProfileKey(DeviceMemory[] devices, string engine)
    {
        string gpu = string.Join("|", devices.Select(d => $"{d.Name}/{d.TotalMiB}"));
        string machine = string.Join("|", Environment.MachineName, RuntimeInformation.OSArchitecture,
            Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"), Environment.ProcessorCount,
            Environment.GetEnvironmentVariable("CUDA_VISIBLE_DEVICES"), gpu, engine);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(machine)))[..16];
    }
}

internal record Strategy(int Drafts = 0, int Threads = 0)
{
    public string Label => Drafts > 0 ? $"MTP {Drafts}" : Threads > 0 ? $"{Threads} CPU threads" : "Standard";
    public static Strategy[] Candidates(bool supportsMtp, int cores)
    {
        if (supportsMtp) return [new(), new(3), new(6)];
        return new[] { 0, Math.Max(1, cores / 2), Math.Min(cores, 8) }.Distinct()
            .Select(n => new Strategy(Threads: n)).ToArray();
    }
}
