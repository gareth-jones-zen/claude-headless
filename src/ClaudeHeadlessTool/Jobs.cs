using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BackgroundTools.Frontmatter;
using BackgroundTools.Outbound;
using PyCompat;
using RepoCommit;
using Tomlyn;
using Tomlyn.Model;
using WinBackground;

namespace ClaudeHeadlessTool;

/// <summary>Settings that can't be used, or a request that can't be met: exit 2.</summary>
public class UsageException(string message) : Exception(message);

/// <summary>Where a job's date comes from: a pattern on an input field ("13/11" in a subject: day, then month; the
/// year that puts it nearest before the input's received date), otherwise the received date (with no pattern, always).</summary>
public sealed record DateRule(string? Field, Regex? Pattern, string Otherwise);

/// <summary>One turn of a conversation (0.3.0): a prompt (a template file, or text), with replacements made after
/// it's filled. Turn 2 on resumes turn 1's conversation, in the same folder.</summary>
public sealed record TurnSpec(string? PromptFile, string? Text, IReadOnlyList<(string From, string To)> Replace);

/// <summary>A value cut from the input or a file (0.3.0), as {extract.NAME}: the text up to `upto`, spaces tidied if
/// asked, then what's after `after` and before `before` (each if it matches), then `pattern`'s first group (which must
/// match), trimmed.</summary>
public sealed record ExtractSpec(string Name, string? Field, string? File, Regex? Upto, bool Tidy, Regex? After, Regex? Before, Regex? Pattern);

/// <summary>A prepare step said there's nothing to do (0.4.0), with what it said.</summary>
public sealed class NothingToDoException(string message) : Exception(message);

/// <summary>A table (CSV) a reply adds rows to (0.3.0): the last fenced block in a turn's reply that matches block
/// (its first group, from the header line on). Rows whose key (the first column) is new are added; existing rows are
/// never changed: where the reply's copy differs, the difference is reported ({table.changes}) for a person to decide.</summary>
public sealed record TableSpec(string File, int Turn, Regex Block);

/// <summary>A reply's items applied through a command (0.6.0): each line of a reply section is a JSON object, and `run`
/// is run once for each, with {item.FIELD} from it (an argument ending "?" is left out when anything in it is empty).
/// A non-zero exit, or output that doesn't match AppliedIf, counts it as not applied; the rest go on. Label names an
/// item in {NAME.applied} and {NAME.failed} (default: its line).</summary>
public sealed record EachSpec(string Name, string Section, IReadOnlyList<string> Run, Regex? AppliedIf, string? Label);

/// <summary>A command run after the output is written (0.12.0): after the each-steps, the commit and the as-written copy,
/// with the same placeholders (and {output} the output's full path). One that fails (a non-zero exit, or it can't be
/// started) raises the job's failed item, and the later ones aren't run; the output it follows is never undone.</summary>
public sealed record AfterSpec(string Name, IReadOnlyList<string> Run);

/// <summary>One [[job]] kind: take an input, give it to Claude with a prompt, check the reply, put the output here.</summary>
public sealed class JobKind
{
    public required string Name { get; init; }
    public string? Prompt { get; init; }                                          // a template file (one turn)
    public IReadOnlyList<TurnSpec> Turns { get; init; } = [];                       // or a conversation (0.3.0)
    public IReadOnlyList<ExtractSpec> Extracts { get; init; } = [];
    public IReadOnlyList<PrepareStep> Prepare { get; init; } = [];
    public bool FreshWork { get; init; }                                            // empty the work folder first
    public string? BodyTemplate { get; init; }                                      // the output's body, from a template file
    public TableSpec? Table { get; init; }
    public IReadOnlyList<string> CommitAlso { get; init; } = [];
    public (string Title, string Text)? Notify { get; init; }
    public IReadOnlyDictionary<string, string> Context { get; init; } = new Dictionary<string, string>();   // name: file
    public IReadOnlyDictionary<string, string> Values { get; init; } = new Dictionary<string, string>();    // name: text
    public DateRule? Date { get; init; }
    public required string Output { get; init; }                                  // a path template
    public required string Work { get; init; }                                    // Claude's folder: a path template
    public IReadOnlyList<string> Claude { get; init; } = [];
    public int TimeoutMinutes { get; init; } = 15;
    public IReadOnlyList<(string Name, bool Required)> Sections { get; init; } = [];
    public string? Body { get; init; }
    public IReadOnlyList<Regex> MustMatch { get; init; } = [];
    public IReadOnlyList<string> EmptyItems { get; init; } = ["none", "nothing"];
    public IReadOnlyList<(string From, string To)> Replace { get; init; } = [];
    public IReadOnlyList<string> Frontmatter { get; init; } = [];
    public string? Marker { get; init; }
    public string? Commit { get; init; }
    public string? CommitBody { get; init; }
    public ReviewTemplate? Review { get; init; }
    public ReviewTemplate? Failed { get; init; }
    public bool DeleteInput { get; init; } = true;
    public string? Skip { get; init; }                                              // a reply section that means "not one for me" (0.4.0)
    public ReviewTemplate? Skipped { get; init; }
    public IReadOnlyList<ScheduleSpec> Schedules { get; init; } = [];               // when run-queue starts it by itself (0.4.0)
    public IReadOnlyList<EachSpec> Each { get; init; } = [];                        // a reply's items applied through a command (0.6.0)
    public IReadOnlyList<AfterSpec> After { get; init; } = [];                      // commands run after the output is written (0.12.0)

    /// <summary>A job that edits files where they are (0.6.0): the repository paths (globs) that the files Claude and the
    /// each-steps change may be in. What changed in them during the run is committed, and nothing else; the output is
    /// then a receipt, written after the commit.</summary>
    public IReadOnlyList<string> CommitChanged { get; init; } = [];

