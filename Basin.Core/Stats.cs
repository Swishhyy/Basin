namespace Basin.Benchmarking;

/// <summary>Median and spread of repeated measurements. StdDev is the sample standard deviation (n - 1).</summary>
public sealed record Stats(int Count, double Median, double Min, double Max, double StdDev)
{
    /// <summary>Standard deviation relative to the median, e.g. 0.05 means samples typically vary by about 5%.</summary>
    public double RelativeSpread => Median == 0 ? 0 : StdDev / Median;

    public static Stats Of(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        if (sorted.Length == 0) return new(0, double.NaN, double.NaN, double.NaN, double.NaN);
        int mid = sorted.Length / 2;
        double median = sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
        double mean = sorted.Average();
        double sd = sorted.Length < 2 ? 0 : Math.Sqrt(sorted.Sum(v => (v - mean) * (v - mean)) / (sorted.Length - 1));
        return new(sorted.Length, median, sorted[0], sorted[^1], sd);
    }

    public override string ToString() => Count switch
    {
        0 => "no samples",
        1 => $"{Median:F2} (single run)",
        _ => $"median {Median:F2}, range {Min:F2}–{Max:F2}, ±{RelativeSpread:P0}, n={Count}"
    };
}
