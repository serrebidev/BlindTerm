using BlindTerm.App;
using BlindTerm.Core;

namespace BlindTerm.Tests;

public class AccessibleAgentCommandTests
{
    [Theory]
    [InlineData("codex")]
    [InlineData("codex resume --last")]
    [InlineData("claude --continue")]
    [InlineData("opencode")]
    [InlineData("opencode mini --no-replay")]
    [InlineData("opencode2 mini")]
    [InlineData("freebuff")]
    [InlineData("gemini")]
    [InlineData("gemini --yolo")]
    [InlineData("muse")]
    [InlineData("muse --yolo")]
    [InlineData("copilot")]
    [InlineData("copilot --yolo")]
    public void SimpleAgentLaunchesCanBeRememberedForLaterChoiceKeys(string command)
        => Assert.True(AccessibleAgentCommand.IsAgentLaunch(command));

    [Theory]
    [InlineData("echo codex")]
    [InlineData("codex | Out-File result.txt")]
    [InlineData("& claude")]
    public void CompoundOrUnrelatedLinesAreNotRememberedAsAgentLaunches(string command)
        => Assert.False(AccessibleAgentCommand.IsAgentLaunch(command));

    [Theory]
    [InlineData("claude", "claude --ax-screen-reader")]
    [InlineData("claude --resume abc", "claude --ax-screen-reader --resume abc")]
    [InlineData("claude --dangerously-skip-permissions",
        "claude --ax-screen-reader --dangerously-skip-permissions")]
    [InlineData("codex", "codex --no-alt-screen -c tui.raw_output_mode=true -c tui.animations=false")]
    [InlineData("codex resume --last",
        "codex --no-alt-screen -c tui.raw_output_mode=true -c tui.animations=false resume --last")]
    [InlineData("codex --dangerously-bypass-approvals-and-sandbox",
        "codex --no-alt-screen -c tui.raw_output_mode=true -c tui.animations=false --dangerously-bypass-approvals-and-sandbox")]
    [InlineData("codex --ask-for-approval never --sandbox danger-full-access",
        "codex --no-alt-screen -c tui.raw_output_mode=true -c tui.animations=false --ask-for-approval never --sandbox danger-full-access")]
    [InlineData("gemini", "gemini --screen-reader")]
    [InlineData("gemini --yolo", "gemini --screen-reader --yolo")]
    [InlineData("gemini --approval-mode yolo", "gemini --screen-reader --approval-mode yolo")]
    public void SimpleInteractiveLaunchesUseTheAccessibleInterface(string command, string expected)
        => Assert.Equal(expected, AccessibleAgentCommand.Adapt(command));

    [Theory]
    [InlineData("claude --ax-screen-reader")]
    [InlineData("codex --no-alt-screen -c tui.raw_output_mode=false -c tui.animations=true")]
    [InlineData("codex -c tui.alternate_screen=true -c tui.raw_output_mode=true -c tui.animations=false")]
    [InlineData("gemini --screen-reader")]
    [InlineData("gemini --screen-reader --yolo")]
    public void ExplicitChoicesAreRespected(string command)
        => Assert.Equal(command, AccessibleAgentCommand.Adapt(command));

    [Theory]
    [InlineData("echo codex")]
    [InlineData("codex | Out-File result.txt")]
    [InlineData("& codex")]
    [InlineData("C:\\tools\\codex.exe")]
    public void CommandsWhoseMeaningCouldChangeAreLeftAlone(string command)
        => Assert.Equal(command, AccessibleAgentCommand.Adapt(command));

    [Theory]
    [InlineData("freebuff")]
    [InlineData("freebuff --continue")]
    [InlineData("muse")]
    [InlineData("muse --yolo")]
    [InlineData("copilot")]
    [InlineData("copilot --yolo")]
    [InlineData("copilot --allow-all")]
    public void FreebuffGetsNoInventedUnsupportedOption(string command)
        => Assert.Equal(command, AccessibleAgentCommand.Adapt(command));

    // OpenCode 1: the minimal interface is an option.
    [Theory]
    [InlineData("opencode", "opencode --mini --no-replay")]
    [InlineData("opencode -c", "opencode --mini --no-replay -c")]
    [InlineData("opencode .", "opencode --mini --no-replay .")]
    [InlineData("opencode --prompt run", "opencode --mini --no-replay --prompt run")]
    [InlineData("opencode mini", "opencode --mini --no-replay")]
    [InlineData("opencode mini -c", "opencode --mini --no-replay -c")]
    [InlineData("opencode --mini --replay", "opencode --mini --replay")]
    [InlineData("opencode run explain this", "opencode run explain this")]
    [InlineData("opencode --print-logs serve", "opencode --print-logs serve")]
    [InlineData("opencode auth login", "opencode auth login")]
    [InlineData("opencode plug example", "opencode plug example")]
    [InlineData("opencode console login", "opencode console login")]
    [InlineData("opencode generate", "opencode generate")]
    public void OpenCode1StartsItsMinimalInterfaceWithAnOption(string command, string expected)
        => Assert.Equal(expected, AccessibleAgentCommand.Adapt(command, _ => 1));

