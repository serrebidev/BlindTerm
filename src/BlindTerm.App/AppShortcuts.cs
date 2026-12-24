using BlindTerm.Core;

namespace BlindTerm.App;

/// <summary>
/// Keys BlindTerm keeps for its own commands.
///
/// Control belongs to the foreground terminal program while one is active, and to native edit
/// controls at the idle shell prompt. Alt is the single BlindTerm-command modifier. In live
/// screen mode an Alt chord can still be sent to the program with Pass Next.
/// </summary>
internal static class AppShortcuts
{
    public enum ScreenTabTarget { None, Output, Input }

    public const Keys FocusTranscript = Keys.Alt | Keys.D1;
    public const Keys FocusCommandLine = Keys.Alt | Keys.D2;
    public const Keys ToggleReview = Keys.Alt | Keys.D3;

    public const Keys ChangeDirectory = Keys.Alt | Keys.D;
    // Shift, because plain Alt+T is how the Terminal menu itself is opened and a menu
    // mnemonic must keep working. Alt+Shift is still inside BlindTerm's Alt namespace.
    public const Keys Triggers = Keys.Alt | Keys.Shift | Keys.T;
    public const Keys ToggleTriggers = Keys.Alt | Keys.Shift | Keys.G;
    public const Keys Connect = Keys.Alt | Keys.N;
    public const Keys ConnectSsh = Keys.Alt | Keys.Shift | Keys.N;
    // Shift, because plain Alt+B is not free: it is how a menu mnemonic would be reached.
    public const Keys BrowseMuds = Keys.Alt | Keys.Shift | Keys.B;
    public const Keys Interrupt = Keys.Alt | Keys.C;
    public const Keys Escape = Keys.Alt | Keys.OemOpenBrackets;
    public const Keys PassNext = Keys.Alt | Keys.P;
    public const Keys SpeakCurrentLine = Keys.Alt | Keys.L;
    public const Keys SpeakScreen = Keys.Alt | Keys.W;
    public const Keys ToggleSpeakOutput = Keys.Alt | Keys.S;
    public const Keys ToggleMudSounds = Keys.Alt | Keys.M;
    public const Keys SpeakVitals = Keys.Alt | Keys.V;
    public const Keys SpeakRoom = Keys.Alt | Keys.X;
    // Shift, on letters whose plain Alt chords are already spoken for -- Alt+D changes
    // directory, Alt+S is the speech switch, Alt+L speaks the current line, and Alt+R is
    // kept for menu access. Alt+Shift is still inside BlindTerm's Alt namespace.
    public const Keys DropBreadcrumb = Keys.Alt | Keys.Shift | Keys.D;
    public const Keys RetraceSteps = Keys.Alt | Keys.Shift | Keys.R;
    public const Keys StopWalk = Keys.Alt | Keys.Shift | Keys.S;
    public const Keys ToggleSessionLog = Keys.Alt | Keys.Shift | Keys.L;
    public const Keys EndOfTranscript = Keys.Alt | Keys.End;
    public const Keys CopyAll = Keys.Alt | Keys.A;
    public const Keys CopyCommandOutput = Keys.Alt | Keys.O;
    public const Keys PreviousCommand = Keys.Alt | Keys.Up;
    public const Keys NextCommand = Keys.Alt | Keys.Down;

    public static IReadOnlyList<Keys> Assigned { get; } =
    [
        FocusTranscript,
        FocusCommandLine,
        ToggleReview,
        ChangeDirectory,
        Triggers,
        ToggleTriggers,
        Connect,
        ConnectSsh,
        BrowseMuds,
        Interrupt,
        Escape,
        PassNext,
        SpeakCurrentLine,
        SpeakScreen,
        ToggleSpeakOutput,
        ToggleMudSounds,
        SpeakVitals,
        SpeakRoom,
        DropBreadcrumb,
        RetraceSteps,
        StopWalk,
        ToggleSessionLog,
        EndOfTranscript,
        CopyAll,
        CopyCommandOutput,
        PreviousCommand,
        NextCommand,
    ];

    /// <summary>
    /// Alt is BlindTerm's command namespace. Reserving it as a group also keeps standard
    /// menu access (Alt+T, Alt+R, Alt+G and Alt+E) working while a full-screen program owns
    /// the keyboard.
    /// </summary>
    public static bool IsApplicationChord(Keys keyData)
        => (keyData & Keys.Alt) == Keys.Alt;

