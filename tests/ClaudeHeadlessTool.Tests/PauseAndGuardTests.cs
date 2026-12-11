using System.Text.Json.Nodes;
using BackgroundTools.Outbound;
using ClaudeHeadless;
using WinBackground;

namespace ClaudeHeadlessTool.Tests;

/// <summary>0.13.0: right-hand's pause and the outbound guard's need-to-know terms. A job with pause = true is held
/// while paused (unattended: raised as pause/held; by hand: goes under a soft pause, exit 2 under a hard one), before
/// it's prepared and again before its reply is applied; other jobs carry on. need_to_know puts the guard's block in the
/// first turn's prompt; every line logged or printed and every review item has a term as its alias. Invented names and
/// terms only ("Bluebell", "code name A"); a fake Claude and a fake helper tool.</summary>
public sealed class PauseAndGuardTests : IDisposable
{
    private readonly string root = TestTemp.NewFolder("pause-guard");
    private readonly string lockName = "ch-" + Guid.NewGuid().ToString("N")[..8];
    private readonly List<string> prompts = [];
    private readonly List<IReadOnlyList<string>> steps = [];

    private const string Term = "Bluebell";
    private const string Alias = "code name A";

    private const string Reply = """
        NOTE:
        ## Ready for you
        - A reply to Alex Morgan about the rota
        DRAFTS:
        {"who": "Alex Morgan", "text": "Thanks Alex, Thursday works."}
        """;

    public PauseAndGuardTests()
    {
        Directory.CreateDirectory(Path.Combine(Folder, "config", "look"));
        WriteSettings();
        File.WriteAllText(Path.Combine(Folder, "config", "look", "prompt.md"),
            "Look across the folder at {input.slot}, and keep to these rules.\n\n<pack>\n{input.slot}\n</pack>\n");
        Request(scheduled: true);
    }

    public void Dispose() => TestTemp.Delete(root);

    private string Folder => Path.Combine(root, "folder");
    private string Local => Path.Combine(root, "local");
    private string ConfigDir => Path.Combine(Folder, "config");
    private string Config => Path.Combine(ConfigDir, "claude-headless.toml");
    private string Input => Path.Combine(root, "scheduled", "look-across-20261210-1030.json");
    private string Output => Path.Combine(Local, "look", "runs", "2026-12-10-1030.md");
    private string ReviewFile => Path.Combine(Local, "pending.json");
    private string LogFile => Path.Combine(Local, "claude-headless.log");
    private string PausePath => Path.Combine(Local, "pause.json");

    private void WriteSettings(string job = "pause = true", string top = "")
    {
        File.WriteAllText(Config, $$"""
            log_file = "%EA_LOCAL%/claude-headless.log"
            pause_file = "%EA_LOCAL%/pause.json"
            {{top}}

            [review]
            file = "%EA_LOCAL%/pending.json"
            lock = "{{lockName}}"

            [[job]]
            name = "look-across"
            prompt = "look/prompt.md"
            output = "%EA_LOCAL%/look/runs/{date:yyyy-MM-dd}-{input.slot}.md"
            work = "%EA_LOCAL%/look/work"
            sections = ["NOTE", "DRAFTS?"]
            body = "NOTE"
            frontmatter = ["slot: {input.slot:json}", "drafts: {drafts.applied:json}"]
            review = { source = "look", type = "done", title = "Look across {input.slot}: {drafts.applied}" }
            failed = { source = "look", type = "failed", title = "The {input.slot} look across failed", error = "{error}" }
            {{job}}

            [[job.prepare]]
            run = ["helper", "pack", "--slot", "{input.slot}"]

            [[job.each]]
            name = "drafts"
            section = "DRAFTS"
            label = "{item.who}: {item.text}"
            run = ["helper", "apply", "--item", "{item:json}"]

            [[job.after]]
            run = ["helper", "publish", "--run", "{output}"]
            """.Replace("\r\n", "\n"));
    }