    /// <summary>The text the first turn starts with (0.9.0): Prompts.DefaultPreamble unless the job's own `preamble`,
    /// or the top-level one, says otherwise. Null: none.</summary>
    public string? Preamble { get; init; } = Prompts.DefaultPreamble;

    /// <summary>pause = true (0.13.0): a job whose run acts outward (its each- and after-steps draft or tell someone) is
    /// held while right-hand's pause is on for claude-headless (pause_file): a run by the queue or a schedule is held and
    /// raised as pause/held; one run by hand goes under a soft pause and is refused (exit 2) under a hard one. Checked
    /// before anything is prepared, and again before the reply is applied. Other jobs carry on while paused.</summary>
    public bool Pause { get; init; }

    /// <summary>need_to_know (0.13.0): the outbound guard's need-to-know block (each term, how transcripts mis-hear it, and
    /// its alias) put in the first turn's prompt, after its rules and before its first data block, with the line for this
    /// use (summary, shareable or prep). Null: no block.</summary>
    public PromptUse? NeedToKnow { get; init; }

    /// <summary>priority (0.14.0): where the job goes on the queue, higher sooner (default 0; -1000 to 1000).</summary>
    public int Priority { get; init; }

    /// <summary>wanted_by (0.14.0): a template filled from the input ("{input.wanted_by}"), read as a date; among jobs of
    /// the same priority, an earlier date goes sooner, and one with a date before one without.</summary>
    public string? WantedBy { get; init; }

    /// <summary>pick (0.14.0): values chosen by the input from a list the settings give, as {pick.NAME}, the only
    /// placeholder filled in the claude arguments: the input picks among them and never writes an argument itself.</summary>
    public IReadOnlyDictionary<string, PickSpec> Picks { get; init; } = new Dictionary<string, PickSpec>();
}

/// <summary>One pick (0.14.0): `by` (a template, usually "{input.FIELD}") filled and trimmed, then matched against the
/// keys of `values` (any case); no match: `otherwise`, or, with none, the job fails.</summary>
public sealed record PickSpec(string Name, string By, IReadOnlyDictionary<string, string> Values, string? Otherwise)
{
    public string? Choose(string chosen) =>
        Values.FirstOrDefault(kv => string.Equals(kv.Key, chosen.Trim(), StringComparison.OrdinalIgnoreCase)).Value ?? Otherwise;
}

/// <summary>A queue item to add: source, type, and fields, each a template. OnlyIf (0.6.0): the item is added only
/// when this template comes out non-empty (so "{NOT APPLIED}" adds it only when something wasn't).
/// Unless (0.14.0) is the reverse: the item is added only when this template comes out empty.</summary>
public sealed record ReviewTemplate(string Source, string Type, IReadOnlyList<(string Key, string Value)> Fields, string? OnlyIf = null, string? Unless = null);

/// <summary>config/claude-headless.toml: the job kinds, and the shared [git] and [review] they use.</summary>
public sealed class JobsConfig
{
    public static readonly string[] KnownKeys = ["job", "git", "review", "log_file", "originals", "originals_root", "schedule", "settle_minutes", "preamble",
        "tenant", "login_hint", "msal_cache", "graph_scope", Pause.SettingName];

    /// <summary>pause_file (0.13.0, usually from the base, beside journal_file): right-hand's pause state, read before a
    /// job with pause = true runs. Null: never paused.</summary>
    public string? PauseFile { get; init; }

    /// <summary>The permission the `pdf` prepare step asks for (0.10.0): Files.ReadWrite.All by default, which reaches the
    /// signed-in person's OneDrive (as sharepoint-files' default does); Files.ReadWrite is enough for the step alone.</summary>
    public const string DefaultGraphScope = "Files.ReadWrite.All";

    /// <summary>Signing in to Microsoft 365 for the `pdf` step (0.10.0), as every tool does: usually from the base
    /// settings (tenant, login_hint, msal_cache: the shared token cache), and graph_scope.</summary>
    public string? Tenant { get; init; }

    public string? LoginHint { get; init; }

    public string? MsalCache { get; init; }

    public string GraphScope { get; init; } = DefaultGraphScope;

    /// <summary>settle_minutes (0.8.0, usually from the base): how long after a wake or logon run-queue retries a schedule
    /// check that failed for a passing reason; 0 turns it off. Used when run-queue is given this file (--config); the
    /// queue task, registered without one, has the default five minutes.</summary>
    public int SettleMinutes { get; init; } = Settling.DefaultMinutes;

    /// <summary>preamble (0.9.0): what each job's first turn starts with, unless the job says otherwise: true (the
    /// default, Prompts.DefaultPreamble), false (none), or text (instead of it, a template like the prompt). Null: none.</summary>
    public string? Preamble { get; init; } = Prompts.DefaultPreamble;

    /// <summary>The queue task's schedule when the settings say nothing (0.5.0): every 15 minutes, at logon, and a minute after
    /// each unlock, so jobs that waited while the laptop slept start at once (GJ, 19 Nov 2026).</summary>
    public static readonly ScheduleSettings DefaultSchedule = new() { EveryMinutes = 15, AtLogon = true, AfterUnlockMinutes = 1 };

    /// <summary>[schedule] (0.5.0): the queue task's triggers, background-tools-lib's shared keys. The task runs run-queue with
    /// no settings file, so the keys a run would check (hours, days, end_date) aren't accepted here.</summary>
    public ScheduleSettings Schedule { get; init; } = DefaultSchedule;

    public required string Path { get; init; }
    public required string Dir { get; init; }
    public required IReadOnlyDictionary<string, JobKind> Kinds { get; init; }
    public GitSettings? Git { get; init; }
    public string? ReviewFile { get; init; }
    public string? ReviewLock { get; init; }
    public string? LogFile { get; init; }

    /// <summary>Where the as-written copy of each output is kept when it isn't committed (0.4.0): for a folder that
    /// isn't a git repo, so a draft can still be compared with what was sent. Null: not kept.</summary>
    public string? Originals { get; init; }