    /// <summary>
    /// Ctrl chords belong to an interactive line-mode program while its input control has
    /// focus. When the transcript has focus, Windows keeps its native caret and selection
    /// commands for NVDA and JAWS. Ctrl+Alt never bypasses BlindTerm's Alt command namespace.
    ///
    /// Paste is the exception. BlindTerm owns the line being typed, so a program can never
    /// receive a pasted path any way other than through this box, and handing Ctrl+V to the
    /// program would take away the only way to put one there. Alt+C sends the interrupt when
    /// Ctrl+C is wanted for something else.
    ///
    /// Return is another: the line it finishes is in this box, so a program handed the key
    /// alone would be sent an empty line and the text would stay behind.
    /// </summary>
    public static bool ShouldPassControlChord(Keys keyData, bool foregroundProgramActive,
        bool terminalInputFocused)
        => foregroundProgramActive
            && terminalInputFocused
            && (keyData & Keys.Control) == Keys.Control
            && (keyData & Keys.Alt) != Keys.Alt
            && (keyData & Keys.KeyCode) is not (Keys.V or Keys.Enter);

    /// <summary>
    /// An unmodified Tab in the terminal's input asks whatever is reading the line to
    /// complete what was typed: the shell's own editor at an idle prompt, or an inline
    /// program that has taken the keyboard.
    ///
    /// The shell prompt is where completion is used most, and it was the one place this did
    /// not reach. A Tab nothing claimed fell through to window tab order, which moved the
    /// reader from the input box round to the transcript and left the typed line behind in a
    /// box the user was no longer standing in -- the text looked lost and no completion had
    /// happened. Nobody pressing Tab at a terminal prompt is asking for that.
    ///
    /// Shift+Tab remains reverse focus navigation to the transcript, and a Tab pressed in the
    /// transcript remains forward focus navigation to the input field.
    /// </summary>
    public static bool ShouldSendCompletionTab(Keys keyData, bool terminalLineLive,
        bool terminalInputFocused)
        => terminalLineLive
            && terminalInputFocused
            && (keyData & Keys.KeyCode) == Keys.Tab
            && (keyData & (Keys.Control | Keys.Alt | Keys.Shift)) == Keys.None;

    /// <summary>
    /// Full-screen programs use the keyboard proxy as their input field and review mode as
    /// their output field. They keep the same focus contract as inline programs: Shift+Tab
    /// moves from live input to readable output, and Tab returns from output to live input.
    /// </summary>
    public static ScreenTabTarget ScreenTab(Keys keyData, bool screenMode, bool reviewing)
    {
        if (!screenMode || (keyData & Keys.KeyCode) != Keys.Tab
                        || (keyData & (Keys.Control | Keys.Alt)) != Keys.None)
            return ScreenTabTarget.None;

        bool shift = (keyData & Keys.Shift) == Keys.Shift;
        if (!reviewing && shift) return ScreenTabTarget.Output;
        if (reviewing && !shift) return ScreenTabTarget.Input;
        return ScreenTabTarget.None;
    }

    /// <summary>The equivalent focus movement for the native line-mode controls.</summary>
    public static ScreenTabTarget LineTab(Keys keyData, bool screenMode, bool inputFocused,
        bool outputFocused)
    {
        if (screenMode || (keyData & Keys.KeyCode) != Keys.Tab
                       || (keyData & (Keys.Control | Keys.Alt)) != Keys.None)
            return ScreenTabTarget.None;

        bool shift = (keyData & Keys.Shift) == Keys.Shift;
        if (inputFocused && shift) return ScreenTabTarget.Output;
        if (outputFocused && !shift) return ScreenTabTarget.Input;
        return ScreenTabTarget.None;
    }

    /// <summary>
    /// Whether a navigation key typed at the command line is the running program's rather
    /// than the edit box's.
    ///
    /// Codex, Claude Code, OpenCode and Freebuff all ask questions no line of text can answer:
    /// a model list chosen with Up and Down, a reasoning level adjusted with Left and Right,
    /// a picker dismissed with Escape. Those keys have to reach the program. A session on the
    /// far end of a wire is the exception handled by <see cref="ShouldRecallRemoteHistory"/>:
    /// BlindTerm owns its sent line history, because neither a server nor a shell on the other
    /// end of a connection hands one back in anything a reader can sit in.
    ///
    /// An empty command line is the boundary. With nothing typed there is no text to move
    /// through and every one of these keys is dead weight, so the program gets them. The
    /// moment there is something typed the box is an ordinary edit box again -- otherwise a
    /// typo in a long prompt could never be corrected, which is a far worse trade. Alt+P
    /// passes a single key either way.
    ///
    /// A remote session has no local model picker or effort selector to drive, so Left, Right,
    /// Home and End stay as ordinary edit-box caret keys. On an empty remote prompt a shell
    /// answers those with a bell, which BlindTerm would read out as "Attention" together with
    /// the prompt. Up, Down, Escape and the page keys are still passed through.
    /// </summary>
    public static bool ShouldPassNavigationKey(Keys keyData, bool foregroundProgramActive,
        bool terminalInputFocused, bool commandLineEmpty, bool remoteSession = false)
    {
        if (!foregroundProgramActive || !terminalInputFocused || !commandLineEmpty) return false;
        if ((keyData & Keys.Alt) == Keys.Alt) return false;
        // A Ctrl chord is the other rule's business, and answering here as well would send it
        // twice.
        if ((keyData & Keys.Control) == Keys.Control) return false;

        Keys key = keyData & Keys.KeyCode;
        if (key is not (Keys.Up or Keys.Down or Keys.Left or Keys.Right
            or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown or Keys.Escape))
            return false;

        if (remoteSession && key is Keys.Left or Keys.Right or Keys.Home or Keys.End)
            return false;

        return true;
    }

