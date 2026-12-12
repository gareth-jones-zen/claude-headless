using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeHeadless;
using PyCompat;
using RepoCommit;
using ReviewQueue;
using WinBackground;

namespace ClaudeHeadlessTool;

/// <summary>Everything the command line touches outside itself, so tests can give it fakes.</summary>
public sealed class CliHost
{
    public TextWriter Out { get; init; } = Console.Out;
    public TextWriter Err { get; init; } = Console.Error;
    public TextWriter? LogEcho { get; init; }
    public Func<string, string?> Env { get; init; } = name => string.IsNullOrEmpty(name) ? null : Environment.GetEnvironmentVariable(name);
    public JobQueue Queue { get; init; } = JobQueue.Default;
    public IClaudeRunner? Claude { get; init; }
    public Func<string, Committer> Committer { get; init; } = repo => new Committer(repo);
    public Action<string, IEnumerable<string>> Notify { get; init; } = Toast.Notify;
    public Func<DateOnly> Today { get; init; } = () => DateOnly.FromDateTime(DateTime.Now);

    /// <summary>The wall clock, for schedules (0.4.0).</summary>
    public Func<DateTime> Now { get; init; } = () => DateTime.Now;

    /// <summary>The program a scheduled job is queued to run with: the windowless exe beside this one.</summary>
    public Func<string> ScheduledExe { get; init; } = () => Path.Combine(AppContext.BaseDirectory, "claude-headless-background.exe");

    /// <summary>Runs a prepare step's command in a folder: (exit code, what it said). Tests give a fake.</summary>
    public Func<IReadOnlyList<string>, string, (int Exit, string Output)> RunStep { get; init; } = (argv, cwd) =>
    {
        var done = Shell.Run(argv[0], argv.Skip(1), TimeSpan.FromMinutes(10), workingDirectory: cwd, utf8: true);
        return (done.ExitCode, (done.StandardError.Trim().Length > 0 ? done.StandardError : done.StandardOutput).Trim());
    };

    /// <summary>Runs a prepare step's command whose standard output is kept (a run step with `to`, 0.14.0): (exit code,
    /// standard output, error output). Tests give a fake.</summary>
    public Func<IReadOnlyList<string>, string, (int Exit, string Out, string Err)> Capture { get; init; } = (argv, cwd) =>
    {
        var done = Shell.Run(argv[0], argv.Skip(1), TimeSpan.FromMinutes(10), workingDirectory: cwd, utf8: true);
        return (done.ExitCode, done.StandardOutput, done.StandardError);
    };

    /// <summary>Makes the `pdf` step's PDFs (0.10.0): background-tools-lib's OfficePdf through the shared sign-in, never a
    /// browser. Tests give a fake.</summary>
    public Func<JobsConfig, Action<string>, IPdfMaker> Pdf { get; init; } = (settings, log) => new GraphPdf(settings, log);

    /// <summary>sign-in (0.10.0): a token for the settings' graph_scope, a browser if one is needed. Tests give a fake.</summary>
    public Action<JobsConfig> SignIn { get; init; } = settings =>
        new GraphPdf(settings, _ => { }, interactive: true).Client.TokenAsync([settings.GraphScope], interactive: true).GetAwaiter().GetResult();

    /// <summary>The command line that queued this run, for putting it back on the queue after a usage limit.</summary>
    public Func<IReadOnlyList<string>> Self { get; init; } = () => [Environment.ProcessPath ?? "claude-headless.exe", .. Environment.GetCommandLineArgs().Skip(1)];

    /// <summary>The queue task (0.5.0: autostart is handled here, from the settings' [schedule]).</summary>
    public Func<ITask> Task { get; init; } = () => new ScheduledTask(HeadlessCli.TaskName, HeadlessCli.TaskDescription);

    /// <summary>The windowless program the queue task runs.</summary>
    public Func<string> BackgroundExe { get; init; } = () => Path.Combine(AppContext.BaseDirectory, "claude-headless-background.exe");

    /// <summary>queue --now (0.6.0): start the queue runner (the windowless exe's run-queue, with no settings file: it
    /// runs the whole queue) and return in about 2 seconds, through background-tools-lib's Shell.StartDetached
    /// (windowless, none of this process's handles, a 2-second watch for an early exit). If another runner holds the
    /// queue, the new one ends at once and the running one takes the job next. Throws Win32Exception if it can't be
    /// started. Tests give a fake.
    /// <para>0.8.3: until then the runner was started with Process.Start, so it inherited this process's output pipes,
    /// and a caller that reads them to the end (Right Hand runs `queue ... --now` so) waited for the whole Claude job, or
    /// for its own time limit.</para></summary>
    public Func<string, DetachedStart> StartQueue { get; init; } = exe => Shell.StartDetached(exe, ["run-queue"]);

    /// <summary>Where run-queue's schedule check learns of the last wake or logon (0.8.0): the machine's own unless a test
    /// gives one.</summary>
    public Settling? Settling { get; init; }

    /// <summary>The wait between a held schedule check's tries; Task.Delay unless a test records it.</summary>
    public Func<TimeSpan, CancellationToken, Task>? Delay { get; init; }

    /// <summary>Who runs a job when `job` isn't given --by (0.13.0): a person at claude-headless.exe (hand), or the queue
    /// and the schedules through the windowless exe (auto). A soft pause holds only auto.</summary>
    public Actor By { get; init; } = Actor.Hand;
}

/// <summary>claude-headless: the seat's queue of Claude Code jobs (status, run-queue, autostart: background-tools-lib's
/// HeadlessCli), and jobs defined in settings (job). Exit codes: 0 done; 1 failed; 2 settings or arguments.</summary>
public static class Cli
{
    public const string Usage =
        "usage: claude-headless [-h] [--version] [--config CONFIG] {status,run-queue,autostart,schedule,job,queue,sign-in,capabilities} ...\n\n" +
        "claude-headless: the seat's queue of Claude Code jobs waiting out a usage limit, and jobs defined in settings.\n\n" +
        "    claude-headless status          the limit, if one is in force, and what's queued\n" +
        "    claude-headless run-queue       queue any scheduled jobs that are due, then run queued jobs one at a time,\n" +
        "                                    until done or the limit is back\n" +
        "    claude-headless --config FILE autostart on\n" +
        "                                    register the queue task from the settings' [schedule] (by default every 15\n" +
        "                                    minutes, at logon and a minute after each unlock); off; status;\n" +
        "                                    restart: run the queue now with this version (after an upgrade)\n" +
        "    claude-headless --config FILE schedule on|off|status\n" +
        "                                    whether run-queue starts this settings file's scheduled jobs\n" +
        "    claude-headless --config FILE job KIND --input FILE\n" +
        "                                    a job from the settings: the input and the prompt to Claude, the reply\n" +
        "                                    checked and written where the settings say, committed, and a review item\n" +
        "        --out FILE                  write the output there instead: no commit, no review item, input kept\n" +
        "        --force                     run it even if its output is there already\n" +
        "        --prepare-only              run the extracts and prepare steps, say what's in the work folder, and\n" +
        "                                    stop: no Claude, no output, no item, the input kept\n" +
        "        --by auto|hand              who's running it, for a job with pause = true (default: hand from this\n" +
        "                                    exe, auto from the windowless one the queue runs)\n" +
        "    claude-headless --config FILE queue KIND --input FILE\n" +
        "                                    put a job from the settings on the queue, for the queue runner\n" +
        "        --now                       and start the runner now, rather than at the queue task's next run\n" +
        "        --force                     run it even if its output is there already (a rerun that replaces it)\n" +
        "    claude-headless --config FILE sign-in\n" +
        "                                    sign in to Microsoft 365 for the pdf prepare step (graph_scope), a browser\n" +
        "                                    if needed; the other tools' sign-in is shared\n" +
        "    claude-headless capabilities    what this version honours, for right-hand pause status (pause)\n";