    /// <summary>The folder an output's path under Originals is taken relative to (default: the folder above the
    /// settings file's).</summary>
    public string OriginalsRoot { get; init; } = "";

    /// <summary>A path setting as a full path, relative to the settings file, with ~ and %VARIABLES%.</summary>
    public required Func<string, string> Resolve { get; init; }

    public static JobsConfig Load(string path, Func<string, string?> env)
    {
        var full = PyPath.Resolve(path);
        if (!File.Exists(full))
            throw new UsageException($"No settings file at {full}.");
        TomlTable raw;
        try
        {
            var text = PyStr.ReadText(full);
            if (text.StartsWith('﻿'))
                text = text[1..];
            var read = BaseSettings.Read(text, full, env, KnownKeys);
            raw = read.Raw;
            env = read.Env;
        }
        catch (TomlException error)
        {
            throw new UsageException($"{full}: {error.Message.TrimEnd()}");
        }
        catch (FormatException error)
        {
            throw new UsageException(error.Message.TrimEnd());
        }
        foreach (var key in raw.Keys)
            if (!KnownKeys.Contains(key))
                throw new UsageException($"{full}: unknown setting '{key}' (known: {string.Join(", ", KnownKeys)}).");
        var dir = System.IO.Path.GetDirectoryName(full)!;
        var vars = env;
        string Resolve(string value)
        {
            var expanded = PyPath.ExpandVars(PyPath.ExpandUser(value, vars), vars).Replace('/', '\\');
            return PyPath.Absolute(PyPath.IsAbsolute(expanded) ? expanded : System.IO.Path.Join(dir, expanded));
        }
        UsageException Bad(string where, string what) => new($"{full}: {where} {what}.");
        // %NAME% in a command's arguments as the settings write them (claude, each and after: 0.12.0), from the base's
        // [paths] and the environment, before any placeholder is filled, so a reply's text is never expanded.
        List<string> Vars(List<string> args) => args.Select(a => Jobs.ExpandVariables(a, vars)).ToList();
        string Text(TomlTable t, string key, string where, string? fallback = null) =>
            t.TryGetValue(key, out var v) ? v is string { Length: > 0 } s ? s : throw Bad(where, $"{key} should be text, and not empty")
                : fallback ?? throw Bad(where, $"needs {key}");
        List<string> Texts(TomlTable t, string key, string where) =>
            !t.TryGetValue(key, out var v) ? []
                : v is TomlArray a && a.All(x => x is string) ? a.Cast<string>().ToList() : throw Bad(where, $"{key} should be a list of text");
        Dictionary<string, string> Table(TomlTable t, string key, string where)
        {
            if (!t.TryGetValue(key, out var v))
                return [];
            if (v is not TomlTable table || table.Values.Any(x => x is not string))
                throw Bad(where, $"{key} should be a table of text");
            return table.ToDictionary(kv => kv.Key, kv => (string)kv.Value!);
        }
        ReviewTemplate? Review(TomlTable t, string key, string where)
        {
            if (!t.TryGetValue(key, out var v))
                return null;
            if (v is not TomlTable r)
                throw Bad(where, $"{key} should be a table: source, type, title and any other fields");
            var fields = r.Where(kv => kv.Key is not ("source" or "type" or "only_if" or "unless")).Select(kv =>
                (kv.Key, kv.Value as string ?? throw Bad(where, $"{key}.{kv.Key} should be text"))).ToList();
            return new ReviewTemplate(Text(r, "source", $"{where} {key}"), Text(r, "type", $"{where} {key}"), fields,
                r.TryGetValue("only_if", out _) ? Text(r, "only_if", $"{where} {key}") : null,
                r.TryGetValue("unless", out _) ? Text(r, "unless", $"{where} {key}") : null);
        }

        // The preamble: true (the default), false (none) or text (instead of the default), top-level or a job's own.
        string? Preamble(object v, Func<Exception> bad) => v switch
        {
            true => Prompts.DefaultPreamble,
            false => null,
            string s when s.Trim().Length > 0 => s,
            _ => throw bad(),
        };
        var preamble = raw.TryGetValue("preamble", out var pv)
            ? Preamble(pv, () => new UsageException($"{full}: preamble should be true (the default), false (none) or text (instead of the default)."))
            : Prompts.DefaultPreamble;

        var kinds = new Dictionary<string, JobKind>(StringComparer.Ordinal);
        if (raw.TryGetValue("job", out var j))
        {
            if (j is not TomlTableArray jobs)
                throw new UsageException($"{full}: job should be [[job]] tables.");
            foreach (var t in jobs)
            {
                var where = $"[[job]] {(t.TryGetValue("name", out var n) ? n : "(no name)")}";
                string[] keys = ["name", "prompt", "context", "values", "date", "output", "work", "claude", "timeout_minutes", "sections",
                    "body", "must_match", "empty_items", "replace", "frontmatter", "marker", "commit", "commit_body", "review", "failed", "delete_input",
                    "turn", "extract", "prepare", "fresh_work", "body_template", "table", "commit_also", "notify", "skip", "skipped", "schedule",
                    "each", "commit_changed", "preamble", "after", "pause", "need_to_know", "priority", "wanted_by", "pick"];
                foreach (var key in t.Keys)
                    if (!keys.Contains(key))
                        throw Bad(where, $"has an unknown setting '{key}'");
                DateRule? date = null;
                if (t.TryGetValue("date", out var d))
                {
                    if (d is not TomlTable dt)
                        throw Bad(where, "date should be a table: field, pattern, otherwise");
                    var field = dt.TryGetValue("field", out _) ? Text(dt, "field", where) : null;
                    var pattern = dt.TryGetValue("pattern", out _) ? new Regex(Text(dt, "pattern", where), RegexOptions.CultureInvariant) : null;
                    if ((field is null) != (pattern is null))
                        throw Bad(where, "date needs field and pattern together, or neither (the received date)");
                    date = new DateRule(field, pattern, Text(dt, "otherwise", where, "received"));
                }
                var sections = Texts(t, "sections", where).Select(s => s.EndsWith('?') ? (s[..^1], false) : (s, true)).ToList();
                var body = t.TryGetValue("body", out _) ? Text(t, "body", where) : null;
                if (body is not null && !sections.Any(s => s.Item1 == body))
                    throw Bad(where, $"body '{body}' isn't one of its sections");
                var name = Text(t, "name", where);
                IEnumerable<TomlTable> Tables(string key) => !t.TryGetValue(key, out var v) ? []
                    : v as TomlTableArray ?? throw Bad(where, $"{key} should be [[job.{key}]] tables");
                Regex? Rx(TomlTable table, string key) =>
                    table.TryGetValue(key, out _) ? new Regex(Text(table, key, where), RegexOptions.CultureInvariant) : null;
                var turns = Tables("turn").Select(tt => new TurnSpec(
                    tt.TryGetValue("prompt", out _) ? Resolve(Text(tt, "prompt", where)) : null,
                    tt.TryGetValue("text", out _) ? Text(tt, "text", where) : null,
                    Table(tt, "replace", where).Select(kv => (kv.Key, kv.Value)).ToList())).ToList();
                if (turns.Any(tu => (tu.PromptFile is null) == (tu.Text is null)))
                    throw Bad(where, "each [[job.turn]] needs prompt (a file) or text, not both");
                if (turns.Count == 0 && !t.TryGetValue("prompt", out _))
                    throw Bad(where, "needs prompt, or [[job.turn]]s");
                var extracts = Tables("extract").Select(e => new ExtractSpec(Text(e, "name", where),
                    e.TryGetValue("field", out _) ? Text(e, "field", where) : null, e.TryGetValue("file", out _) ? Resolve(Text(e, "file", where)) : null,
                    Rx(e, "upto"), e.TryGetValue("tidy", out var ti) && ti is true, Rx(e, "after"), Rx(e, "before"), Rx(e, "pattern"))).ToList();
                if (extracts.Any(e => (e.Field is null) == (e.File is null)))
                    throw Bad(where, "each [[job.extract]] needs field (from the input) or file, not both");
                var prepare = Tables("prepare").Select(p => Steps.Read(p, what => Bad(where, what))).ToList();
                var schedules = new List<ScheduleSpec>();
                foreach (var st in Tables("schedule"))
                {
                    foreach (var key in st.Keys)
                        if (key is not ("on" or "at" or "input"))
                            throw Bad(where, $"[[job.schedule]] has an unknown setting '{key}' (known: on, at, input)");
                    try
                    {
                        schedules.Add(ScheduleSpec.Parse(Text(st, "on", where), Text(st, "at", where), Table(st, "input", where)));
                    }
                    catch (FormatException error)
                    {
                        throw Bad(where, error.Message);
                    }
                }
                var skip = t.TryGetValue("skip", out _) ? Text(t, "skip", where) : null;
                if (skip is not null && sections.Any(s => s.Item1 == skip))
                    throw Bad(where, $"skip '{skip}' shouldn't also be one of its sections");
                TableSpec? tableSpec = null;
                if (t.TryGetValue("table", out var tb))
                {
                    if (tb is not TomlTable tt)
                        throw Bad(where, "table should be a table: file, turn, block");
                    tableSpec = new TableSpec(Text(tt, "file", where),
                        tt.TryGetValue("turn", out var tn) ? tn is long ln && ln >= 1 ? (int)ln : throw Bad(where, "table.turn should be 1 or more") : 1,
                        Rx(tt, "block") ?? throw Bad(where, "table needs block, a pattern for the fenced block"));
                }
                var each = new List<EachSpec>();
                foreach (var et in Tables("each"))
                {
                    foreach (var key in et.Keys)
                        if (key is not ("name" or "section" or "run" or "applied_if" or "label"))
                            throw Bad(where, $"[[job.each]] has an unknown setting '{key}' (known: name, section, run, applied_if, label)");
                    var spec = new EachSpec(Text(et, "name", where), Text(et, "section", where), Vars(Texts(et, "run", where)), Rx(et, "applied_if"),
                        et.TryGetValue("label", out _) ? Text(et, "label", where) : null);
                    if (spec.Run.Count == 0)
                        throw Bad(where, $"[[job.each]] {spec.Name} needs run, a command");
                    if (!sections.Any(s => s.Item1 == spec.Section))
                        throw Bad(where, $"[[job.each]] {spec.Name}: section '{spec.Section}' isn't one of its sections");
                    if (spec.Section == body)
                        throw Bad(where, $"[[job.each]] {spec.Name}: section '{spec.Section}' is the body");
                    if (each.Any(e => e.Name == spec.Name))
                        throw Bad(where, $"has two [[job.each]] called {spec.Name}");
                    each.Add(spec);
                }
                var after = new List<AfterSpec>();
                foreach (var at in Tables("after"))
                {
                    foreach (var key in at.Keys)
                        if (key is not ("name" or "run"))
                            throw Bad(where, $"[[job.after]] has an unknown setting '{key}' (known: run, name)");
                    var run = Vars(Texts(at, "run", where));
                    if (run.Count == 0)
                        throw Bad(where, "[[job.after]] needs run, a command");
                    var afterName = at.TryGetValue("name", out _) ? Text(at, "name", where) : System.IO.Path.GetFileNameWithoutExtension(run[0]);
                    if (after.Any(a => a.Name == afterName))
                        throw Bad(where, $"has two [[job.after]] called {afterName} (give each a name)");
                    after.Add(new AfterSpec(afterName, run));
                }
                var commitChanged = Texts(t, "commit_changed", where);
                if (commitChanged.Count > 0 && !t.ContainsKey("commit"))
                    throw Bad(where, "commit_changed needs commit, the message");
                if (commitChanged.Count > 0 && (tableSpec is not null || t.ContainsKey("commit_also")))
                    throw Bad(where, "commit_changed commits what changed: it doesn't go with table or commit_also");
                if (commitChanged.Count > 0 && t.TryGetValue("fresh_work", out var cfw) && cfw is true)
                    throw Bad(where, "commit_changed edits files where they are: fresh_work would empty the folder");
                (string, string)? notify = null;
                if (t.TryGetValue("notify", out var no))
                    notify = no is TomlTable nt ? (Text(nt, "title", where), Text(nt, "text", where)) : throw Bad(where, "notify should be a table: title, text");
                PromptUse? needToKnow = !t.TryGetValue("need_to_know", out var ntk) ? null : ntk switch
                {
                    "summary" => PromptUse.Summary,
                    "shareable" => PromptUse.Shareable,
                    "prep" => PromptUse.Prep,
                    _ => throw Bad(where, "need_to_know should be summary (the owner's own record), shareable (a version for others) or prep"),
                };
                var picks = new Dictionary<string, PickSpec>(StringComparer.Ordinal);
                if (t.TryGetValue("pick", out var pk))
                {
                    if (pk is not TomlTable pickTable)
                        throw Bad(where, "pick should be a table: each name a table of by, values and otherwise");
                    foreach (var (pickName, pv2) in pickTable)
                    {
                        if (!Regex.IsMatch(pickName, "^[A-Za-z0-9_-]+$", RegexOptions.CultureInvariant))
                            throw Bad(where, $"pick '{pickName}' should be a name of letters, digits, _ and -");
                        if (pv2 is not TomlTable one)
                            throw Bad(where, $"pick.{pickName} should be a table: by, values and otherwise");
                        foreach (var key in one.Keys)
                            if (key is not ("by" or "values" or "otherwise"))
                                throw Bad(where, $"pick.{pickName} has an unknown setting '{key}' (known: by, values, otherwise)");
                        var choices = Table(one, "values", $"{where} pick.{pickName}");
                        if (choices.Count == 0 || choices.Values.Any(v => v.Length == 0))
                            throw Bad(where, $"pick.{pickName} needs values: a table of choices, each to text that isn't empty");
                        picks[pickName] = new PickSpec(pickName, Text(one, "by", $"{where} pick.{pickName}"), choices,
                            one.TryGetValue("otherwise", out _) ? Text(one, "otherwise", $"{where} pick.{pickName}") : null);
                    }
                }
                var claudeArgs = Texts(t, "claude", where) is { Count: > 0 } c ? Vars(c) : ["-p", "--output-format", "json"];
                foreach (var arg in claudeArgs)
                    foreach (Match used in Jobs.PickPlaceholder().Matches(arg))
                        if (!picks.ContainsKey(used.Groups[1].Value))
                            throw Bad(where, $"claude: '{used.Value}' names no pick");
                var priority = !t.TryGetValue("priority", out var pr) ? 0
                    : pr is long pl && pl is >= -1000 and <= 1000 ? (int)pl : throw Bad(where, "priority should be a whole number from -1000 to 1000 (higher runs sooner)");
                kinds[name] = new JobKind
                {
                    Priority = priority,
                    WantedBy = t.TryGetValue("wanted_by", out _) ? Text(t, "wanted_by", where) : null,
                    Picks = picks,
                    Name = name,
                    Prompt = t.TryGetValue("prompt", out _) ? Resolve(Text(t, "prompt", where)) : null,
                    Turns = turns,
                    Extracts = extracts,
                    Prepare = prepare,
                    FreshWork = t.TryGetValue("fresh_work", out var fw) && (fw is bool fb ? fb : throw Bad(where, "fresh_work should be true or false")),
                    BodyTemplate = t.TryGetValue("body_template", out _) ? Resolve(Text(t, "body_template", where)) : null,
                    Table = tableSpec,
                    CommitAlso = Texts(t, "commit_also", where),
                    Notify = notify,
                    Context = Table(t, "context", where).ToDictionary(kv => kv.Key, kv => Resolve(kv.Value)),
                    Values = Table(t, "values", where),
                    Date = date,
                    Output = Text(t, "output", where),
                    Work = Text(t, "work", where),
                    Claude = claudeArgs,
                    TimeoutMinutes = t.TryGetValue("timeout_minutes", out var tm) ? tm is long m && m is >= 1 and <= 240 ? (int)m : throw Bad(where, "timeout_minutes should be 1 to 240") : 15,
                    Sections = sections,
                    Body = body,
                    MustMatch = Texts(t, "must_match", where).Select(p => new Regex(p, RegexOptions.CultureInvariant)).ToList(),
                    EmptyItems = t.TryGetValue("empty_items", out _) ? Texts(t, "empty_items", where) : ["none", "nothing"],
                    Replace = Table(t, "replace", where).Select(kv => (kv.Key, kv.Value)).ToList(),
                    Frontmatter = Texts(t, "frontmatter", where),
                    Marker = t.TryGetValue("marker", out _) ? Text(t, "marker", where) : null,
                    Commit = t.TryGetValue("commit", out _) ? Text(t, "commit", where) : null,
                    CommitBody = t.TryGetValue("commit_body", out _) ? Text(t, "commit_body", where) : null,
                    Review = Review(t, "review", where),
                    Failed = Review(t, "failed", where),
                    DeleteInput = !t.TryGetValue("delete_input", out var di) || (di is bool b ? b : throw Bad(where, "delete_input should be true or false")),
                    Skip = skip,
                    Skipped = Review(t, "skipped", where),
                    Schedules = schedules,
                    Each = each,
                    After = after,
                    CommitChanged = commitChanged,
                    Preamble = t.TryGetValue("preamble", out var jp)
                        ? Preamble(jp, () => Bad(where, "preamble should be true (the default), false (none) or text (instead of the default)"))
                        : preamble,
                    Pause = t.TryGetValue("pause", out var pz) && (pz is bool pb ? pb : throw Bad(where, "pause should be true or false")),
                    NeedToKnow = needToKnow,
                };
            }
        }
        GitSettings? git = null;
        if (raw.TryGetValue("git", out var g))
        {
            try
            {
                git = GitSettings.Read(g, full, Resolve);
            }
            catch (FormatException error)
            {
                throw new UsageException(error.Message);
            }
        }
        string? reviewFile = null, reviewLock = null;
        if (raw.TryGetValue("review", out var rv))
        {
            if (rv is not TomlTable r)
                throw new UsageException($"{full}: [review] should be a table: file, and lock.");
            reviewFile = r.TryGetValue("file", out var f) && f is string { Length: > 0 } fs ? Resolve(fs) : throw new UsageException($"{full}: [review] needs file.");
            reviewLock = r.TryGetValue("lock", out var l) && l is string ls ? ls : null;
        }
        string? Optional(string key) => !raw.TryGetValue(key, out var v) ? null
            : v is string { Length: > 0 } s ? Resolve(s) : throw new UsageException($"{full}: {key} should be text, and not empty.");
        return new JobsConfig
        {
            Path = full, Dir = dir, Kinds = kinds, Git = git, ReviewFile = reviewFile, ReviewLock = reviewLock, Resolve = Resolve,
            LogFile = raw.TryGetValue("log_file", out var lf) && lf is string { Length: > 0 } lfs ? Resolve(lfs) : null,
            Originals = Optional("originals"),
            OriginalsRoot = Optional("originals_root") ?? System.IO.Path.GetDirectoryName(dir) ?? dir,
            Schedule = ReadSchedule(raw, full),
            SettleMinutes = ReadSettleMinutes(raw, full),
            Preamble = preamble,
            PauseFile = Optional(Pause.SettingName),
            Tenant = raw.TryGetValue("tenant", out var tenant) && tenant is string { Length: > 0 } tenantText ? tenantText : null,
            LoginHint = raw.TryGetValue("login_hint", out var lh) && lh is string { Length: > 0 } lhs ? lhs : null,
            MsalCache = Optional("msal_cache"),
            GraphScope = raw.TryGetValue("graph_scope", out var gs) ? gs is string { Length: > 0 } gss ? gss
                : throw new UsageException($"{full}: graph_scope should be text, a permission such as Files.ReadWrite.All.") : DefaultGraphScope,
        };
    }

