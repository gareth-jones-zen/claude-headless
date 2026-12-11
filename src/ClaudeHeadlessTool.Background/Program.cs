// claude-headless-background.exe: no window, ever. What the run-queue task runs, and what queued jobs can run: unattended,
// so a job with pause = true is held by a soft pause (--by hand says otherwise).
return ClaudeHeadlessTool.Cli.Run(args, new ClaudeHeadlessTool.CliHost { Out = TextWriter.Null, Err = TextWriter.Null, By = WinBackground.Actor.Auto });
