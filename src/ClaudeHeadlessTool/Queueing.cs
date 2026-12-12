using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ClaudeHeadless;
using PyCompat;
using WinBackground;

namespace ClaudeHeadlessTool;

/// <summary>Where a job goes on the queue (0.14.0): its job's priority (higher sooner; 0 by default), then the date it's
/// wanted by (earlier sooner; none after any date), then the order it was queued in.</summary>
public sealed record QueuePlace(int Priority, DateOnly? WantedBy)
{
    public static readonly QueuePlace Default = new(0, null);

    /// <summary>"priority 5, wanted by Mon 14 Dec 2026"; empty for the default.</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (Priority != 0)
            parts.Add($"priority {Priority}");
        if (WantedBy is { } day)
            parts.Add($"wanted by {day.ToString("ddd d MMM yyyy", CultureInfo.InvariantCulture)}");
        return string.Join(", ", parts);
    }
}

/// <summary>The queue in priority order (0.14.0). background-tools-lib's JobQueue adds a job at the end, or at the front
/// (meeting-preps' updates: a meeting to beat). A job from a claude-headless settings file is added with its place
/// written on the item ("priority", "wanted_by"), just before the first such item it comes before, else at the end.
/// Items another tool queued carry no place and are never compared: they stay where they were put, so an update put
/// at the front still runs first, and a job queued at the end by another tool keeps its turn behind the items ahead
/// of it. Every runner takes the first item, so the order holds whichever runner works the queue. The file is
/// written as JobQueue writes it (indent 2, Windows line endings, through one atomic replace), and JobQueue and the
/// Python package keep the extra fields when they take an item.</summary>
public static partial class Queueing
{
    /// <summary>A job's place, from its settings and its input: priority as set; wanted_by filled from the input and read
    /// as a date (2026-12-14, an ISO time, or "14 Dec 2026"); empty or unreadable is no date.</summary>
    public static QueuePlace For(JobKind job, JsonObject? input, Action<string>? warn = null)
    {
        DateOnly? wanted = null;
        if (job.WantedBy is { } template && input is not null)
        {
            var text = (Jobs.Fill(template, name => name.StartsWith("input.", StringComparison.Ordinal) ? Jobs.Field(input, name[6..]) : null, single: true) ?? "").Trim();
            wanted = Date(text);
            if (wanted is null && text.Length > 0)
                warn?.Invoke($"wanted_by '{PyStr.Head(text, 60)}' isn't a date: queued without one");
        }
        return new QueuePlace(job.Priority, wanted);
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}", RegexOptions.CultureInvariant)]
    private static partial Regex IsoDay();

    private static readonly string[] Formats = ["d MMM yyyy", "ddd d MMM yyyy", "d MMMM yyyy", "dddd d MMMM yyyy", "ddd, d MMM yyyy"];

    internal static DateOnly? Date(string text)
    {
        if (text.Length == 0)
            return null;
        if (IsoDay().Match(text) is { Success: true } iso
            && DateOnly.TryParseExact(iso.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return day;
        return DateOnly.TryParseExact(text, Formats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var named) ? named : null;
    }

    /// <summary>Queue a job at its place. The same job twice is queued once (as JobQueue's Add). True if added.</summary>
    public static bool Add(JobQueue queue, IEnumerable<string> argv, string cwd, QueuePlace place)
    {
        var data = Read(queue.QueueFile);
        var items = (JsonArray)data["items"]!;
        var wanted = new JsonArray(argv.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray());
        if (items.Any(item => item is JsonObject o && PyJson.Equal(o["argv"], wanted)))
            return false;
        var item = new JsonObject
        {
            ["argv"] = wanted,
            ["cwd"] = cwd,
            ["added"] = PyTime.IsoFormat(Limits.Now(), secondsOnly: true),
            ["priority"] = place.Priority,
        };
        if (place.WantedBy is { } day)
            item["wanted_by"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var at = items.Count;
        for (var i = 0; i < items.Count; i++)
            if (PlaceOf(items[i]) is { } theirs && Before(place, theirs))
            {
                at = i;
                break;
            }
        items.Insert(at, item);
        Write(queue, data);
        return true;
    }

    /// <summary>Whether a new item at `mine` goes ahead of one at `theirs`: strictly sooner, so equals keep their order.</summary>
    internal static bool Before(QueuePlace mine, QueuePlace theirs)
    {
        if (mine.Priority != theirs.Priority)
            return mine.Priority > theirs.Priority;
        return mine.WantedBy is { } a && (theirs.WantedBy is not { } b || a < b);
    }

    /// <summary>An item's place, or null for one another tool queued (no "priority").</summary>
    internal static QueuePlace? PlaceOf(JsonNode? node)
    {
        if (node is not JsonObject item || item["priority"] is not JsonValue p || p.GetValueKind() != JsonValueKind.Number || !p.TryGetValue<int>(out var priority))
            return null;
        var wanted = item["wanted_by"] is JsonValue w && w.TryGetValue<string>(out var s) ? Date(s) : null;
        return new QueuePlace(priority, wanted);
    }

    private static JsonObject Read(string path)
    {
        try
        {
            if (PyJson.Parse(PyJson.ReadStrict(path)) is JsonObject data && data["items"] is JsonArray)
                return data;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or DecoderFallbackException)
        {
        }
        return new JsonObject { ["items"] = new JsonArray() };
    }

    private static void Write(JobQueue queue, JsonObject data)
    {
        Directory.CreateDirectory(queue.Home);
        var path = queue.QueueFile;
        var temp = $"{path}.{Environment.ProcessId}.tmp";
        File.WriteAllText(temp, PyStr.WindowsNewlines(PyJson.Dump(data, 2)), new UTF8Encoding(false));
        try
        {
            AtomicFile.Replace(temp, path, "claude-headless's job queue");
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}