    private static int ReadSettleMinutes(TomlTable raw, string full)
    {
        try
        {
            return Settling.MinutesFrom(raw, full);
        }
        catch (FormatException error)
        {
            throw new UsageException(error.Message);
        }
    }

    /// <summary>The [schedule] table, or the defaults. Strict: an unknown or unsupported key is an error.</summary>
    public static ScheduleSettings ReadSchedule(TomlTable raw, string full)
    {
        if (!raw.TryGetValue("schedule", out var s))
            return DefaultSchedule;
        if (s is not TomlTable table)
            throw new UsageException($"{full}: [schedule] should be a table (every_minutes, at_logon, after_unlock_minutes).");
        foreach (var key in new[] { "hours", "days", "end_date" })
            if (table.ContainsKey(key))
                throw new UsageException($"{full}: [schedule] {key} isn't used by claude-headless: the queue task runs whenever it's due.");
        try
        {
            return ScheduleSettings.Parse(table, DefaultSchedule, TaskKind.Job, $"{full}: [schedule]");
        }
        catch (FormatException error)
        {
            throw new UsageException(error.Message.TrimEnd());
        }
    }
}

/// <summary>A job's run: its input, the values its templates can use, and what it did.</summary>
public static partial class Jobs
{
    /// <summary>A template's placeholders: {name}, {name:format}, {name|text if empty}; {{ and }} for braces.</summary>
    [GeneratedRegex(@"\{\{|\}\}|\{([^{}:|]+)(?::([^{}|]*))?(?:\|([^{}]*))?\}", RegexOptions.CultureInvariant)]
    internal static partial Regex Placeholder();