    // OpenCode 2: the minimal interface is a subcommand, with options of its own.
    [Theory]
    [InlineData("opencode", "opencode mini --no-replay")]
    [InlineData("  opencode.cmd", "  opencode.cmd mini --no-replay")]
    [InlineData("opencode2", "opencode2 mini --no-replay")]
    [InlineData("opencode -c", "opencode mini --no-replay -c")]
    [InlineData("opencode -s ses_1 --fork", "opencode mini --no-replay -s ses_1 --fork")]
    [InlineData("opencode --model=a/b --prompt \"run it\"",
        "opencode mini --no-replay --model=a/b --prompt \"run it\"")]
    [InlineData("opencode --auto", "opencode mini --no-replay --auto")]
    [InlineData("opencode mini --auto", "opencode mini --no-replay --auto")]
    [InlineData("opencode --replay", "opencode mini --replay")]
    [InlineData("opencode .", "opencode mini --no-replay")]
    [InlineData("opencode . -c", "opencode mini --no-replay -c")]
    [InlineData("opencode mini", "opencode mini --no-replay")]
    [InlineData("opencode mini -c", "opencode mini --no-replay -c")]
    [InlineData("opencode --standalone mini", "opencode --standalone mini --no-replay")]
    [InlineData("opencode mini --replay", "opencode mini --replay")]
    [InlineData("opencode mini --no-replay --log-level debug",
        "opencode mini --no-replay --log-level debug")]
    [InlineData("opencode --mini", "opencode mini --no-replay")]
    [InlineData("opencode --mini --no-replay -c", "opencode mini --no-replay -c")]
    public void OpenCode2StartsItsMinimalInterfaceWithASubcommand(string command, string expected)
        => Assert.Equal(expected, AccessibleAgentCommand.Adapt(command, _ => 2));

    // Mini takes no directory and no approval option, and none of these start a session.
    [Theory]
    [InlineData("opencode C:\\code\\project")]
    [InlineData("opencode --help")]
    [InlineData("opencode mini --help")]
    [InlineData("opencode --version")]
    [InlineData("opencode run explain this")]
    [InlineData("opencode auth login")]
    [InlineData("opencode service status")]
    [InlineData("opencode api GET /api/session")]
    [InlineData("opencode update")]
    [InlineData("opencode | more")]
    public void OpenCode2CommandsMiniCannotRunAreLeftAlone(string command)
        => Assert.Equal(command, AccessibleAgentCommand.Adapt(command, _ => 2));

    // The far end of SSH or WSL: only what was typed says which version reads it.
    [Theory]
    [InlineData("opencode", "opencode")]
    [InlineData("opencode -c", "opencode -c")]
    [InlineData("opencode mini", "opencode mini --no-replay")]
    [InlineData("opencode --mini", "opencode --no-replay --mini")]
    [InlineData("opencode serve", "opencode serve")]
    [InlineData("opencode2", "opencode2 mini --no-replay")]
    public void AnUnknownOpenCodeIsNotGuessedAt(string command, string expected)
        => Assert.Equal(expected, AccessibleAgentCommand.Adapt(command, _ => null));

    [Theory]
    [InlineData("claude")]
    [InlineData("opencode serve")]
    [InlineData("opencode | more")]
    [InlineData("echo opencode")]
    public void TheVersionIsOnlyAskedForWhenItDecidesSomething(string command)
        => AccessibleAgentCommand.Adapt(command, _ => throw new InvalidOperationException());

    [Theory]
    [InlineData(TerminalSessionKind.Shell, false, false, true)]
    [InlineData(TerminalSessionKind.Shell, true, true, false)]   // a prompt typed to the agent
    [InlineData(TerminalSessionKind.Shell, true, false, true)]   // a nested shell
    [InlineData(TerminalSessionKind.Handoff, true, true, false)]
    [InlineData(TerminalSessionKind.Ssh, true, true, true)]      // cannot tell; as before
    [InlineData(TerminalSessionKind.Remote, true, false, false)]
    public void OnlyALineAShellReadsIsAdapted(
        TerminalSessionKind kind, bool programOwnsInput, bool agentRunning, bool expected)
        => Assert.Equal(expected,
            AccessibleAgentCommand.ShellReads(kind, programOwnsInput, agentRunning));
}
