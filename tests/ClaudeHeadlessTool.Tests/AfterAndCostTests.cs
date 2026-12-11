using System.Diagnostics;
using System.Text.Json.Nodes;
using ClaudeHeadless;

namespace ClaudeHeadlessTool.Tests;

/// <summary>0.12.0: [[job.after]] steps run once the output is written, the run's cost in the receipt ({run} and
/// {run.*}), %VARIABLES% in the claude, each and after arguments, and {item:json}; with the settings a scheduled,
/// read-only "look across the folder" job uses (a pack step that may have nothing to do, optional sections, drafts
/// applied by a command and committed with commit_changed, and slots from its schedules). An invented folder (a git
/// repository), a fake Claude and a fake helper tool.</summary>
public sealed class AfterAndCostTests : IDisposable
{
    private readonly string root = TestTemp.NewFolder("after-cost");
    private readonly string lockName = "ch-" + Guid.NewGuid().ToString("N")[..8];
    private readonly List<IReadOnlyList<string>> claudeCalls = [];
    private readonly List<IReadOnlyList<string>> steps = [];
    private readonly List<bool> receiptThereAtPublish = [];

    private const string Reply = """
        NOTE:
        ## Ready for you
        - A reply to Ann Lee about the tag list: comms/replies/2026-12-10-ann-lee-tag-list.md
        DRAFTS:
        {"who": "Ann Lee", "chat": "19:abc@thread.v2", "text": "Thanks Ann, Thursday works."}
        NOW:
        none
        """;

    private string Settings(string extra = "") => SettingsText(extra).Replace("\r\n", "\n");

    private string SettingsText(string extra) => $$"""
        [git]
        repo = ".."
        push = false
        trailers = ["Co-Authored-By: Test <test@example.com>"]

        [review]
        file = "%EA_LOCAL%/pending.json"
        lock = "{{lockName}}"

        [[job]]
        name = "look-across"
        prompt = "look/prompt.md"
        output = "%EA_LOCAL%/look/runs/{date:yyyy-MM-dd}-{input.slot}.md"
        work = ".."
        claude = ["-p", "--output-format", "json", "--model", "sonnet", "--tools", "Read,Glob,Grep", "--restricted",
                  "--add-dir", "%EA_LOCAL%/look/pack", "--append-system-prompt", "50% of %NOT_A_VARIABLE% costs $5"]
        sections = ["NOTE", "DRAFTS?", "CHASES?", "NOW?"]
        body = "NOTE"
        commit_changed = ["comms/replies/*.md"]
        commit = "Replies drafted by the {input.slot} look across the folder"
        frontmatter = ["slot: {input.slot:json}", "cost_usd: {run.cost_usd}?", "turns: {run.turns}", "claude_turns: {run.claude_turns}", "model: {run.model}?",
                       "input_tokens: {run.input_tokens}", "output_tokens: {run.output_tokens}", "cache_read_tokens: {run.cache_read_tokens}",
                       "cache_creation_tokens: {run.cache_creation_tokens}", "duration_ms: {run.duration_ms}", "drafts: {drafts.applied:json}"]
        failed = { source = "look", type = "failed", title = "The {input.slot} look across failed", error = "{error}", rerun = "helper publish --run {output}" }
        {{extra}}

        [[job.prepare]]
        run = ["%LOCALAPPDATA%/Programs/helper/helper.exe", "pack", "--folder", "..", "--slot", "{input.slot}"]
        nothing_to_do_exit = 3

        [[job.each]]
        name = "drafts"
        section = "DRAFTS"
        label = "{item.who}"
        run = ["%LOCALAPPDATA%/Programs/helper/helper.exe", "apply", "--folder", "..", "--item", "{item:json}", "--pack", "%EA_LOCAL%/look/pack"]

        [[job.after]]
        run = ["%LOCALAPPDATA%/Programs/helper/helper.exe", "publish", "--folder", "..", "--run", "{output}", "--cost", "{run.cost_usd}", "--usage", "{run:json}"]

        [[job.after]]
        name = "tidy"
        run = ["%LOCALAPPDATA%/Programs/helper/helper.exe", "tidy", "--slot", "{input.slot}"]

        [[job.schedule]]
        on = "weekdays"
        at = "10:30"
        input = { slot = "1030" }

        [[job.schedule]]
        on = "weekdays"
        at = "13:30"
        input = { slot = "1330" }
        """;

