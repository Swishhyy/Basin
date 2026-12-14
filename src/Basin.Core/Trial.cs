namespace Basin;

public record Trial(Strategy Mode, double Code, double Prose, bool Match)
{
    // Harmonic mean gives each workload the same token budget.
    public double Score => 2 / (1 / Code + 1 / Prose);
    public string Label => Mode.Label;
    public override string ToString() => $"{Label}    /    Python {Code:F1}    /    Explanation {Prose:F1}    /    {Score:F1} tok/s   /   {(Match ? "Matched" : "Different output, excluded")}";
}