    /// <summary>Kept beside the work folder (not in it: Claude reads there) between a usage limit and the rerun: the
    /// input, and each finished turn's session and reply, so the rerun carries on from the turn that was cut off.</summary>
    public static string Progress(string work) => Path.TrimEndingDirectorySeparator(work) + ".claude-headless-progress.json";

    public static string Version =>
        typeof(Cli).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    public static int Run(IReadOnlyList<string> argv, CliHost host)
    {
        var args = argv.ToList();
        string? config = null;
        var at = args.IndexOf("--config");
        if (at >= 0 && at + 1 < args.Count)
        {
            config = args[at + 1];
            args.RemoveRange(at, 2);
        }
        if (args.Count > 0 && args[0] is "-h" or "--help")
        {
            host.Out.Write(Usage);
            return 0;
        }
        if (args.Count > 0 && args[0] == "--version")
        {
            host.Out.WriteLine(Version);
            return 0;
        }
        if (args.Count > 0 && args[0] == "schedule")
            return Schedule(args.Skip(1).ToList(), config, host);
        if (args.Count > 0 && args[0] == "autostart")
            return Autostart(args.Skip(1).ToList(), config, host);
        if (args.Count > 0 && args[0] == "queue")
            return QueueJob(args.Skip(1).ToList(), config, host);
        if (args.Count > 0 && args[0] == "sign-in")
            return SignIn(args.Skip(1).ToList(), config, host);
        if (args.Count > 0 && args[0] == "capabilities")
        {
            if (args.Count > 1)
                return Bad(host, $"unrecognized arguments: {string.Join(" ", args.Skip(1))}");
            host.Out.WriteLine(string.Join(" ", Gates.Capabilities));
            return 0;
        }
        if (args.Count == 1 && args[0] == "run-queue")
        {
            // The scheduled jobs that are due go on the queue first, so this run starts them. Just after a wake or logon a
            // check that fails for a passing reason (a file held open, OneDrive not ready) is tried again quietly (0.8.0);
            // a retry queues nothing twice, as the queue keeps one of each job and its input is named by when it fell due.
            var log = Logger.Create(host.Queue.LogFile, host.LogEcho);
            try
            {
                TimeSpan? window = null;
                if (config is not null)
                {
                    try
                    {
                        window = TimeSpan.FromMinutes(JobsConfig.Load(config, host.Env).SettleMinutes);
                    }
                    catch (Exception)
                    {
                        // the check logs a settings file it can't read
                    }
                }
                Settle.Run(() => Schedules.Check(host.Queue.Home, config is null ? null : Path.GetFullPath(config), host.Now(), host.Env,
                    host.ScheduledExe, (argv, cwd, place) => Queueing.Add(host.Queue, argv, cwd, place), log), log, new SettleOptions
                {
                    What = "schedule check", Window = window, Settling = host.Settling, Delay = host.Delay,
                });
            }
            catch (Exception error)
            {
                log($"schedule: check failed: {FailureText.Line(error)}{Settle.Note(error)}");
            }
        }
        if (args.Count == 0 || args[0] != "job")
            return HeadlessCli.Run(args, new HeadlessHost
            {
                Out = host.Out, Err = host.Err, LogEcho = host.LogEcho, Queue = host.Queue, Version = Version,
                BackgroundCommand = () => (Path.Combine(AppContext.BaseDirectory, "claude-headless-background.exe"), []),
            });

        string? kind = null, input = null, outFile = null;
        bool force = false, prepareOnly = false;
        var by = host.By;
        for (var i = 1; i < args.Count; i++)
        {
            if (args[i] == "--input" && i + 1 < args.Count)
                input = args[++i];
            else if (args[i] == "--by" && i + 1 < args.Count && args[i + 1] is "auto" or "hand")
                by = ActorText.Parse(args[++i]);
            else if (args[i] == "--out" && i + 1 < args.Count)
                outFile = args[++i];
            else if (args[i] == "--force")
                force = true;
            else if (args[i] == "--prepare-only")
                prepareOnly = true;
            else if (kind is null && !args[i].StartsWith('-'))
                kind = args[i];
            else
                return Bad(host, $"unrecognized arguments: {args[i]}");
        }
        if (config is null || kind is null || input is null)
            return Bad(host, "job needs --config FILE, the kind, and --input FILE");
        try
        {
            var settings = JobsConfig.Load(config, host.Env);
            if (!settings.Kinds.TryGetValue(kind, out var job))
                throw new UsageException($"No job called '{kind}' in {settings.Path} (there are: {string.Join(", ", settings.Kinds.Keys)}).");
            return RunJob(settings, job, Path.GetFullPath(input), outFile is null ? null : Path.GetFullPath(outFile), host, force, prepareOnly, by);
        }
        catch (UsageException error)
        {
            host.Err.WriteLine(error.Message);
            return 2;
        }
        catch (Exception error)
        {
            host.Err.WriteLine(FailureText.Line(error));
            return 1;
        }
    }

