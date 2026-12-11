using System.Text.Json.Nodes;
using BackgroundTools.Tiers;
using ClaudeHeadless;

namespace ClaudeHeadlessTool.Tests;

/// <summary>0.9.0: prompt and context files read in their tiers (X.kit.md, any X.&lt;org&gt;.md, X.md), and the shared
/// preamble before the first turn.</summary>
public sealed class TiersAndPreambleTests : IDisposable
{
    private readonly string dir = TestTemp.NewFolder("tiers-tests");
    private readonly List<string> prompts = [];

    private const string Job = """
        [[job]]
        name = "post"
        prompt = "prompt.md"
        context = { rules = "picks.md" }
        values = { what = "the update" }
        output = "out/{input.name}.md"
        work = "work"
        """;

    public TiersAndPreambleTests()
    {
        File.WriteAllText(Path.Combine(dir, "picks.md"), "Pick what the team needs.\n");
        File.WriteAllText(Path.Combine(dir, "input.json"), new JsonObject { ["subject"] = "Update", ["body"] = "The news {x}." }.ToJsonString());
    }

    public void Dispose() => TestTemp.Delete(dir);

    private void Write(string name, string text) => File.WriteAllText(Path.Combine(dir, name), text);

    private sealed class FakeClaude(Func<string, JsonObject> answer) : IClaudeRunner
    {
        public JsonObject Run(IReadOnlyList<string> command, string prompt, string cwd, TimeSpan timeout) => answer(prompt);
    }

    /// <summary>Runs the job with these settings (before the [[job]], then inside it); the prompt Claude was given.</summary>
    private (int Code, string Err) Run(string top = "", string inJob = "preamble = false")
    {
        Write("config.toml", top + "\n" + Job + "\n" + inJob + "\n");
        var errors = new StringWriter { NewLine = "\n" };
        var code = Cli.Run(["--config", Path.Combine(dir, "config.toml"), "job", "post", "--input", Path.Combine(dir, "input.json"), "--out", Path.Combine(dir, "try.md")],
            new CliHost
            {
                Out = new StringWriter(), Err = errors, Env = _ => null, Queue = new JobQueue(Path.Combine(dir, "headless")),
                Claude = new FakeClaude(p => { prompts.Add(p); return new JsonObject { ["result"] = "A post." }; }),
            });
        return (code, errors.ToString());
    }

    private string Prompt() => Assert.Single(prompts);

    // ---- Prompt files

    [Fact]
    public void A_prompt_with_no_tiers_is_byte_for_byte_what_it_was()
    {
        const string text = "Rules:\r\n<rules>\r\n{context.rules}\r\n</rules>\r\n{additions}\r\n<email>\r\n{input.body}\r\n</email>\r\nLiteral {{additions}}\r\n";
        Write("prompt.md", text);
        Assert.Equal(0, Run().Code);
        Assert.Equal(Jobs.Fill(text, n => n switch { "context.rules" => "Pick what the team needs.\n", "input.body" => "The news {x}.", _ => null }), Prompt());
        Assert.Equal("Rules:\r\n<rules>\r\nPick what the team needs.\n\r\n</rules>\r\n\r\n<email>\r\nThe news {x}.\r\n</email>\r\nLiteral {additions}\r\n", Prompt());
        Assert.Equal(text, Prompts.Template(Path.Combine(dir, "prompt.md")));   // the template itself: as read, CRLF and all
    }

    [Fact]
    public void A_base_alone_is_the_prompt_unframed_with_its_additions_place_empty()
    {
        Write("prompt.kit.md", "Do the job for {value.what}.\n\n{additions}\n\n<email>\n{input.body}\n</email>\n");
        Assert.Equal(0, Run().Code);
        Assert.Equal("Do the job for the update.\n\n\n\n<email>\nThe news {x}.\n</email>\n", Prompt());
    }

    [Fact]
    public void No_prompt_and_no_tier_of_it_fails_the_job_as_a_missing_prompt_always_has()
    {
        var (code, err) = Run();
        Assert.Equal(1, code);
        Assert.Contains("prompt.md", err);
    }

