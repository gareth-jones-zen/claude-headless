using BackgroundTools.Outbound;
using BackgroundTools.WriteDoor;
using ReviewQueue;
using WinBackground;

namespace ClaudeHeadlessTool;

/// <summary>right-hand's pause and outbound guard as claude-headless uses them (0.13.0). It sends nothing itself, so
/// the guard is read only for its need-to-know terms: the block a job's prompt can be given (need_to_know), and the
/// redaction of anything it prints, logs or puts in a review item. The pause holds only a job with pause = true.</summary>
public static class Gates
{
    /// <summary>The name the pause file knows this tool by (`right-hand pause --tool claude-headless`).</summary>
    public const string Tool = "claude-headless";

    /// <summary>What `capabilities` prints: the pause, honoured by jobs that declare it. Not the outbound guard: no
    /// text is sent from here (a job's each- and after-steps send through their own tools, which check it).</summary>
    public static IReadOnlyList<string> Capabilities { get; } = [Pause.Capability];

    /// <summary>The guard's tiers in the settings' folder (outbound-guard-kit.toml, a layer's, the owner's). None of
    /// them there: (null, null), no guard installed and nothing to redact. Any there but one won't read (or the kit's is
    /// missing): (null, why), naming the file, never what's in it.</summary>
    public static (OutboundGuard? Guard, string? Problem) LoadGuard(string configFolder)
    {
        var tiers = GuardTiers.Find(configFolder);
        if (!tiers.Any(t => File.Exists(t.Path)))
            return (null, null);
        try
        {
            return (OutboundGuard.Load(tiers), null);
        }
        catch (OutboundGuardException error)
        {
            return (null, error.Message);
        }
    }

    /// <summary>The pause gate for a job with pause = true: the library's write door with no guard (pause only), raising
    /// pause/held in the settings' review queue for an unattended hold.</summary>
    public static WriteDoor PauseDoor(JobsConfig settings, Action<string> log) => WriteDoor.Open(new DoorOptions
    {
        Tool = Tool,
        PauseFile = settings.PauseFile,
        Queue = settings.ReviewFile is { } file ? new QueueFile(file, settings.ReviewLock) : null,
        Log = log,
    });

    /// <summary>A prompt template with the need-to-know block put in: immediately before its first data block (after
    /// the prompt's own rules and any tiers spliced into it), else at the end. The block's braces are doubled, so a term
    /// is never read as a placeholder. An empty block (no terms): the template unchanged.</summary>
    public static string WithNeedToKnow(string template, string block)
    {
        if (block.Trim().Length == 0)
            return template;
        var text = template.Replace("\r\n", "\n", StringComparison.Ordinal);
        var escaped = block.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("{", "{{", StringComparison.Ordinal)
            .Replace("}", "}}", StringComparison.Ordinal).Trim('\n');
        var at = Prompts.FirstDataBlock(text);
        return at >= 0 ? text[..at] + escaped + "\n\n" + text[at..] : text.TrimEnd('\n') + "\n\n" + escaped + "\n";
    }
}