    /// <summary>autostart on|off|status (0.5.0): the queue task, built from the settings' [schedule] (background-tools-lib's
    /// shared keys; with no --config, or no [schedule], every 15 minutes, at logon and a minute after each unlock). The
    /// old --every and --after-unlock flags still work, but not together with the same key in [schedule].</summary>
    private static int Autostart(List<string> args, string? config, CliHost host)
    {
        int? every = null, afterUnlock = null;
        string? action = null;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--every" && i + 1 < args.Count && int.TryParse(args[i + 1], out var minutes) && minutes >= 1)
            {
                every = minutes;
                i++;
            }
            else if (args[i].StartsWith("--every=", StringComparison.Ordinal) && int.TryParse(args[i][8..], out var m) && m >= 1)
                every = m;
            else if (args[i] == "--after-unlock" && i + 1 < args.Count && int.TryParse(args[i + 1], out var u) && u >= 0)
            {
                afterUnlock = u;
                i++;
            }
            else if (action is null && args[i] is "on" or "off" or "restart" or "status")
                action = args[i];
            else
                return Bad(host, $"unrecognized arguments: {args[i]}");
        }
        if (action is null)
            return Bad(host, "the following arguments are required: action");
        ScheduleSettings schedule;
        try
        {
            schedule = JobsConfig.DefaultSchedule;
            Tomlyn.Model.TomlTable? table = null;
            if (config is not null)
            {
                var settings = JobsConfig.Load(config, host.Env);
                schedule = settings.Schedule;
                table = ReadScheduleTable(settings.Path);
            }
            if (every is { } e)
            {
                if (table?.ContainsKey("every_minutes") == true)
                    throw new UsageException("--every and [schedule] every_minutes both set: use [schedule] (--every is the old way).");
                schedule = schedule with { EveryMinutes = e };
            }
            if (afterUnlock is { } a)
            {
                if (table?.ContainsKey("after_unlock_minutes") == true)
                    throw new UsageException("--after-unlock and [schedule] after_unlock_minutes both set: use [schedule] (--after-unlock is the old way).");
                schedule = schedule with { AfterUnlockMinutes = a };
            }
            schedule.Validate(TaskKind.Job);
        }
        catch (UsageException error)
        {
            host.Err.WriteLine(error.Message);
            return 2;
        }
        catch (FormatException error)
        {
            host.Err.WriteLine(error.Message.TrimEnd());
            return 2;
        }
        var task = host.Task();
        try
        {
            switch (action)
            {
                case "on":
                    var line = task.Enable(host.BackgroundExe(), ["run-queue"], null, schedule.ToTaskSchedule(TaskKind.Job, TimeSpan.FromHours(4)));
                    host.Out.WriteLine($"Autostart is on: '{task.Name}' {Describe(schedule)}.");
                    host.Out.WriteLine($"  {line}");
                    return 0;
                case "off":
                    host.Out.WriteLine(task.Disable() ? "Autostart is off." : "Autostart was already off.");
                    return 0;
                case "restart":
                    // After an upgrade (0.6.0). The queue task runs the queue and ends, so there's nothing long-running to
                    // replace: a run in progress is never stopped (that would kill the job it's running), and carries on
                    // with the version it started with; otherwise the task is started now, with this one.
                    var now = task.Status();
                    if (now is null)
                    {
                        host.Out.WriteLine("Autostart is off, so there's nothing to restart.");
                        return 0;
                    }
                    if (string.Equals(now.GetValueOrDefault("state"), "Running", StringComparison.OrdinalIgnoreCase))
                    {
                        host.Out.WriteLine($"'{task.Name}' is running the queue now: it carries on as it is, and its next run uses {Version}.");
                        return 0;
                    }
                    try
                    {
                        host.Out.WriteLine(task.Start() ? $"Started '{task.Name}' now, with {Version}." : "Autostart is off, so there's nothing to restart.");
                    }
                    catch (InvalidOperationException error) when (error is not TaskChangeException)
                    {
                        host.Err.WriteLine(error.Message);
                        return 1;
                    }
                    return 0;
                default:
                    var info = task.Status();
                    if (info is null)
                    {
                        host.Out.WriteLine("Autostart is off.");
                        return 0;
                    }
                    host.Out.WriteLine($"Autostart is on ('{task.Name}').");
                    foreach (var key in new[] { "state", "last_run", "last_result", "next_run" })
                        host.Out.WriteLine($"  {key.Replace('_', ' '),-12} {info.GetValueOrDefault(key, "")}");
                    if (ScheduleDrift.Advice(ScheduleDrift.Check(info, schedule.Fingerprint(TaskKind.Job)), "claude-headless") is { } advice)
                        host.Out.WriteLine($"  {advice}");
                    return 0;
            }
        }
        catch (TaskChangeException error)
        {
            // A refusal is one line, not a stack trace; the queue task already run by another live copy's queue runner
            // (meeting-summaries' own autostart, or another copy) is "already on" for `on` (background-tools-lib 0b9b7c0).
            return HeadlessCli.AutostartRefused(error, action, host.Out, host.Err);
        }
    }

    /// <summary>The settings file's own [schedule] table (not the base's), to tell a key set there from a default.</summary>
    private static Tomlyn.Model.TomlTable? ReadScheduleTable(string path)
    {
        var text = PyStr.ReadText(path);
        if (text.StartsWith('﻿'))
            text = text[1..];
        return PyToml.Read(text, path).TryGetValue("schedule", out var s) ? s as Tomlyn.Model.TomlTable : null;
    }

    /// <summary>"runs every 15 minutes, at logon and 1 minute(s) after each unlock".</summary>
    private static string Describe(ScheduleSettings s)
    {
        var parts = new List<string>();
        if (s.EveryMinutes is > 0 and var m)
            parts.Add($"runs every {m} minutes");
        else if (s.DailyAt is { } d)
            parts.Add($"runs daily at {d}");
        if (s.AtLogon)
            parts.Add("at logon");
        if (s.AfterUnlockMinutes > 0)
            parts.Add($"{s.AfterUnlockMinutes} minute(s) after each unlock");
        return parts.Count switch
        {
            0 => "is registered",
            1 => parts[0],
            _ => string.Join(", ", parts[..^1]) + " and " + parts[^1],
        };
    }

    /// <summary>queue KIND --input FILE [--now] [--force] (0.6.0): put a job on the queue, as the windowless exe with this
    /// settings file, for the queue runner (the queue task, or --now: a runner started at once), at its place (0.14.0:
    /// its priority, then the input's wanted-by date, then oldest). --force (0.14.0) queues it to run even if its output is
    /// there. The same job twice is queued once.
    /// For a program (a web page, say) that wants a job run without waiting for it or holding a window open.</summary>
    private static int QueueJob(List<string> args, string? config, CliHost host)
    {
        string? kind = null, input = null;
        bool now = false, force = false;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--input" && i + 1 < args.Count)
                input = args[++i];
            else if (args[i] == "--now")
                now = true;
            else if (args[i] == "--force")
                force = true;
            else if (kind is null && !args[i].StartsWith('-'))
                kind = args[i];
            else
                return Bad(host, $"unrecognized arguments: {args[i]}");
        }
        if (config is null || kind is null || input is null)
            return Bad(host, "queue needs --config FILE, the kind, and --input FILE");
        try
        {
            var settings = JobsConfig.Load(config, host.Env);
            if (!settings.Kinds.TryGetValue(kind, out var job))
                throw new UsageException($"No job called '{kind}' in {settings.Path} (there are: {string.Join(", ", settings.Kinds.Keys)}).");
            var full = Path.GetFullPath(input);
            if (!File.Exists(full))
                throw new UsageException($"No input at {full}.");
            // Its place (0.14.0): the job's priority, and the date the input says it's wanted by, if the job reads one.
            JsonObject? read = null;
            if (job.WantedBy is not null)
            {
                try
                {
                    read = JsonNode.Parse(File.ReadAllText(full, Encoding.UTF8)) as JsonObject;
                }
                catch (JsonException)
                {
                }
                if (read is null)
                    throw new UsageException($"{full} isn't a JSON object.");
            }
            var place = Queueing.For(job, read, what => host.Err.WriteLine($"{kind}: {what}."));
            List<string> argv = [host.ScheduledExe(), "--config", settings.Path, "job", kind, "--input", full];
            if (force)
                argv.Add("--force");   // 0.14.0: run it even though its output is there (a rerun that replaces it)
            var added = Queueing.Add(host.Queue, argv, settings.Dir, place);
            var where = place.Describe() is { Length: > 0 } d ? $" ({d})" : "";
            host.Out.WriteLine(added ? $"Queued {kind} for {full}{where}." : $"{kind} for {full} is queued already.");
            if (now && StartRunner(host, kind))
                host.Out.WriteLine(host.Queue.LimitUntil() is { } until
                    ? $"The usage limit is in force until {until.ToLocalTime():HH:mm}: it runs after that."
                    : "Started the queue runner.");
            return 0;
        }
        catch (UsageException error)
        {
            host.Err.WriteLine(error.Message);
            return 2;
        }
    }

    /// <summary>queue --now's runner (0.8.3): started detached, and how it went written to the queue's log (runner.log,
    /// where the runner itself logs: one that fails at start may have none open yet). A runner that exits non-zero in
    /// its first 2 seconds, or can't be started, is also said on the error output; either way the job stays queued for
    /// the queue task's next run, and the command still exits 0 (the job was queued). False if it didn't start.</summary>
    private static bool StartRunner(CliHost host, string kind)
    {
        var log = Logger.Create(host.Queue.LogFile);
        const string Waits = "the job waits for the next run-queue (up to 15 min)";
        string? problem;
        try
        {
            var started = host.StartQueue(host.BackgroundExe());
            if (!started.FailedAtStart)
            {
                log($"queue --now: {kind}: queue runner {started.Describe()}");
                return true;
            }
            problem = $"the queue runner {started.Describe()}; {Waits}";
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            problem = $"couldn't start the queue runner ({Shell.WinErrorText(error)}): {host.BackgroundExe()}; {Waits}";
        }
        log($"queue --now: {kind}: {problem}");
        host.Err.WriteLine(char.ToUpperInvariant(problem[0]) + problem[1..] + ".");
        return false;
    }

    private static int Bad(CliHost host, string message)
    {
        host.Err.WriteLine("usage: claude-headless [-h] [--version] [--config CONFIG] {status,run-queue,autostart,schedule,job,queue,sign-in,capabilities} ...");
        host.Err.WriteLine($"claude-headless: error: {message}");
        return 2;
    }

    /// <summary>schedule on|off|status (0.4.0): whether run-queue starts a settings file's [[job.schedule]]s. The queue
    /// task is registered without settings, so the settings file is recorded beside the queue instead.</summary>
    private static int Schedule(List<string> args, string? config, CliHost host)
    {
        if (args.Count != 1 || args[0] is not ("on" or "off" or "status"))
            return Bad(host, "schedule needs one of on, off, status");
        var home = host.Queue.Home;
        var now = host.Now();
        try
        {
            if (args[0] == "off")
            {
                if (config is null)
                    return Bad(host, "schedule off needs --config FILE");
                var path = JobsConfig.Load(config, host.Env).Path;
                host.Out.WriteLine(Schedules.Off(home, path) ? $"Schedules are off for {path}." : $"Schedules were already off for {path}.");
                return 0;
            }
            if (args[0] == "on")
            {
                if (config is null)
                    return Bad(host, "schedule on needs --config FILE");
                var settings = JobsConfig.Load(config, host.Env);
                Schedules.On(home, settings, now);
                host.Out.WriteLine($"Schedules are on for {settings.Path}: run-queue (the queue task) starts each job when it's due.");
                ShowSchedules(settings, home, now, host);
                return 0;
            }
            var files = config is null ? Schedules.Recorded(home).ToList() : [JobsConfig.Load(config, host.Env).Path];
            if (files.Count == 0)
                host.Out.WriteLine("No settings file's schedules are on (claude-headless --config FILE schedule on).");
            foreach (var file in files)
            {
                var on = Schedules.Recorded(home).Contains(file, StringComparer.OrdinalIgnoreCase);
                host.Out.WriteLine(on ? $"Schedules are on for {file}." : $"Schedules are off for {file} (schedule on to start them).");
                try
                {
                    ShowSchedules(JobsConfig.Load(file, host.Env), home, now, host);
                }
                catch (Exception error) when (error is UsageException or IOException)
                {
                    host.Out.WriteLine($"  couldn't read it: {error.Message}");
                }
            }
            return 0;
        }
        catch (UsageException error)
        {
            host.Err.WriteLine(error.Message);
            return 2;
        }
    }

    private static void ShowSchedules(JobsConfig settings, string home, DateTime now, CliHost host)
    {
        var any = false;
        foreach (var job in settings.Kinds.Values)
            for (var n = 0; n < job.Schedules.Count; n++)
            {
                any = true;
                var spec = job.Schedules[n];
                var last = Schedules.Last(home, settings.Path, job.Name, n);
                host.Out.WriteLine($"  {job.Name}: {spec}; next {(spec.Next(now) is { } next ? next.ToString("ddd d MMM yyyy HH:mm", CultureInfo.InvariantCulture) : "never")}"
                                   + (last is { } l ? $"; last started (or switched on) {l.ToString("ddd d MMM yyyy HH:mm", CultureInfo.InvariantCulture)}" : ""));
            }
        if (!any)
            host.Out.WriteLine("  (no job has a [[job.schedule]])");
    }

    /// <summary>One job, start to finish. The output already there: nothing to do (unless forced). A usage limit: back
    /// on the queue for after the reset, carrying on from the turn it reached. A reply that isn't the shape the settings
    /// ask for, a step or Claude failing: a "failed" review item (if the settings give one) and exit 1, the input kept.</summary>
    internal static int RunJob(JobsConfig settings, JobKind job, string inputPath, string? outFile, CliHost host, bool force = false,
        bool prepareOnly = false, Actor? actor = null)
    {
        var by = actor ?? host.By;
        // The outbound guard's need-to-know terms (0.13.0), when its tiers are here: every line logged or printed, and
        // every review item and notification, has each term as its alias, whatever Claude's reply or a step said.
        var (guard, guardProblem) = Gates.LoadGuard(settings.Dir);
        var plainLog = Logger.Create(settings.LogFile, host.Out, stampEcho: false);
        Action<string> log = guard is null ? plainLog : line => plainLog(guard.Redact(line));
        string Safe(string text) => guard?.Redact(text) ?? text;
        if (guardProblem is not null)
            log($"job {job.Name}: outbound guard: {guardProblem}" + (job.NeedToKnow is null ? " (this run's lines aren't redacted)" : ""));
        var input = JsonNode.Parse(File.ReadAllText(inputPath, Encoding.UTF8)) as JsonObject
                    ?? throw new UsageException($"{inputPath} isn't a JSON object.");
        var date = Jobs.DateOf(job.Date, input);
        var values = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["date"] = date, ["today"] = host.Today(), ["input.path"] = inputPath,
            ["input.name"] = Path.GetFileNameWithoutExtension(inputPath),
        };
        object? Value(string name)
        {
            if (values.TryGetValue(name, out var v))
                return v;
            if (name.StartsWith("input.", StringComparison.Ordinal))
                return Jobs.Field(input, name[6..]);
            if (name.StartsWith("value.", StringComparison.Ordinal))
                return job.Values.GetValueOrDefault(name[6..]);
            if (name.StartsWith("context.", StringComparison.Ordinal) && job.Context.TryGetValue(name[8..], out var file))
                return Prompts.Context(file);   // in its tiers, if it has them (0.9.0)
            return null;
        }
        string Path1(string template) => settings.Resolve(Jobs.Fill(template, Value, single: true)!);

        var target = outFile ?? Path1(job.Output);
        string Shown(string path) => settings.Git is { } g && path.StartsWith(g.Repo, StringComparison.OrdinalIgnoreCase)
            ? Path.GetRelativePath(g.Repo, path).Replace('\\', '/') : path;
        values["output"] = Shown(target);
        if (outFile is null && File.Exists(target) && !force && !prepareOnly)
        {
            log($"job {job.Name}: {Shown(target)} exists already, nothing to do");
            return 0;
        }

        // pause = true (0.13.0): held while paused, before anything is prepared; asked again before the reply is applied.
        var door = job.Pause ? Gates.PauseDoor(settings, log) : null;
        int? Held(bool started, string? snapshotFile)
        {
            var pass = door!.Check(by, what: $"{job.Name} run");
            if (pass.Go)
            {
                if (!started)
                    pass.Say(host.Out);   // a soft pause, run by hand: it goes, and says so
                return null;
            }
            if (by == Actor.Hand)
                return pass.Refuse(host.Err);   // exit 2: nothing done, the input kept
            // Unattended: the door has logged it and counted it in pause/held. Not replayed: a scheduled run's input goes
            // (its schedule makes the next one); any other input is kept, to be run by hand once the pause is over.
            if (outFile is null && input["schedule"] is not null)
            {
                Finish(job, inputPath, work: Path1(job.Work), snapshotFile);
                log($"job {job.Name}: held while paused{(started ? ", its reply not applied" : "")}; not replayed: its schedule runs it next time");
            }
            else
                log($"job {job.Name}: held while paused{(started ? ", its reply not applied" : "")}; the input is kept: claude-headless --config {settings.Path} job {job.Name} --input {inputPath}");
            return 0;
        }
        if (door is not null && Held(false, null) is { } heldAtStart)
            return heldAtStart;

        // The picks (0.14.0): each chosen by the input from the settings' own values, as {pick.NAME}; the only placeholder
        // filled in the claude arguments, so the input chooses among what the settings allow and never writes an argument.
        var picked = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pick in job.Picks.Values)
        {
            var given = (Jobs.Fill(pick.By, Value, single: true) ?? "").Trim();
            if (pick.Choose(given) is not { } chosen)
            {
                var why = $"pick {pick.Name}: '{PyStr.Head(given, 60)}' isn't one of {string.Join(", ", pick.Values.Keys)}, and there's no otherwise";
                if (!prepareOnly)
                    return Failed(settings, job, Value, values, why, log, host, Safe);
                host.Err.WriteLine(Safe($"couldn't prepare the job: {why}"));   // a try: no item
                return 1;
            }
            picked[pick.Name] = chosen;
            values[$"pick.{pick.Name}"] = chosen;
        }
        var claude = Jobs.FillPicks(job.Claude, picked);

        var work = Path1(job.Work);
        values["work"] = work;
        string reply;
        List<string>? body = null;
        Dictionary<string, List<string>>? replySections = null;

        // need_to_know (0.13.0): the block is the guard's, so a guard that won't read stops the job before it's prepared.
        var needToKnowBlock = "";
        if (job.NeedToKnow is { } use)
        {
            if (guardProblem is not null)
                return Failed(settings, job, Value, values, $"need_to_know: the outbound guard can't read its settings, so the job isn't run without its terms ({guardProblem})", log, host, Safe);
            if (guard is null)
                log($"job {job.Name}: need_to_know: no outbound guard settings beside {Path.GetFileName(settings.Path)}, so no need-to-know block");
            needToKnowBlock = guard?.PromptBlock(use) ?? "";
        }

        // A job that edits in place (commit_changed): what git already sees as changed, before the job touches anything,
        // so only what the job changed is committed. Kept until the job finishes, so a rerun after a usage limit (which
        // may have cut Claude off half way through its edits) still counts the earlier attempt's edits as the job's.
        Committer? inPlace = settings.Git is { Commit: true } inPlaceGit && job.CommitChanged.Count > 0 && outFile is null && !prepareOnly
            ? host.Committer(inPlaceGit.Repo) : null;
        var snapshot = inPlace is null ? null : Changes.SnapshotFile(host.Queue.Home, job.Name, inputPath);
        IReadOnlyDictionary<string, string>? before = null;
        try
        {
            if (inPlace is not null)
                before = Changes.Before(inPlace, snapshot!);
            foreach (var extract in job.Extracts)
                values[$"extract.{extract.Name}"] = Jobs.Extract(extract, input);

            // A conversation: the turns, each resuming the last. One prompt is one turn.
            var turns = job.Turns.Count > 0 ? job.Turns : [new TurnSpec(job.Prompt, null, [])];
            var progressPath = Progress(work);
            var done = LoadProgress(progressPath, inputPath);
            // What the run costs (0.12.0), over every turn that finished, a cut-off attempt's too: {run} and {run.*}.
            var cost = new RunCost();
            foreach (var turnDone in done)
                cost.Add(turnDone.Cost ?? new JsonObject());
            cost.Fill(values, claude);
            if (prepareOnly && done.Count > 0)
                throw new UsageException($"this input is part-way through ({done.Count} of {turns.Count} turns done, waiting to carry on): its work folder isn't prepared again");
            if (done.Count == 0)
            {
                if (job.FreshWork && Directory.Exists(work))
                {
                    if (Directory.Exists(Path.Combine(work, ".git")) || File.Exists(Path.Combine(work, ".git")))
                        throw new InvalidDataException($"fresh_work would empty {work}, a git repository: not done");
                    Directory.Delete(work, true);
                }   // nothing left from another run: the method may depend on what's here
                Directory.CreateDirectory(work);
                var context = new Steps.Context(t => Jobs.Fill(t, Value, single: true)!, settings.Resolve, input, host.Today(), log, job.Name,
                    () => host.Pdf(settings, log));
                foreach (var step in job.Prepare)
                    Prepare(step, context, settings, host, log, job.Name);
                if (prepareOnly)
                {
                    PreparedOnly(job, work, host);
                    return 0;
                }
            }
            else
                log($"job {job.Name}: carrying on from turn {done.Count + 1} (turns before it finished earlier)");
            for (var n = 0; n < done.Count; n++)
                (values[$"turn.{n + 1}"], values[$"turn.{n + 1}.session"]) = (done[n].Reply, done[n].Session);

            var runner = host.Claude ?? new ClaudeRunner(host.Queue);
            for (var n = done.Count; n < turns.Count; n++)
            {
                var turn = turns[n];
                // A prompt file in its tiers (0.9.0): the base with the later tiers spliced in; the first turn after the preamble.
                var template = turn.PromptFile is not null ? Prompts.Template(turn.PromptFile) : turn.Text!;
                if (n == 0)
                    template = Prompts.WithPreamble(job.Preamble, Gates.WithNeedToKnow(template, needToKnowBlock));
                var prompt = Jobs.Fill(template, Value)!;
                foreach (var (from, to) in turn.Replace)
                    prompt = prompt.Replace(from, Jobs.Fill(to, Value), StringComparison.Ordinal);
                var command = n == 0 ? claude : [.. claude, "--resume", (string)values["turn.1.session"]!];
                JsonObject result;
                try
                {
                    result = runner.Run(command, prompt, work, TimeSpan.FromMinutes(job.TimeoutMinutes));
                }
                catch (LimitReachedException limit)
                {
                    // Back at its place (0.14.0), then the limit recorded (Retry finds it queued and doesn't add it twice).
                    Queueing.Add(host.Queue, host.Self(), Environment.CurrentDirectory, Queueing.For(job, input));
                    host.Queue.Retry(host.Self(), Environment.CurrentDirectory, limit.Reset);
                    log($"job {job.Name}: usage limit{(turns.Count > 1 ? $" at turn {n + 1}" : "")}, queued again for after {limit.Reset.ToLocalTime():HH:mm}");
                    return 0;
                }
                var text = (result["result"]?.ToString() ?? "").Trim();
                var session = result["session_id"]?.ToString() ?? (n > 0 ? (string)values["turn.1.session"]! : "");
                (values[$"turn.{n + 1}"], values[$"turn.{n + 1}.session"]) = (text, session);
                done.Add((session, text, RunCost.Slice(result)));
                cost.Add(result);
                cost.Fill(values, claude);
                if (turns.Count > 1)
                    SaveProgress(progressPath, inputPath, done);
                log($"job {job.Name}: turn {n + 1} of {turns.Count} done" + (result["total_cost_usd"] is JsonValue c ? $" (${c.GetValue<double>():0.00})" : ""));
            }
            log($"job {job.Name}: the run: {cost.Describe(claude)}");
            reply = done[^1].Reply;

            // "Not one for me": a SKIP: section (named by `skip`) means no output, and a `skipped` item saying why.
            if (job.Skip is { } skipName && Jobs.Sections(reply, [(skipName, false)]).TryGetValue(skipName, out var skipLines))
            {
                var why = Jobs.Items(skipLines, []);
                values[skipName] = why.Count > 0 ? why : ["(no reason given)"];
                log($"job {job.Name}: skipped: {string.Join("; ", (List<string>)values[skipName]!)}");
                if (outFile is not null)
                    return 0;
                AddItem(settings, job.Skipped, Value, Safe);
                Finish(job, inputPath, work, snapshot);
                return 0;
            }

            if (job.Sections.Count > 0)
            {
                var sections = replySections = Jobs.Sections(reply, job.Sections);
                foreach (var (name, _) in job.Sections.Where(s => s.Name != job.Body))
                    values[name] = Jobs.Items(sections.GetValueOrDefault(name), job.EmptyItems);
                if (job.Body is not null)
                    body = sections[job.Body].Where(l => l.Trim().Length > 0).Select(l => l.TrimEnd()).ToList();
            }
            if (body is null && job.BodyTemplate is not null)
                body = Jobs.Fill(File.ReadAllText(job.BodyTemplate, Encoding.UTF8), Value)!.Replace("\r\n", "\n").TrimEnd('\n').Split('\n').ToList();
            body ??= reply.Replace("\r\n", "\n").Split('\n').Where(l => l.Trim().Length > 0).Select(l => l.TrimEnd()).ToList();
            var bodyText = string.Join("\n", body);
            foreach (var pattern in job.MustMatch)
                if (!pattern.IsMatch(bodyText))
                    throw new InvalidDataException($"the reply's {job.Body ?? "text"} doesn't match {pattern}: {PyStr.Head(bodyText, 80)}");
        }
        catch (NothingToDoException nothing)
        {
            log($"job {job.Name}: nothing to do{(nothing.Message.Length > 0 ? $": {nothing.Message}" : "")}");
            if (prepareOnly)
                return 0;
            if (outFile is null)
                Finish(job, inputPath, work, snapshot);
            return 0;
        }
        catch (Exception error) when (error is InvalidDataException or ClaudeRunException or TimeoutException or IOException)
        {
            if (prepareOnly)
            {
                log($"job {job.Name}: prepare failed: {error.Message}");
                host.Err.WriteLine(Safe($"couldn't prepare the job: {error.Message}"));
                return 1;
            }
            return Failed(settings, job, Value, values, error.Message, log, host, Safe);
        }
        // Paused while Claude was working: nothing of the reply is applied, written or committed.
        if (door is not null && Held(true, snapshot) is { } heldAfterClaude)
            return heldAfterClaude;
        foreach (var (from, to) in job.Replace)
            body = body.Select(l => l.Replace(from, to, StringComparison.Ordinal)).ToList();

        // The table: new rows added, existing rows never changed (Claude's changes are reported instead).
        string? tablePath = null, tableText = null;
        if (job.Table is { } table)
        {
            tablePath = Path1(table.File);
            var turnReply = values.GetValueOrDefault($"turn.{table.Turn}") as string ?? "";
            if (Jobs.Merge(File.Exists(tablePath) ? File.ReadAllText(tablePath, Encoding.UTF8) : "", turnReply, table.Block) is { } merged)
            {
                tableText = merged.Text;
                values["table.added"] = merged.Added;
                values["table.changes"] = merged.Changes;
                if (merged.Changes.Count > 0)
                    log($"job {job.Name}: the reply's table differs from {Shown(tablePath)} in {merged.Changes.Count} existing row(s): not applied, reported");
            }
            else
                log($"job {job.Name}: WARNING no table block in turn {table.Turn}'s reply; {Shown(tablePath)} left as it is");
        }

        // The reply's items applied through their commands (not with --out: that's a try, which changes nothing).
        foreach (var each in job.Each)
        {
            if (outFile is null)
                RunEach(each, replySections?.GetValueOrDefault(each.Section), job, settings, Value, values, host, log);
            else
                log($"job {job.Name}: {each.Name}: not run (--out)");
        }

        // Edited in place: commit what changed in the paths the job may change, and only that, before the receipt.
        if (inPlace is not null && before is not null && settings.Git is { } placeGit)
        {
            var globs = job.CommitChanged.Select(Jobs.Glob).ToList();
            List<string> inside, outside;
            try
            {
                (inside, outside) = Changes.Since(inPlace, before, globs);
            }
            catch (IOException error)
            {
                (inside, outside) = ([], []);
                values["commit.error"] = error.Message;
                log($"job {job.Name}: couldn't see what changed: {error.Message}");
            }
            values["changed"] = inside;
            values["changed.outside"] = outside;
            if (outside.Count > 0)
                log($"job {job.Name}: changed outside commit_changed, not committed: {string.Join(", ", outside)}");
            if (inside.Count > 0)
            {
                var subject = Jobs.Fill(job.Commit!, Value, single: true)!;
                var committed = inPlace.Commit(Committer.Message(subject, job.CommitBody is null ? null : Jobs.Fill(job.CommitBody, Value)),
                    inside, trailers: placeGit.Trailers, push: placeGit.Push);
                values["commit"] = committed.Commit ?? "";
                values["commit.error"] = committed.Error ?? "";   // git not set up here (Skipped) is no error
                log(committed.Error is { } e ? $"  commit failed: {e}" : committed.Committed
                    ? $"  committed {committed.Commit} ({inside.Count} file(s)){(placeGit.Push ? committed.Pushed ? ", pushed" : $", push failed: {committed.PushError}" : "")}"
                    : $"  nothing committed{(committed.Skipped is { } s ? $": {s}" : "")}");
            }
            else
                log($"job {job.Name}: nothing changed to commit");
        }

        var lines = new List<string>();
        if (job.Frontmatter.Count > 0)
        {
            // Each filled line made to read (0.7.0): whatever a value holds ("FW: ..."), the line is quoted if it must be.
            var header = Jobs.Header(job.Frontmatter.Select(f => Jobs.Fill(f, Value, single: true)).OfType<string>());
            foreach (var key in header.Quoted)
                log($"job {job.Name}: frontmatter line '{key}' quoted");
            if (header.Left.Count > 0)
                return Failed(settings, job, Value, values, "the frontmatter doesn't read: " + string.Join("; ", header.Left.Select(p =>
                    $"line '{p.Key ?? p.Text}': {p.What}")), log, host, Safe);
            lines.Add("---");
            lines.AddRange(header.Lines);
            lines.Add("---");
            if (job.BodyTemplate is not null && job.Marker is null)
                lines.Add("");
        }
        if (job.Marker is not null)
            lines.Add(job.Marker);
        lines.AddRange(body);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, string.Join("\n", lines) + "\n", new UTF8Encoding(false));
        log($"job {job.Name}: {(job.CommitChanged.Count > 0 ? "wrote the receipt" : "drafted")} {Shown(target)}");
        if (outFile is not null)
        {
            if (job.After.Count > 0)
                log($"job {job.Name}: after-steps not run (--out)");
            return 0;
        }
        if (tablePath is not null && tableText is not null)
            File.WriteAllText(tablePath, tableText, new UTF8Encoding(false));

        var keptByGit = job.CommitChanged.Count > 0;   // in place: committed above; the receipt is no draft to keep
        if (settings.Git is { Commit: true } git && job.Commit is not null && job.CommitChanged.Count == 0)
        {
            var paths = new List<string> { target };
            if (tablePath is not null && tableText is not null)
                paths.Add(tablePath);
            paths.AddRange(job.CommitAlso.Select(Path1).Where(File.Exists));
            var subject = Jobs.Fill(job.Commit, Value, single: true)!;
            var committed = host.Committer(git.Repo).Commit(Committer.Message(subject, job.CommitBody is null ? null : Jobs.Fill(job.CommitBody, Value)),
                paths, trailers: git.Trailers, push: git.Push);
            log(committed.Error is { } e ? $"  commit failed: {e}" : committed.Committed
                ? $"  committed {committed.Commit}{(git.Push ? committed.Pushed ? ", pushed" : $", push failed: {committed.PushError}" : "")}" : "  nothing to commit");
            keptByGit = committed.Committed;
        }
        // Not committed as written (no git, not a repo, or the commit didn't land): keep a copy outside the folder, so
        // the draft can still be compared with what was sent once it's been edited.
        if (!keptByGit && settings.Originals is { } originals)
        {
            var relative = Path.GetRelativePath(settings.OriginalsRoot, target);
            if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
                relative = Path.GetFileName(target);
            var copy = Path.Combine(originals, relative);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(target, copy, true);
                log($"  kept the as-written copy: {copy}");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                log($"  couldn't keep the as-written copy: {error.Message}");
            }
        }
        // The after-steps (0.12.0): with the output written and committed. One that fails raises the failed item once
        // the rest is done; the output stays as written, and the input goes (a rerun would find the output there).
        var afterFailed = job.After.Count > 0 ? RunAfter(job, settings, target, Shown(target), Value, values, host, log) : null;
        AddItem(settings, job.Review, Value, Safe);
        if (job.Notify is { } notify)
            host.Notify(Safe(Jobs.Fill(notify.Title, Value, single: true)!), [Safe(Jobs.Fill(notify.Text, Value)!)]);
        Finish(job, inputPath, work, snapshot);
        return afterFailed is null ? 0 : Failed(settings, job, Value, values, afterFailed, log, host, Safe);
    }

    /// <summary>The [[job.after]] steps (0.12.0), in order, each run in the settings' folder with the job's placeholders
    /// and {output} the output's full path (only the program is taken as a path, as for each-steps). What each said is
    /// {after.NAME} (0.14.0), for the review item. The first that exits non-zero, or can't be started, ends them: why,
    /// for the failed item; null when they all ran.</summary>
    private static string? RunAfter(JobKind job, JobsConfig settings, string target, string shown, Func<string, object?> value,
        Dictionary<string, object?> values, CliHost host, Action<string> log)
    {
        object? AfterValue(string name) => name == "output" ? target : value(name);
        for (var i = 0; i < job.After.Count; i++)
        {
            var after = job.After[i];
            var argv = after.Run.Select(a => Jobs.Fill(a, AfterValue, single: true)).OfType<string>().ToList();
            string? why = null;
            if (argv.Count == 0)
                why = $"after step {after.Name} has no command (its program came out empty)";
            else
            {
                if (argv[0].Contains('/') || argv[0].Contains('\\'))
                    argv[0] = settings.Resolve(argv[0]);
                try
                {
                    var (exit, output) = host.RunStep(argv, settings.Dir);
                    values[$"after.{after.Name}"] = output.Trim();   // what it said, for the review item (0.14.0)
                    var said = PyStr.Head(output.Trim().Replace("\r\n", " ").Replace('\n', ' '), 300);
                    if (exit == 0)
                    {
                        log($"job {job.Name}: after: {after.Name} done{(said.Length > 0 ? $": {said}" : "")}");
                        continue;
                    }
                    why = $"after step {after.Name} exited {exit}{(said.Length > 0 ? $": {said}" : "")}";
                }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or TimeoutException)
                {
                    why = $"after step {after.Name} couldn't run: {error.Message}";
                }
            }
            if (i + 1 < job.After.Count)
                why += $" (the {job.After.Count - i - 1} after it not run)";
            log($"job {job.Name}: {why}; {shown} stays as written");
            return why;
        }
        return null;
    }

    /// <summary>A review item from its template, unless its only_if comes out empty (0.6.0) or its unless doesn't (0.14.0); each field through the
    /// outbound guard's redaction (0.13.0: a need-to-know term becomes its alias), as items are shown on screen.</summary>
    private static void AddItem(JobsConfig settings, ReviewTemplate? review, Func<string, object?> value, Func<string, string> safe)
    {
        if (review is null || settings.ReviewFile is not { } file)
            return;
        if (review.OnlyIf is { } onlyIf && (Jobs.Fill(onlyIf, value, single: true) ?? "").Trim().Length == 0)
            return;
        if (review.Unless is { } unless && (Jobs.Fill(unless, value, single: true) ?? "").Trim().Length > 0)
            return;   // 0.14.0: only when the template comes out empty
        new QueueFile(file, settings.ReviewLock).Add(review.Source, review.Type, Fields(review, value, safe));
    }

    /// <summary>One [[job.each]] (0.6.0): each line of its reply section a JSON object (a line of a JSON list, or a list
    /// on one line, will do; code fences are ignored), and its command run for each, in the settings' folder. What it
    /// did is {NAME.applied}, and what it couldn't, with why, {NAME.failed}: one failing doesn't stop the rest.</summary>
    private static void RunEach(EachSpec each, List<string>? lines, JobKind job, JobsConfig settings, Func<string, object?> value,
        Dictionary<string, object?> values, CliHost host, Action<string> log)
    {
        var applied = new List<string>();
        var failed = new List<string>();
        foreach (var line in Jobs.Items(lines, job.EmptyItems).Where(l => !l.StartsWith("```", StringComparison.Ordinal)))
        {
            JsonNode? parsed = null;
            try
            {
                parsed = JsonNode.Parse(line.TrimEnd(','));
            }
            catch (JsonException)
            {
            }
            var items = parsed switch
            {
                JsonObject o => [o],
                JsonArray a when a.All(x => x is JsonObject) => a.Select(x => x!.AsObject()).ToList(),
                _ => new List<JsonObject>(),
            };
            if (items.Count == 0)
                failed.Add($"{PyStr.Head(line, 120)} (not a JSON object)");
            foreach (var item in items)
            {
                object? ItemValue(string name) => name == "item" ? item   // the whole item, as {item:json} (0.12.0)
                    : name.StartsWith("item.", StringComparison.Ordinal) ? Jobs.ItemField(item, name[5..]) : value(name);
                var label = each.Label is not null && Jobs.Fill(each.Label, ItemValue, single: true) is { Length: > 0 } l ? l : item.ToJsonString();
                var argv = each.Run.Select(a => Jobs.Fill(a, ItemValue, single: true)).OfType<string>().ToList();
                if (argv.Count == 0)
                {
                    failed.Add($"{label} (no command)");
                    continue;
                }
                if (argv[0].Contains('/') || argv[0].Contains('\\'))
                    argv[0] = settings.Resolve(argv[0]);
                int exit;
                string output;
                try
                {
                    (exit, output) = host.RunStep(argv, settings.Dir);
                }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or TimeoutException)
                {
                    (exit, output) = (-1, error.Message);
                }
                var said = PyStr.Head(output.Trim().Replace("\r\n", " ").Replace('\n', ' '), 200);
                if (exit != 0)
                    failed.Add($"{label} ({Path.GetFileNameWithoutExtension(argv[0])} exited {exit}: {said})");
                else if (each.AppliedIf is { } ok && !ok.IsMatch(output.Trim()))
                    failed.Add($"{label} ({Path.GetFileNameWithoutExtension(argv[0])} said: {said})");
                else
                    applied.Add(label);
            }
        }
        values[$"{each.Name}.applied"] = applied;
        values[$"{each.Name}.failed"] = failed;
        log($"job {job.Name}: {each.Name}: {applied.Count} applied" + (failed.Count > 0 ? $", {failed.Count} not: {string.Join("; ", failed)}" : ""));
    }

    /// <summary>A job done (or skipped, or with nothing to do): the input and its attachments deleted (unless the
    /// settings keep it), the progress file, and an in-place job's snapshot.</summary>
    private static void Finish(JobKind job, string inputPath, string work, string? snapshot = null)
    {
        if (snapshot is not null && File.Exists(snapshot))
            File.Delete(snapshot);
        if (job.DeleteInput)
        {
            File.Delete(inputPath);
            var attachments = Path.Combine(Path.GetDirectoryName(inputPath)!, Path.GetFileNameWithoutExtension(inputPath) + "-attachments");
            if (Directory.Exists(attachments))
                Directory.Delete(attachments, true);   // mail-triage's queue handler keeps them beside the email for the job
        }
        if (File.Exists(Progress(work)))
            File.Delete(Progress(work));
    }

    /// <summary>One prepare step: a command (run) here, the built-in steps in Steps.</summary>
    private static void Prepare(PrepareStep step, Steps.Context context, JobsConfig settings, CliHost host, Action<string> log, string job)
    {
        if (step.Kind != StepKind.Run)
        {
            Steps.Do(step, context);
            return;
        }
        var argv = step.Run!.Select(context.Fill).Select(a => a.Contains('/') || a.Contains('\\') ? settings.Resolve(a) : a).ToList();
        string? to = null, kept = null;
        int exit;
        string output;
        if (step.To is { } toTemplate)
        {
            // `to` (0.14.0): a read-only tool's answer (calendar-report, md-inbox list --json) kept for Claude, with no script.
            to = settings.Resolve(context.Fill(toTemplate));
            string err;
            (exit, kept, err) = host.Capture(argv, settings.Dir);
            output = (err.Trim().Length > 0 ? err : kept).Trim();
        }
        else
            (exit, output) = host.RunStep(argv, settings.Dir);
        if (step.NothingToDoExit is { } nothing && exit == nothing)
            throw new NothingToDoException(PyStr.Head(output, 300));
        if (exit != 0)
            throw new InvalidDataException($"prepare step {Path.GetFileName(argv[0])} exited {exit}: {PyStr.Head(output, 300)}");
        if (to is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.WriteAllText(to, kept!, new UTF8Encoding(false));
            log($"job {job}: prepared {to} ({Path.GetFileName(argv[0])}, {kept!.Length:N0} characters)");
            return;
        }
        log($"job {job}: prepared ({Path.GetFileName(argv.Count > 1 ? argv[^1] : argv[0])})");
    }

    /// <summary>--prepare-only (0.10.0): what the steps left in the work folder, a line a file with its size, so the
    /// steps can be checked without asking Claude.</summary>
    private static void PreparedOnly(JobKind job, string work, CliHost host)
    {
        var files = Directory.Exists(work) ? Directory.EnumerateFiles(work, "*", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase).ToList() : [];
        host.Out.WriteLine($"job {job.Name}: prepared only (--prepare-only), Claude not asked; {files.Count} file(s) in {work}:");
        foreach (var file in files)
            host.Out.WriteLine($"  {Path.GetRelativePath(work, file).Replace('\\', '/')} ({new FileInfo(file).Length:N0} bytes)");
    }

    /// <summary>sign-in (0.10.0): a token for the pdf step's permission, through the shared token cache, opening a
    /// browser if one is needed (at a console only).</summary>
    private static int SignIn(List<string> args, string? config, CliHost host)
    {
        if (args.Count > 0)
            return Bad(host, $"unrecognized arguments: {string.Join(" ", args)}");
        if (config is null)
            return Bad(host, "sign-in needs --config FILE (its tenant, login_hint, msal_cache and graph_scope)");
        try
        {
            var settings = JobsConfig.Load(config, host.Env);
            host.SignIn(settings);
            host.Out.WriteLine($"Signed in: the pdf prepare step can use {settings.GraphScope}.");
            return 0;
        }
        catch (UsageException error)
        {
            host.Err.WriteLine(error.Message);
            return 2;
        }
        catch (Exception error)
        {
            host.Err.WriteLine($"Couldn't sign in: {FailureText.Line(error)}");
            return 1;
        }
    }

    private static List<(string Session, string Reply, JsonObject? Cost)> LoadProgress(string path, string input)
    {
        try
        {
            if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is JsonObject p && p["input"]?.ToString() == input
                && p["turns"] is JsonArray turns)
                return turns.OfType<JsonObject>().Select(t => (t["session"]?.ToString() ?? "", t["reply"]?.ToString() ?? "",
                    t["cost"]?.DeepClone() as JsonObject)).ToList();
        }
        catch (Exception error) when (error is IOException or JsonException)
        {
        }
        return [];
    }

    private static void SaveProgress(string path, string input, List<(string Session, string Reply, JsonObject? Cost)> done)
    {
        var turns = new JsonArray();
        foreach (var (session, reply, cost) in done)
            turns.Add((JsonNode)new JsonObject { ["session"] = session, ["reply"] = reply, ["cost"] = cost?.DeepClone() });
        File.WriteAllText(path, new JsonObject { ["input"] = input, ["turns"] = turns }.ToJsonString(), new UTF8Encoding(false));
    }

    /// <summary>A failed job: why (redacted: a ClaudeRunException quotes Claude's output, a must_match failure the
    /// reply) logged, said, and in the failed item. Exit 1.</summary>
    private static int Failed(JobsConfig settings, JobKind job, Func<string, object?> value, Dictionary<string, object?> values, string why,
        Action<string> log, CliHost host, Func<string, string> safe)
    {
        why = safe(why);
        values["error"] = why;
        log($"job {job.Name}: failed: {why}");
        host.Err.WriteLine($"couldn't run the job: {why}");
        AddItem(settings, job.Failed, value, safe);
        return 1;
    }

    private static JsonObject Fields(ReviewTemplate review, Func<string, object?> value, Func<string, string> safe)
    {
        var fields = new JsonObject();
        foreach (var (key, template) in review.Fields)
            if (Jobs.Fill(template, value, single: !template.Contains('\n')) is { } filled)   // a "?" field with nothing in it is left out
                fields[key] = safe(filled);
        return fields;
    }
}