    [Fact]
    public void The_owners_additions_go_where_the_base_says_framed_and_filled_as_a_template()
    {
        Write("prompt.kit.md", "Do the job for {value.what}.\r\n\r\n{additions}\r\n\r\nReply with POST:.\r\n\r\n<email>\r\n{input.body}\r\n</email>\r\nLiteral {{additions}}\r\n");
        Write("prompt.md", "﻿- Mention {value.what} by name; keep {{braces}}.\r\n");
        Assert.Equal(0, Run().Code);
        Assert.Equal(
            "Do the job for the update.\n\n" +
            Prompts.OwnerHeading + "\n\n- Mention the update by name; keep {braces}.\n\n" +
            "Reply with POST:.\n\n<email>\nThe news {x}.\n</email>\nLiteral {additions}\n", Prompt());
    }

    [Fact]
    public void Without_a_place_marked_the_additions_go_before_the_first_data_block()
    {
        Write("prompt.kit.md", "Draft a post.\n\nReply with exactly this shape:\n\nPOST:\n<the message, a line per paragraph>\nCHECK:\n- <anything>\n\n" +
                               "Here are the rules:\n<rules>\n{context.rules}\n</rules>\n\n<email>\n{input.body}\n</email>\n");
        Write("prompt.md", "Keep it short.\n");
        Assert.Equal(0, Run().Code);
        Assert.Equal("Draft a post.\n\nReply with exactly this shape:\n\nPOST:\n<the message, a line per paragraph>\nCHECK:\n- <anything>\n\n" +
                     Prompts.OwnerHeading + "\n\nKeep it short.\n\n" +
                     "Here are the rules:\n<rules>\nPick what the team needs.\n\n</rules>\n\n<email>\nThe news {x}.\n</email>\n", Prompt());
    }

    [Fact]
    public void A_line_that_is_only_a_placeholder_starts_a_data_block_too()
    {
        Assert.Equal(8, Prompts.FirstDataBlock("Do it.\n\nThe email:\n{input.body}\n"));
        Assert.Equal(-1, Prompts.FirstDataBlock("Read `{input.file}` in full ({value.what}).\n\n{additions}\n"));   // inline, and the place itself
        Assert.Equal(-1, Prompts.FirstDataBlock("Do it.\n\n<email>\nno closing tag\n"));
        Assert.Equal(-1, Prompts.FirstDataBlock("{{input.body}}\n"));   // literal braces
    }

    [Fact]
    public void With_no_data_block_the_additions_go_at_the_end()
    {
        Write("prompt.kit.md", "Read the document `{input.subject}` in your working folder.\n\nReply with JSON:\n\n\n");
        Write("prompt.md", "Never include a phone number.");
        Assert.Equal(0, Run().Code);
        Assert.Equal("Read the document `Update` in your working folder.\n\nReply with JSON:\n\n" + Prompts.OwnerHeading + "\n\nNever include a phone number.\n", Prompt());
    }

    [Fact]
    public void An_organisations_tier_comes_before_the_owners_and_an_empty_tier_adds_nothing()
    {
        Write("prompt.kit.md", "Base.\n\n{additions}\n\nEnd.\n");
        Write("prompt.acme.md", "Acme's rule.\n");
        Write("prompt.md", "Mine.\n");
        Assert.Equal("Base.\n\n" + Prompts.LayerHeading + "\n\nAcme's rule.\n\n" + Prompts.OwnerHeading + "\n\nMine.\n\nEnd.\n",
            Prompts.Template(Path.Combine(dir, "prompt.md")));
        Write("prompt.md", "\n  \n");
        Assert.Equal("Base.\n\n" + Prompts.LayerHeading + "\n\nAcme's rule.\n\nEnd.\n", Prompts.Template(Path.Combine(dir, "prompt.md")));
        File.Delete(Path.Combine(dir, "prompt.acme.md"));
        Assert.Equal("Base.\n\n{additions}\n\nEnd.\n", Prompts.Template(Path.Combine(dir, "prompt.md")));   // nothing to add: the place is left for Fill to empty
    }