    /// <summary>{pick.NAME} (0.14.0): the one placeholder filled in the claude arguments; any other braces there are left
    /// as they are, as they always were.</summary>
    [GeneratedRegex(@"\{pick\.([A-Za-z0-9_-]+)\}", RegexOptions.CultureInvariant)]
    internal static partial Regex PickPlaceholder();

    /// <summary>The claude arguments with each {pick.NAME} filled from the picks made for this run.</summary>
    public static List<string> FillPicks(IReadOnlyList<string> args, IReadOnlyDictionary<string, string> picked) =>
        args.Select(a => PickPlaceholder().Replace(a, m => picked[m.Groups[1].Value])).ToList();

    /// <summary>Fills a template. Values may be text, a list (joined with "; ") or a date (formatted). A line template
    /// ending "?" is left out (null) when any of its placeholders came out empty. single: values trimmed to one line.</summary>
    public static string? Fill(string template, Func<string, object?> value, bool single = false)
    {
        var optional = template.EndsWith('?');
        if (optional)
            template = template[..^1];
        var empty = false;
        var text = Placeholder().Replace(template, m =>
        {
            if (m.Value == "{{")
                return "{";
            if (m.Value == "}}")
                return "}";
            var v = value(m.Groups[1].Value.Trim());
            var format = m.Groups[2].Success ? m.Groups[2].Value : null;
            var shown = format == "slug" ? Slug(v is IEnumerable<string> words ? string.Join(" ", words) : v?.ToString() ?? "")
                : format == "json" ? Json(v) : v switch
            {
                null => "",
                DateTimeOffset at => at.DateTime.ToString(format ?? "yyyy-MM-dd", CultureInfo.InvariantCulture),
                DateOnly day => day.ToString(format ?? "yyyy-MM-dd", CultureInfo.InvariantCulture),
                IEnumerable<string> list => string.Join("; ", list),
                _ => format is not null && Iso(v.ToString()!) is { } parsed ? parsed.DateTime.ToString(format, CultureInfo.InvariantCulture) : v.ToString()!,
            };
            if (single)
                shown = shown.ReplaceLineEndings(" ").Trim();
            if (shown.Length == 0 && m.Groups[3].Success)
                shown = m.Groups[3].Value;
            if (shown.Length == 0)
                empty = true;
            return shown;
        });
        return optional && empty ? null : text;
    }

