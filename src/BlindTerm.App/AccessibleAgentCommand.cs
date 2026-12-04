using System.Text.RegularExpressions;
using BlindTerm.Core;

namespace BlindTerm.App;

/// <summary>
/// Selects the least repainting interface an agent CLI offers when it is launched as a
/// simple shell command.
///
/// Environment variables cover Claude too, but its explicit flag is retained here because
/// it takes precedence over settings and has survived regressions in environment detection.
/// Codex currently has no screen-reader renderer; raw scrollback with animations disabled
/// is its copy-friendly linear TUI, and staying out of the alternate screen is what keeps the
/// command line -- and therefore the keys its pickers are driven with -- on screen at all.
/// OpenCode's minimal interface is its intended linear path: an option in version 1, a
/// subcommand in version 2, and neither accepts the other's. Gemini's screen-reader mode is
/// its linear path. Freebuff, Muse and Copilot expose no corresponding switch and already
/// render inline, so no unsupported argument is invented for them; they are still recognised so
/// their choice prompts keep their number keys.
/// </summary>
internal static partial class AccessibleAgentCommand
{
    /// <summary>Subcommands of either version, other than mini itself.</summary>
    private static readonly HashSet<string> OpenCodeSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "acp", "agent", "api", "attach", "auth", "completion", "console", "db", "debug", "export",
        "generate", "github", "import", "machine", "mcp", "models", "pair", "plug", "plugin", "pr",
        "providers", "reload", "run", "serve", "service", "session", "stats", "uninstall", "update",
        "upgrade", "web",
    };

    /// <summary>Options of either version whose value is the next word.</summary>
    private static readonly HashSet<string> OpenCodeValueOptions = new(StringComparer.Ordinal)
    {
        "--agent", "--cors", "--hostname", "--log-level", "--mdns-domain", "--model", "-m", "--port",
        "--prompt", "--replay-limit", "--server", "--session", "-s",
    };

    /// <summary>Everything version 2's mini accepts. Its other options belong to the full screen.</summary>
    private static readonly HashSet<string> OpenCodeMiniOptions = new(StringComparer.Ordinal)
    {
        "--agent", "--auto", "--continue", "-c", "--fork", "--log-level", "--mini", "--model", "-m",
        "--no-replay", "--print-logs", "--prompt", "--replay", "--replay-limit", "--server",
        "--session", "-s", "--standalone",
    };

    /// <summary>
    /// Whether a submitted line is a shell's to run rather than a prompt for an agent that is
    /// already running. Over SSH the two cannot be told apart.
    /// </summary>
    public static bool ShellReads(TerminalSessionKind kind, bool programOwnsInput, bool agentRunning)
        => kind != TerminalSessionKind.Remote
           && (kind == TerminalSessionKind.Ssh || !(programOwnsInput && agentRunning));

    /// <param name="openCodeMajor">
    /// The major version of the OpenCode a name would start, or null where that is unknown.
    /// </param>
    public static string Adapt(string command, Func<string, int?>? openCodeMajor = null)
    {
        Match match = SimpleLaunch().Match(command);
        if (!match.Success) return command;

        string leading = match.Groups["leading"].Value;
        string executable = match.Groups["executable"].Value;
        string rest = match.Groups["rest"].Value;
        string name = Path.GetFileNameWithoutExtension(executable);

        // Do not reinterpret compound shell expressions. The user may be testing an exact
        // command line or depending on quoting rules that belong to the shell, not to us.
        if (rest.IndexOfAny(['|', ';', '&']) >= 0) return command;

        var additions = new List<string>();
        if (name.Equals("claude", StringComparison.OrdinalIgnoreCase))
        {
            if (!HasOption(rest, "--ax-screen-reader")) additions.Add("--ax-screen-reader");
        }
        else if (name.Equals("gemini", StringComparison.OrdinalIgnoreCase))
        {
            if (!HasOption(rest, "--screen-reader")) additions.Add("--screen-reader");
        }
        else if (name.Equals("codex", StringComparison.OrdinalIgnoreCase))
        {
            if (!HasOption(rest, "--no-alt-screen") && !HasConfig(rest, "tui.alternate_screen"))
                additions.Add("--no-alt-screen");
            if (!HasConfig(rest, "tui.raw_output_mode"))
                additions.Add("-c tui.raw_output_mode=true");
            if (!HasConfig(rest, "tui.animations"))
                additions.Add("-c tui.animations=false");
        }
        else if (name.StartsWith("opencode", StringComparison.OrdinalIgnoreCase))
        {
            // Only version 2 has ever installed a command called opencode2.
            return leading + executable + (name.Length > "opencode".Length
                ? OpenCode(rest, () => 2)
                : OpenCode(rest, () => openCodeMajor?.Invoke(executable)));
        }

        if (additions.Count == 0) return command;
        return $"{leading}{executable} {string.Join(' ', additions)}{rest}";
    }

    /// <summary>
    /// Whether a line starts one of the interactive coding agents whose choice prompts use
    /// single number keys. Kept separate from <see cref="Adapt"/> because the window needs to
    /// remember who owns later input after the launch line itself has disappeared.
    /// </summary>
    public static bool IsAgentLaunch(string command)
    {
        Match match = SimpleLaunch().Match(command);
        if (!match.Success) return false;

        string rest = match.Groups["rest"].Value;
        return rest.IndexOfAny(['|', ';', '&']) < 0;
    }

    /// <summary>The arguments that start OpenCode's minimal interface, or the ones given.</summary>
    private static string OpenCode(string rest, Func<int?> installedMajor)
    {
        Match[] words = Words().Matches(rest).ToArray();
        var options = new List<string>();
        var positionals = new List<Match>();
        for (int i = 0; i < words.Length; i++)
        {
            string word = Unquoted(words[i]);
            if (!word.StartsWith('-'))
            {
                positionals.Add(words[i]);
                continue;
            }
            options.Add(word.Split('=')[0]);
            if (OpenCodeValueOptions.Contains(word)) i++;
        }

        string? first = positionals.Count > 0 ? Unquoted(positionals[0]) : null;
        if (first is not null && OpenCodeSubcommands.Contains(first)) return rest;

        Match? mini = first == "mini" ? positionals[0] : null;
        Match? miniOption = words.FirstOrDefault(word => word.Value == "--mini");
        string replay = options.Contains("--replay") || options.Contains("--no-replay")
            ? string.Empty
            : " --no-replay";

        // Where the version is unknown, the spelling used is the only evidence of it.
        int? major = installedMajor() ?? (mini is not null ? 2 : miniOption is not null ? 1 : null);
        if (major is null) return rest;

        if (major < 2)
            return (miniOption is null ? " --mini" : string.Empty) + replay + Without(rest, mini);

        if (!options.All(OpenCodeMiniOptions.Contains)) return rest;
        if (mini is not null && positionals.Count == 1)
        {
            int end = mini.Index + mini.Length;
            return rest[..end] + replay + rest[end..];
        }

        // Mini takes no directory, and the current one is where it starts anyway.
        if (positionals.Count > 1 || first is not (null or "." or "./" or ".\\")) return rest;
        return " mini" + replay + Without(rest, miniOption, positionals.FirstOrDefault());
    }

    /// <summary>The text without these words and the space before each.</summary>
    private static string Without(string text, params Match?[] words)
    {
        foreach (Match word in words.OfType<Match>().OrderByDescending(word => word.Index))
            text = text[..word.Index].TrimEnd() + text[(word.Index + word.Length)..];
        return text;
    }

    private static string Unquoted(Match word) => word.Value.Trim('"', '\'');

    private static bool HasOption(string arguments, string option)
        => Regex.IsMatch(arguments, $@"(?:^|\s){Regex.Escape(option)}(?:\s|=|$)",
                         RegexOptions.IgnoreCase);

    private static bool HasConfig(string arguments, string key)
        => Regex.IsMatch(arguments,
                         $@"(?:^|\s)(?:-c|--config)(?:\s+|=)[^\r\n]*{Regex.Escape(key)}\s*=",
                         RegexOptions.IgnoreCase);

    // Quotes may sit inside a word: --prompt="two words" is one.
    [GeneratedRegex("(?:\"[^\"]*\"|'[^']*'|\\S)+", RegexOptions.CultureInvariant)]
    private static partial Regex Words();

    [GeneratedRegex(@"^(?<leading>\s*)(?<executable>(?:claude|codex|opencode2?|freebuff|gemini|muse|copilot)(?:\.(?:exe|cmd|ps1))?)(?<rest>(?:\s.*)?)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SimpleLaunch();
}