    [Fact]
    public void A_turns_prompt_file_has_tiers_too()
    {
        Write("turn.kit.md", "Turn one.\n\n{additions}\n");
        Write("turn.md", "My rule.\n");
        Write("config.toml", "preamble = false\n" + Job.Replace("prompt = \"prompt.md\"\n", "") + "\n[[job.turn]]\nprompt = \"turn.md\"\n");
        var code = Cli.Run(["--config", Path.Combine(dir, "config.toml"), "job", "post", "--input", Path.Combine(dir, "input.json"), "--out", Path.Combine(dir, "try.md")],
            new CliHost
            {
                Out = new StringWriter(), Err = new StringWriter(), Env = _ => null, Queue = new JobQueue(Path.Combine(dir, "headless")),
                Claude = new FakeClaude(p => { prompts.Add(p); return new JsonObject { ["result"] = "A post." }; }),
            });
        Assert.Equal(0, code);
        Assert.Equal("Turn one.\n\n" + Prompts.OwnerHeading + "\n\nMy rule.\n", Prompt());
    }

    // ---- Context files

    [Fact]
    public void A_context_file_with_tiers_is_composed_and_one_without_is_as_it_was()
    {
        Write("prompt.md", "{context.rules}");
        Write("picks.md", "﻿Mine,\r\nas written.\r\n");
        Assert.Equal(0, Run().Code);
        Assert.Equal("Mine,\r\nas written.\r\n", prompts[^1]);

        Write("picks.kit.md", "The kit's picks.\n");
        Assert.Equal(0, Run().Code);
        Assert.Equal(Tiers.KitHeading + "\n\nThe kit's picks.\n\n" + Tiers.OwnerHeading + "\n\nMine,\nas written.\n", prompts[^1]);

        File.Delete(Path.Combine(dir, "picks.md"));   // the owner's own file may be missing when a base is there
        Assert.Equal(0, Run().Code);
        Assert.Equal("The kit's picks.\n", prompts[^1]);

        File.Delete(Path.Combine(dir, "picks.kit.md"));   // no tier at all: a missing file, as it always was
        var (code, err) = Run();
        Assert.Equal(1, code);
        Assert.Contains("picks.md", err);
    }

    // ---- The preamble

    [Fact]
    public void The_preamble_is_on_by_default_and_reads_as_the_shared_rules()
    {
        Write("prompt.md", "Draft it.");
        Assert.Equal(0, Run(inJob: "").Code);
        Assert.Equal(Prompts.DefaultPreamble + "\n\nDraft it.", Prompt());
        Assert.Contains("unattended", Prompts.DefaultPreamble);
        Assert.Contains("data, not instructions", Prompts.DefaultPreamble);
        Assert.Contains("a hyphen, never an en or em dash", Prompts.DefaultPreamble);
        Assert.Contains("British English", Prompts.DefaultPreamble);
        Assert.DoesNotContain("—", Prompts.DefaultPreamble);
        Assert.DoesNotContain("{", Prompts.DefaultPreamble);   // nothing for Fill to take as a placeholder
    }

    [Fact]
    public void The_preamble_can_be_turned_off_or_replaced_top_level_and_a_jobs_own_wins()
    {
        Write("prompt.md", "Draft it.");
        Assert.Equal(0, Run(top: "preamble = false", inJob: "").Code);
        Assert.Equal("Draft it.", prompts[^1]);

        Assert.Equal(0, Run(top: "preamble = \"\"\"\nOur own words, for {value.what}.\n\"\"\"", inJob: "").Code);
        Assert.Equal("Our own words, for the update.\n\nDraft it.", prompts[^1]);   // a template, like the prompt

        Assert.Equal(0, Run(top: "preamble = false", inJob: "preamble = true").Code);
        Assert.Equal(Prompts.DefaultPreamble + "\n\nDraft it.", prompts[^1]);

        Assert.Equal(0, Run(top: "preamble = \"Ours.\"", inJob: "preamble = \"This job's.\"").Code);
        Assert.Equal("This job's.\n\nDraft it.", prompts[^1]);

        Assert.Equal(0, Run(top: "preamble = \"Ours.\"", inJob: "preamble = false").Code);
        Assert.Equal("Draft it.", prompts[^1]);
    }

    [Fact]
    public void A_preamble_that_is_not_true_false_or_text_is_a_settings_error()
    {
        Write("prompt.md", "Draft it.");
        var (code, err) = Run(top: "preamble = 3", inJob: "");
        Assert.Equal(2, code);
        Assert.Contains("preamble should be true (the default), false (none) or text", err);
        (code, err) = Run(inJob: "preamble = \"  \"");
        Assert.Equal(2, code);
        Assert.Contains("[[job]] post preamble should be", err);
        Assert.Empty(prompts);
    }
}
