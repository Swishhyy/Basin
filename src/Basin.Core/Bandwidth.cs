using System.Diagnostics;
using System.Numerics;

namespace Basin;

public static class Bandwidth
{
    // Touch every page before timing. Each worker reads a disjoint region.
    public static double Sample(CancellationToken token)
    {
        int workers = Math.Clamp(Environment.ProcessorCount, 1, 16);
        var data = new int[workers][];
        var sums = new int[workers];
        var parallel = new ParallelOptions { CancellationToken = token };
        Parallel.For(0, workers, parallel, i =>
        {
            data[i] = new int[4 * 1024 * 1024];
            Array.Fill(data[i], 1);
        });
        void Sweep()
        {
            Parallel.For(0, workers, parallel, i =>
            {
                var values = data[i];
                var total = Vector<int>.Zero;
                for (int j = 0; j < values.Length; j += Vector<int>.Count)
                    total += new Vector<int>(values, j);
                sums[i] = Vector.Sum(total);
            });
        }
        Sweep();
        double[] rates = new double[5];
        for (int i = 0; i < rates.Length; i++)
        {
            var clock = Stopwatch.StartNew();
            for (int pass = 0; pass < 4; pass++) Sweep();
            double seconds = clock.Elapsed.TotalSeconds;
            if (sums.Any(s => s != data[0].Length)) throw new InvalidOperationException("Memory check failed.");
            rates[i] = 4d * workers * data[0].Length * sizeof(int) / 1073741824 / seconds;
        }
        Array.Sort(rates);
        return rates[2];
    }

    public static string Describe(double bandwidth, double host)
    {
        if (host <= 0) return "Estimated weights fit in GPU memory.";
        return $"RAM scan {bandwidth:F1} GiB/s   /   Dense single-stream estimate {bandwidth / host:F1} tok/s before compute   /   10 tok/s needs ~{10 * host:F0} GiB/s";
    }
}
