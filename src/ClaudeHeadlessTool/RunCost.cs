using System.Globalization;
using System.Text.Json.Nodes;

namespace ClaudeHeadlessTool;

/// <summary>What a job's Claude run cost (0.12.0), added up over its turns from Claude Code's JSON result
/// (`--output-format json`): total_cost_usd, num_turns, usage (tokens), modelUsage (by model) and duration_ms. A turn
/// that finished before a usage limit counts too: each turn's Slice is kept in the progress file with its reply. As
/// placeholders: {run} (all of it, as {run:json}) and {run.cost_usd}, {run.turns}, {run.claude_turns}, {run.model},
/// {run.models}, {run.input_tokens}, {run.output_tokens}, {run.cache_read_tokens}, {run.cache_creation_tokens} and
/// {run.duration_ms}.</summary>
public sealed class RunCost
{
    /// <summary>Dollars, as Claude Code works them out (an estimate on a subscription seat); null when no turn said.</summary>
    public double? CostUsd { get; private set; }

    /// <summary>The job's turns (messages sent: one, or a [[job.turn]] each) that finished.</summary>
    public int Turns { get; private set; }

    /// <summary>Claude's own turns within them (num_turns: each tool call and answer).</summary>
    public long ClaudeTurns { get; private set; }

    public long InputTokens { get; private set; }

    public long OutputTokens { get; private set; }

    public long CacheReadTokens { get; private set; }

    public long CacheCreationTokens { get; private set; }

    public long DurationMs { get; private set; }

    /// <summary>Each model Claude Code used, with what it cost (modelUsage's costUSD), in the order first seen.</summary>
    private readonly List<(string Model, double Cost)> models = [];

    /// <summary>One turn's result (Claude Code's JSON) added in.</summary>
    public void Add(JsonObject result)
    {
        Turns++;
        if (Number(result["total_cost_usd"]) is { } cost)
            CostUsd = (CostUsd ?? 0) + cost;
        ClaudeTurns += Whole(result["num_turns"]);
        DurationMs += Whole(result["duration_ms"]);
        if (result["usage"] is JsonObject usage)
        {
            InputTokens += Whole(usage["input_tokens"]);
            OutputTokens += Whole(usage["output_tokens"]);
            CacheReadTokens += Whole(usage["cache_read_input_tokens"]);
            CacheCreationTokens += Whole(usage["cache_creation_input_tokens"]);
        }
        if (result["modelUsage"] is JsonObject byModel)
            foreach (var (model, use) in byModel)
            {
                var spent = use is JsonObject u ? Number(u["costUSD"]) ?? 0 : 0;
                var at = models.FindIndex(m => m.Model == model);
                if (at < 0)
                    models.Add((model, spent));
                else
                    models[at] = (model, models[at].Cost + spent);
            }
    }

    /// <summary>The run as a JSON object: its own shape, kept in the progress file and given as {run}. model is the
    /// model that cost the most (Claude Code may use a small one for side tasks), else the claude arguments' --model.</summary>
    public JsonObject ToJson(IReadOnlyList<string> claude)
    {
        var main = models.Count > 0 ? models.OrderByDescending(m => m.Cost).First().Model : ModelArgument(claude);
        return new JsonObject
        {
            ["cost_usd"] = CostUsd is { } c ? Math.Round(c, 6) : null,
            ["turns"] = Turns,
            ["claude_turns"] = ClaudeTurns,
            ["model"] = main,
            ["models"] = new JsonArray(models.Select(m => (JsonNode?)JsonValue.Create(m.Model)).ToArray()),
            ["input_tokens"] = InputTokens,
            ["output_tokens"] = OutputTokens,
            ["cache_read_tokens"] = CacheReadTokens,
            ["cache_creation_tokens"] = CacheCreationTokens,
            ["duration_ms"] = DurationMs,
        };
    }

    /// <summary>The part of a turn's result that Add reads, to keep in the progress file beside its reply, so a rerun
    /// after a usage limit still counts the turns that finished before it.</summary>
    public static JsonObject Slice(JsonObject result)
    {
        var slice = new JsonObject();
        foreach (var key in new[] { "total_cost_usd", "num_turns", "duration_ms", "usage", "modelUsage" })
            if (result[key] is { } node)
                slice[key] = node.DeepClone();
        return slice;
    }

    /// <summary>The placeholders: {run} and {run.NAME} for each of ToJson's fields (a list for models; nothing for a
    /// cost no turn gave, or a model nobody named).</summary>
    public void Fill(IDictionary<string, object?> values, IReadOnlyList<string> claude)
    {
        var json = ToJson(claude);
        values["run"] = json;
        foreach (var (name, node) in json)
            values[$"run.{name}"] = node switch
            {
                null => null,
                JsonArray list => list.Select(x => x!.ToString()).ToList(),
                JsonValue v when v.TryGetValue<double>(out var d) => d.ToString("0.######", CultureInfo.InvariantCulture),
                _ => node.ToString(),
            };
    }

    /// <summary>"$0.70 (1 turn, 7 Claude turns, claude-sonnet-4-5)", for the log.</summary>
    public string Describe(IReadOnlyList<string> claude)
    {
        var model = ToJson(claude)["model"]?.ToString();
        return $"{(CostUsd is { } c ? $"${c.ToString("0.00", CultureInfo.InvariantCulture)}" : "cost not given")} ({Turns} turn{(Turns == 1 ? "" : "s")}, " +
               $"{ClaudeTurns} Claude turn{(ClaudeTurns == 1 ? "" : "s")}{(model is { Length: > 0 } ? $", {model}" : "")})";
    }

    private static string? ModelArgument(IReadOnlyList<string> claude)
    {
        for (var i = 0; i < claude.Count; i++)
        {
            if (claude[i] == "--model" && i + 1 < claude.Count)
                return claude[i + 1];
            if (claude[i].StartsWith("--model=", StringComparison.Ordinal))
                return claude[i][8..];
        }
        return null;
    }

    /// <summary>A number however it's held: read from JSON text, or made in code (an int, a long), or as text.</summary>
    private static double? Number(JsonNode? node)
    {
        if (node is not JsonValue v)
            return null;
        if (v.TryGetValue<double>(out var d))
            return d;
        if (v.TryGetValue<long>(out var l))
            return l;
        if (v.TryGetValue<int>(out var i))
            return i;
        if (v.TryGetValue<decimal>(out var m))
            return (double)m;
        return v.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? d : null;
    }

    private static long Whole(JsonNode? node) => Number(node) is { } d ? (long)Math.Round(d) : 0;
}
