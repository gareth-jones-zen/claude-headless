using System.Diagnostics;
using System.Text.Json.Nodes;
using ClaudeHeadless;

namespace ClaudeHeadlessTool.Tests;

/// <summary>0.14.0: a job's place on the queue (priority, then the input's wanted-by date, then oldest), with jobs other
/// tools queue (an update at the front) left where they are; queue --force; pick (the input choosing among the
/// settings' values, the one placeholder in the claude arguments); unless on an item; {after.NAME}. And a read-only task
/// job end to end, as delegated tasks runs one: an invented folder (a git repository), a fake Claude, a fake helper.</summary>
public sealed class PriorityAndTaskTests : IDisposable
{
    private readonly string root = TestTemp.NewFolder("priority-task");
    private readonly string lockName = "ch-" + Guid.NewGuid().ToString("N")[..8];
    private readonly List<IReadOnlyList<string>> claudeCalls = [];
    private readonly List<string> prompts = [];
    private readonly List<IReadOnlyList<string>> steps = [];

    private const string Reply = """
        RESULT:
        ## Bluebell quotes compared
        Example Ltd's quote is cheaper over three years; the other has the shorter install.
        - Recommend Example Ltd, if the install date can move.
        SOURCES:
        - projects/bluebell.md
        - https://example.com/pricing
        DONE:
        - Both quotes read and compared
        NOT DONE:
        - none
        CHECK:
        - The install dates are from the email of 3 Dec
        """;

    private const string Asking = """
        RESULT:
        ## Bluebell quotes compared (part done)
        - Only the first quote could be read.
        SOURCES:
        - projects/bluebell.md
        QUESTIONS:
        - Which quote is the second one? It isn't in the folder; my best guess is the 3 Dec email.
        """;

    private string SettingsText(string extra = "") => $$"""
        [git]
        repo = ".."
        push = false
        trailers = ["Co-Authored-By: Test <test@example.com>"]

        [review]
        file = "%EA_LOCAL%/pending.json"
        lock = "{{lockName}}"

        [[job]]
        name = "task-compare"
        priority = 10
        wanted_by = "{input.wanted_by}"
        pick = { tools = { by = "{input.web}", values = { true = "Read,Glob,Grep,WebSearch,WebFetch", false = "Read,Glob,Grep" } } }
        prompt = "tasks/compare.md"
        output = "../assistant/tasks/{input.name}.md"
        work = ".."
        claude = ["-p", "--output-format", "json", "--model", "opus", "--tools", "{pick.tools}", "--allowedTools", "{pick.tools}",
                  "--restricted", "--strict-mcp-config", "--permission-mode", "dontAsk", "--max-turns", "40",
                  "--append-system-prompt", "{\"not\": \"a placeholder\"} {input.web}"]
        timeout_minutes = 30
        sections = ["RESULT", "SOURCES", "QUESTIONS?", "DONE?", "NOT DONE?", "CHECK?"]
        body = "RESULT"
        skip = "SKIP"
        replace = { "—" = "-" }
        frontmatter = ["status: draft", "task: {input.task:json}", "kind: compare", "web: {pick.tools}", "sources: {SOURCES:json}",
                       "data-sensitivity: {input.data_sensitivity}?", "questions: {QUESTIONS:json}", "done: {DONE:json}",
                       "not-done: {NOT DONE:json}", "check: {CHECK:json}"]
        marker = "[DRAFT]"
        commit = "Task {input.name}: compare [DRAFT]"
        review = { source = "tasks", type = "check", title = "Check the task: {input.headline}", file = "{output}", checks = "{after.land}?", unless = "{QUESTIONS}" }
        skipped = { source = "tasks", type = "skipped", title = "Task not run: {input.headline}", reason = "{SKIP}" }
        failed = { source = "tasks", type = "failed", title = "Task failed: {input.headline}", error = "{error}", rerun = "claude-headless --config config/claude-headless.toml job task-compare --input {input.path}" }
        {{extra}}

        [[job.after]]
        name = "land"
        run = ["%LOCALAPPDATA%/Programs/helper/helper.exe", "landed", "--output", "{output}"]

        [[job]]
        name = "tidy"
        priority = -5
        prompt = "tasks/compare.md"
        output = "%EA_LOCAL%/tidy/{input.name}.md"
        work = "%EA_LOCAL%/tidy-work"

        [[job]]
        name = "plain"
        prompt = "tasks/compare.md"
        output = "%EA_LOCAL%/plain/{input.name}.md"
        work = "%EA_LOCAL%/plain-work"

        [[job.schedule]]
        on = "daily"
        at = "07:30"
        """;

