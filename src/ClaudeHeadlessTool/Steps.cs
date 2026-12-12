using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using M365Graph;
using PyCompat;
using Tomlyn.Model;
using WinBackground;

namespace ClaudeHeadlessTool;

/// <summary>What a [[job.prepare]] step does: run a command (0.3.0), copy files (0.3.0; patterns, folders and dates
/// 0.10.0; skip_marked 0.11.0), gather files into one, list an input's links, keep an attachment, or make a PDF (0.10.0).</summary>
public enum StepKind { Run, Copy, Gather, Links, Attachment, Pdf }

/// <summary>What a step does when it finds nothing: fail the job, carry on, or end it as "nothing to do this time".</summary>
public enum IfNone { Fail, CarryOn, NothingToDo }

/// <summary>Files dated after the latest date a pattern's first group finds in the first 20 lines of some files (an
/// earlier report's `weeks: A to B`, say): "since the last output".</summary>
public sealed record AfterLatest(string Files, Regex Pattern);

/// <summary>Also copy the latest few dated files left out by after (or after_latest), into another folder: context
/// from before the new ones.</summary>
public sealed record EarlierFiles(int Latest, string To);

/// <summary>A step before Claude, declared in settings (Steps.Read), every value a template. A run step that exits
/// with NothingToDoExit (0.4.0), or a step that finds nothing with if_none = "nothing to do" (0.10.0), means there's
/// nothing to do this time: no output, no item, the input deleted.</summary>
public sealed record PrepareStep(StepKind Kind)
{
    public IReadOnlyList<string>? Run { get; init; }
    public int? NothingToDoExit { get; init; }

    /// <summary>copy and gather: the paths and patterns; links: the input field; attachment: the name pattern; pdf:
    /// the file.</summary>
    public IReadOnlyList<string> Sources { get; init; } = [];

    /// <summary>copy of one path with no pattern (the 0.3.0 form): `to` is the file, not a folder.</summary>
    public bool Single { get; init; }

    public string? To { get; init; }
    public string? From { get; init; }
    public IReadOnlyList<string> Except { get; init; } = [];
    public bool Flat { get; init; }
    public int? Days { get; init; }
    public int? Months { get; init; }
    public string? After { get; init; }
    public AfterLatest? AfterLatest { get; init; }
    public int LeaveNewest { get; init; }
    public EarlierFiles? Earlier { get; init; }
    public string? DatesTo { get; init; }
    public IfNone IfNone { get; init; } = IfNone.Fail;
    public string? Empty { get; init; }
    public string? Footer { get; init; }
    public bool Largest { get; init; }
    public bool UnlessExists { get; init; }

    /// <summary>copy and gather (0.11.0): leave out a markdown file whose frontmatter's data-sensitivity names
    /// personnel, need-to-know, confidential or NDA (Steps.Marked).</summary>
    public bool SkipMarked { get; init; }

    /// <summary>Whether files are chosen by the dates their names start with (yyyy-MM-dd): any of the date settings.</summary>
    public bool Dated => Days is not null || Months is not null || After is not null || AfterLatest is not null || LeaveNewest > 0
                         || Earlier is not null || DatesTo is not null;

    /// <summary>The copy step of 0.3.0, as tests and older code made it.</summary>
    public static PrepareStep CopyFile(string from, string to) => new(StepKind.Copy) { Sources = [from], To = to, Single = true };
}

/// <summary>Makes a PDF of an Office file (Microsoft 365 through Graph, by default). Tests give a fake.</summary>
public interface IPdfMaker
{
    byte[] Convert(string path);
}

/// <summary>Reading and running [[job.prepare]] steps.</summary>
public static partial class Steps
{
    private static readonly string[] Verbs = ["run", "copy", "gather", "links", "attachment", "pdf"];

    private static readonly string[] Dating = ["days", "months", "after", "after_latest", "leave_newest", "earlier", "dates_to"];