    /// <summary>A job's frontmatter lines, as filled, made to read (0.7.0): each line background-tools-lib's Frontmatter
    /// can fix is re-written with its value quoted (Quoted names their keys); what it can't fix (a line that isn't
    /// "key: value", a key given twice) is Left, and fails the job.</summary>
    public static (List<string> Lines, List<string> Quoted, IReadOnlyList<FrontmatterProblem> Left) Header(IEnumerable<string> filled)
    {
        var lines = filled.ToList();
        if (lines.Count == 0)
            return (lines, [], []);
        var repair = Frontmatter.Repair("---\n" + string.Join("\n", lines) + "\n---\n");
        if (!repair.Changed)
            return (lines, [], repair.Left);
        var parts = repair.Text.Split('\n');
        return (parts[1..^2].ToList(), repair.Fixed.Select(p => p.Key ?? $"line {p.Line - 1}").ToList(), repair.Left);
    }

    /// <summary>{name:json} (0.6.0): a value as JSON, for a command that takes JSON: text as a JSON string, a list as an
    /// array of strings, a JSON value as it is, nothing as null.</summary>
    public static string Json(object? value) => value switch
    {
        null => "null",
        JsonNode node => node.ToJsonString(Readable),
        IEnumerable<string> list => new JsonArray(list.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()).ToJsonString(Readable),
        DateOnly day => JsonValue.Create(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToJsonString(Readable),
        _ => JsonValue.Create(value.ToString() ?? "").ToJsonString(Readable),
    };

    /// <summary>JSON as a person would write it: quotes, apostrophes and accents as they are (only what JSON needs is
    /// escaped), so a receipt or a command's argument reads plainly.</summary>
    private static readonly JsonSerializerOptions Readable = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>An item's field for {item.FIELD} (0.6.0): text as text, a list of text as a list, anything else as JSON;
    /// missing: null.</summary>
    public static object? ItemField(JsonObject item, string name) => item[name] switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonArray a when a.All(x => x is JsonValue xv && xv.TryGetValue<string>(out _)) => a.Select(x => x!.GetValue<string>()).ToList(),
        var node => node,
    };