    public AfterAndCostTests()
    {
        Directory.CreateDirectory(Path.Combine(Folder, "config", "look"));
        Write("inbox/waiting.md", "# Waiting\n");
        Write("comms/replies/.keep", "");
        Git("init", "-q", "-b", "main");
        Git("config", "user.name", "Test");
        Git("config", "user.email", "test@example.com");
        Git("config", "commit.gpgsign", "false");
        Git("config", "core.autocrlf", "false");
        Git("add", "-A");
        Git("commit", "-q", "-m", "The fixture");
        Write("inbox/waiting.md", "# Waiting\n\nSomeone's work in progress.\n");   // uncommitted, not the job's
        File.WriteAllText(Config, Settings());
        File.WriteAllText(Path.Combine(Folder, "config", "look", "prompt.md"), "Look across the folder at {input.slot}.\n");
        Request("1030");
    }

    public void Dispose() => TestTemp.Delete(root);

    private string Folder => Path.Combine(root, "folder");
    private string Local => Path.Combine(root, "local");
    private string Config => Path.Combine(Folder, "config", "claude-headless.toml");
    private string Input => Path.Combine(root, "scheduled", "look-across-20261210-1030.json");
    private string Receipt => Path.Combine(Local, "look", "runs", "2026-12-10-1030.md");
    private string ReviewFile => Path.Combine(Local, "pending.json");
    private const string DraftFile = "comms/replies/2026-12-10-ann-lee-tag-list.md";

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