    public PriorityAndTaskTests()
    {
        Directory.CreateDirectory(Path.Combine(Folder, "config", "tasks"));
        Write("projects/bluebell.md", "# Bluebell\n");
        Write("assistant/tasks/.keep", "");
        Git("init", "-q", "-b", "main");
        Git("config", "user.name", "Test");
        Git("config", "user.email", "test@example.com");
        Git("config", "commit.gpgsign", "false");
        Git("config", "core.autocrlf", "false");
        Git("add", "-A");
        Git("commit", "-q", "-m", "The fixture");
        File.WriteAllText(Config, SettingsText().Replace("\r\n", "\n"));
        File.WriteAllText(Path.Combine(Folder, "config", "tasks", "compare.md"), "Do this task for Alex Morgan:\n{input.task}\n");
    }

    public void Dispose() => TestTemp.Delete(root);

    private string Folder => Path.Combine(root, "folder");
    private string Local => Path.Combine(root, "local");
    private string Home => Path.Combine(root, "headless");
    private string Config => Path.Combine(Folder, "config", "claude-headless.toml");
    private string ReviewFile => Path.Combine(Local, "pending.json");
    private string Output(string name) => Path.Combine(Folder, "assistant", "tasks", name + ".md");

    private void Write(string path, string text)
    {
        var full = Path.Combine(Folder, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private string Git(params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = Folder, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        using var git = Process.Start(info)!;
        var output = git.StandardOutput.ReadToEnd();
        var error = git.StandardError.ReadToEnd();
        git.WaitForExit();
        Assert.True(git.ExitCode == 0, $"git {string.Join(" ", args)}: {error}");
        return output.Replace("\r\n", "\n");
    }

    private string? Env(string name) => name switch
    {
        "EA_LOCAL" => Local,
        "LOCALAPPDATA" => Path.Combine(root, "appdata"),
        _ => null,
    };

    /// <summary>An input as the reconciler writes one: the file is named after the task, so {input.name} is its name.</summary>
    private string Input(string name, string? wantedBy = null, bool? web = true, string? sensitivity = null)
    {
        var path = Path.Combine(Local, "tasks", "running", name + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var input = new JsonObject { ["task"] = "Compare the two Bluebell quotes.", ["headline"] = "Compare the two Bluebell quotes", ["kind"] = "compare" };
        if (wantedBy is not null)
            input["wanted_by"] = wantedBy;
        if (web is { } w)
            input["web"] = w;
        if (sensitivity is not null)
            input["data_sensitivity"] = sensitivity;
        File.WriteAllText(path, input.ToJsonString());
        return path;
    }

    private sealed class FakeClaude(Func<IReadOnlyList<string>, string, JsonObject> answer) : IClaudeRunner
    {
        public JsonObject Run(IReadOnlyList<string> command, string prompt, string cwd, TimeSpan timeout) => answer(command, prompt);
    }

    private CliHost Host(StringWriter output, StringWriter errors, Func<IReadOnlyList<string>, string, JsonObject>? claude = null,
        IReadOnlyList<string>? self = null, (int, string)? landed = null) => new()
    {
        Out = output, Err = errors, Env = Env, Queue = new JobQueue(Home),
        Claude = new FakeClaude(claude ?? ((command, prompt) =>
        {
            claudeCalls.Add(command);
            prompts.Add(prompt);
            return new JsonObject { ["result"] = Reply, ["session_id"] = "s-1" };
        })),
        RunStep = (argv, _) =>
        {
            steps.Add(argv);
            return landed ?? (0, "moved to Check it; 2 sources found");
        },
        Capture = (argv, _) =>
        {
            steps.Add(argv);
            return argv[1] switch
            {
                "events" => (0, "[{\"subject\": \"Bluebell review\", \"start\": \"2026-12-14T10:00:00\"}]\n", ""),
                "quiet" => (3, "", "nothing new"),
                _ => (1, "partial", "Graph said 401: sign in again"),
            };
        },
        ScheduledExe = () => "claude-headless-background.exe",
        Notify = (_, _) => { },
        Self = () => self ?? [],
        Today = () => new DateOnly(2026, 12, 12),
    };

    private (int Code, string Out, string Err) Cli1(IReadOnlyList<string> args, Func<IReadOnlyList<string>, string, JsonObject>? claude = null,
        IReadOnlyList<string>? self = null, (int, string)? landed = null)
    {
        var output = new StringWriter { NewLine = "\n" };
        var errors = new StringWriter { NewLine = "\n" };
        var code = Cli.Run(args, Host(output, errors, claude, self, landed));
        return (code, output.ToString(), errors.ToString());
    }

    private (int Code, string Out, string Err) Queue(string kind, string input, params string[] extra) =>
        Cli1(["--config", Config, "queue", kind, "--input", input, .. extra]);

    private (int Code, string Out, string Err) Job(string kind, string input, params string[] extra) =>
        Cli1(["--config", Config, "job", kind, "--input", input, .. extra]);

    private List<string> Order() => new JobQueue(Home).Pending().Select(j => Path.GetFileNameWithoutExtension(j.Argv[j.Argv.ToList().IndexOf("--input") + 1])).ToList();

    private JsonArray Items() => File.Exists(ReviewFile) ? JsonNode.Parse(File.ReadAllText(ReviewFile))!["items"]!.AsArray() : [];

    private JsonArray QueueItems() => JsonNode.Parse(File.ReadAllText(new JobQueue(Home).QueueFile))!["items"]!.AsArray();

    // ---- the queue's order --------------------------------------------------------------------------------

    [Fact]
    public void The_queue_runs_higher_priority_first_then_the_earliest_wanted_by_then_the_oldest()
    {
        Assert.Equal(0, Queue("plain", Input("p1")).Code);
        Assert.Equal(0, Queue("tidy", Input("t1")).Code);
        var said = Queue("task-compare", Input("c-none", wantedBy: null));
        Assert.Equal(0, said.Code);
        Assert.Contains("(priority 10).", said.Out);
        Assert.Contains("(priority 10, wanted by Wed 16 Dec 2026).", Queue("task-compare", Input("c-16", wantedBy: "2026-12-16")).Out);
        Queue("task-compare", Input("c-14", wantedBy: "Mon 14 Dec 2026"));
        Queue("task-compare", Input("c-14b", wantedBy: "2026-12-14T17:00:00"));   // the same day, later: after the first
        Queue("plain", Input("p2"));
        Queue("tidy", Input("t2"));
        Assert.Equal(["c-14", "c-14b", "c-16", "c-none", "p1", "p2", "t1", "t2"], Order());

        // Each item carries its place; one with no date has none.
        var items = QueueItems();
        Assert.Equal((10, "2026-12-14"), ((int)items[0]!["priority"]!, (string?)items[0]!["wanted_by"]));
        Assert.Null(items[3]!["wanted_by"]);
        Assert.Equal(-5, (int)items[7]!["priority"]!);

        // The same job twice is queued once, as before.
        Assert.Contains("is queued already", Queue("plain", Path.Combine(Local, "tasks", "running", "p1.json")).Out);
        Assert.Equal(8, Order().Count);
    }

    [Fact]
    public void Jobs_other_tools_queue_keep_their_place_so_an_update_put_at_the_front_still_runs_first()
    {
        var queue = new JobQueue(Home);
        queue.Add(["meeting-preps.exe", "update", "--input", "prep-update"], Folder, front: true);   // a meeting to beat
        Queue("plain", Input("p1"));
        queue.Add(["meeting-summaries.exe", "draft", "--input", "summary"], Folder);                 // another tool's, at the end
        Queue("task-compare", Input("c1"));
        Assert.Equal(["prep-update", "c1", "p1", "summary"], Order());
        Queue("tidy", Input("t1"));                                                                  // after everything: the end
        Assert.Equal(["prep-update", "c1", "p1", "summary", "t1"], Order());
        queue.Add(["meeting-preps.exe", "update", "--input", "prep-update-2"], Folder, front: true);
        Queue("task-compare", Input("c2", wantedBy: "2026-12-13"));
        Assert.Equal(["prep-update-2", "prep-update", "c2", "c1", "p1", "summary", "t1"], Order());

        // The library's runner takes the first, and keeps the places on the rest.
        Assert.Equal("prep-update-2", queue.Take()!.Argv[^1]);
        Assert.Equal("prep-update", queue.Take()!.Argv[^1]);
        Assert.Equal(10, (int)QueueItems()[1]!["priority"]!);
        Assert.Equal("2026-12-13", (string?)QueueItems()[0]!["wanted_by"]);
    }

    [Theory]
    [InlineData("2026-12-14", "2026-12-14")]
    [InlineData("2026-12-14T09:00:00+00:00", "2026-12-14")]
    [InlineData("Mon 14 Dec 2026", "2026-12-14")]
    [InlineData("14 Dec 2026", "2026-12-14")]
    [InlineData("14 December 2026", "2026-12-14")]
    [InlineData("", null)]
    [InlineData("soon", null)]
    [InlineData("2026-13-40", null)]
    public void Wanted_by_reads_a_date_in_the_forms_a_list_uses(string text, string? day) =>
        Assert.Equal(day, Queueing.Date(text)?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));

    [Fact]
    public void A_wanted_by_that_is_not_a_date_is_queued_without_one_and_said()
    {
        var (code, output, errors) = Queue("task-compare", Input("c1", wantedBy: "when you can"));
        Assert.Equal(0, code);
        Assert.Contains("task-compare: wanted_by 'when you can' isn't a date: queued without one.", errors);
        Assert.Contains("(priority 10).", output);
        Assert.Null(QueueItems()[0]!["wanted_by"]);
    }

    [Fact]
    public void Queue_force_queues_a_rerun_that_replaces_the_output()
    {
        var input = Input("c1");
        Assert.Equal(0, Queue("task-compare", input, "--force").Code);
        var job = Assert.Single(new JobQueue(Home).Pending());
        Assert.Equal(["claude-headless-background.exe", "--config", Config, "job", "task-compare", "--input", input, "--force"], job.Argv);
        Assert.Contains("is queued already", Queue("task-compare", input, "--force").Out);
        Assert.Equal(0, Queue("task-compare", input).Code);   // without --force it's another command line
        Assert.Equal(2, new JobQueue(Home).Pending().Count);
    }

    [Fact]
    public void A_job_that_meets_the_usage_limit_goes_back_at_its_place()
    {
        Queue("plain", Input("p1"));
        var input = Input("c1", wantedBy: "2026-12-15");
        var self = new[] { "claude-headless-background.exe", "--config", Config, "job", "task-compare", "--input", input };
        var (code, output, _) = Cli1(["--config", Config, "job", "task-compare", "--input", input],
            claude: (_, _) => throw new LimitReachedException(DateTimeOffset.Now.AddHours(2), "limit"), self: self);
        Assert.Equal(0, code);
        Assert.Contains("queued again for after", output);
        Assert.Equal(["c1", "p1"], Order());
        Assert.Equal((10, "2026-12-15"), ((int)QueueItems()[0]!["priority"]!, (string?)QueueItems()[0]!["wanted_by"]));
        Assert.NotNull(new JobQueue(Home).LimitUntil());
    }

    [Fact]
    public void A_scheduled_job_is_queued_with_its_priority()
    {
        File.WriteAllText(Config, SettingsText().Replace("\r\n", "\n").Replace("name = \"plain\"\n", "name = \"plain\"\npriority = 3\n"));
        new JobQueue(Home).Remember(DateTimeOffset.Now.AddHours(3));   // a usage limit, so run-queue runs nothing
        var output = new StringWriter();
        CliHost At(DateTime now) => new()
        {
            Out = output, Err = output, Env = Env, Queue = new JobQueue(Home), Now = () => now, ScheduledExe = () => "claude-headless-background.exe",
        };
        Assert.Equal(0, Cli.Run(["--config", Config, "schedule", "on"], At(new DateTime(2026, 12, 10, 6, 0, 0))));
        Queue("tidy", Input("t1"));
        Cli.Run(["run-queue"], At(new DateTime(2026, 12, 10, 8, 0, 0)));
        Assert.Equal(["plain-20261210-0730", "t1"], Order());
        Assert.Equal(3, (int)QueueItems()[0]!["priority"]!);
    }

    [Theory]
    [InlineData("priority = \"high\"", "priority should be a whole number from -1000 to 1000 (higher runs sooner)")]
    [InlineData("priority = 5000", "priority should be a whole number from -1000 to 1000")]
    [InlineData("wanted_by = 3", "wanted_by should be text")]
    [InlineData("pick = \"web\"", "pick should be a table")]
    [InlineData("pick = { tools = { by = \"{input.web}\" } }", "pick.tools needs values")]
    [InlineData("pick = { tools = { by = \"{input.web}\", values = { yes = \"\" } } }", "pick.tools needs values")]
    [InlineData("pick = { tools = { by = \"{input.web}\", values = { yes = \"Read\" }, when = \"x\" } }", "pick.tools has an unknown setting 'when'")]
    [InlineData("pick = { tools = { values = { yes = \"Read\" } } }", "needs by")]
    [InlineData("claude = [\"--tools\", \"{pick.tool}\"]", "claude: '{pick.tool}' names no pick")]
    [InlineData("review = { source = \"t\", type = \"x\", title = \"y\", unless = 4 }", "unless should be text")]
    public void Settings_it_can_not_use_are_refused(string setting, string error)
    {
        File.WriteAllText(Config, SettingsText().Replace("\r\n", "\n").Replace("name = \"plain\"\n", $"name = \"plain\"\n{setting}\n"));
        var (code, _, errors) = Queue("plain", Input("p1"));
        Assert.Equal(2, code);
        Assert.Contains(error, errors);
    }

    [Fact]
    public void A_run_step_with_to_keeps_what_the_command_printed_for_Claude()
    {
        var pack = Path.Combine(Local, "tasks", "pack", "compare", "calendar.json");
        File.WriteAllText(Config, SettingsText("""
            [[job.prepare]]
            run = ["%LOCALAPPDATA%/Programs/calendar-report/calendar-report.exe", "events", "me", "--days", "3", "--format", "json"]
            to = "%EA_LOCAL%/tasks/pack/compare/calendar.json"
            """).Replace("\r\n", "\n"));
        var (code, output, errors) = Job("task-compare", Input("c1"));
        Assert.True(code == 0, errors + output);
        Assert.Equal("[{\"subject\": \"Bluebell review\", \"start\": \"2026-12-14T10:00:00\"}]\n", File.ReadAllText(pack));
        Assert.Equal(["events", "me", "--days", "3", "--format", "json"], steps[0].Skip(1));
        Assert.EndsWith(Path.Combine("Programs", "calendar-report", "calendar-report.exe"), steps[0][0]);
        Assert.Contains($"prepared {pack} (calendar-report.exe, ", output);

        // A failure keeps nothing, fails the job with what it said on its error output, and asks no Claude.
        File.Delete(pack);
        File.WriteAllText(Config, SettingsText("""
            [[job.prepare]]
            run = ["%LOCALAPPDATA%/Programs/calendar-report/calendar-report.exe", "who", "Sam Rivers"]
            to = "%EA_LOCAL%/tasks/pack/compare/calendar.json"
            """).Replace("\r\n", "\n"));
        claudeCalls.Clear();
        var failed = Job("task-compare", Input("c2"));
        Assert.Equal(1, failed.Code);
        Assert.Contains("prepare step calendar-report.exe exited 1: Graph said 401: sign in again", failed.Err);
        Assert.False(File.Exists(pack));
        Assert.Empty(claudeCalls);

        // Its nothing-to-do exit is honoured as for any run step.
        File.WriteAllText(Config, SettingsText("""
            [[job.prepare]]
            run = ["%LOCALAPPDATA%/Programs/teams-post/teams-post.exe", "quiet"]
            to = "%EA_LOCAL%/tasks/pack/compare/chats.json"
            nothing_to_do_exit = 3
            """).Replace("\r\n", "\n"));
        var input = Input("c3");
        var nothing = Job("task-compare", input);
        Assert.Equal(0, nothing.Code);
        Assert.Contains("nothing to do: nothing new", nothing.Out);
        Assert.False(File.Exists(input));
        Assert.Empty(claudeCalls);
    }

    // ---- a task, end to end -------------------------------------------------------------------------------

    [Fact]
    public void A_task_runs_read_only_and_lands_as_a_committed_draft_with_a_check_item()
    {
        var head = Git("rev-parse", "HEAD").Trim();
        var input = Input("2026-12-12-compare-the-two-bluebell-quotes", wantedBy: "2026-12-14", sensitivity: "internal");
        var (code, output, errors) = Job("task-compare", input);
        Assert.True(code == 0, errors + output);

        // Claude: read-only, the web tools picked by the input, and no other braces touched (not even {input.web}).
        var command = Assert.Single(claudeCalls);
        Assert.Equal("Read,Glob,Grep,WebSearch,WebFetch", command[command.ToList().IndexOf("--tools") + 1]);
        Assert.Equal("Read,Glob,Grep,WebSearch,WebFetch", command[command.ToList().IndexOf("--allowedTools") + 1]);
        Assert.Equal("{\"not\": \"a placeholder\"} {input.web}", command[^1]);
        Assert.Contains("Do this task for Alex Morgan:\nCompare the two Bluebell quotes.", prompts[0]);

        // The output: frontmatter, the marker, the result; committed alone.
        var name = "2026-12-12-compare-the-two-bluebell-quotes";
        var text = File.ReadAllText(Output(name));
        Assert.Equal("""
            ---
            status: draft
            task: "Compare the two Bluebell quotes."
            kind: compare
            web: Read,Glob,Grep,WebSearch,WebFetch
            sources: ["projects/bluebell.md","https://example.com/pricing"]
            data-sensitivity: internal
            questions: []
            done: ["Both quotes read and compared"]
            not-done: []
            check: ["The install dates are from the email of 3 Dec"]
            ---
            [DRAFT]
            ## Bluebell quotes compared
            Example Ltd's quote is cheaper over three years; the other has the shorter install.
            - Recommend Example Ltd, if the install date can move.

            """.Replace("\r\n", "\n"), text);
        Assert.Equal(head, Git("rev-parse", "HEAD~1").Trim());
        Assert.Equal($"assistant/tasks/{name}.md\n", Git("show", "--name-only", "--format=", "HEAD"));
        Assert.StartsWith($"Task {name}: compare [DRAFT]\n", Git("log", "-1", "--format=%B"));

        // The after-step was given the output, and what it said is on the check item.
        var step = Assert.Single(steps);
        Assert.Equal(["landed", "--output", Output(name)], step.Skip(1));
        var item = Assert.Single(Items())!.AsObject();
        Assert.Equal(("tasks", "check", "Check the task: Compare the two Bluebell quotes"), ((string?)item["source"], (string?)item["type"], (string?)item["title"]));
        Assert.Equal($"assistant/tasks/{name}.md", (string?)item["file"]);
        Assert.Equal("moved to Check it; 2 sources found", (string?)item["checks"]);
        Assert.False(File.Exists(input));

        // Queued again without --force: the output is there, so nothing is done.
        input = Input(name);
        Assert.Equal(0, Job("task-compare", input).Code);
        Assert.Single(claudeCalls);
    }

    [Fact]
    public void A_task_with_questions_has_no_check_item_and_a_continue_with_force_replaces_its_output()
    {
        var name = "2026-12-12-compare-the-two-bluebell-quotes";
        var (code, output, errors) = Cli1(["--config", Config, "job", "task-compare", "--input", Input(name, web: false)],
            claude: (command, _) => { claudeCalls.Add(command); return new JsonObject { ["result"] = Asking }; },
            landed: (0, "moved to Needs you; tasks/question raised"));
        Assert.True(code == 0, errors + output);
        Assert.Equal("Read,Glob,Grep", claudeCalls[0][claudeCalls[0].ToList().IndexOf("--tools") + 1]);   // no web
        var first = File.ReadAllText(Output(name));
        Assert.Contains("questions: [\"Which quote is the second one? It isn't in the folder; my best guess is the 3 Dec email.\"]", first);
        Assert.Contains("web: Read,Glob,Grep\n", first);
        Assert.Empty(Items());                                                // unless = "{QUESTIONS}": the helper raises the question
        Assert.Single(steps);                                                 // ...from the after-step, which ran

        // The rerun with the answers: --force runs it although its output is there, and replaces it (git keeps the old).
        Assert.Equal(0, Cli1(["--config", Config, "job", "task-compare", "--input", Input(name, web: false), "--force"]).Code);
        var second = File.ReadAllText(Output(name));
        Assert.Contains("questions: []", second);
        Assert.Contains("## Bluebell quotes compared\n", second);
        Assert.Equal("check", (string?)Assert.Single(Items())!["type"]);
        Assert.Contains("(part done)", Git("show", "HEAD~1:assistant/tasks/" + name + ".md"));
    }

    [Fact]
    public void A_pick_the_input_does_not_match_fails_the_job_before_Claude_and_otherwise_is_the_fallback()
    {
        var input = Input("c1", web: null);   // no web field at all
        var (code, _, errors) = Job("task-compare", input);
        Assert.Equal(1, code);
        Assert.Contains("pick tools: '' isn't one of true, false, and there's no otherwise", errors);
        Assert.Empty(claudeCalls);
        Assert.Empty(steps);
        Assert.Equal("failed", (string?)Assert.Single(Items())!["type"]);
        Assert.True(File.Exists(input));   // kept for the rerun
        var tried = Job("task-compare", input, "--prepare-only");     // a try says so, with no item
        Assert.Equal(1, tried.Code);
        Assert.Contains("couldn't prepare the job: pick tools: ''", tried.Err);
        Assert.Single(Items());

        File.WriteAllText(Config, SettingsText().Replace("\r\n", "\n").Replace("false = \"Read,Glob,Grep\" }", "false = \"Read,Glob,Grep\" }, otherwise = \"Read\""));
        Assert.Equal(0, Job("task-compare", input).Code);
        Assert.Equal("Read", claudeCalls[0][claudeCalls[0].ToList().IndexOf("--tools") + 1]);
    }

    [Fact]
    public void A_task_too_big_for_its_kind_skips_with_no_output_and_no_after_step()
    {
        var input = Input("c1");
        var (code, output, _) = Cli1(["--config", Config, "job", "task-compare", "--input", input],
            claude: (_, _) => new JsonObject { ["result"] = "SKIP: too big: split it into the price and the install dates" });
        Assert.Equal(0, code);
        Assert.Contains("skipped: too big", output);
        Assert.False(File.Exists(Output("c1")));
        Assert.Empty(steps);
        var item = Assert.Single(Items())!;
        Assert.Equal(("skipped", "too big: split it into the price and the install dates"), ((string?)item["type"], (string?)item["reason"]));
    }
}
