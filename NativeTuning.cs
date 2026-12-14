using System.IO;
using System.Net.Http.Json;
using System.Text.Json;
using System.Windows;

namespace Basin;

public partial class MainWindow
{
    const string CodeTask = "Write only a Python function merge_ranges(intervals) taking unsorted integer pairs. Normalize reversed endpoints. Return a sorted list of tuples merging overlaps and shared endpoints but not adjacent disjoint intervals. Preserve input. Add two concise inline comments. No markdown.";
    const string ProseTask = "In about 100 words, explain to an IT student why a 17 GB local language model can run on a 12 GB GPU with 64 GB system RAM yet feel slow. Include an example bandwidth calculation and one practical tradeoff. Use plain language.";
    record Trial(Strategy Mode, double Code, double Prose, bool Match)
    {
        // Harmonic mean gives each workload the same token budget.
        public double Score => 2 / (1 / Code + 1 / Prose);
        public string Label => Mode.Label;
        public override string ToString() => $"{Label}    /    Python {Code:F1}    /    Explanation {Prose:F1}    /    {Score:F1} tok/s   /   {(Match ? "Matched" : "Different output, excluded")}";
    }

    string NativeProfile => Path.Combine(profiles, digests[Model] + "-" + hardwareKey + "-verified.json");
    Strategy SavedStrategy()
    {
        if (Prediction.IsChecked != true) return new();
        try
        {
            if (File.Exists(NativeProfile))
            {
                var profile = JsonSerializer.Deserialize<Trial>(File.ReadAllText(NativeProfile));
                if (profile?.Match == true && profile.Mode != null &&
                   Strategy.Candidates(profile.Mode.Drafts > 0, Environment.ProcessorCount).Contains(profile.Mode))
                    return profile.Mode;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return new();
    }

    async Task<(double Speed, string Text)> SampleReply(string prompt, int limit, CancellationToken token)
    {
        using var response = await inference!.PostAsJsonAsync("v1/chat/completions", new
        {
            messages = new[] { new { role = "user", content = prompt } },
            temperature = 0,
            max_tokens = limit,
            stream = false,
            cache_prompt = false
        }, token);
        response.EnsureSuccessStatusCode();
        var root = await response.Content.ReadFromJsonAsync<JsonElement>(token);
        var timing = root.GetProperty("timings");
        var reply = root.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
        double speed = timing.GetProperty("predicted_per_second").GetDouble();
        if (limit > 4 && (timing.GetProperty("predicted_n").GetInt32() < 32 || string.IsNullOrWhiteSpace(reply) ||
            speed <= 0 || !double.IsFinite(speed) || (prompt == CodeTask && !reply.Contains("def merge_ranges"))))
            throw new InvalidDataException("Insufficient benchmark output. Prior profile kept.");
        return (speed, reply ?? "");
    }

    async void TuneNativeClick(object sender, RoutedEventArgs args) => await TuneNative();

    async Task TuneNative()
    {
        operation = new();
        Busy(true);
        var old = Direct.IsChecked;
        Direct.IsChecked = true;
        Report.Text = "";
        try
        {
            var token = operation.Token;
            var completed = new List<Trial>();
            var meta = await Post("show", new { model = Model }, token);
            bool mtp = meta.GetProperty("model_info").EnumerateObject().Any(p =>
                p.Name.EndsWith(".nextn_predict_layers") && p.Value.ValueKind == JsonValueKind.Number && p.Value.GetInt32() > 0);
            var modes = Strategy.Candidates(mtp, Environment.ProcessorCount);
            (string Code, string Prose) baseline = default;
            foreach (var mode in modes)
            {
                token.ThrowIfCancellationRequested();
                Status.Text = $"Trial {completed.Count + 1}/{modes.Length}   /   Loading model";
                await LoadNative(token, trial: mode);
                if (mode.Drafts > 0 && !usingPrediction) throw new InvalidOperationException("Multi-token prediction unavailable. Standard decoding remains available.");
                await SampleReply("Reply OK.", 4, token);
                Status.Text = $"Trial {completed.Count + 1}/{modes.Length}   /   Python";
                var code = await SampleReply(CodeTask, 192, token);
                Status.Text = $"Trial {completed.Count + 1}/{modes.Length}   /   Explanation";
                var prose = await SampleReply(ProseTask, 192, token);
                if (completed.Count == 0) baseline = (code.Text, prose.Text);
                bool match = baseline == (code.Text, prose.Text);
                var trial = new Trial(mode, code.Speed, prose.Speed, match);
                completed.Add(trial);
                Report.Text = string.Join(Environment.NewLine, completed);
            }
            var best = completed.Where(t => t.Match).MaxBy(t => t.Score)!;
            Directory.CreateDirectory(profiles);
            string temp = NativeProfile + "." + Guid.NewGuid().ToString("N");
            try
            {
                await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(best), token);
                token.ThrowIfCancellationRequested();
                File.Move(temp, NativeProfile, true);
            }
            finally { File.Delete(temp); }
            Prediction.IsChecked = true;
            Status.Text = $"Saved {best.Label} for {Model}. Applies on next load.";
        }
        catch (Exception e)
        {
            Status.Text = e is OperationCanceledException ? "Tuning stopped. Prior profile kept." : e.Message;
        }
        finally
        {
            StopNative();
            Direct.IsChecked = old;
            Details.Text = "";
            Placement.Text = "Native engine unloaded";
            Split.Value = 0;
            operation.Dispose();
            operation = null;
            Busy(false);
        }
    }
}