    /// <summary>%NAME% (0.12.0): each variable the settings know (the base's [paths], then the environment) put in, and
    /// any other %...% left as it is. Only %NAME%, not $NAME or ~, so an argument's other text (JSON, a price) is safe.</summary>
    public static string ExpandVariables(string text, Func<string, string?> env) =>
        text.Contains('%') ? Variable().Replace(text, m => env(m.Groups[1].Value) is { Length: > 0 } value ? value : m.Value) : text;

    [GeneratedRegex("%([A-Za-z_][A-Za-z0-9_-]*)%", RegexOptions.CultureInvariant)]
    private static partial Regex Variable();

    /// <summary>A repository path glob (0.6.0) as a pattern: ** any folders (or none), * anything but a slash, ? one
    /// character but a slash; matched without regard to case, with forward slashes.</summary>
    public static Regex Glob(string glob)
    {
        var pattern = new StringBuilder("^");
        var g = glob.Replace('\\', '/').TrimStart('/');
        for (var i = 0; i < g.Length; i++)
        {
            if (g[i] == '*' && i + 1 < g.Length && g[i + 1] == '*')
            {
                i++;
                if (i + 1 < g.Length && g[i + 1] == '/')
                {
                    i++;
                    pattern.Append("(?:.*/)?");
                }
                else
                    pattern.Append(".*");
            }
            else if (g[i] == '*')
                pattern.Append("[^/]*");
            else if (g[i] == '?')
                pattern.Append("[^/]");
            else
                pattern.Append(Regex.Escape(g[i].ToString()));
        }
        return new Regex(pattern.Append('$').ToString(), RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    }

    /// <summary>{name:slug} (0.4.0): text as a file name part. Reply and forward prefixes (RE:, FW:, FWD:) dropped,
    /// lower case, apostrophes dropped, anything not a letter or digit a hyphen, at most 50 characters (cut at a
    /// hyphen where there's one in the last half). Nothing left: "untitled".</summary>
    public static string Slug(string text)
    {
        var s = Regex.Replace(text, @"^(\s*(re|fw|fwd|aw|wg)\s*:)+", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        s = Regex.Replace(s.ToLowerInvariant(), "['\u2018\u2019]", "");
        s = Regex.Replace(s, "[^a-z0-9]+", "-").Trim('-');
        if (s.Length > 50)
        {
            s = s[..50];
            var cut = s.LastIndexOf('-');
            if (cut >= 25)
                s = s[..cut];
            s = s.Trim('-');
        }
        return s.Length > 0 ? s : "untitled";
    }

    internal static DateTimeOffset? Iso(string text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    /// <summary>The job's date: the rule's pattern on its field (day, then month; the year that puts it nearest before
    /// the received date, a year back if it would be more than a week after it), else the received date.</summary>
    public static DateOnly DateOf(DateRule? rule, JsonObject input)
    {
        var received = Iso(Field(input, rule?.Otherwise ?? "received")) is { } r ? DateOnly.FromDateTime(r.DateTime) : DateOnly.FromDateTime(DateTime.Today);
        if (rule?.Pattern is null || rule.Pattern.Match(Field(input, rule.Field!)) is not { Success: true } m || m.Groups.Count < 3)
            return received;
        if (!int.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture, out var day) || !int.TryParse(m.Groups[2].Value, CultureInfo.InvariantCulture, out var month))
            return received;
        try
        {
            var when = new DateOnly(received.Year, month, day);
            return when > received.AddDays(7) ? when.AddYears(-1) : when;
        }
        catch (ArgumentOutOfRangeException)
        {
            return received;
        }
    }

    internal static string Field(JsonObject input, string name) =>
        input[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : input[name]?.ToJsonString() ?? "";

    /// <summary>The reply taken apart: each section's lines, by name. A line "NAME:" (or "NAME: text") starts a
    /// section; anything before the first is ignored. Missing a required section is an error.</summary>
    public static Dictionary<string, List<string>> Sections(string reply, IReadOnlyList<(string Name, bool Required)> sections)
    {
        var found = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        List<string>? current = null;
        var names = string.Join("|", sections.Select(s => Regex.Escape(s.Name)));
        var head = new Regex($@"^\s*({names}):\s*(.*)$", RegexOptions.CultureInvariant);
        foreach (var line in reply.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (sections.Count > 0 && head.Match(line) is { Success: true } m && !found.ContainsKey(m.Groups[1].Value))
            {
                current = found[m.Groups[1].Value] = [];
                if (m.Groups[2].Value.Trim().Length > 0)
                    current.Add(m.Groups[2].Value);
                continue;
            }
            current?.Add(line);
        }
        var missing = sections.Where(s => s.Required && !found.ContainsKey(s.Name)).Select(s => s.Name + ":").ToList();
        if (missing.Count > 0)
            throw new InvalidDataException($"the reply has no {string.Join(" / ", missing)} section{(missing.Count > 1 ? "s" : "")}");
        return found;
    }

    /// <summary>An extract's value (see ExtractSpec): from the input's field or the file.</summary>
    public static string Extract(ExtractSpec spec, JsonObject input)
    {
        var text = spec.Field is not null ? Field(input, spec.Field) : File.ReadAllText(spec.File!, Encoding.UTF8);
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (spec.Upto?.Match(text) is { Success: true } upto)
            text = text[..upto.Index];
        if (spec.Tidy)
        {
            text = Regex.Replace(text, "[ \t\u00a0]+", " ");
            text = Regex.Replace(text, @"\n\s*\n+", "\n\n").Trim();
        }
        if (spec.After?.Match(text) is { Success: true } after)
            text = text[(after.Index + after.Length)..];
        if (spec.Before?.Match(text) is { Success: true } before)
            text = text[..before.Index];
        if (spec.Pattern is not null)
            text = spec.Pattern.Match(text) is { Success: true } m && m.Groups.Count > 1 ? m.Groups[1].Value
                : throw new InvalidDataException($"extract {spec.Name}: {spec.Pattern} doesn't match");
        return text.Trim();
    }

    /// <summary>A table merge (see TableSpec): the file's text with the reply's new rows added, the rows added, and how
    /// the reply's copy differs from the file's existing rows (a line each; never applied). No block: null.</summary>
    public static (string Text, List<string> Added, List<string> Changes)? Merge(string existing, string reply, Regex block)
    {
        var matches = block.Matches(reply);
        if (matches.Count == 0)
            return null;
        var proposed = matches[^1].Groups[1].Value.Replace("\r\n", "\n", StringComparison.Ordinal).Trim().Split('\n')
            .Select(l => l.TrimEnd()).Where(l => l.Length > 0).ToList();
        var newline = existing.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        if (existing.Trim().Length == 0)   // no table yet: the reply's is the start of it
            return (string.Join(newline, proposed) + newline, proposed.Skip(1).ToList(), []);
        var lines = existing.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n').ToList();
        static string Key(string row) => row.Split(',')[0].Trim();
        var changes = new List<string>();
        if (proposed.Count > 0 && proposed[0] != lines[0])
            changes.Add($"header: {lines[0]} -> {proposed[0]}");
        var rows = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in lines.Skip(1))
            rows.TryAdd(Key(row), row);
        var added = new List<string>();
        foreach (var row in proposed.Skip(1))
        {
            if (!rows.TryGetValue(Key(row), out var mine))
            {
                added.Add(row);
                rows[Key(row)] = row;
            }
            else if (mine != row)
                changes.Add($"{Key(row)}: {Differences(lines[0], mine, row)}");
        }
        var text = string.Join(newline, lines.Concat(added)) + newline;
        return (text, added, changes);
    }

    /// <summary>How two rows differ, column by column, named from the header: "base 104 -> 105, churn (empty) -> 1.2".</summary>
    private static string Differences(string header, string mine, string theirs)
    {
        var names = header.Split(',');
        var (a, b) = (mine.Split(','), theirs.Split(','));
        var parts = new List<string>();
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var (x, y) = (i < a.Length ? a[i] : "", i < b.Length ? b[i] : "");
            if (x != y)
                parts.Add($"{(i < names.Length ? names[i] : $"column {i + 1}")} {(x.Length > 0 ? x : "(empty)")} -> {(y.Length > 0 ? y : "(empty)")}");
        }
        return string.Join(", ", parts);
    }

    /// <summary>A section as items: its lines without a leading "- " or "* ", blank ones and "none"-like ones left out.</summary>
    public static List<string> Items(IEnumerable<string>? lines, IReadOnlyList<string> empty) =>
        (lines ?? []).Select(l => Regex.Replace(l, @"^\s*[-*]\s*", "").Trim())
            .Where(l => l.Length > 0 && !empty.Contains(l, StringComparer.OrdinalIgnoreCase)).ToList();
}