    /// <summary>The input: one a schedule wrote (its "schedule" field), or one queued by something else.</summary>
    private void Request(bool scheduled)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Input)!);
        var input = new JsonObject { ["received"] = "2026-12-10T10:30:00", ["slot"] = "1030" };
        if (scheduled)
            input["schedule"] = "weekdays 10:30";
        File.WriteAllText(Input, input.ToJsonString());
    }

    private void GuardTiers(string? owner)
    {
        File.WriteAllText(Path.Combine(ConfigDir, "outbound-guard-kit.toml"), OutboundGuard.KitTierText);
        if (owner is not null)
            File.WriteAllText(Path.Combine(ConfigDir, "outbound-guard.toml"), owner);
    }

    private const string OwnerTier = """
        [[term]]
        alias = "code name A"
        term = "Bluebell"
        heard = ["blue bell"]
        why = "Need-to-know (a test, 11 Dec 2026)"
        """;

    private void Pause(IReadOnlyCollection<string>? tools = null, bool hard = false) =>
        PauseFile.Pause(PausePath, tools, DateTimeOffset.Now.AddMinutes(-1), reason: "a test", hard: hard);

    private string? Env(string name) => name switch
    {
        "EA_LOCAL" => Local,
        "LOCALAPPDATA" => Path.Combine(root, "appdata"),
        _ => null,
    };

    private sealed class FakeClaude(Func<string, JsonObject> answer) : IClaudeRunner
    {
        public JsonObject Run(IReadOnlyList<string> command, string prompt, string cwd, TimeSpan timeout) => answer(prompt);
    }

    private static JsonObject Result(string reply) => new() { ["result"] = reply, ["session_id"] = "s-1", ["total_cost_usd"] = 0.2 };

    private (int Code, string Out, string Err) Run(Actor by, Func<string, JsonObject>? claude = null, params string[] extra)
    {
        var output = new StringWriter { NewLine = "\n" };
        var errors = new StringWriter { NewLine = "\n" };
        var code = Cli.Run(["--config", Config, "job", "look-across", "--input", Input, .. extra], new CliHost
        {
            Out = output, Err = errors, Env = Env, Queue = new JobQueue(Path.Combine(root, "headless")), By = by,
            Claude = new FakeClaude(claude ?? (prompt => { prompts.Add(prompt); return Result(Reply); })),
            RunStep = (argv, _) => { steps.Add(argv); return (0, argv[1] == "apply" ? "drafted" : "done"); },
            Today = () => new DateOnly(2026, 12, 10),
            Self = () => ["claude-headless.exe", "job", "look-across", "--input", Input],
        });
        return (code, output.ToString(), errors.ToString());
    }

    private JsonArray Items() => File.Exists(ReviewFile) ? JsonNode.Parse(File.ReadAllText(ReviewFile))!["items"]!.AsArray() : [];

    private JsonObject? Held() => Items().OfType<JsonObject>().SingleOrDefault(i => (string?)i["source"] == "pause" && (string?)i["type"] == "held");

    private string Log() => File.Exists(LogFile) ? File.ReadAllText(LogFile) : "";

    // ---- pause -----------------------------------------------------------------------------------------------------

    [Fact]
    public void Not_paused_a_pause_job_runs_as_any_other()
    {
        var (code, output, errors) = Run(Actor.Auto);
        Assert.True(code == 0, errors + output);
        Assert.Single(prompts);
        Assert.Equal(["pack", "apply", "publish"], steps.Select(s => s[1]));
        Assert.True(File.Exists(Output));
        Assert.Null(Held());
    }

    [Fact]
    public void Paused_an_unattended_run_is_held_before_anything_is_prepared_and_raised_as_pause_held()
    {
        Pause();
        var (code, output, errors) = Run(Actor.Auto);
        Assert.True(code == 0, errors + output);
        Assert.Empty(prompts);                 // Claude never asked
        Assert.Empty(steps);                   // nothing prepared, applied or published
        Assert.False(File.Exists(Output));
        Assert.False(File.Exists(Input));      // a scheduled run isn't replayed: its schedule makes the next one
        var held = Held()!;
        Assert.Equal("claude-headless", (string?)held["tool"]);
        Assert.Equal("claude-headless: 1 look-across run held while paused", (string?)held["title"]);
        Assert.Contains("held while paused; not replayed", Log());

        Request(scheduled: true);
        Run(Actor.Auto);
        Assert.Equal("claude-headless: 2 look-across runs held while paused", (string?)Held()!["title"]);   // one item, its count kept current
        Assert.DoesNotContain(Items().OfType<JsonObject>(), i => (string?)i["type"] == "failed");
    }

    [Fact]
    public void A_held_run_whose_input_wasnt_from_a_schedule_keeps_it_for_a_run_by_hand()
    {
        Request(scheduled: false);
        Pause();
        var (code, _, _) = Run(Actor.Auto);
        Assert.Equal(0, code);
        Assert.True(File.Exists(Input));
        Assert.Contains("the input is kept: claude-headless --config", Log());
        Assert.NotNull(Held());
    }

    [Fact]
    public void By_hand_a_soft_pause_lets_it_go_and_says_so()
    {
        Pause();
        var (code, output, errors) = Run(Actor.Hand);
        Assert.True(code == 0, errors + output);
        Assert.Contains("because you ran it by hand", output);
        Assert.Equal(["pack", "apply", "publish"], steps.Select(s => s[1]));
        Assert.True(File.Exists(Output));
        Assert.Null(Held());
    }

    [Fact]
    public void By_hand_a_hard_pause_refuses_with_exit_2_and_does_nothing()
    {
        Pause(hard: true);
        var (code, _, errors) = Run(Actor.Hand);
        Assert.Equal(2, code);
        Assert.Contains("right-hand resume", errors);
        Assert.Empty(prompts);
        Assert.Empty(steps);
        Assert.True(File.Exists(Input));       // kept
        Assert.Null(Held());                   // a person is there: exit 2 tells them
    }

    [Fact]
    public void By_auto_on_the_console_is_held_as_the_queue_would_be()
    {
        Pause();
        var (code, _, _) = Run(Actor.Hand, null, "--by", "auto");
        Assert.Equal(0, code);
        Assert.Empty(prompts);
        Assert.NotNull(Held());
    }

    [Fact]
    public void Only_a_pause_over_claude_headless_holds_it()
    {
        Pause(["teams-post"]);
        Run(Actor.Auto);
        Assert.Single(prompts);                // another tool's pause: it runs

        File.Delete(Output);
        Request(scheduled: true);
        Pause(["claude-headless"]);
        Run(Actor.Auto);
        Assert.Single(prompts);                // its own: held
        Assert.NotNull(Held());
    }

    [Fact]
    public void A_job_without_pause_carries_on_while_paused()
    {
        WriteSettings(job: "");
        Pause(hard: true);
        var (code, output, errors) = Run(Actor.Auto);
        Assert.True(code == 0, errors + output);
        Assert.Equal(["pack", "apply", "publish"], steps.Select(s => s[1]));
        Assert.Null(Held());
    }

    [Fact]
    public void A_pause_taken_while_Claude_works_stops_the_reply_being_applied()
    {
        var (code, output, errors) = Run(Actor.Auto, prompt =>
        {
            prompts.Add(prompt);
            Pause();
            return Result(Reply);
        });
        Assert.True(code == 0, errors + output);
        Assert.Equal(["pack"], steps.Select(s => s[1]));   // prepared before the pause; nothing applied or published after it
        Assert.False(File.Exists(Output));
        Assert.Contains("its reply not applied", Log());
        Assert.NotNull(Held());
    }

    [Fact]
    public void A_pause_file_that_wont_read_holds_every_run_by_hand_too()
    {
        Directory.CreateDirectory(Local);
        File.WriteAllText(PausePath, "not json");
        Assert.Equal(0, Run(Actor.Auto).Code);
        Assert.Empty(prompts);
        Assert.Contains("can't be read", (string?)Held()!["title"]);
        Request(scheduled: true);
        Assert.Equal(2, Run(Actor.Hand).Code);
        Assert.Empty(prompts);
    }

    [Fact]
    public void Capabilities_says_pause()
    {
        var output = new StringWriter { NewLine = "\n" };
        Assert.Equal(0, Cli.Run(["capabilities"], new CliHost { Out = output, Err = TextWriter.Null }));
        Assert.Equal("pause\n", output.ToString());
    }

    [Theory]
    [InlineData("pause = \"yes\"", "pause should be true or false")]
    [InlineData("need_to_know = \"prompt\"", "need_to_know should be summary")]
    public void Settings_that_wont_do_are_exit_2(string job, string said)
    {
        WriteSettings(job: job);
        var (code, _, errors) = Run(Actor.Hand);
        Assert.Equal(2, code);
        Assert.Contains(said, errors);
    }

    // ---- the need-to-know terms --------------------------------------------------------------------------------------

    [Fact]
    public void Need_to_know_puts_the_guards_block_after_the_rules_and_before_the_data()
    {
        GuardTiers(OwnerTier);
        WriteSettings(job: "need_to_know = \"shareable\"");
        var (code, output, errors) = Run(Actor.Hand);
        Assert.True(code == 0, errors + output);
        var prompt = Assert.Single(prompts);
        Assert.Contains($"{Alias}: *{Term}* (also heard as *blue bell*)", prompt);   // the model has to see the words
        Assert.Contains("In the LEFT OUT bullets, name what you left out by alias only.", prompt);
        var block = prompt.IndexOf("**Need-to-know terms.**", StringComparison.Ordinal);
        Assert.True(prompt.IndexOf("keep to these rules", StringComparison.Ordinal) < block);
        Assert.True(block < prompt.IndexOf("<pack>", StringComparison.Ordinal));
        Assert.StartsWith(Prompts.DefaultPreamble, prompt);
        Assert.DoesNotContain(Term, output + errors + Log());
    }

    [Fact]
    public void Without_need_to_know_or_without_terms_there_is_no_block()
    {
        GuardTiers(OwnerTier);
        Run(Actor.Hand);
        Assert.DoesNotContain("Need-to-know terms", Assert.Single(prompts));

        File.Delete(Path.Combine(ConfigDir, "outbound-guard.toml"));   // the kit's tier only: no terms
        WriteSettings(job: "need_to_know = \"summary\"");
        File.Delete(Output);
        Request(scheduled: true);
        Assert.Equal(0, Run(Actor.Hand).Code);
        Assert.DoesNotContain("Need-to-know terms", prompts[1]);
    }

    [Fact]
    public void A_guard_that_wont_read_stops_a_need_to_know_job_before_it_is_prepared()
    {
        GuardTiers("[[term]\nalias = ");
        WriteSettings(job: "need_to_know = \"summary\"");
        var (code, _, errors) = Run(Actor.Hand);
        Assert.Equal(1, code);
        Assert.Contains("outbound-guard.toml", errors);
        Assert.Empty(prompts);
        Assert.Empty(steps);
        Assert.Single(Items().OfType<JsonObject>(), i => (string?)i["type"] == "failed");

        WriteSettings();                                  // a job that doesn't need the terms still runs
        Assert.Equal(0, Run(Actor.Hand).Code);
        Assert.Single(prompts);
    }

    [Fact]
    public void A_reply_naming_a_term_reaches_the_log_console_and_review_items_only_as_its_alias()
    {
        GuardTiers(OwnerTier);
        const string Naming = """
            NOTE:
            ## Ready for you
            - The Bluebell rota reply
            DRAFTS:
            {"who": "Sam Rivers", "text": "The blue bell rota is ready."}
            """;
        var (code, output, errors) = Run(Actor.Hand, prompt => { prompts.Add(prompt); return Result(Naming); });
        Assert.True(code == 0, errors + output);
        var done = Assert.Single(Items().OfType<JsonObject>(), i => (string?)i["type"] == "done");
        Assert.Equal($"Look across 1030: Sam Rivers: The [{Alias}] rota is ready.", (string?)done["title"]);
        Assert.Contains(Term, File.ReadAllText(Output));                  // the output is the owner's record: as written
        Assert.Contains("blue bell", steps.Single(s => s[1] == "apply")[^1]);   // and the work is done with the words
        foreach (var text in new[] { output, errors, Log(), File.ReadAllText(ReviewFile) })
        {
            Assert.DoesNotContain(Term, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("blue bell", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void An_error_quoting_Claudes_output_is_redacted_in_the_log_console_and_failed_item()
    {
        GuardTiers(OwnerTier);
        var (code, output, errors) = Run(Actor.Hand, _ => throw new ClaudeRunException("claude reported an error: couldn't read the Bluebell notes"));
        Assert.Equal(1, code);
        var failed = Assert.Single(Items().OfType<JsonObject>(), i => (string?)i["type"] == "failed");
        Assert.Equal($"claude reported an error: couldn't read the [{Alias}] notes", (string?)failed["error"]);
        foreach (var text in new[] { output, errors, Log(), File.ReadAllText(ReviewFile) })
            Assert.DoesNotContain(Term, text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"[{Alias}]", errors);
    }
}
