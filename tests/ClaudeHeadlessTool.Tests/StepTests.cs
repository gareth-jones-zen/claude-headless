using System.Text;
using System.Text.Json.Nodes;
using ClaudeHeadless;

namespace ClaudeHeadlessTool.Tests;

/// <summary>The built-in prepare steps (0.10.0): links, gather, copy with patterns and dates, attachment and pdf, and
/// --prepare-only. The parity tests run made-up inputs (Parity/) through the steps a settings file now declares, and
/// compare the result byte for byte with what the PowerShell scripts they replaced made of the same inputs (the
/// general job's general-prepare.ps1, the weekly-mining job's prepare.ps1 and the broadband job's deck-to-pdf.ps1,
/// run on 11 Dec 2026; the expected files are their output). Today is fixed at that day, as the scripts' windows were.</summary>
public sealed class StepTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 12, 11);
    private static string Parity => Path.Combine(AppContext.BaseDirectory, "Parity");

    private readonly string dir = TestTemp.NewFolder("step-tests");
    private readonly List<(string Prompt, string Cwd)> prompts = [];
    private readonly List<string> pdfs = [];
    private Func<string, byte[]> pdfMaker = path => Encoding.ASCII.GetBytes("%PDF-1.7 made from " + Path.GetFileName(path));

    public void Dispose() => TestTemp.Delete(dir);

    private sealed class FakeClaude(Func<string, string, JsonObject> answer) : IClaudeRunner
    {
        public JsonObject Run(IReadOnlyList<string> command, string prompt, string cwd, TimeSpan timeout) => answer(prompt, cwd);
    }

    private sealed class FakePdf(Func<string, byte[]> make) : IPdfMaker
    {
        public byte[] Convert(string path) => make(path);
    }

    private string P(params string[] parts) => Path.Combine([dir, .. parts]);

    private void Settings(string jobs) => File.WriteAllText(P("config.toml"), $"""
        [review]
        file = "queue/pending.json"
        lock = "ch-step-{Guid.NewGuid().ToString("N")[..8]}"

        {jobs}
        """);

    private (int Code, string Out, string Err) Run(params string[] args)
    {
        var output = new StringWriter { NewLine = "\n" };
        var errors = new StringWriter { NewLine = "\n" };
        var code = Cli.Run(["--config", P("config.toml"), .. args], new CliHost
        {
            Out = output, Err = errors, Env = _ => null, Queue = new JobQueue(P("headless")),
            Claude = new FakeClaude((prompt, cwd) =>
            {
                prompts.Add((prompt, cwd));
                return new JsonObject { ["result"] = "POST:\nA post.\n", ["session_id"] = "s-1" };
            }),
            Pdf = (_, _) => new FakePdf(path => { pdfs.Add(path); return pdfMaker(path); }),
            SignIn = _ => { },
            Notify = (_, _) => { },
            Today = () => Today,
            RunStep = (_, _) => throw new InvalidOperationException("no command steps here"),
        });
        return (code, output.ToString(), errors.ToString());
    }

    private void CopyTree(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    /// <summary>Every file below a folder, by its relative path, with its bytes.</summary>
    private static SortedDictionary<string, byte[]> Tree(string folder) =>
        new(Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(folder, f).Replace('\\', '/'), File.ReadAllBytes), StringComparer.Ordinal);

    private JsonArray? Queue() => File.Exists(P("queue", "pending.json"))
        ? JsonNode.Parse(File.ReadAllText(P("queue", "pending.json")))!["items"]!.AsArray() : null;

    // ---------------------------------------------------------------- general: links and recent posts

    private const string General = """
        [[job]]
        name = "general"
        prompt = "prompt.md"
        context = { links = "work/links.md", recent = "work/recent.md" }
        output = "out/{input.subject:slug}.md"
        work = "work"
        fresh_work = true
        sections = ["POST"]
        body = "POST"
        failed = { source = "team-chat", type = "failed", title = "couldn't draft", reason = "{error}" }

        [[job.prepare]]
        links = "body"
        to = "{work}/links.md"
        empty = "(no links in the email)"
        [[job.prepare]]
        gather = "RECENT/*.md"
        days = 30
        to = "{work}/recent.md"
        empty = "(no posts or drafts in the last 30 days)"
        footer = "(Posts the owner typed straight into Teams aren't here: only those drafted or posted from files.)"
        """;

    [Fact]
    public void General_links_and_recent_posts_match_the_script_byte_for_byte_and_reach_the_prompt()
    {
        Settings(General.Replace("RECENT", "recent"));
        CopyTree(Path.Combine(Parity, "general", "recent"), P("recent"));
        File.Copy(Path.Combine(Parity, "general", "email.json"), P("email.json"));
        File.WriteAllText(P("prompt.md"), "LINKS\n{context.links}\nRECENT\n{context.recent}");

        var (code, _, err) = Run("job", "general", "--input", P("email.json"));
        Assert.True(code == 0, err);
        Assert.Equal(File.ReadAllBytes(Path.Combine(Parity, "general", "expected", "links.md")), File.ReadAllBytes(P("work", "links.md")));
        Assert.Equal(File.ReadAllBytes(Path.Combine(Parity, "general", "expected", "recent.md")), File.ReadAllBytes(P("work", "recent.md")));
        Assert.Equal(["links.md", "recent.md"], Directory.GetFiles(P("work")).Select(Path.GetFileName).Order());
        var prompt = Assert.Single(prompts).Prompt;
        Assert.Contains("LINKS\n- https://forms.office.com/r/AbC123?origin=lprlink   (was a Safe Link)\n- https://intranet.example.com/events/winter-social", prompt);
        Assert.DoesNotContain("safelinks", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("## 2026-11-11-boundary.md", prompt);
        Assert.DoesNotContain("2026-11-10-too-old", prompt);
    }

    [Fact]
    public void General_with_no_links_and_no_folder_matches_the_script()
    {
        Settings(General.Replace("RECENT", "missing"));
        File.Copy(Path.Combine(Parity, "general", "email-no-links.json"), P("email.json"));
        File.WriteAllText(P("prompt.md"), "x");
        var (code, output, err) = Run("job", "general", "--input", P("email.json"), "--prepare-only");
        Assert.True(code == 0, err);
        Assert.Equal(File.ReadAllBytes(Path.Combine(Parity, "general", "expected-none", "links.md")), File.ReadAllBytes(P("work", "links.md")));
        Assert.Equal(File.ReadAllBytes(Path.Combine(Parity, "general", "expected-none", "recent.md")), File.ReadAllBytes(P("work", "recent.md")));
        Assert.Contains("prepared only (--prepare-only), Claude not asked; 2 file(s) in", output);
        Assert.Contains("  links.md (24 bytes)", output);
        Assert.Empty(prompts);
        Assert.True(File.Exists(P("email.json")));   // kept
        Assert.False(Directory.Exists(P("out")));
        Assert.Null(Queue());
    }

    // ---------------------------------------------------------------- weekly-mining: an allow-list with dates

    private const string Weekly = """
        [[job]]
        name = "weekly-mining"
        prompt = "prompt.md"
        context = { weeks = "state/weeks.txt" }
        output = "out/{date:yyyy-MM}.md"
        work = "work"
        fresh_work = true
        frontmatter = ["weeks: {context.weeks}"]
        failed = { source = "weekly-mining", type = "failed", title = "failed", error = "{error}" }

        [[job.prepare]]
        copy = "repo/comms/weekly-updates/whole-team/????-??-??.md"
        to = "{work}/weeks/new"
        leave_newest = 1
        after = "2026-11-02"
        after_latest = { files = "repo/reports/weekly-updates-mining/*.md", pattern = '^weeks:\s*"?\d{4}-\d{2}-\d{2}\s+to\s+(\d{4}-\d{2}-\d{2})' }
        earlier = { latest = 8, to = "{work}/weeks/history" }
        dates_to = "state/weeks.txt"
        if_none = "nothing to do"
        [[job.prepare]]
        copy = ["projects/*.md", "inbox/*.md", "strategy/roadmap.md", "research/*/report.md", "research/done/*/report.md"]
        from = "repo"
        except = ["research/**/development-external-input/*"]
        to = "{work}/known"
        [[job.prepare]]
        copy = ["meetings/catch-ups/*/summaries/*.md", "meetings/series/*/summaries/*.md", "meetings/ad-hoc/summaries/*.md", "comms/weekly-updates/*.md"]
        from = "repo"
        months = 6
        to = "{work}/known"
        [[job.prepare]]
        copy = ["repo/meetings/preps/**/*-sysdev-smt-prep.md", "repo/meetings/preps/**/*-sysdev-leadership-prep.md", "repo/meetings/preps/**/*-sysdev-smt-and-leadership-prep.md"]
        months = 2
        flat = true
        to = "{work}/known/preps"
        [[job.prepare]]
        copy = ["repo/reports/weekly-updates-mining/*.md", "repo/reports/weekly-updates-mining/*.csv"]
        to = "{work}/previous"
        """;

    private void WeeklyScene()
    {
        Settings(Weekly);
        CopyTree(Path.Combine(Parity, "weekly", "repo"), P("repo"));
        File.WriteAllText(P("prompt.md"), "Mine the weeks {context.weeks}.");
        File.WriteAllText(P("input.json"), """{"received": "2026-12-02T12:00:00"}""");
    }

    [Fact]
    public void Weekly_mining_copies_exactly_what_the_script_did()
    {
        WeeklyScene();
        var (code, _, err) = Run("job", "weekly-mining", "--input", P("input.json"));
        Assert.True(code == 0, err);
        var expected = Tree(Path.Combine(Parity, "weekly", "expected", "work"));
        var actual = Tree(P("work"));
        Assert.Equal(expected.Keys, actual.Keys);
        foreach (var (path, bytes) in expected)
            Assert.True(bytes.SequenceEqual(actual[path]), path);
        Assert.Equal(File.ReadAllBytes(Path.Combine(Parity, "weekly", "expected", "weeks.txt")), File.ReadAllBytes(P("state", "weeks.txt")));
        Assert.Equal("Mine the weeks 2026-11-23 to 2026-11-30.", Assert.Single(prompts).Prompt[(Prompts.DefaultPreamble.Length + 2)..]);
        Assert.StartsWith("---\nweeks: 2026-11-23 to 2026-11-30\n---\n", File.ReadAllText(P("out", "2026-12.md")));
    }

    [Fact]
    public void Weekly_mining_with_no_new_final_week_is_nothing_to_do_as_the_scripts_exit_3_was()
    {
        WeeklyScene();
        File.WriteAllText(P("repo", "reports", "weekly-updates-mining", "2026-12.md"), "---\nweeks: 2026-11-23 to 2026-11-30\n---\n");
        var (code, output, err) = Run("job", "weekly-mining", "--input", P("input.json"));
        Assert.True(code == 0, err);
        Assert.Contains("nothing to do: no file matching repo/comms/weekly-updates/whole-team/????-??-??.md whose name starts with a date after 2026-11-30 (the newest 1 left out)", output);
        Assert.Empty(prompts);
        Assert.False(File.Exists(P("input.json")));   // the input deleted, as for any nothing-to-do
        Assert.Null(Queue());
        Assert.False(Directory.Exists(P("work", "weeks")));   // nothing copied before it stopped
    }

    // ---------------------------------------------------------------- broadband: the deck kept, a PDF for Claude

    private const string Broadband = """
        [[job]]
        name = "broadband"
        prompt = "prompt.md"
        output = "out/{date:yyyy-MM}.md"
        work = "work"
        fresh_work = true
        failed = { source = "broadband", type = "failed", title = "failed", error = "{error}" }

        [[job.extract]]
        name = "deck"
        field = "attachments"
        pattern = '(?i)"name":"[^"]*\.(pptx|pdf)"'

        [[job.prepare]]
        attachment = "*.{extract.deck}"
        to = "kept/{date:yyyy-MM}.{extract.deck}"
        [[job.prepare]]
        attachment = "*.pdf"
        pick = "largest"
        to = "{work}/deck.pdf"
        if_none = "carry on"
        [[job.prepare]]
        pdf = "kept/{date:yyyy-MM}.{extract.deck}"
        to = "{work}/deck.pdf"
        unless_exists = true
        """;

    private string BroadbandScene(params string[] names)
    {
        Settings(Broadband);
        CopyTree(Path.Combine(Parity, "broadband", "attachments"), P("saved"));
        File.WriteAllText(P("prompt.md"), "Read deck.pdf.");
        var attachments = new JsonArray();
        foreach (var name in names)
            attachments.Add((JsonNode)new JsonObject { ["name"] = name, ["path"] = P("saved", name), ["size"] = new FileInfo(P("saved", name)).Length });
        File.WriteAllText(P("email.json"), new JsonObject { ["subject"] = "Monthly report", ["received"] = "2026-12-07T09:00:00Z", ["body"] = "x", ["attachments"] = attachments }.ToJsonString());
        return P("email.json");
    }

    [Fact]
    public void Broadband_keeps_the_deck_and_uses_the_largest_attached_pdf_as_the_script_did()
    {
        var input = BroadbandScene("data.xlsx", "Monthly Report.pptx", "summary.pdf", "Monthly Report.pdf");
        var (code, _, err) = Run("job", "broadband", "--input", input);
        Assert.True(code == 0, err);
        Assert.Equal(File.ReadAllBytes(P("saved", "Monthly Report.pptx")), File.ReadAllBytes(P("kept", "2026-12.pptx")));
        Assert.Equal(File.ReadAllBytes(P("saved", "Monthly Report.pdf")), File.ReadAllBytes(P("work", "deck.pdf")));
        Assert.Empty(pdfs);   // an attached PDF: Microsoft 365 isn't asked
        Assert.Equal(P("work"), Assert.Single(prompts).Cwd);
        Assert.Equal(["deck.pdf"], Directory.GetFiles(P("work")).Select(Path.GetFileName));
    }

    [Fact]
    public void Broadband_with_a_pdf_deck_keeps_the_first_pdf_and_reads_the_largest_as_the_script_did()
    {
        var input = BroadbandScene("summary.pdf", "Monthly Report.pdf");
        Assert.Equal(0, Run("job", "broadband", "--input", input).Code);
        Assert.Equal(File.ReadAllBytes(P("saved", "summary.pdf")), File.ReadAllBytes(P("kept", "2026-12.pdf")));
        Assert.Equal(File.ReadAllBytes(P("saved", "Monthly Report.pdf")), File.ReadAllBytes(P("work", "deck.pdf")));
        Assert.Empty(pdfs);
    }

    [Fact]
    public void Broadband_with_only_a_deck_has_microsoft_365_make_the_pdf_of_the_kept_deck()
    {
        var input = BroadbandScene("Monthly Report.pptx", "data.xlsx");
        var (code, output, err) = Run("job", "broadband", "--input", input);
        Assert.True(code == 0, err);
        Assert.Equal(P("kept", "2026-12.pptx"), Assert.Single(pdfs));
        Assert.Equal("%PDF-1.7 made from 2026-12.pptx", File.ReadAllText(P("work", "deck.pdf")));
        Assert.Contains("no attachment matching *.pdf", output);   // carry on
        Assert.Contains("2026-12.pptx made a PDF by Microsoft 365", output);
    }

    [Fact]
    public void A_pdf_that_cant_be_made_fails_the_job_with_why()
    {
        var input = BroadbandScene("Monthly Report.pptx");
        pdfMaker = _ => throw new M365Graph.SignInNeededException("no account in the token cache");
        var (code, _, err) = Run("job", "broadband", "--input", input);
        Assert.Equal(1, code);
        Assert.Empty(prompts);
        var why = (string?)Assert.Single(Queue()!)!["error"];
        Assert.Contains("couldn't make a PDF of 2026-12.pptx through Microsoft 365: ", why);
        Assert.Contains("no account in the token cache", why);
        Assert.Contains("claude-headless --config <settings> sign-in", why);
        Assert.Contains("couldn't run the job", err);
        Assert.True(File.Exists(input));
    }

    [Fact]
    public void No_matching_attachment_fails_naming_what_was_attached_as_the_script_did()
    {
        Settings("""
            [[job]]
            name = "keep"
            prompt = "prompt.md"
            output = "out/x.md"
            work = "work"
            failed = { source = "x", type = "failed", title = "failed", error = "{error}" }
            [[job.prepare]]
            attachment = "*.pptx"
            to = "kept/deck.pptx"
            """);
        Settings2Inputs(out var input, "data.xlsx");
        Assert.Equal(1, Run("job", "keep", "--input", input).Code);
        Assert.Equal("no attachment matching *.pptx (attachments: data.xlsx)", (string?)Assert.Single(Queue()!)!["error"]);

        File.WriteAllText(input, """{"received": "2026-12-07T09:00:00Z", "attachments": []}""");
        Assert.Equal(1, Run("job", "keep", "--input", input, "--prepare-only").Code);   // --prepare-only says why, and adds no item
        Assert.Single(Queue()!);
    }

    private void Settings2Inputs(out string input, params string[] names)
    {
        CopyTree(Path.Combine(Parity, "broadband", "attachments"), P("saved"));
        File.WriteAllText(P("prompt.md"), "x");
        var attachments = new JsonArray();
        foreach (var name in names)
            attachments.Add((JsonNode)new JsonObject { ["name"] = name, ["path"] = P("saved", name), ["size"] = new FileInfo(P("saved", name)).Length });
        input = P("email.json");
        File.WriteAllText(input, new JsonObject { ["received"] = "2026-12-07T09:00:00Z", ["attachments"] = attachments }.ToJsonString());
    }

    // ---------------------------------------------------------------- copy, gather: the details

    [Fact]
    public void Copy_keeps_paths_below_from_or_the_patterns_folder_and_one_file_still_goes_to_a_file()
    {
        File.WriteAllText(P("prompt.md"), "x");
        Directory.CreateDirectory(P("src", "a", "deep"));
        File.WriteAllText(P("src", "a", "one.md"), "1");
        File.WriteAllText(P("src", "a", "deep", "two.md"), "2");
        File.WriteAllText(P("src", "a", "deep", "skip.txt"), "no");
        File.WriteAllText(P("single.csv"), "c");
        Settings("""
            [[job]]
            name = "c"
            prompt = "prompt.md"
            output = "out/x.md"
            work = "work"
            [[job.prepare]]
            copy = "src/a/**/*.md"
            to = "{work}/below-pattern"
            [[job.prepare]]
            copy = ["a/**/*.md", "missing.md"]
            from = "src"
            except = ["a/deep/*"]
            to = "{work}/below-from"
            [[job.prepare]]
            copy = "single.csv"
            to = "{work}/renamed.csv"
            """);
        File.WriteAllText(P("in.json"), """{"received": "2026-12-07T09:00:00Z"}""");
        var (code, _, err) = Run("job", "c", "--input", P("in.json"), "--prepare-only");
        Assert.True(code == 0, err);
        Assert.Equal(["below-from/a/one.md", "below-pattern/deep/two.md", "below-pattern/one.md", "renamed.csv"], Tree(P("work")).Keys);
    }

    [Fact]
    public void A_single_file_missing_fails_and_carry_on_lets_it_go()
    {
        File.WriteAllText(P("prompt.md"), "x");
        File.WriteAllText(P("in.json"), """{"received": "2026-12-07T09:00:00Z"}""");
        Settings("""
            [[job]]
            name = "c"
            prompt = "prompt.md"
            output = "out/x.md"
            work = "work"
            [[job.prepare]]
            copy = "nope.csv"
            to = "{work}/nope.csv"
            """);
        Assert.Equal(1, Run("job", "c", "--input", P("in.json"), "--prepare-only").Code);
        File.WriteAllText(P("config.toml"), File.ReadAllText(P("config.toml")) + "\nif_none = \"carry on\"\n");
        Assert.Equal(0, Run("job", "c", "--input", P("in.json"), "--prepare-only").Code);
    }

    // ---------------------------------------------------------------- skip_marked (0.11.0)

    private const string MarkedJob = """
        [[job]]
        name = "c"
        prompt = "prompt.md"
        output = "out/x.md"
        work = "work"
        [[job.prepare]]
        copy = "notes/**/*"
        to = "{work}/known"
        skip_marked = true
        """;

    private void Note(string name, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(P("notes", name))!);
        File.WriteAllText(P("notes", name), text);
    }

    [Fact]
    public void Skip_marked_leaves_out_each_marked_markdown_file_and_logs_its_path_only()
    {
        File.WriteAllText(P("prompt.md"), "x");
        File.WriteAllText(P("in.json"), """{"received": "2026-12-07T09:00:00Z"}""");
        Note("personnel.md", "---\ntitle: A\ndata-sensitivity: Personnel\n---\nSECRET-A\n");
        Note("need.md", "---\ndata-sensitivity: need-to-know\n---\nSECRET-B\n");
        Note("need-spaced.md", "---\ndata-sensitivity: \"internal; need to know\"\n---\nSECRET-C\n");
        Note("deep/confidential.md", "---\r\nData-Sensitivity : CONFIDENTIAL\r\n---\r\nSECRET-D\r\n");
        Note("nda.md", "---\ndata-sensitivity: under NDA\n---\nSECRET-E\n");
        Note("mentions.md", "---\ndata-sensitivity: internal, no personnel content\n---\nSECRET-F\n");   // fails safe
        Note("unmarked.md", "---\ntitle: B\ndata-sensitivity: internal\n---\nkept\n");
        Note("agenda.md", "---\ndata-sensitivity: internal, standard agenda\n---\nkept\n");   // NDA is a whole word
        Note("no-frontmatter.md", "data-sensitivity: personnel\n\nkept: not in a frontmatter\n");
        Note("below.md", "---\ntitle: C\n---\ndata-sensitivity: personnel\n");   // after the frontmatter: not a marking
        Note("table.csv", "---\ndata-sensitivity: personnel\n---\n");   // not markdown: unaffected
        Settings(MarkedJob);

        var (code, output, err) = Run("job", "c", "--input", P("in.json"), "--prepare-only");

        Assert.True(code == 0, err);
        Assert.Equal(["known/agenda.md", "known/below.md", "known/no-frontmatter.md", "known/table.csv", "known/unmarked.md"], Tree(P("work")).Keys);
        foreach (var name in new[] { "deep\\confidential.md", "mentions.md", "nda.md", "need-spaced.md", "need.md", "personnel.md" })
            Assert.Contains($"job c: prepared: skipped {P("notes", name)} (marked personnel, need-to-know, confidential or NDA)", output);
        Assert.Equal(6, output.Split('\n').Count(l => l.Contains("prepared: skipped ")));
        Assert.DoesNotContain("SECRET", output);
        Assert.Contains("copied 5 file(s)", output);
    }

    [Fact]
    public void Without_skip_marked_marked_files_are_copied_as_before()
    {
        File.WriteAllText(P("prompt.md"), "x");
        File.WriteAllText(P("in.json"), """{"received": "2026-12-07T09:00:00Z"}""");
        Note("personnel.md", "---\ndata-sensitivity: personnel\n---\n");
        Settings(MarkedJob.Replace("skip_marked = true", ""));
        Assert.Equal(0, Run("job", "c", "--input", P("in.json"), "--prepare-only").Code);
        Assert.Equal(["known/personnel.md"], Tree(P("work")).Keys);
    }

    [Fact]
    public void Skip_marked_works_for_one_file_gather_and_earlier_and_all_skipped_is_what_if_none_says()
    {
        File.WriteAllText(P("prompt.md"), "x");
        File.WriteAllText(P("in.json"), """{"received": "2026-12-07T09:00:00Z"}""");
        Note("one.md", "---\ndata-sensitivity: confidential\n---\n");
        Note("dated/2026-11-01-old.md", "---\ndata-sensitivity: personnel\n---\nSECRET\n");
        Note("dated/2026-11-02-old.md", "old\n");
        Note("dated/2026-12-01-new.md", "---\ndata-sensitivity: nda\n---\nSECRET\n");
        Settings("""
            [[job]]
            name = "c"
            prompt = "prompt.md"
            output = "out/x.md"
            work = "work"
            [[job.prepare]]
            copy = "notes/one.md"
            to = "{work}/one.md"
            skip_marked = true
            [[job.prepare]]
            gather = "notes/dated/*.md"
            to = "{work}/gathered.md"
            skip_marked = true
            [[job.prepare]]
            copy = "notes/dated/*.md"
            to = "{work}/new"
            after = "2026-11-30"
            earlier = { latest = 5, to = "{work}/history" }
            skip_marked = true
            if_none = "nothing to do"
            """);

        var (code, output, err) = Run("job", "c", "--input", P("in.json"), "--prepare-only");

        Assert.True(code == 0, err);
        Assert.Contains("nothing to do: no file matching notes/dated/*.md whose name starts with a date after 2026-11-30 (1 skipped as marked)", output);
        Assert.Equal(["gathered.md"], Tree(P("work")).Keys);   // one.md skipped; the copy stopped before copying anything
        Assert.Equal("## 2026-11-02-old.md\n\nold\n", File.ReadAllText(P("work", "gathered.md")));
        Assert.Contains($"skipped {P("notes", "one.md")}", output);
    }

    // ---------------------------------------------------------------- days with after_latest (0.11.0)

    private const string DaysAndLatest = """
        [[job]]
        name = "mine"
        prompt = "prompt.md"
        context = { weeks = "state/weeks.txt" }
        output = "out/{date:yyyy-MM}.md"
        work = "work"
        fresh_work = true
        [[job.prepare]]
        copy = "weeks/????-??-??.md"
        to = "{work}/new"
        leave_newest = 1
        days = 42
        after_latest = { files = "reports/*.md", pattern = '^weeks:\s*"?\d{4}-\d{2}-\d{2}\s+to\s+(\d{4}-\d{2}-\d{2})' }
        earlier = { latest = 3, to = "{work}/history" }
        dates_to = "state/weeks.txt"
        if_none = "nothing to do"
        """;

    /// <summary>A weekly page every Monday from 2026-08-31 to 2026-12-07 (today is 2026-12-11).</summary>
    private void Weeks()
    {
        Directory.CreateDirectory(P("weeks"));
        Directory.CreateDirectory(P("reports"));
        for (var d = new DateOnly(2026, 8, 31); d <= Today; d = d.AddDays(7))
            File.WriteAllText(P("weeks", d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + ".md"), "a week\n");
        File.WriteAllText(P("prompt.md"), "x");
        File.WriteAllText(P("in.json"), """{"received": "2026-12-07T09:00:00Z"}""");
        Settings(DaysAndLatest);
    }

    private string[] Names(string folder) =>
        Directory.Exists(P("work", folder)) ? Directory.GetFiles(P("work", folder)).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal).ToArray() : [];

    [Fact]
    public void Days_with_after_latest_and_no_earlier_output_takes_the_days_and_the_history_before_them()
    {
        Weeks();   // no report yet: a first run takes at most six weeks (from 2026-10-30)
        var (code, _, err) = Run("job", "mine", "--input", P("in.json"), "--prepare-only");
        Assert.True(code == 0, err);
        Assert.Equal(["2026-11-02.md", "2026-11-09.md", "2026-11-16.md", "2026-11-23.md", "2026-11-30.md"], Names("new"));   // 12-07 the newest, left
        Assert.Equal(["2026-10-12.md", "2026-10-19.md", "2026-10-26.md"], Names("history"));
        Assert.Equal("2026-11-02 to 2026-11-30", File.ReadAllText(P("state", "weeks.txt")));
    }

    [Fact]
    public void Days_with_after_latest_applies_both_the_later_bound_winning()
    {
        Weeks();
        // A recent report: after_latest is the later bound, so only what came after it is new.
        File.WriteAllText(P("reports", "2026-11.md"), "---\nweeks: 2026-11-02 to 2026-11-16\n---\n");
        Assert.Equal(0, Run("job", "mine", "--input", P("in.json"), "--prepare-only").Code);
        Assert.Equal(["2026-11-23.md", "2026-11-30.md"], Names("new"));
        Assert.Equal(["2026-11-02.md", "2026-11-09.md", "2026-11-16.md"], Names("history"));

        // A report long ago: days is the later bound, and the history is the weeks just before the window, with no gap.
        File.WriteAllText(P("reports", "2026-11.md"), "---\nweeks: 2026-08-31 to 2026-09-07\n---\n");
        var (code, output, err) = Run("job", "mine", "--input", P("in.json"), "--prepare-only");
        Assert.True(code == 0, err);
        Assert.Equal(["2026-11-02.md", "2026-11-09.md", "2026-11-16.md", "2026-11-23.md", "2026-11-30.md"], Names("new"));
        Assert.Equal(["2026-10-12.md", "2026-10-19.md", "2026-10-26.md"], Names("history"));
        Assert.Contains("copied 5 file(s)", output);
    }

    [Fact]
    public void Days_with_after_latest_and_nothing_after_the_latest_is_nothing_to_do()
    {
        Weeks();
        File.WriteAllText(P("reports", "2026-12.md"), "---\nweeks: 2026-11-23 to 2026-11-30\n---\n");
        var (code, output, err) = Run("job", "mine", "--input", P("in.json"), "--prepare-only");
        Assert.True(code == 0, err);
        Assert.Contains("nothing to do: no file matching weeks/????-??-??.md whose name starts with a date after 2026-11-30 from 2026-10-30 on (the newest 1 left out)", output);
        Assert.Empty(Names("new"));
        Assert.Empty(Names("history"));
    }

    // ---------------------------------------------------------------- settings

    [Theory]
    [InlineData("copy = \"a\"\nrun = [\"x\"]\nto = \"b\"", "needs one of run, copy")]
    [InlineData("to = \"b\"", "needs one of run, copy")]
    [InlineData("copy = \"a\"", "copy needs to")]
    [InlineData("copy = \"a\"\nto = \"b\"\nnothing_to_do_exit = 3", "nothing_to_do_exit goes with a prepare step's run")]
    [InlineData("copy = \"a\"\nto = \"b\"\ndays = 3", "one file is copied to `to` as it is")]
    [InlineData("copy = \"a/*\"\nto = \"b\"\ndays = 3\nmonths = 1", "days or months, not both")]
    [InlineData("copy = \"a/*\"\nto = \"b\"\nearlier = { latest = 2, to = \"c\" }", "earlier needs after, after_latest, days or months")]
    [InlineData("copy = \"a/*\"\nto = \"b\"\nskip_marked = \"yes\"", "skip_marked should be true or false")]
    [InlineData("pdf = \"a.pptx\"\nto = \"b\"\nskip_marked = true", "[[job.prepare]] pdf has an unknown setting 'skip_marked'")]
    [InlineData("copy = \"a/*\"\nto = \"b\"\nif_none = \"skip\"", "if_none should be")]
    [InlineData("copy = \"a/*\"\nto = \"b\"\nafter_latest = { files = \"r/*.md\", pattern = 'weeks' }", "after_latest's pattern needs a group")]
    [InlineData("links = \"body\"\nto = \"b\"\ndays = 2", "[[job.prepare]] links has an unknown setting 'days'")]
    [InlineData("attachment = \"*.pdf\"\nto = \"b\"\npick = \"smallest\"", "pick should be")]
    [InlineData("gather = \"a/*\"\nto = \"b\"\nflat = true", "[[job.prepare]] gather has an unknown setting 'flat'")]
    public void Settings_that_cant_be_used_are_refused_with_why(string step, string why)
    {
        Settings($"""
            [[job]]
            name = "c"
            prompt = "prompt.md"
            output = "out/x.md"
            work = "work"
            [[job.prepare]]
            {step}
            """);
        File.WriteAllText(P("in.json"), "{}");
        var (code, _, err) = Run("job", "c", "--input", P("in.json"));
        Assert.Equal(2, code);
        Assert.Contains(why, err);
    }

    [Fact]
    public void The_sign_in_settings_come_from_the_base_and_sign_in_uses_them()
    {
        File.WriteAllText(P("base.toml"), "tenant = \"t-1\"\nlogin_hint = \"someone@example.com\"\nmsal_cache = \"cache/msal.json\"\nunrelated = 1\n");
        File.WriteAllText(P("config.toml"), "base = \"base.toml\"\ngraph_scope = \"Files.ReadWrite\"\n");
        var settings = JobsConfig.Load(P("config.toml"), _ => null);
        Assert.Equal(("t-1", "someone@example.com", P("cache", "msal.json"), "Files.ReadWrite"),
            (settings.Tenant, settings.LoginHint, settings.MsalCache, settings.GraphScope));
        File.WriteAllText(P("plain.toml"), "base = \"base.toml\"\n");
        Assert.Equal("Files.ReadWrite.All", JobsConfig.Load(P("plain.toml"), _ => null).GraphScope);

        var output = new StringWriter();
        JobsConfig? signedIn = null;
        Assert.Equal(0, Cli.Run(["--config", P("config.toml"), "sign-in"], new CliHost { Out = output, Err = output, Env = _ => null, SignIn = s => signedIn = s }));
        Assert.Equal("Files.ReadWrite", signedIn!.GraphScope);
        Assert.Contains("Signed in: the pdf prepare step can use Files.ReadWrite.", output.ToString());
        Assert.Equal(1, Cli.Run(["--config", P("config.toml"), "sign-in"], new CliHost { Out = output, Err = output, Env = _ => null, SignIn = _ => throw new InvalidOperationException("no browser") }));
        Assert.Equal(2, Cli.Run(["sign-in"], new CliHost { Out = output, Err = output, Env = _ => null }));
    }

    [Fact]
    public void Prepare_only_wont_redo_a_job_part_way_through_its_turns()
    {
        WeeklyScene();
        Directory.CreateDirectory(P("work"));
        File.WriteAllText(Cli.Progress(P("work")), new JsonObject { ["input"] = P("input.json"), ["turns"] = new JsonArray(new JsonObject { ["session"] = "s", ["reply"] = "r" }) }.ToJsonString());
        var (code, _, err) = Run("job", "weekly-mining", "--input", P("input.json"), "--prepare-only");
        Assert.Equal(2, code);
        Assert.Contains("part-way through (1 of 1 turns done", err);
    }
}