    private static readonly Dictionary<string, string[]> Allowed = new(StringComparer.Ordinal)
    {
        ["run"] = ["run", "nothing_to_do_exit", "to"],
        ["copy"] = ["copy", "to", "from", "except", "flat", "if_none", "skip_marked", .. Dating],
        ["gather"] = ["gather", "to", "from", "except", "empty", "footer", "if_none", "skip_marked", "days", "months", "after", "after_latest", "leave_newest"],
        ["links"] = ["links", "to", "empty"],
        ["attachment"] = ["attachment", "to", "pick", "if_none"],
        ["pdf"] = ["pdf", "to", "unless_exists"],
    };

    /// <summary>One [[job.prepare]] table, checked: exactly one verb, only its own settings, each of the right kind.</summary>
    public static PrepareStep Read(TomlTable p, Func<string, Exception> bad)
    {
        var verbs = Verbs.Where(p.ContainsKey).ToList();
        if (verbs.Count != 1)
            throw bad("each [[job.prepare]] needs one of run, copy (with to), gather, links, attachment or pdf (each with to)");
        var verb = verbs[0];
        foreach (var key in p.Keys)
            if (!Allowed[verb].Contains(key))
                throw bad(key == "nothing_to_do_exit" ? "nothing_to_do_exit goes with a prepare step's run (elsewhere, if_none = \"nothing to do\")"
                    : $"[[job.prepare]] {verb} has an unknown setting '{key}' (known: {string.Join(", ", Allowed[verb])})");

        string Text(string key) => p[key] is string { Length: > 0 } s ? s : throw bad($"[[job.prepare]] {verb}: {key} should be text, and not empty");
        string? Optional(string key) => p.ContainsKey(key) ? Text(key) : null;
        IReadOnlyList<string> Texts(string key) => !p.TryGetValue(key, out var v) ? []
            : v is string { Length: > 0 } one ? [one]
            : v is TomlArray a && a.Count > 0 && a.All(x => x is string { Length: > 0 }) ? a.Cast<string>().ToList()
            : throw bad($"[[job.prepare]] {verb}: {key} should be text, or a list of text");
        int? Count(string key, int least) => !p.TryGetValue(key, out var v) ? null
            : v is long n && n >= least && n <= 10_000 ? (int)n : throw bad($"[[job.prepare]] {verb}: {key} should be a whole number, {least} or more");
        bool Flag(string key) => p.TryGetValue(key, out var v) && (v is bool b ? b : throw bad($"[[job.prepare]] {verb}: {key} should be true or false"));
        IfNone None(IfNone fallback) => !p.ContainsKey("if_none") ? fallback : Text("if_none") switch
        {
            "fail" => IfNone.Fail,
            "carry on" => IfNone.CarryOn,
            "nothing to do" => IfNone.NothingToDo,
            _ => throw bad($"[[job.prepare]] {verb}: if_none should be \"fail\", \"carry on\" or \"nothing to do\""),
        };
        string To() => p.ContainsKey("to") ? Text("to") : throw bad($"[[job.prepare]] {verb} needs to");

        if (verb == "run")
        {
            var run = Texts("run");
            return new PrepareStep(StepKind.Run)
            {
                Run = run,
                To = Optional("to"),   // 0.14.0: what it prints on its standard output, saved there
                NothingToDoExit = p.TryGetValue("nothing_to_do_exit", out var nx) ? nx is long nl && nl is >= 1 and <= 255 ? (int)nl
                    : throw bad("nothing_to_do_exit should be an exit code, 1 to 255") : null,
            };
        }
        if (verb is "links" or "pdf")
            return new PrepareStep(verb == "links" ? StepKind.Links : StepKind.Pdf)
            {
                Sources = [Text(verb)], To = To(), Empty = Optional("empty"), UnlessExists = Flag("unless_exists"),
            };
        if (verb == "attachment")
            return new PrepareStep(StepKind.Attachment)
            {
                Sources = [Text("attachment")], To = To(), IfNone = None(IfNone.Fail),
                Largest = Optional("pick") switch
                {
                    null or "first" => false,
                    "largest" => true,
                    _ => throw bad("[[job.prepare]] attachment: pick should be \"first\" or \"largest\""),
                },
            };

        // copy and gather: paths and patterns, from a folder, with dates.
        var sources = Texts(verb);
        var patterned = verb == "gather" || sources.Count > 1 || sources.Any(HasWildcard);
        if (!patterned && p.Keys.Any(k => k is "from" or "except" or "flat" || Dating.Contains(k)))
            throw bad("[[job.prepare]] copy: one file is copied to `to` as it is; from, except, flat and the date settings go with a pattern or a list");
        if (p.ContainsKey("days") && p.ContainsKey("months"))
            throw bad($"[[job.prepare]] {verb}: days or months, not both");
        AfterLatest? afterLatest = null;
        if (p.TryGetValue("after_latest", out var al))
        {
            if (al is not TomlTable at || at.Keys.Any(k => k is not ("files" or "pattern")) || at["files"] is not string { Length: > 0 } files
                || at["pattern"] is not string { Length: > 0 } pattern)
                throw bad($"[[job.prepare]] {verb}: after_latest should be a table: files (a pattern) and pattern (a regular expression whose first group is a date)");
            var rx = new Regex(pattern, RegexOptions.CultureInvariant);
            if (rx.GetGroupNumbers().Length < 2)
                throw bad($"[[job.prepare]] {verb}: after_latest's pattern needs a group, the date");
            afterLatest = new AfterLatest(files, rx);
        }
        EarlierFiles? earlier = null;
        if (p.TryGetValue("earlier", out var ev))
        {
            if (ev is not TomlTable et || et.Keys.Any(k => k is not ("latest" or "to")) || et["to"] is not string { Length: > 0 } eto
                || !(et.TryGetValue("latest", out var el) && el is long n && n >= 1))
                throw bad($"[[job.prepare]] {verb}: earlier should be a table: latest (how many) and to (a folder)");
            if (!p.ContainsKey("after") && afterLatest is null && !p.ContainsKey("days") && !p.ContainsKey("months"))
                throw bad($"[[job.prepare]] {verb}: earlier needs after, after_latest, days or months (it's the files they leave out)");
            earlier = new EarlierFiles((int)(long)et["latest"], eto);
        }
        return new PrepareStep(verb == "copy" ? StepKind.Copy : StepKind.Gather)
        {
            Sources = sources, Single = !patterned, To = To(), From = Optional("from"), Except = Texts("except"), Flat = Flag("flat"),
            Days = Count("days", 1), Months = Count("months", 1), After = Optional("after"), AfterLatest = afterLatest,
            LeaveNewest = Count("leave_newest", 1) ?? 0, Earlier = earlier, DatesTo = Optional("dates_to"),
            IfNone = None(patterned ? IfNone.CarryOn : IfNone.Fail), Empty = Optional("empty"), Footer = Optional("footer"),
            SkipMarked = Flag("skip_marked"),
        };
    }