    /// <summary>
    /// A single number used to answer an interactive coding-agent question, or null when the
    /// key belongs to BlindTerm's native command edit instead.
    ///
    /// Agent pickers commonly label their answers 1 through 4 and act on that key immediately.
    /// BlindTerm normally buffers printable text in its accessible edit control, which made a
    /// number appear locally without ever reaching the picker. Only a bare, unmodified digit
    /// on an empty agent line is exceptional. Once text exists, the number is ordinary editable
    /// prompt text again. Alt digits remain BlindTerm focus commands.
    /// </summary>
    public static char? AgentAnswerDigit(Keys keyData, bool agentProgramActive,
        bool numberedChoiceVisible, bool terminalInputFocused, bool commandLineEmpty)
    {
        if (!agentProgramActive || !numberedChoiceVisible
            || !terminalInputFocused || !commandLineEmpty) return null;
        if ((keyData & (Keys.Control | Keys.Alt | Keys.Shift)) != Keys.None) return null;

        Keys key = keyData & Keys.KeyCode;
        if (key is >= Keys.D0 and <= Keys.D9) return (char)('0' + key - Keys.D0);
        if (key is >= Keys.NumPad0 and <= Keys.NumPad9) return (char)('0' + key - Keys.NumPad0);
        return null;
    }

    /// <summary>
    /// Whether this session's far end is another machine rather than a shell or a console on
    /// this one.
    ///
    /// Two separate answers follow from it, which is why it is asked in one place. A remote
    /// shell has no local process tree to detect a running program in, so the empty-command-line
    /// key rules that drive an agent CLI's pickers must not be assumed. And nobody on the far
    /// end can hand its own history back as something a reader can sit in, so BlindTerm keeps
    /// that here instead. A shell reached through the Windows OpenSSH client counts: spoken to
    /// through a local program is not the same thing as local.
    /// </summary>
    public static bool IsRemoteHost(TerminalSessionKind kind)
        => kind is TerminalSessionKind.Remote or TerminalSessionKind.Ssh;

    /// <summary>
    /// Whether an arrow in the command line of a session on the far end of a wire recalls
    /// BlindTerm's own sent-line history.
    ///
    /// Only unmodified Up and Down do this. Left and Right remain editing/navigation keys, and
    /// arrows in the output stay in the output so somebody reading never gets moved away.
    ///
    /// Without it the arrows are handed to the far end, where a shell prompt replies with its
    /// own history at best and its bell at worst -- which BlindTerm reads out as "Attention"
    /// alongside the prompt, while the line that was recalled is nowhere the reader can go and
    /// read it.
    ///
    /// <paramref name="remoteHost"/> is the window's single answer to "is the far end another
    /// machine", rather than the session kind: a client typed at a prompt is started by a local
    /// shell, so the kind says Shell for the whole of a connection that is not local at all.
    /// Asking the kind here while the key rules asked something else is how the two got out of
    /// step, and it is why this takes the answer and not the question.
    /// </summary>
    public static bool ShouldRecallRemoteHistory(Keys keyData, bool remoteHost,
        bool terminalInputFocused)
        => remoteHost
            && terminalInputFocused
            && (keyData & (Keys.Control | Keys.Alt | Keys.Shift)) == Keys.None
            && (keyData & Keys.KeyCode) is Keys.Up or Keys.Down;

    /// <summary>
    /// Whether a typed character in line-mode output should start typing in the command line.
    /// Navigation and control characters are deliberately excluded, so arrows keep reading the
    /// output exactly where its caret already is.
    /// </summary>
    public static bool ShouldMoveTypingToInput(char character, bool screenMode,
        bool outputFocused, bool inputEnabled)
        => !screenMode && outputFocused && inputEnabled && !char.IsControl(character);
}