    private void Request(string slot)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Input)!);
        File.WriteAllText(Input, new JsonObject
        {
            ["received"] = "2026-12-10T10:30:00", ["queued"] = "2026-12-10T10:31:00", ["schedule"] = "weekdays 10:30", ["slot"] = slot,
        }.ToJsonString());
    }

    private static JsonObject Result(string reply, double? cost = 0.7012, string? model = "claude-sonnet-x")
    {
        var result = new JsonObject
        {
            ["result"] = reply, ["session_id"] = "s-1", ["num_turns"] = 6, ["duration_ms"] = 41000,
            ["usage"] = new JsonObject { ["input_tokens"] = 12, ["output_tokens"] = 900, ["cache_read_input_tokens"] = 50000, ["cache_creation_input_tokens"] = 8000 },
        };
        if (cost is { } c)
            result["total_cost_usd"] = c;
        if (model is not null)
            result["modelUsage"] = new JsonObject
            {
                ["claude-small-x"] = new JsonObject { ["costUSD"] = 0.01 },
                [model] = new JsonObject { ["costUSD"] = (cost ?? 0) - 0.01 },
            };
        return result;
    }

    private sealed class FakeClaude(Func<IReadOnlyList<string>, JsonObject> answer) : IClaudeRunner
    {
        public JsonObject Run(IReadOnlyList<string> command, string prompt, string cwd, TimeSpan timeout) => answer(command);
    }

    /// <summary>The helper tool, faked: pack says what it's told to; apply writes the draft into the folder (as the real
    /// one would, uncommitted); publish records whether the receipt is there yet; tidy says what it's told to.</summary>
    private (int, string) Helper(IReadOnlyList<string> argv, (int, string) pack, (int, string) publish, (int, string) tidy)
    {
        steps.Add(argv);
        switch (argv[1])
        {
            case "pack":
                return pack;
            case "apply":
                Write(DraftFile, "---\nstatus: draft\n---\n[DRAFT]\nThanks Ann, Thursday works.\n");
                return (0, "drafted");
            case "publish":
                receiptThereAtPublish.Add(File.Exists(argv[argv.ToList().IndexOf("--run") + 1]));
                return publish;
            default:
                return tidy;
        }
    }

    private (int Code, string Out, string Err) Run(Func<IReadOnlyList<string>, JsonObject>? claude = null, (int, string)? pack = null,
        (int, string)? publish = null, (int, string)? tidy = null, params string[] extra)
    {
        var output = new StringWriter { NewLine = "\n" };
        var errors = new StringWriter { NewLine = "\n" };
        var code = Cli.Run(["--config", Config, "job", "look-across", "--input", Input, .. extra], new CliHost
        {
            Out = output, Err = errors, Env = Env, Queue = new JobQueue(Path.Combine(root, "headless")),
            Claude = new FakeClaude(claude ?? (command => { claudeCalls.Add(command); return Result(Reply); })),
            RunStep = (argv, _) => Helper(argv, pack ?? (0, "packed"), publish ?? (0, "published"), tidy ?? (0, "")),
            Today = () => new DateOnly(2026, 12, 10),
            Self = () => ["claude-headless.exe", "job", "look-across", "--input", Input],
        });
        return (code, output.ToString(), errors.ToString());
    }

    private JsonArray Queue() => File.Exists(ReviewFile) ? JsonNode.Parse(File.ReadAllText(ReviewFile))!["items"]!.AsArray() : [];

    private static string Line(string text, string key) =>
        text.Replace("\r\n", "\n").Split('\n').Single(l => l.StartsWith(key + ": ", StringComparison.Ordinal))[(key.Length + 2)..];

    [Fact]
    public void After_steps_run_once_the_output_is_written_and_committed_and_the_receipt_has_the_runs_cost()
    {
        var head = Git("rev-parse", "HEAD").Trim();
        var (code, output, errors) = Run();
        Assert.True(code == 0, errors + output);

        // Claude's arguments: %EA_LOCAL% put in; an unknown %...%, a lone % and $5 left as they are.
        var command = Assert.Single(claudeCalls);
        Assert.Equal(Path.Combine(Local, "look", "pack").Replace('\\', '/'), command[command.ToList().IndexOf("--add-dir") + 1].Replace('\\', '/'));
        Assert.Equal("50% of %NOT_A_VARIABLE% costs $5", command[^1]);

        // The steps in order: pack (the slot from the schedule's input), apply (the whole item as JSON, and %EA_LOCAL% in
        // an argument), then publish (the receipt's full path, already written) and tidy.
        Assert.Equal(["pack", "apply", "publish", "tidy"], steps.Select(s => s[1]));
        Assert.All(steps, s => Assert.EndsWith(Path.Combine("appdata", "Programs", "helper", "helper.exe"), s[0]));
        Assert.Equal(["--folder", "..", "--slot", "1030"], steps[0].Skip(2));
        var item = JsonNode.Parse(steps[1][steps[1].ToList().IndexOf("--item") + 1])!.AsObject();
        Assert.Equal(("Ann Lee", "19:abc@thread.v2", "Thanks Ann, Thursday works."), ((string?)item["who"], (string?)item["chat"], (string?)item["text"]));
        Assert.Equal(Path.Combine(Local, "look", "pack").Replace('\\', '/'), steps[1][^1].Replace('\\', '/'));
        Assert.Equal(["--folder", "..", "--run", Receipt, "--cost", "0.7012"], steps[2].Skip(2).Take(6));
        var run = JsonNode.Parse(steps[2][^1])!.AsObject();   // {run:json}: all of it, for a command
        Assert.Equal(0.7012, (double)run["cost_usd"]!);
        Assert.Equal((1, 6L, "claude-sonnet-x"), ((int)run["turns"]!, (long)run["claude_turns"]!, (string?)run["model"]));
        Assert.Equal(["claude-small-x", "claude-sonnet-x"], run["models"]!.AsArray().Select(m => (string?)m));
        Assert.Equal((12L, 900L, 50000L, 8000L, 41000L), ((long)run["input_tokens"]!, (long)run["output_tokens"]!,
            (long)run["cache_read_tokens"]!, (long)run["cache_creation_tokens"]!, (long)run["duration_ms"]!));
        Assert.Equal([true], receiptThereAtPublish);
        Assert.Equal(["--slot", "1030"], steps[3].Skip(2));
        Assert.Contains("job look-across: after: helper done: published", output);
        Assert.Contains("job look-across: after: tidy done", output);

        // The draft apply wrote is committed, and nothing else (not the work in progress that was already there).
        Assert.Equal(head, Git("rev-parse", "HEAD~1").Trim());
        Assert.Equal(DraftFile + "\n", Git("show", "--name-only", "--format=", "HEAD"));
        Assert.StartsWith("Replies drafted by the 1030 look across the folder\n", Git("log", "-1", "--format=%B"));
        Assert.Equal(" M inbox/waiting.md\n", Git("status", "--porcelain", "--untracked-files=no"));

        // The receipt: the cost, the turns, the model that cost the most and the tokens, a line each, as the settings say.
        var receipt = File.ReadAllText(Receipt);
        Assert.StartsWith("---\nslot: \"1030\"\ncost_usd: 0.7012\nturns: 1\nclaude_turns: 6\nmodel: claude-sonnet-x\ninput_tokens: 12\n" +
                          "output_tokens: 900\ncache_read_tokens: 50000\ncache_creation_tokens: 8000\nduration_ms: 41000\ndrafts: [\"Ann Lee\"]\n---\n## Ready for you", receipt);
        Assert.DoesNotContain("quoted", output);   // every line reads as it is
        Assert.Contains("job look-across: the run: $0.70 (1 turn, 6 Claude turns, claude-sonnet-x)", output);

        Assert.Empty(Queue());
        Assert.False(File.Exists(Input));
    }

    [Fact]
    public void A_failing_after_step_raises_the_failed_item_and_leaves_the_output_as_written()
    {
        var (code, output, errors) = Run(publish: (2, "today.md is open elsewhere"));
        Assert.Equal(1, code);
        Assert.True(File.Exists(Receipt));
        Assert.Contains("## Ready for you", File.ReadAllText(Receipt));
        Assert.Equal(DraftFile + "\n", Git("show", "--name-only", "--format=", "HEAD"));   // committed all the same
        Assert.Equal(["pack", "apply", "publish"], steps.Select(s => s[1]));   // tidy, after it, not run
        Assert.Contains("after step helper exited 2: today.md is open elsewhere (the 1 after it not run)", output);
        Assert.Contains("stays as written", output);
        Assert.Contains("couldn't run the job: after step helper exited 2", errors);
        var failed = Assert.Single(Queue())!.AsObject();
        Assert.Equal(("look", "failed", "The 1030 look across failed"), ((string?)failed["source"], (string?)failed["type"], (string?)failed["title"]));
        Assert.Equal("after step helper exited 2: today.md is open elsewhere (the 1 after it not run)", (string?)failed["error"]);
        Assert.Equal($"helper publish --run {Receipt}", (string?)failed["rerun"]);   // outside the folder: its full path
        Assert.False(File.Exists(Input));   // a rerun would find the output there: the after-step's own command is the rerun

        // A step that can't be started is the same.
        File.Delete(Receipt);
        Request("1030");
        steps.Clear();
        var output2 = new StringWriter { NewLine = "\n" };
        Assert.Equal(1, Cli.Run(["--config", Config, "job", "look-across", "--input", Input], new CliHost
        {
            Out = output2, Err = output2, Env = Env, Queue = new JobQueue(Path.Combine(root, "headless")),
            Claude = new FakeClaude(_ => Result(Reply)),
            RunStep = (argv, _) => argv[1] == "tidy" ? throw new System.ComponentModel.Win32Exception(2, "The system cannot find the file specified") : Helper(argv, (0, ""), (0, ""), (0, "")),
            Today = () => new DateOnly(2026, 12, 10),
        }));
        Assert.Contains("after step tidy couldn't run: The system cannot find the file specified", output2.ToString());
        Assert.DoesNotContain("not run)", output2.ToString());   // the last one: none after it
    }

    [Fact]
    public void Nothing_to_do_from_the_pack_step_asks_no_Claude_and_runs_no_after_step()
    {
        var (code, output, _) = Run(pack: (3, "nothing new since 10:30"));
        Assert.Equal(0, code);
        Assert.Empty(claudeCalls);
        Assert.Equal(["pack"], steps.Select(s => s[1]));
        Assert.Contains("job look-across: nothing to do: nothing new since 10:30", output);
        Assert.False(File.Exists(Receipt));
        Assert.Empty(Queue());
        Assert.False(File.Exists(Input));

        Request("1030");   // any other exit is a failure, with no after-step either
        Assert.Equal(1, Run(pack: (1, "no folder")).Code);
        Assert.Equal(["pack", "pack"], steps.Select(s => s[1]));
        Assert.Equal("failed", (string?)Assert.Single(Queue())!["type"]);
    }

    [Fact]
    public void Optional_sections_may_be_missing_and_out_runs_no_after_step()
    {
        var (code, output, errors) = Run(_ => Result("NOTE:\n## Due\n- Nothing due today\n"));
        Assert.True(code == 0, errors + output);
        Assert.Equal(["pack", "publish", "tidy"], steps.Select(s => s[1]));   // no DRAFTS: nothing applied
        Assert.Equal("[]", Line(File.ReadAllText(Receipt), "drafts"));
        Assert.Contains("job look-across: nothing changed to commit", output);

        Request("1030");
        steps.Clear();
        var elsewhere = Path.Combine(root, "try.md");
        Assert.Equal(0, Run(_ => Result(Reply), extra: ["--out", elsewhere]).Code);
        Assert.Equal(["pack"], steps.Select(s => s[1]));   // --out is a try: no each-step, no after-step
        Assert.Contains("## Ready for you", File.ReadAllText(elsewhere));
        Assert.True(File.Exists(Input));
    }

    [Fact]
    public void With_no_cost_or_models_given_the_model_is_the_claude_arguments_and_the_cost_line_is_left_out()
    {
        var (code, output, errors) = Run(_ => Result("NOTE:\n- quiet\n", cost: null, model: null));
        Assert.True(code == 0, errors + output);
        var receipt = File.ReadAllText(Receipt);
        Assert.DoesNotContain("cost_usd: ", receipt);
        Assert.Equal("sonnet", Line(receipt, "model"));
        var run = JsonNode.Parse(steps.Single(s => s[1] == "publish")[^1])!.AsObject();
        Assert.Null(run["cost_usd"]);
        Assert.Empty(run["models"]!.AsArray());
        Assert.Equal(["--folder", "..", "--run", Receipt], steps.Single(s => s[1] == "publish").Skip(2).Take(4));
        Assert.Equal("", steps.Single(s => s[1] == "publish")[^3]);   // "{run.cost_usd}", with no cost: an empty argument
        Assert.Contains("job look-across: the run: cost not given (1 turn, 6 Claude turns, sonnet)", output);
    }

    [Fact]
    public void The_cost_of_a_conversation_counts_the_turns_before_a_usage_limit()
    {
        File.WriteAllText(Config, Settings().Replace("prompt = \"look/prompt.md\"\n", "")
            .Replace("[[job.prepare]]", "[[job.turn]]\nprompt = \"look/prompt.md\"\n[[job.turn]]\ntext = \"Now the drafts.\"\n\n[[job.prepare]]"));
        var reset = DateTimeOffset.Now.AddMinutes(-1);   // already passed, so the rerun can go
        var calls = 0;
        JsonObject Answer(IReadOnlyList<string> command)
        {
            calls++;
            if (calls == 1)
                return Result("first look", cost: 0.5, model: "claude-opus-x");
            if (calls == 2)
                throw new LimitReachedException(reset, "limit");
            return Result(Reply, cost: 0.25, model: "claude-opus-x");
        }
        var (first, said, _) = Run(Answer);
        Assert.Equal(0, first);
        Assert.Contains("usage limit at turn 2", said);
        Assert.False(File.Exists(Receipt));
        var (code, output, errors) = Run(Answer);
        Assert.True(code == 0, errors + output);
        Assert.Contains("carrying on from turn 2", output);
        var run = JsonNode.Parse(steps.Single(s => s[1] == "publish")[^1])!.AsObject();
        Assert.Equal("0.75", Line(File.ReadAllText(Receipt), "cost_usd"));
        Assert.Equal((0.75, 2, 12L), ((double)run["cost_usd"]!, (int)run["turns"]!, (long)run["claude_turns"]!));
        Assert.Equal(("claude-opus-x", 24L), ((string?)run["model"], (long)run["input_tokens"]!));
        Assert.Contains("the run: $0.75 (2 turns, 12 Claude turns, claude-opus-x)", output);
    }

    [Fact]
    public void Each_schedule_queues_the_job_with_its_slot()
    {
        var home = Path.Combine(root, "headless");
        new JobQueue(home).Remember(DateTimeOffset.Now.AddHours(3));   // a usage limit, so run-queue runs nothing
        CliHost Host(DateTime now) => new()
        {
            Out = TextWriter.Null, Err = TextWriter.Null, Env = Env, Queue = new JobQueue(home), Now = () => now,
            ScheduledExe = () => "claude-headless-background.exe", Notify = (_, _) => { },
        };
        Assert.Equal(0, Cli.Run(["--config", Config, "schedule", "on"], Host(new DateTime(2026, 12, 10, 9, 0, 0))));
        Cli.Run(["run-queue"], Host(new DateTime(2026, 12, 10, 14, 0, 0)));   // asleep through both: each queued once
        var slots = new JobQueue(home).Pending().Select(j => JsonNode.Parse(File.ReadAllText(j.Argv[^1]))!["slot"]!.ToString()).Order().ToList();
        Assert.Equal(["1030", "1330"], slots);
    }

    [Theory]
    [InlineData("[[job.after]]\nrun = [\"x\"]\nwhen = \"always\"", "[[job.after]] has an unknown setting 'when' (known: run, name)")]
    [InlineData("[[job.after]]\nname = \"publish\"", "[[job.after]] needs run, a command")]
    [InlineData("[[job.after]]\nrun = [\"a/x.exe\"]\n[[job.after]]\nrun = [\"b/x.exe\"]", "has two [[job.after]] called x (give each a name)")]
    public void After_settings_it_can_not_use_are_refused(string after, string error)
    {
        File.WriteAllText(Config, Settings().Replace("[[job.after]]\nname = \"tidy\"", after + "\n[[job.after]]\nname = \"tidy\""));
        var errors = new StringWriter();
        Assert.Equal(2, Cli.Run(["--config", Config, "job", "look-across", "--input", Input], new CliHost { Out = TextWriter.Null, Err = errors, Env = Env }));
        Assert.Contains(error, errors.ToString());
    }

    [Theory]
    [InlineData("%EA_LOCAL%/pack", "C:/local/pack")]
    [InlineData("%UNKNOWN%/x", "%UNKNOWN%/x")]
    [InlineData("50% off, $EA_LOCAL and ~", "50% off, $EA_LOCAL and ~")]
    [InlineData("{\"id\": \"%\"}", "{\"id\": \"%\"}")]
    public void Variables_in_arguments_are_only_percent_names_it_knows(string text, string expanded) =>
        Assert.Equal(expanded, Jobs.ExpandVariables(text, name => name.Equals("EA_LOCAL", StringComparison.OrdinalIgnoreCase) ? "C:/local" : null));
}