    private static bool HasWildcard(string path) => path.Contains('*') || path.Contains('?');

    /// <summary>What a step needs from the job: templates filled, paths resolved, the input, today, the log, and the
    /// PDF maker.</summary>
    internal sealed record Context(Func<string, string> Fill, Func<string, string> Resolve, JsonObject Input, DateOnly Today,
        Action<string> Log, string Job, Func<IPdfMaker> Pdf);

    /// <summary>Runs one built-in step (not `run`: Cli runs commands). Throws NothingToDoException for "nothing to do",
    /// InvalidDataException for a failure the job reports.</summary>
    internal static void Do(PrepareStep step, Context c)
    {
        switch (step.Kind)
        {
            case StepKind.Copy when step.Single:
                var from = c.Resolve(c.Fill(step.Sources[0]));
                var to = c.Resolve(c.Fill(step.To!));
                if (!File.Exists(from))
                {
                    if (None(step, $"no file to copy: {from}"))
                        return;
                }
                if (step.SkipMarked && Marked(from))
                {
                    c.Log($"job {c.Job}: prepared: skipped {from} (marked {MarkedWords})");
                    return;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(from, to, true);
                return;
            case StepKind.Copy:
            case StepKind.Gather:
                Files(step, c);
                return;
            case StepKind.Links:
                Links(step, c);
                return;
            case StepKind.Attachment:
                Attachment(step, c);
                return;
            case StepKind.Pdf:
                Pdf(step, c);
                return;
            default:
                throw new InvalidOperationException($"not a built-in step: {step.Kind}");
        }
    }

    /// <summary>if_none: false to carry on; throws for "fail" and "nothing to do"; true when the caller should stop
    /// (carry on, with nothing to do in this step).</summary>
    private static bool None(PrepareStep step, string why) => step.IfNone switch
    {
        IfNone.NothingToDo => throw new NothingToDoException(why),
        IfNone.Fail => throw new InvalidDataException(why),
        _ => true,
    };

    // ---------------------------------------------------------------- copy and gather

    /// <summary>A file a pattern found: its full path, the path it keeps below the step's from (or its pattern's
    /// fixed folder), and the date its name starts with.</summary>
    internal sealed record Found(string Full, string Kept, string? Date)
    {
        public string Name => Path.GetFileName(Full);
    }

    /// <summary>The files a copy or gather step's patterns find, less except, as (full path, kept path, date), in the
    /// order the patterns give them, each once.</summary>
    internal static List<Found> Find(PrepareStep step, Context c)
    {
        var root = step.From is null ? null : c.Resolve(c.Fill(step.From));
        string Full(string pattern)
        {
            var filled = c.Fill(pattern);
            return root is null || Path.IsPathRooted(filled) || filled.StartsWith('~') || filled.StartsWith('%') ? c.Resolve(filled) : c.Resolve(Path.Join(root, filled));
        }
        var except = step.Except.Select(e => Jobs.Glob(Full(e).Replace('\\', '/'))).ToList();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var found = new List<Found>();
        foreach (var pattern in step.Sources)
        {
            var full = Full(pattern);
            var parts = full.Replace('\\', '/').Split('/');
            var wild = Array.FindIndex(parts, HasWildcard);
            List<string> files;
            string fixedFolder;
            if (wild < 0)
            {
                files = File.Exists(full) ? [Path.GetFullPath(full)] : [];
                fixedFolder = Path.GetDirectoryName(full)!;
            }
            else
            {
                fixedFolder = string.Join('\\', parts[..wild]) + (wild == 1 ? "\\" : "");   // "C:" alone is the drive root
                var rest = string.Join('/', parts[wild..]);
                var match = Jobs.Glob(rest);
                files = !Directory.Exists(fixedFolder) ? []
                    : Directory.EnumerateFiles(fixedFolder, "*", new EnumerationOptions
                    {
                        RecurseSubdirectories = rest.Contains('/'), IgnoreInaccessible = true, MatchType = MatchType.Simple,
                    }).Where(f => match.IsMatch(Path.GetRelativePath(fixedFolder, f).Replace('\\', '/'))).Order(StringComparer.Ordinal).ToList();
            }
            foreach (var file in files)
            {
                if (!seen.Add(file) || except.Any(e => e.IsMatch(file.Replace('\\', '/'))))
                    continue;
                var below = Path.GetRelativePath(root ?? fixedFolder, file);
                if (below.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(below))
                    below = Path.GetFileName(file);
                var date = DatePrefix().Match(Path.GetFileName(file));
                found.Add(new Found(file, below, date.Success ? date.Groups[1].Value : null));
            }
        }
        return found;
    }

    /// <summary>The files chosen by date: (the new ones, the earlier ones, the cut-off date, what was asked for, in
    /// words). Without date settings, every file found.</summary>
    internal static (List<Found> Chosen, List<Found> Earlier, string Asked) Choose(PrepareStep step, Context c, List<Found> found)
    {
        var asked = new StringBuilder("no file matching " + string.Join(", ", step.Sources.Select(c.Fill)));
        if (!step.Dated)
            return (found, [], asked.ToString());
        var dated = found.Where(f => f.Date is not null).OrderBy(f => f.Date, StringComparer.Ordinal).ThenBy(f => f.Name, StringComparer.Ordinal).ToList();
        if (step.LeaveNewest > 0)
            dated = dated.Take(Math.Max(0, dated.Count - step.LeaveNewest)).ToList();
        string? cut = null;
        if (step.After is not null)
            cut = Date(c.Fill(step.After), "after");
        if (step.AfterLatest is { } latest)
        {
            var finder = new PrepareStep(StepKind.Copy) { Sources = [latest.Files] };
            foreach (var file in Find(finder, c with { }))
                foreach (var line in File.ReadLines(file.Full, Encoding.UTF8).Take(20))
                    if (latest.Pattern.Match(line) is { Success: true } m && IsDate(m.Groups[1].Value) && (cut is null || string.CompareOrdinal(m.Groups[1].Value, cut) > 0))
                        cut = m.Groups[1].Value;
        }
        string? since = null;
        if (step.Days is { } days)
            since = c.Today.AddDays(-days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        else if (step.Months is { } months)
            since = c.Today.AddMonths(-months).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        // Every date setting is a lower bound, and they all apply: a file is new when it's after the cut (after,
        // after_latest) and within days or months. What they leave out is older than every new file, so earlier is
        // the latest few of those: the history just before the new ones, with no gap between the two.
        bool New(Found f) => (cut is null || string.CompareOrdinal(f.Date, cut) > 0) && (since is null || string.CompareOrdinal(f.Date, since) >= 0);
        var chosen = dated.Where(New).ToList();
        var earlier = step.Earlier is { } e && (cut is not null || since is not null)
            ? dated.Where(f => !New(f)).TakeLast(e.Latest).ToList() : [];
        asked.Append(" whose name starts with a date");
        if (cut is not null)
            asked.Append($" after {cut}");
        if (since is not null)
            asked.Append($" from {since} on");
        if (step.LeaveNewest > 0)
            asked.Append($" (the newest {step.LeaveNewest} left out)");
        return (chosen, earlier, asked.ToString());
    }

    private static string Date(string text, string what) =>
        IsDate(text.Trim()) ? text.Trim() : throw new InvalidDataException($"{what} should be a date (yyyy-MM-dd), not '{text}'");

    private static bool IsDate(string text) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    private static void Files(PrepareStep step, Context c)
    {
        var (chosen, earlier, asked) = Choose(step, c, Find(step, c));
        if (step.SkipMarked)
        {
            var before = chosen.Count;
            chosen = Unmarked(chosen, c);
            earlier = Unmarked(earlier, c);
            if (chosen.Count < before)
                asked += $" ({before - chosen.Count} skipped as marked)";
        }
        var to = c.Resolve(c.Fill(step.To!));
        if (chosen.Count == 0 && None(step, asked) && step.Kind == StepKind.Copy)
        {
            if (step.DatesTo is not null)
                Write(c.Resolve(c.Fill(step.DatesTo)), "");
            c.Log($"job {c.Job}: prepared: nothing to copy ({asked})");
            return;
        }
        if (step.Kind == StepKind.Gather)
        {
            var parts = chosen.OrderByDescending(f => f.Name, StringComparer.Ordinal)
                .Select(f => $"## {f.Name}\n\n{File.ReadAllText(f.Full, Encoding.UTF8).Trim()}").ToList();
            var text = parts.Count > 0 ? string.Join("\n\n", parts) : c.Fill(step.Empty ?? "(none)");
            if (step.Footer is not null)
                text += "\n\n" + c.Fill(step.Footer);
            Write(to, text + "\n");
            c.Log($"job {c.Job}: prepared: gathered {chosen.Count} file(s) into {to}");
            return;
        }
        Copy(chosen, to, step.Flat);
        var more = "";
        if (step.Earlier is { } e)
        {
            var earlierTo = c.Resolve(c.Fill(e.To));
            Copy(earlier, earlierTo, step.Flat);
            more = $", and {earlier.Count} earlier to {earlierTo}";
        }
        if (step.DatesTo is not null)
            Write(c.Resolve(c.Fill(step.DatesTo)), chosen.Count == 0 ? "" : $"{chosen[0].Date} to {chosen[^1].Date}");
        c.Log($"job {c.Job}: prepared: copied {chosen.Count} file(s) to {to}{more}");
    }

    /// <summary>The files not marked (Marked), each one left out logged by its path, never its content.</summary>
    private static List<Found> Unmarked(List<Found> files, Context c)
    {
        var kept = new List<Found>(files.Count);
        foreach (var file in files)
            if (Marked(file.Full))
                c.Log($"job {c.Job}: prepared: skipped {file.Full} (marked {MarkedWords})");
            else
                kept.Add(file);
        return kept;
    }

    private const string MarkedWords = "personnel, need-to-know, confidential or NDA";

    /// <summary>Whether a markdown file (.md) is marked: a line of its YAML frontmatter (between a first line of "---"
    /// and the next "---") is `data-sensitivity: ...` whose value names personnel, need-to-know (or "need to know"),
    /// confidential or NDA, in any case. It fails safe: a value that merely mentions one ("no personnel content") counts
    /// too. A file with no frontmatter, or none of those, isn't marked; nor is any other kind of file. The same test the
    /// right-hand kit's kit-candidates pack uses.</summary>
    internal static bool Marked(string path)
    {
        if (!path.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            return false;
        using var lines = File.ReadLines(path, Encoding.UTF8).GetEnumerator();
        if (!lines.MoveNext() || lines.Current.Trim() != "---")
            return false;
        while (lines.MoveNext() && lines.Current.Trim() != "---")
            if (DataSensitivity().Match(lines.Current) is { Success: true } m && Sensitive().IsMatch(m.Groups[1].Value))
                return true;
        return false;
    }

    [GeneratedRegex(@"^data-sensitivity\s*:(.*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DataSensitivity();

    [GeneratedRegex(@"personnel|need[- ]to[- ]know|confidential|\bnda\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Sensitive();

    private static void Copy(List<Found> files, string to, bool flat)
    {
        foreach (var file in files)
        {
            var target = Path.Join(to, flat ? file.Name : file.Kept);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file.Full, target, true);
        }
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(false));
    }

    // ---------------------------------------------------------------- links, attachments, PDFs

    /// <summary>Every link in an input field, Safe Links unwrapped (background-tools-lib's SafeLinks), a line each:
    /// "- link", with "   (was a Safe Link)" after one that was.</summary>
    private static void Links(PrepareStep step, Context c)
    {
        var links = SafeLinks.In(Jobs.Field(c.Input, c.Fill(step.Sources[0])));
        var text = links.Count > 0 ? string.Join("\n", links.Select(l => "- " + l.Url + (l.WasSafeLink ? "   (was a Safe Link)" : "")))
            : c.Fill(step.Empty ?? "(no links)");
        var to = c.Resolve(c.Fill(step.To!));
        Write(to, text + "\n");
        c.Log($"job {c.Job}: prepared: {links.Count} link(s) in {to}");
    }

    /// <summary>The input's attachment whose name matches (the first, or the largest), copied to `to`. The input's
    /// "attachments" are mail-triage's: [{name, path, size}], each saved beside the email.</summary>
    private static void Attachment(PrepareStep step, Context c)
    {
        var pattern = c.Fill(step.Sources[0]);
        var match = Jobs.Glob(pattern);
        var attachments = (c.Input["attachments"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(a => (Name: (string?)a["name"] ?? "", Path: (string?)a["path"] ?? "", Size: a["size"] is JsonValue v && v.TryGetValue<long>(out var n) ? n : 0))
            .Where(a => a.Path.Length > 0 && File.Exists(a.Path)).ToList();
        var matching = attachments.Where(a => match.IsMatch(a.Name)).ToList();
        if (step.Largest)
            matching = matching.OrderByDescending(a => a.Size).ToList();   // stable: the first of equal sizes
        if (matching.Count == 0)
        {
            var names = attachments.Count > 0 ? string.Join(", ", attachments.Select(a => a.Name)) : "none";
            if (None(step, $"no attachment matching {pattern} (attachments: {names})"))
            {
                c.Log($"job {c.Job}: prepared: no attachment matching {pattern}");
                return;
            }
        }
        var chosen = matching[0];
        var to = c.Resolve(c.Fill(step.To!));
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Copy(chosen.Path, to, true);
        c.Log($"job {c.Job}: prepared: kept the attachment {chosen.Name} as {to}");
    }

    /// <summary>A PDF of a file at `to`: a PDF is copied as it is; anything else is made a PDF by Microsoft 365
    /// (IPdfMaker). unless_exists leaves a `to` that's already there (an attached PDF an earlier step kept).</summary>
    private static void Pdf(PrepareStep step, Context c)
    {
        var to = c.Resolve(c.Fill(step.To!));
        if (step.UnlessExists && File.Exists(to))
        {
            c.Log($"job {c.Job}: prepared: {Path.GetFileName(to)} is there already, not made again");
            return;
        }
        var from = c.Resolve(c.Fill(step.Sources[0]));
        if (!File.Exists(from))
            throw new InvalidDataException($"no file to make a PDF of: {from}");
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        if (string.Equals(Path.GetExtension(from), ".pdf", StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(from, to, true);
            c.Log($"job {c.Job}: prepared: {Path.GetFileName(from)} is a PDF already, copied to {to}");
            return;
        }
        byte[] pdf;
        try
        {
            pdf = c.Pdf().Convert(from);
        }
        catch (Exception error) when (error is not NothingToDoException && error is GraphRequestException or GraphDeliveryUnknownException
                                          or SignInNeededException or UploadFailedException or InvalidDataException or InvalidOperationException
                                          or HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException)
        {
            var hint = error is SignInNeededException ? " (at a console: claude-headless --config <settings> sign-in)" : "";
            throw new InvalidDataException($"couldn't make a PDF of {Path.GetFileName(from)} through Microsoft 365: {FailureText.Line(error)}{hint}");
        }
        File.WriteAllBytes(to, pdf);
        c.Log($"job {c.Job}: prepared: {Path.GetFileName(from)} made a PDF by Microsoft 365 ({pdf.Length:N0} bytes), {to}");
    }

    [GeneratedRegex(@"^(\d{4}-\d{2}-\d{2})", RegexOptions.CultureInvariant)]
    private static partial Regex DatePrefix();
}

/// <summary>The PDF maker the exe uses: background-tools-lib's OfficePdf, signed in as the other tools are (the
/// shared token cache, the base settings' tenant and login hint), never opening a browser in a job.</summary>
public sealed class GraphPdf(JobsConfig settings, Action<string> log, bool interactive = false) : IPdfMaker
{
    public GraphClient Client { get; } = new(new GraphClientOptions
    {
        Tenant = settings.Tenant ?? "organizations",
        LoginHint = settings.LoginHint,
        Scopes = [settings.GraphScope],
        Interactive = interactive,
        SignInHint = $"At a console, run: claude-headless --config \"{settings.Path}\" sign-in",
        Log = log,
        CachePath = settings.MsalCache ?? Graph.DefaultCachePath,
    });

    public byte[] Convert(string path) => new OfficePdf(Client, [settings.GraphScope]).Convert(path);
}
