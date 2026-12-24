using System.ComponentModel;
using System.Diagnostics;
using System.Media;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using BlindTerm.App.Defterm;
using BlindTerm.Core;
using BlindTerm.Core.DefaultTerminal;
using BlindTerm.Core.Net;
using BlindTerm.Core.Pty;
using BlindTerm.Core.Sound;
using BlindTerm.Core.Speech;
using BlindTerm.Core.Triggers;
using BlindTerm.Core.Updates;

namespace BlindTerm.App;

/// <summary>
/// Three controls, top to bottom, and two ways of using them.
///
///  1. Transcript -- a read-only multiline text box, which is a real Win32 edit control. That
///     is the whole accessibility strategy: NVDA and JAWS have read edit controls perfectly
///     for twenty years, so arrowing by line, word and character, say-all, braille following
///     the caret, the JAWS cursor, find, select and copy all work without a line of code here.
///  2. Current line -- whatever the program has not finished printing. A complete prompt is
///     recorded provisionally in the transcript as soon as it is spoken, but stays here while
///     it waits for an answer.
///  3. Command line -- an ordinary text box. Enter sends.
///
/// When a full-screen program takes the screen the window switches to screen mode: every
/// keystroke goes to the program instead of to a control, and reading follows the cursor.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class MainForm : Form
{
    private readonly TextBox _transcript = new();
    private readonly ScreenSurface _screenSurface = new();
    // A native edit control gives NVDA and JAWS their normal keyboard-echo context while the
    // form routes the actual keystrokes to the full-screen program. Its text never changes.
    private readonly KeyboardEchoProxy _screenKeyboard;
    private readonly Label _live = new();
    private readonly TextBox _command = new();
    private readonly MenuStrip _menu = new();
    // ToolStrip menu mode does not necessarily move Win32 focus away from the control below
    // it. Remember the MenuStrip's own activation events instead: while it is active, native
    // menu navigation must see every key before the terminal's global keyboard routing does.
    private bool _menuActive;
    private readonly ToolStripMenuItem _speakOutputItem = new("Speak &output");
    private readonly ToolStripMenuItem _speakInBackgroundItem = new("Speak output in the &background");
    private readonly ToolStripMenuItem _speakOffCursorItem = new("Speak &background changes");
    private readonly ToolStripMenuItem _mudSoundsItem = new("&MUD sounds");
    private readonly ToolStripMenuItem _downloadSoundsItem = new("&Download sounds a MUD offers");
    private readonly ToolStripMenuItem _mudStatusItem = new("MUD room and vitals in the &transcript");
    private readonly ToolStripMenuItem _speakMudStatusItem = new("Speak MUD room and &vitals");
    private readonly ToolStripMenuItem _triggersActiveItem = new("Trigg&ers are active");
    private readonly ToolStripMenuItem _checkUpdatesItem = new("Check for &updates...");
    private readonly ToolStripMenuItem _defaultTerminalItem = new("Use BlindTerm as the &default terminal");
    private readonly ToolStripMenuItem _sessionLogItem = new("Log this session to a &file");
    private readonly System.Windows.Forms.Timer _reviewFocusSpeechTimer = new() { Interval = 120 };
    // Sounds repeat by being started again when they finish, so something has to notice that
    // they have. Four times a second is under the gap anyone hears between two repeats.
    private readonly System.Windows.Forms.Timer _soundTimer = new() { Interval = 250 };
    // A shell redraws a completed line in as many pieces as it likes -- the flushed text
    // echoed back, then the completion replacing its last word. Reading the first piece would
    // announce half a command; this waits for the redrawing to stop.
    private readonly System.Windows.Forms.Timer _completionEchoTimer = new() { Interval = 120 };
    // Streaming output can change both the transcript and its live final line dozens of times
    // in one scheduler slice. Collapse those changes into one native edit and one label update
    // so layout and accessibility events do not keep the UI thread -- and NVDA -- busy.
    private readonly System.Windows.Forms.Timer _transcriptMirrorTimer = new() { Interval = 16 };
    private readonly System.Windows.Forms.Timer _updateTimer = new();

    private readonly TerminalHost _host;
    private readonly AppSettings _settings;
    private readonly SettingsStore _settingsStore;
    private readonly UpdateClient _updates = new();
    private readonly TerminalNews _news = new();
    private readonly ScreenNews _screenNews = new();
    private readonly ForegroundProgramState _foregroundProgram;
    private readonly CommandCompletionInput _completionInput = new();
    private readonly TypedCharacters _typed = new();
    private readonly CommandCompletionEcho _completionEcho = new();
    private readonly LatestResponse _latestResponse = new();

    /// <summary>First transcript line whose pending UI mirror may differ.</summary>
    private int? _mirrorFromLine;
    private bool _mirrorFollow;
    private string? _pendingLiveText;
    private BlindTerm.Core.Vt.OpenCodeMiniOverlay? _openCodeOverlay;

    private MspPlayer? _sounds;
    private SoundDownloader? _soundDownloads;

    /// <summary>
    /// What the user has asked to be told about, and what to do about each. Loaded from the
    /// settings when the window is built, and reloaded whenever the dialog changes them.
    /// </summary>
    private readonly TriggerEngine _triggers = new();

    /// <summary>
    /// The aliases in force over the settings' own list, so what is written or removed by
    /// typing at a MUD is what the settings hold and what gets saved.
    /// </summary>
    private readonly MudAliasBook _aliases;

    /// <summary>
    /// The timers in force over the settings' own list, and when each next wants to fire.
    /// The schedule is restarted when a session connects and whenever a timer is written
    /// or taken away -- see <see cref="MudTimerSchedule"/>.
    /// </summary>
    private readonly MudTimerBook _timers;
    private readonly MudTimerSchedule _timerSchedule;

    /// <summary>Asks the timer schedule what is owed, four times a second.</summary>
    private readonly System.Windows.Forms.Timer _mudTimerPump = new() { Interval = 250 };

    /// <summary>Whether the timers are running in this window: only while it holds a MUD.</summary>
    private bool _mudTimersArmed;

    /// <summary>Where a trigger's own sounds are played. Built the first time one asks.</summary>
    private SoundBoard? _triggerSounds;

    private readonly CommandHistory _history = new();
    private readonly CommandHistory _telnetHistory = new();
    private int _commandBlockIndex = -1;
    private bool _nanoAnnounced;
    private bool _askedAboutDefaultTerminal;
    private bool _checkingForUpdates;
    private string? _offeredUpdateVersion;
    private string? _nanoPrompt;
    private int _proxyNanoRow = -1;

    /// <summary>
    /// A locally launched coding agent owns single-number choice keys. Ordinary printable text
    /// still belongs to the accessible command edit, but a bare numbered answer must reach the
    /// agent immediately rather than sit unseen in that edit waiting for Return.
    /// </summary>
    private bool _agentLineProgram;

    /// <summary>
    /// A shell started by this window is running the ssh client, so the prompt in front of the
    /// reader is on a machine at the other end of a connection.
    ///
    /// The session kind cannot tell anyone that: --ssh and the Terminal menu are the kinds that
    /// say Ssh, and a client typed at a prompt leaves this window a Shell with a child process.
    /// Remembered from the line that started it, and worked out again every time a line is
    /// submitted at an idle prompt, because starting a program is the only thing a submitted
    /// line at an idle prompt can do.
    /// </summary>
    private bool _sshLineProgram;

    /// <summary>The screen a full-screen program is showing, or null in line mode.</summary>
    private string[]? _screen;

    /// <summary>
    /// While set, keys are sent to the program raw even in line mode. This is the escape
    /// hatch for a chord BlindTerm would otherwise claim.
    /// </summary>
    private bool _passThroughNext;

    /// <summary>
    /// Set while the screen is frozen for reading.
    ///
    /// In a full-screen program every key belongs to the program, which leaves nothing to
    /// read the screen *with*: an arrow key moves the editor's cursor rather than moving down
    /// a line. Review mode is the way out. It stops the frame being redrawn, hands the
    /// keyboard back to the text box, and lets the screen reader do what it does to any edit
    /// control -- line, word and character navigation, say-all, braille following the caret.
    /// The program carries on running, untouched, and nothing typed reaches it.
    /// </summary>
    private bool _reviewing;

    /// <summary>Whether keystrokes are going straight to the program.</summary>
    private bool LivePassthrough => _screen is not null && !_reviewing;

    /// <summary>Whether the caret has been parked away from the end to read something.</summary>
    private bool FollowingOutput => _screen is not null || _transcript.SelectionStart >= LastLineStart;

    private bool ScreenMode => _screen is not null;

    /// <summary>
    /// Whether the far end is a host on the network rather than a shell or console Windows
    /// handed over. A remote shell has no local process tree to detect a program in, so the
    /// empty-command-line key rules that drive an agent CLI's pickers must not be assumed, and
    /// its history is BlindTerm's to keep rather than the far end's to answer with.
    ///
    /// This is the one answer both of those rules ask, and it has two ways to be yes: a session
    /// BlindTerm opened itself knows from its kind, and a shell running the ssh client that
    /// somebody typed knows from the line that started it. Working the answer out separately at
    /// each place that needed it is how the key rules came to call an ssh session local while
    /// the session itself said Remote, and how an ssh client typed at a prompt was missed
    /// altogether.
    /// </summary>
    private bool RemoteSession => AppShortcuts.IsRemoteHost(_host.Kind) || _sshLineProgram;

    public MainForm(TerminalHost host, AppSettings settings, SettingsStore settingsStore)
    {
        _host = host;
        // Asked of the session rather than captured once: the window is built before the
        // shell it will show has been started, and what counts as a running program differs
        // between a shell, a handed-over console and a host on the network.
        _foregroundProgram = new ForegroundProgramState(() => _host.ProgramOwnsInput);
        _screenKeyboard = new KeyboardEchoProxy();
        _settings = settings;
        _settingsStore = settingsStore;
        _aliases = new MudAliasBook(settings.Aliases);
        _timers = new MudTimerBook(settings.Timers);
        _timerSchedule = new MudTimerSchedule(_timers);
        _mudTimerPump.Tick += OnMudTimerTick;
        _mudTimerPump.Start();
        _host.Announcer.SpeakInBackground = settings.SpeakInBackground;
        ReloadTriggers();

        Text = "BlindTerm";
        Width = 1000;
        Height = 700;
        KeyPreview = true;

        BuildMenu();
        BuildControls();

        // Moving focus between the live surface and the review edit control makes screen
        // readers announce the control name, role and states. Speak the useful result just
        // after that focus event so it replaces that furniture instead of being replaced by
        // it. The short delay lets NVDA finish handling the key gesture and its resulting
        // focus event; without it, NVDA's later focus announcement replaces the useful line.
        _reviewFocusSpeechTimer.Tick += (_, _) =>
        {
            _reviewFocusSpeechTimer.Stop();
            if (_reviewing) SpeakCaretLine();
            else if (ScreenMode) Say("Back to the program");
        };

        _soundTimer.Tick += (_, _) =>
        {
            _sounds?.Tick();
            _triggerSounds?.Tick();

            // Nothing left to watch, so stop watching. The timer starts when a sound starts
            // and only ever stopped when sounds were turned off or the window closed, so a
            // window that had played one sound kept waking four times a second for the rest
            // of the session -- on the window thread, for nothing.
            if (_sounds?.IsPlaying != true && _triggerSounds?.IsPlaying != true) _soundTimer.Stop();
        };
        _completionEchoTimer.Tick += (_, _) =>
        {
            _completionEchoTimer.Stop();
            SpeakCompletedLine();
        };
        _transcriptMirrorTimer.Tick += (_, _) => FlushTranscriptMirror();
        _updateTimer.Tick += async (_, _) => await CheckForUpdates(automatic: true);
        ConfigureAutomaticUpdates();

        _host.Updated += OnUpdated;
        _host.Bell += OnBell;
        _host.SoundRequested += OnSoundRequested;
        _host.StatusReceived += OnStatusReceived;
        _host.MsdpStatusReceived += OnStatusReceived;
        _host.TitleChanged += title => Text = string.IsNullOrWhiteSpace(title) ? "BlindTerm" : $"{title} — BlindTerm";
        _host.Exited += OnExited;
    }

    // ---- Construction ----

    private void BuildControls()
    {
        var font = new Font("Consolas", 11f);

        _transcript.Multiline = true;
        _transcript.ReadOnly = true;
        _transcript.ScrollBars = ScrollBars.Vertical;
        // A logical line longer than the window must wrap rather than run off the right edge.
        // Codex, Claude Code and OpenCode write whole paragraphs to one row, and a terminal
        // that keeps them on one unwrapped line hides everything past the window's edge, which
        // reads as truncated even though the text is all there.
        _transcript.WordWrap = true;
        // Keep the selection visible when focus moves away, so a reader still reports it.
        _transcript.HideSelection = false;
        _transcript.ShortcutsEnabled = true;
        _transcript.Font = font;
        _transcript.Dock = DockStyle.Fill;
        // Said out loud rather than left to the default. These two are native edit controls,
        // and a native edit control paints itself out of the system's own brushes, which are
        // still the light ones whatever colour mode the rest of the window is in. Naming the
        // system colours here is what puts the transcript and the command line into the same
        // dark as everything around them -- and it is not a dark-only fix, because in light
        // mode these are exactly the colours they were already being painted.
        _transcript.BackColor = SystemColors.Window;
        _transcript.ForeColor = SystemColors.WindowText;
        _transcript.AccessibleName = "Output";
        _transcript.AccessibleRole = AccessibleRole.Text;
        _transcript.TabIndex = 0;

        _screenSurface.Dock = DockStyle.Fill;
        _screenSurface.TabIndex = 0;
        _screenSurface.Visible = false;

        _screenKeyboard.BorderStyle = BorderStyle.None;
        _screenKeyboard.BackColor = SystemColors.Window;
        _screenKeyboard.ForeColor = SystemColors.WindowText;
        _screenKeyboard.Size = new Size(2, 2);
        _screenKeyboard.Location = new Point(0, 0);
        _screenKeyboard.TabStop = false;
        _screenKeyboard.Visible = false;

        _live.AutoSize = true;
        _live.Padding = new Padding(2, 0, 2, 0);
        _live.Font = font;
        _live.Dock = DockStyle.Fill;
        _live.TabStop = false;
        // A label has nowhere to put its content but its name, and naming it "Current line" --
        // which is what this did -- left a reader that reached it with no way to read the line
        // it holds. The name is the line; the description says what the line is.
        _live.AccessibleDescription = "Current line: the prompt or output not yet finished.";
        _live.TabIndex = 1;

        _command.Font = font;
        _command.Dock = DockStyle.Fill;
        _command.BackColor = SystemColors.Window;
        _command.ForeColor = SystemColors.WindowText;
        _command.AccessibleName = "Command line";
        _command.TabIndex = 2;
        _command.KeyDown += OnCommandKeyDown;

        // The transcript and live screen share the large top region. Only one is visible:
        // the edit control while reading, and the non-editable surface while keys belong to
        // a full-screen program. The other two rows remain one line each.
        var terminalView = new Panel { Dock = DockStyle.Fill };
        terminalView.Controls.Add(_transcript);
        terminalView.Controls.Add(_screenSurface);
        terminalView.Controls.Add(_screenKeyboard);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(6),
        };
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(terminalView, 0, 0);
        layout.Controls.Add(_live, 0, 1);
        layout.Controls.Add(_command, 0, 2);

        Controls.Add(layout);
        Controls.Add(_menu);
        MainMenuStrip = _menu;

        // Where the window opens, rather than where it lands and is then moved to. Without
        // this the output pane takes focus first because it is first in the tab order, and a
        // screen reader reads it out before the command line takes over -- so the window
        // announces itself twice before anything has happened.
        ActiveControl = _command;
    }

    /// <summary>
    /// Every command also lives in the menu. Alt is the application-command modifier, leaving
    /// ordinary Ctrl editing keys alone. The menu is how anyone finds the commands, and both
    /// readers announce menus perfectly.
    /// </summary>
    private void BuildMenu()
    {
        var terminal = new ToolStripMenuItem("&Terminal");
        terminal.DropDownItems.Add(Item("Change &directory...", AppShortcuts.ChangeDirectory,
            ChangeDirectory));
        terminal.DropDownItems.Add(Item("Connect to a telnet &host...", AppShortcuts.Connect,
            ConnectToHost));
        terminal.DropDownItems.Add(Item("Connect to an &SSH host...", AppShortcuts.ConnectSsh,
            ConnectToSshHost));
        // In the menu in its own right, not only as a button inside the connect dialog.
        // "Which MUD" is a different question from "what address", and somebody who has not
        // got an address has no reason to open a dialog that asks for one.
        var browseItem = Item("&Browse for MUDs...", AppShortcuts.BrowseMuds, BrowseForMuds);
        browseItem.AccessibleDescription =
            "Search a directory of MUDs by genre, players online, thirty-day average or name, "
            + "and connect to the one you choose.";
        terminal.DropDownItems.Add(browseItem);
        terminal.DropDownItems.Add(new ToolStripSeparator());
        terminal.DropDownItems.Add(Item("Send Ctrl+&C (interrupt)", AppShortcuts.Interrupt,
            () => _host.Send([0x03])));
        terminal.DropDownItems.Add(Item("Send &Escape", AppShortcuts.Escape,
            () => _host.Send([0x1b])));
        terminal.DropDownItems.Add(Item("Send Shift+&Tab", Keys.None,
            () => _host.Send([0x1b, (byte)'[', (byte)'Z'])));
        terminal.DropDownItems.Add(new ToolStripSeparator());
        terminal.DropDownItems.Add(Item("&Pass next chord to the program", AppShortcuts.PassNext,
            () => { _passThroughNext = true; Say("Pass through next key. Press Alt+P again to cancel"); }));
        terminal.DropDownItems.Add(new ToolStripSeparator());
        _sessionLogItem.ShortcutKeys = AppShortcuts.ToggleSessionLog;
        _sessionLogItem.AccessibleDescription =
            "Write everything this session prints to a file under the BlindTerm folder in "
            + "Application Data, for reading back later. Starts the log, or stops it.";
        _sessionLogItem.Click += (_, _) => ToggleSessionLog();
        terminal.DropDownItems.Add(_sessionLogItem);
        terminal.DropDownItems.Add(Item("E&xit", Keys.None, Close));

        var edit = new ToolStripMenuItem("&Edit");
        edit.DropDownItems.Add(Item("Copy &all", AppShortcuts.CopyAll, CopyAll));
        edit.DropDownItems.Add(Item("Copy current command &output", AppShortcuts.CopyCommandOutput,
            CopyCommandOutput));
        edit.DropDownItems.Add(new ToolStripSeparator());
        edit.DropDownItems.Add(Item("&Transcript", AppShortcuts.FocusTranscript, FocusTranscript));
        edit.DropDownItems.Add(Item("&Command line", AppShortcuts.FocusCommandLine,
            FocusCommandLine));
        edit.DropDownItems.Add(Item("&End of transcript", AppShortcuts.EndOfTranscript, GoToEnd));
        edit.DropDownItems.Add(new ToolStripSeparator());
        edit.DropDownItems.Add(Item("&Previous command", AppShortcuts.PreviousCommand,
            PreviousCommand));
        edit.DropDownItems.Add(Item("&Next command", AppShortcuts.NextCommand, NextCommand));

        var tools = new ToolStripMenuItem("T&ools");
        tools.DropDownItems.Add(Item("&Settings...", Keys.None, ShowSettings));
        _defaultTerminalItem.CheckOnClick = false;
        _defaultTerminalItem.Click += (_, _) => ToggleDefaultTerminal();
        _defaultTerminalItem.AccessibleDescription =
            "Whether Windows opens BlindTerm when a command-line program needs a terminal.";
        RefreshDefaultTerminalItem();
        tools.DropDownItems.Add(_defaultTerminalItem);
        tools.DropDownItems.Add(new ToolStripSeparator());

        var triggersItem = Item("T&riggers...", AppShortcuts.Triggers, ShowTriggers);
        triggersItem.AccessibleDescription =
            "Things to watch the output for, and what to do when one of them happens: say "
            + "something, play a sound, keep a line quiet, or send a line back.";
        tools.DropDownItems.Add(triggersItem);
        _triggersActiveItem.Checked = _settings.TriggersEnabled;
        _triggersActiveItem.ShortcutKeys = AppShortcuts.ToggleTriggers;
        _triggersActiveItem.AccessibleDescription =
            "The master switch over every trigger. Turning it off stops them all without "
            + "changing any of them.";
        _triggersActiveItem.Click += (_, _) => ToggleTriggers();
        tools.DropDownItems.Add(_triggersActiveItem);
        tools.DropDownItems.Add(new ToolStripSeparator());

        var read = new ToolStripMenuItem("&Reading");
        read.DropDownItems.Add(Item("&Read the screen (freeze and navigate)", AppShortcuts.ToggleReview, ToggleReview));
        read.DropDownItems.Add(Item("Speak &current line", AppShortcuts.SpeakCurrentLine, SpeakCurrentLine));
        read.DropDownItems.Add(Item("Speak whole &screen", AppShortcuts.SpeakScreen, SpeakScreen));
        _speakOutputItem.Checked = true;
        _speakOutputItem.ShortcutKeys = AppShortcuts.ToggleSpeakOutput;
        _speakOutputItem.Click += (_, _) => ToggleSpeakOutput();
        read.DropDownItems.Add(_speakOutputItem);
        _speakInBackgroundItem.Checked = _settings.SpeakInBackground;
        _speakInBackgroundItem.AccessibleDescription =
            "Whether output is spoken while you are working in another window. Off by default: "
            + "a screen reader has one voice, and a terminal that keeps talking after you have "
            + "left it talks over whatever you went to read. Speech is only for when you are "
            + "in the app.";
        _speakInBackgroundItem.Click += (_, _) => ToggleSpeakInBackground();
        read.DropDownItems.Add(_speakInBackgroundItem);
        _speakOffCursorItem.Click += (_, _) => ToggleOffCursor();
        read.DropDownItems.Add(_speakOffCursorItem);
        _mudSoundsItem.Checked = _settings.MudSounds;
        _mudSoundsItem.ShortcutKeys = AppShortcuts.ToggleMudSounds;
        _mudSoundsItem.AccessibleDescription =
            "Whether a MUD may play sounds. Its sound triggers are kept out of the text either way.";
        _mudSoundsItem.Click += (_, _) => ToggleMudSounds();
        read.DropDownItems.Add(_mudSoundsItem);
        // Beside the switch it is really part of. A MUD keeps its sounds on its own web
        // server, so for anyone without a sound pack already unpacked, turning sounds on and
        // leaving this off is turning on silence -- and the setting was buried in a dialog.
        _downloadSoundsItem.Checked = _settings.DownloadSounds;
        _downloadSoundsItem.AccessibleDescription =
            "Whether a sound a MUD offers may be fetched when this machine does not have it. "
            + "The address comes from the MUD.";
        _downloadSoundsItem.Click += (_, _) => ToggleDownloadSounds();
        read.DropDownItems.Add(_downloadSoundsItem);

        read.DropDownItems.Add(new ToolStripSeparator());
        read.DropDownItems.Add(Item("Speak &room and exits", AppShortcuts.SpeakRoom, SpeakRoom));
        read.DropDownItems.Add(Item("Speak &health and other pools", AppShortcuts.SpeakVitals, SpeakVitals));
        read.DropDownItems.Add(Item("Drop a &breadcrumb", AppShortcuts.DropBreadcrumb, DropBreadcrumb));
        read.DropDownItems.Add(Item("&Retrace my steps", AppShortcuts.RetraceSteps, RetraceSteps));
        read.DropDownItems.Add(Item("Sto&p walking", AppShortcuts.StopWalk, StopWalkCommand));
        _mudStatusItem.Checked = _settings.MudStatus;
        _mudStatusItem.AccessibleDescription =
            "Whether what a MUD says about the room and the character is written into the "
            + "transcript as it happens.";
        _mudStatusItem.Click += (_, _) => ToggleMudStatus();
        read.DropDownItems.Add(_mudStatusItem);
        _speakMudStatusItem.Checked = _settings.SpeakMudStatus;
        _speakMudStatusItem.AccessibleDescription =
            "Whether those lines are also read out as they arrive, rather than only on request.";
        _speakMudStatusItem.Click += (_, _) => ToggleSpeakMudStatus();
        read.DropDownItems.Add(_speakMudStatusItem);
        read.DropDownItems.Add(Item("&Server information", ShowServerInformation));
        tools.DropDownItems.Add(read);

        var help = new ToolStripMenuItem("&Help");
        _checkUpdatesItem.Click += async (_, _) => await CheckForUpdates();
        help.DropDownItems.Add(_checkUpdatesItem);
        help.DropDownItems.Add(Item("Report an &issue on GitHub...", () => ReportIssue.Show(this)));
        help.DropDownItems.Add(new ToolStripSeparator());
        help.DropDownItems.Add(Item("&About BlindTerm...", ShowAbout));

        _menu.Items.AddRange([terminal, edit, tools, help]);
        _menu.Dock = DockStyle.Top;
        _menu.MenuActivate += (_, _) => _menuActive = true;
        _menu.MenuDeactivate += (_, _) => _menuActive = false;
    }

    private static ToolStripMenuItem Item(string text, Keys shortcut, Action action)
    {
        var item = new ToolStripMenuItem(text) { ShortcutKeys = shortcut };
        item.Click += (_, _) => action();
        return item;
    }

    private static ToolStripMenuItem Item(string text, Action action)
    {
        var item = new ToolStripMenuItem(text);
        item.Click += (_, _) => action();
        return item;
    }

    // ---- Terminal updates ----

    private void OnUpdated(TerminalUpdate update)
    {
        // Output is read on a background thread and marshalled here, so an update can still be
        // in flight when the window closes -- most reliably when the shell is told to exit and
        // its farewell line arrives just after. Appending to a disposed text box throws on the
        // UI thread, which ends the process rather than the window.
        if (IsDisposed || Disposing) return;

        if (!update.External) _openCodeOverlay = update.OpenCodeOverlay;

        if (update.AlternateScreen is not null)
        {
            FlushTranscriptMirror();
            EnterOrUpdateScreenMode(update);
            return;
        }

        if (_screen is not null)
        {
            // LeaveScreenMode puts the whole transcript back, this update's lines included, so
            // they are not mirrored again. They still have to be read out, logged and shown to
            // the triggers, and the prompt that came with them is the current line.
            LeaveScreenMode();
        }
        else
        {
            QueueTranscriptMirror(update);
        }

        // A batch the app wrote itself carries no reading of the terminal, so the prompt the
        // shell is sitting at is whatever it already was. Applying this batch's empty live
        // text would blank the current line and drop password mode halfway through a login.
        if (!update.External)
        {
            _pendingLiveText = update.LiveText;
            if (!_transcriptMirrorTimer.Enabled) _transcriptMirrorTimer.Start();
            if (_completionEcho.Pending)
            {
                _completionEchoTimer.Stop();
                _completionEchoTimer.Start();
            }
        }

        // The log is the raw record, so it is written before triggers decide what is
        // spoken: a line a trigger silences was still said, and it belongs in the record
        // somebody reads back later.
        _sessionLog?.Write(update.NewLines);
        if (_sessionLog is { Failed: true })
        {
            CloseSessionLog();
            Say("Session log stopped. The file could not be written.");
        }

        // Worked out before anything is spoken, because one of the things a trigger can ask
        // for is that a line is not.
        TriggerOutcome fired = _triggers.Run(update, SessionKind);

        IReadOnlyList<string> news = _news.News(update);
        if (fired.AnySilenced) news = [.. news.Where(line => !fired.IsSilenced(line))];
        _host.Announcer.Enqueue(news);

        Apply(fired);
    }

    /// <summary>Which kind of far end this window is showing, as a trigger asks about it.</summary>
    private TriggerWhere SessionKind
        => _host.Kind == TerminalSessionKind.Remote ? TriggerWhere.Mud : TriggerWhere.Shell;

    /// <summary>
    /// Does what a batch of lines asked the triggers for, in one order every time.
    ///
    /// Sounds first, because they are the fastest thing to hear and the one that says
    /// "something happened" before any words have arrived. Then speech, urgent lines going in
    /// at the head of the batch that is about to be spoken rather than ahead of it -- a line
    /// said now and cut off a twentieth of a second later by the output it was about is not a
    /// warning. Sending is last: it is the only one that changes anything at the far end.
    /// </summary>
    private void Apply(TriggerOutcome fired)
    {
        if (fired.IsEmpty) return;

        if (fired.Beep) SystemSounds.Exclamation.Play();
        foreach (string sound in fired.Sounds) PlayTriggerSound(sound);

        foreach (TriggerSpeech speech in fired.Speech)
        {
            // Gated on the window being focused like everything else: the user only wants
            // to hear the app while they are in it. Interject speaks the urgent line now,
            // Enqueue runs it through the same attended gate when it later flushes.
            if (speech.Now) _host.Announcer.Interject(speech.Text);
            else _host.Announcer.Enqueue([speech.Text]);
        }

        foreach (string line in fired.Sends) _host.SendLine(line);

        // A trigger that has been switched off for running away is a change to the list, and
        // it has to still be off tomorrow or the loop starts again on the next connection.
        if (fired.Notes.Count > 0)
        {
            TrySaveSettings();
            foreach (string note in fired.Notes) _host.Announcer.Interject(note);
        }
    }

    /// <summary>
    /// Plays a file a trigger named.
    ///
    /// The board is built the first time one is asked for rather than with the window: most
    /// sessions have no trigger with a sound on it, and there is no reason for them to open
    /// the multimedia layer at all. Nothing is said when a file will not play -- the dialog
    /// checks that when the trigger is saved, which is where it can be corrected.
    /// </summary>
    private void PlayTriggerSound(string path)
    {
        _triggerSounds ??= new SoundBoard(new MciSoundOutput());
        _triggerSounds.Volume = _settings.SoundVolume;
        if (_triggerSounds.Play(path) && !_soundTimer.Enabled) _soundTimer.Start();
    }

    private void EnterOrUpdateScreenMode(TerminalUpdate update)
    {
        string[] rows = update.AlternateScreen
            ?? throw new ArgumentException("A screen-mode update must contain screen rows.", nameof(update));
        bool entering = _screen is null;
        _screen = rows;
        _screenSurface.SetRows(rows, update.CursorRow);
        bool nano = IsNano(rows);
        if (nano && IsNanoBodyRow(rows, update.CursorRow) && _proxyNanoRow != update.CursorRow)
        {
            _screenKeyboard.SetLine(rows[update.CursorRow], update.CursorColumn);
            _proxyNanoRow = update.CursorRow;
        }

        if (entering)
        {
            // A completion read back now would describe a line on a screen that is gone.
            EndCompletionEcho();
            _host.Announcer.DiscardPending();
            _news.Reset();
            _screenNews.Reset();
            _reviewing = false;
            _transcript.Visible = false;
            _screenSurface.Visible = true;
            _screenSurface.BringToFront();
            _screenKeyboard.Visible = true;
            _screenKeyboard.BringToFront();
            _live.Visible = false;
            _command.Enabled = false;
            _command.Visible = false;
            // This focus target has no text value and no caret. NVDA therefore leaves arrow
            // keys alone instead of waiting for a local caret move and re-reading a hint on
            // every key; BlindTerm alone announces the program's resulting cursor movement.
            _screenKeyboard.Focus();
        }

        AnnounceNano(rows);
        AnnounceNanoPrompt(rows);

        // Frozen for reading. The program is still running and still repainting; the point of
        // review mode is that none of it disturbs the text being read.
        if (_reviewing) return;

        var announcement = _screenNews.News(_screen!, update.CursorRow, update.CursorColumn);
        if (!announcement.IsEmpty && !nano)
            _host.Announcer.AnnounceIfAttended(announcement.Text, announcement.Priority);
    }

    /// <summary>
    /// Freezes the screen and hands the keyboard back, or gives it to the program again.
    /// </summary>
    private void ToggleReview()
    {
        if (!ScreenMode)
        {
            // In line mode the transcript is always readable; there is nothing to freeze.
            FocusTranscript();
            return;
        }

        _reviewing = !_reviewing;

        if (_reviewing)
        {
            SetTranscriptText(string.Join(Environment.NewLine, _screen!));
            _transcript.Visible = true;
            _transcript.BringToFront();
            _live.Visible = false;
            _command.Visible = false;

            // Land on the row the program's cursor is on, so reading starts where the user is
            // rather than at the top of a screenful of editor furniture.
            // Counted here, because the text box counts a row it had to wrap as two.
            MoveCaret(_screen!.Take(Math.Max(0, _host.Engine.CursorScreenRow))
                              .Sum(row => row.Length + Environment.NewLine.Length));
            _transcript.Focus();
            _screenSurface.Visible = false;
            _screenKeyboard.Visible = false;
            RestartReviewFocusSpeechTimer();
        }
        else
        {
            _screenSurface.SetRows(_screen!, _host.Engine.CursorScreenRow);
            _screenSurface.Visible = true;
            _screenSurface.BringToFront();
            _screenKeyboard.Visible = true;
            _screenKeyboard.BringToFront();
            _live.Visible = false;
            _command.Visible = false;
            _screenKeyboard.Focus();
            _transcript.Visible = false;
            _screenNews.Reset();
            RestartReviewFocusSpeechTimer();
        }
    }

    private void RestartReviewFocusSpeechTimer()
    {
        _reviewFocusSpeechTimer.Stop();
        _reviewFocusSpeechTimer.Start();
    }

    private void LeaveScreenMode()
    {
        _screen = null;
        _reviewing = false;
        _screenNews.Reset();
        _nanoAnnounced = false;
        _nanoPrompt = null;
        _proxyNanoRow = -1;
        _screenSurface.Visible = false;
        _screenKeyboard.Visible = false;
        _transcript.Visible = true;
        _transcript.BringToFront();
        _live.Visible = true;
        _command.Enabled = true;
        _command.Visible = true;
        // The transcript is authoritative again, and it kept its text throughout.
        SetTranscriptText(_host.Transcript.Text());
        MoveCaret(LastLineStart);
        _command.Focus();
    }

    private void OnBell()
    {
        SystemSounds.Beep.Play();

        // While the terminal's own line editor owns the line, every keystroke is being sent
        // to it, so a bell here is that editor answering one of them: a completion that found
        // nothing, or an arrow with nowhere to go. A shell rings at the end of a line every
        // time somebody presses an arrow into it, and reading the prompt out as "Attention" on
        // each of those is not information, it is the far end's keyboard feedback shouted back.
        // "Your turn", which is the bell worth hearing, is rung when nobody is typing.
        if (_completionInput.Active) return;

        string detail = _live.Text.Trim();
        // Claude Code rings the bell when it wants input, so this is how you know it is your
        // turn. Saying only "attention" would leave you to go and look.
        _host.Announcer.AnnounceNow(detail.Length > 0 ? $"Attention. {detail}" : "Attention");
    }

    private void AnnounceNano(string[] rows)
    {
        if (_nanoAnnounced) return;
        string? file = ScreenNews.NanoFileName(rows);
        if (file is null) return;
        _nanoAnnounced = true;
        _host.Announcer.AnnounceIfAttended($"New nano. {file}", SpeechPriority.Now);
    }

    private static bool IsNano(string[] rows)
        => rows.Any(row => row.TrimStart().StartsWith("GNU nano ", StringComparison.OrdinalIgnoreCase));

    private static bool IsNanoBodyRow(string[] rows, int row)
        => rows.Length <= 3 || row >= 1 && row < rows.Length - 2;

    private void AnnounceNanoPrompt(string[] rows)
    {
        string? prompt = ScreenNews.NanoPrompt(rows);
        if (prompt is null)
        {
            _nanoPrompt = null;
            return;
        }
        if (string.Equals(prompt, _nanoPrompt, StringComparison.Ordinal)) return;
        _nanoPrompt = prompt;
        _host.Announcer.AnnounceIfAttended(prompt, SpeechPriority.Now);
    }

    /// <summary>
    /// Reflects the current choice in the menu, so the item reads as a state rather than as a
    /// command with an unknown effect. Both readers announce the checked state of a menu item.
    /// </summary>
    private void RefreshDefaultTerminalItem()
    {
        if (!DefaultTerminalConfig.IsSupported)
        {
            _defaultTerminalItem.Enabled = false;
            // A tooltip is a mouse channel: a reader browsing this menu never hears one, and a
            // disabled item cannot be focused to ask. The reason goes in the text, which both
            // readers do read out on a disabled menu item.
            string need = StoreCopy.IsInstalled ? "the download from the BlindTerm website" : "Windows 11";
            _defaultTerminalItem.Text = $"Use BlindTerm as the &default terminal (needs {need})";
            _defaultTerminalItem.ToolTipText = $"Choosing a default terminal needs {need}.";
            return;
        }

        DefaultTerminalConfig.Selection selection = DefaultTerminalConfig.Read();
        _defaultTerminalItem.Checked = DefaultTerminalConfig.IsFullyRegistered();
        _defaultTerminalItem.ToolTipText = _defaultTerminalItem.Checked
            ? "Windows opens BlindTerm for command-line programs."
            : $"Windows currently opens {DefaultTerminalConfig.Describe(selection)}.";
    }

    private void ToggleDefaultTerminal()
    {
        bool wasDefault = DefaultTerminalConfig.IsFullyRegistered();
        string message = wasDefault
            ? DefaultTerminalPrompt.Revert(this)
            : DefaultTerminalPrompt.Apply(this);

        RefreshDefaultTerminalItem();
        Say(message);
    }

    private void OnExited(int? code)
    {
        if (IsDisposed || Disposing) return;

        // A walk whose connection has ended is over, wherever it had got to.
        CancelWalk();

        // So are the MUD's sounds. Music it asked to have repeated has nobody left to stop it.
        StopMudSounds();

        // The timers belong to the connection too: left armed, they would go on sending
        // their lines to a session that is no longer there to receive them. The pump
        // notices the session is gone as well, but the exit is the moment it is known.
        _mudTimersArmed = false;

        // A connection dialled from a prompt ends the way a program run from a prompt ends:
        // by handing the window back to the shell that was underneath it, still where it was.
        // ReturnToShell says no when there was no shell, or when it died behind the
        // connection, and then this is an ordinary end of session after all.
        if (_host.Kind == TerminalSessionKind.Remote && _host.ReturnToShell())
        {
            _foregroundProgram.Resumed();
            _host.AppendExternal(["[Disconnected]"]);
            Text = _shellTitle ?? "BlindTerm";
            _shellTitle = null;
            // The prompt this shell is sitting at scrolled away while the connection was in
            // front of it. A bare Return makes it print another, so there is somewhere
            // visible to be.
            _host.SendLine(string.Empty);
            // Whatever the MUD last said about the room and the character was about a place
            // and a person this window is no longer showing.
            _mud.Reset();
            _command.Enabled = true;
            SetLiveTextNow(string.Empty);
            KeepFocus();
            return;
        }

        _foregroundProgram.Exited();
        EndCompletionEcho();

        string message = _host.Kind switch
        {
            // A closed socket has no exit code, and "exited with code 0" would be a lie about
            // a connection that simply ended.
            TerminalSessionKind.Remote => "[Disconnected]",
            TerminalSessionKind.Ssh when code is null or 0 => "[SSH disconnected]",
            TerminalSessionKind.Ssh => $"[SSH exited with code {code}]",
            TerminalSessionKind.Handoff when code is null => "[Program exited]",
            TerminalSessionKind.Handoff => $"[Program exited with code {code}]",
            _ when code is null => "[Shell exited]",
            _ => $"[Shell exited with code {code}]",
        };
        _host.AppendExternal([message]);
        SetLiveTextNow(message);
        _command.Enabled = false;
        Say(message);

        // A console that Windows popped up for one program is over when that program is
        // over, and so is a window opened for a shell or a connection that has since ended.
        // A run that finished cleanly leaves nothing such a window can do but sit saying
        // so, so it closes itself -- like the console it stands in for -- once the exit
        // line has had a moment to be heard. See ScheduleCloseAfterRunEnded.
        ScheduleCloseAfterRunEnded(code);
    }

    /// <summary>
    /// How long a finished window stays up after its exit line is said before it closes
    /// itself. Long enough for the announcement to be heard before focus moves on, short
    /// enough that a dead window is never left sitting.
    /// </summary>
    private const int ExitCloseDelayMilliseconds = 1500;

    /// <summary>
    /// Closes the window itself after a run that ended cleanly.
    ///
    /// The close is decided again when the delay fires, not only when it is scheduled: a
    /// full-screen program's final repaint can still be working its way through, and
    /// somebody may have parked in the transcript to read in the meantime. Either one
    /// cancels the close, and the window stays exactly as it would have today.
    /// </summary>
    private void ScheduleCloseAfterRunEnded(int? code)
    {
        if (!CloseAfterExit.Wanted(_host.Kind, code, FollowingOutput, ScreenMode)) return;

        var timer = new System.Windows.Forms.Timer { Interval = ExitCloseDelayMilliseconds };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            timer.Dispose();
            if (IsDisposed || Disposing) return;
            if (!CloseAfterExit.Wanted(_host.Kind, code, FollowingOutput, ScreenMode)) return;
            Close();
        };
        timer.Start();
    }

    // ---- Mirroring the transcript into the text box ----

    private int LastLineStart => TextBoxScroll.LastContentLineStart(_transcript);

    private void SetTranscriptText(string text)
    {
        _transcriptMirrorTimer.Stop();
        _mirrorFromLine = null;
        _mirrorFollow = false;
        _pendingLiveText = null;
        _transcript.Text = text;
    }

    private void SetLiveTextNow(string text)
    {
        _pendingLiveText = null;
        if (_live.Text == text) return;
        _live.Text = text;
        CommandAccessibility.Apply(_command, text);
    }

    private void BeginLatestResponse()
    {
        if (_host.Kind != TerminalSessionKind.Remote) return;
        _latestResponse.Begin(_host.Transcript);
    }

    /// <summary>Marks the smallest suffix changed by a terminal update.</summary>
    private void QueueTranscriptMirror(TerminalUpdate update)
    {
        if (ScreenMode || update.NewLines.Count == 0 && update.Edits.Count == 0) return;

        int first = update.NewLines.Count > 0 ? update.FirstNewLine : int.MaxValue;
        foreach (Transcript.Edit edit in update.Edits) first = Math.Min(first, edit.Line);

        _mirrorFromLine = _mirrorFromLine is int pending ? Math.Min(pending, first) : first;
        // Once known true, it stays true for this pending replacement. Re-querying the native
        // edit control for every PTY read was measurable work during a large output burst.
        if (!_mirrorFollow) _mirrorFollow = FollowingOutput;
        if (!_transcriptMirrorTimer.Enabled) _transcriptMirrorTimer.Start();
    }

    /// <summary>
    /// Applies every queued append and repaint as one suffix replacement.
    ///
    /// Replacing each streamed character separately makes a wrapping Win32 edit control lay
    /// out the whole document and raise an accessibility event each time. The authoritative
    /// transcript already contains the final state, so one replacement after the short
    /// coalescing interval produces the same text with bounded UI and screen-reader work.
    /// </summary>
    private void FlushTranscriptMirror()
    {
        _transcriptMirrorTimer.Stop();
        if (ScreenMode)
        {
            _pendingLiveText = null;
            return;
        }

        if (_pendingLiveText is string liveText) SetLiveTextNow(liveText);
        if (_mirrorFromLine is not int first) return;

        first = Math.Clamp(first, 0, _host.Transcript.Count);
        bool follow = _mirrorFollow;
        _mirrorFromLine = null;
        _mirrorFollow = false;

        var selection = new TextSelection(_transcript.SelectionStart, _transcript.SelectionLength);
        int start = first >= _host.Transcript.Count
            ? _transcript.TextLength
            : _host.Transcript.CaretOffset(first);
        start = Math.Clamp(start, 0, _transcript.TextLength);
        int oldLength = _transcript.TextLength - start;

        var replacement = new StringBuilder();
        for (int line = first; line < _host.Transcript.Count; line++)
            replacement.Append(_host.Transcript.Lines[line]).Append(Environment.NewLine);
        string text = replacement.ToString();

        _transcript.Select(start, oldLength);
        _transcript.SelectedText = text;
        selection = selection.AfterReplacement(start, oldLength, text.Length);

        int selectionStart = Math.Min(selection.Start, _transcript.TextLength);
        int selectionLength = Math.Min(selection.Length, _transcript.TextLength - selectionStart);
        _transcript.Select(selectionStart, selectionLength);
        if (follow) TextBoxScroll.ToBottom(_transcript);
    }

    // ---- Commands ----

    private void Say(string text) => _host.Announcer.AnnounceNow(text);

    private void FocusTranscript()
    {
        if (ScreenMode && !_reviewing)
        {
            ToggleReview();
            return;
        }

        FlushTranscriptMirror();
        _transcript.Focus();
        MoveCaret(LastLineStart);
    }

    private void FocusOutputAtLatestResponse()
    {
        if (_host.Kind != TerminalSessionKind.Remote)
        {
            FocusTranscript();
            return;
        }

        FlushTranscriptMirror();
        _transcript.Focus();
        MoveCaret(_latestResponse.StartOffset(_host.Transcript));
    }

    private void FocusCommandLine()
    {
        // A control that is not there to focus says nothing about it by itself: a disabled
        // control and a hidden one both refuse focus without a word, so Alt+2 while a
        // full-screen program held the keyboard, or while a frozen screen was being read, was
        // a command that did nothing and said nothing about why.
        if (ScreenMode)
        {
            Say(_reviewing
                ? "Reading the frozen screen. Alt+3 goes back to the program"
                : "The program has the keyboard, so there is no command line while it runs");
            return;
        }

        if (_command.Enabled) _command.Focus();
    }

    /// <summary>
    /// Puts focus on the command line only when it is not already somewhere the user chose to
    /// put it. A session ending underneath someone who is reading the output is not a reason
    /// to move them out of it.
    /// </summary>
    private void KeepFocus()
    {
        if (_command.Focused || _transcript.Focused) return;
        FocusCommandLine();
    }

    private void GoToEnd()
    {
        if (ScreenMode && !_reviewing) ToggleReview();
        FlushTranscriptMirror();
        _transcript.Focus();
        MoveCaret(LastLineStart);
        SpeakCaretLine();
    }

    private void MoveCaret(int offset)
    {
        _transcript.SelectionStart = Math.Clamp(offset, 0, _transcript.TextLength);
        _transcript.SelectionLength = 0;
        _transcript.ScrollToCaret();
    }

    private void SpeakCaretLine()
    {
        string line = TextBoxScroll.LineAt(_transcript.Text, _transcript.SelectionStart);
        Say(string.IsNullOrWhiteSpace(line) ? "blank" : line);
    }

    private void SpeakCurrentLine()
    {
        if (ScreenMode)
        {
            string row = _screen is not null && _host.Engine.CursorScreenRow < _screen.Length
                ? _screen[_host.Engine.CursorScreenRow]
                : string.Empty;
            Say(row.Trim().Length > 0 ? row : "Cursor line is empty");
            return;
        }
        Say(_live.Text.Trim().Length > 0 ? _live.Text : "Current line is empty");
    }

    /// <summary>
    /// Puts what the terminal completed back into the command box, and reads it out.
    ///
    /// Both halves are the point. Speaking it is the only way Tab is heard to have done
    /// anything: the completed line sits on the terminal's unfinished current line, which is
    /// announced only when it reads as a prompt, and a command ending in a file name never
    /// does. Putting it in the box is what keeps it somewhere it can be reviewed a character
    /// at a time and corrected, which is the whole reason there is a native edit in front of
    /// a terminal here. Typing after this reaches the terminal and the box alike, so the two
    /// stay in step.
    /// </summary>
    private void SpeakCompletedLine()
    {
        if (_completionEcho.Completed(_live.Text) is not { } completed) return;
        if (ScreenMode || !_completionInput.Active) return;

        _completionInput.Completed(completed);
        if (_command.Text != completed)
        {
            _command.Text = completed;
            _command.SelectionStart = _command.TextLength;
        }

        Say(completed);
    }

    private void SpeakScreen()
    {
        string text = _screen is not null
            ? ScreenNews.Whole(_screen)
            : _openCodeOverlay?.ReviewText ?? string.Join("\n", _transcript.Lines.TakeLast(_host.Engine.Rows));
        Say(text.Length > 0 ? text : "Nothing on screen");
    }

    private void ToggleSpeakOutput()
    {
        _host.Announcer.Enabled = !_host.Announcer.Enabled;
        _speakOutputItem.Checked = _host.Announcer.Enabled;
        Say(_host.Announcer.Enabled ? "Speak output on" : "Speak output off");
    }

    private void ToggleSpeakInBackground()
    {
        _settings.SpeakInBackground = !_settings.SpeakInBackground;
        _host.Announcer.SpeakInBackground = _settings.SpeakInBackground;
        _speakInBackgroundItem.Checked = _settings.SpeakInBackground;
        TrySaveSettings();
        Say(_settings.SpeakInBackground
            ? "Speaking output from the background"
            : "Only speaking output while this window is in front");
    }

    /// <summary>
    /// This window has become the one the user is in, so it may speak again.
    ///
    /// A screen reader has one voice for the whole desktop. Every window that keeps talking
    /// after being left behind is talking over whatever the user went to read, and with
    /// BlindTerm as the default terminal there can be several of them at once.
    /// </summary>
    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        _host.Announcer.Attended = true;
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        _host.Announcer.Attended = false;
        // What was already waiting goes too, or leaving a busy terminal is followed by it
        // saying one last thing into whatever was switched to.
        _host.Announcer.DiscardStreamed();
    }

    /// <summary>
    /// Acts on a sound a MUD asked for.
    ///
    /// The player is built the first time one arrives rather than with the window: most
    /// sessions are a shell and will never see one, and there is no reason for them to open
    /// the multimedia layer at all.
    /// </summary>
    private void OnSoundRequested(MspTrigger trigger)
    {
        if (IsDisposed || Disposing || !_settings.MudSounds) return;

        _sounds ??= BuildSoundPlayer();
        _sounds.MasterVolume = _settings.SoundVolume;
        if (_sounds.Handle(trigger) && !_soundTimer.Enabled) _soundTimer.Start();
    }

    private MspPlayer BuildSoundPlayer()
    {
        string folder = _settings.SoundDirectory.Length > 0
            ? _settings.SoundDirectory
            : SoundLibrary.DefaultDirectory;
        var library = new SoundLibrary(folder);

        // Only built when downloading is switched on, so nothing that could reach the network
        // exists in a session that has not asked for it.
        _soundDownloads = _settings.DownloadSounds ? new SoundDownloader(library) : null;
        SoundDownloader? downloads = _soundDownloads;

        var player = new MspPlayer(new MciSoundOutput(), library)
        {
            MasterVolume = _settings.SoundVolume,
            Download = downloads is null ? null : downloads.Fetch,
        };
        player.Unplayable += SaySoundProblem;
        _soundProblemSaid = null;
        return player;
    }

    /// <summary>
    /// Stops what the MUD is playing and puts its player away. The next sound asked for builds
    /// another. The timer is left to stop itself, because a trigger's sound may need it.
    /// </summary>
    private void StopMudSounds()
    {
        _sounds?.Dispose();
        _sounds = null;
        _soundDownloads?.Dispose();
        _soundDownloads = null;
    }

    /// <summary>The last thing said about sounds, so a busy MUD says it once and not per trigger.</summary>
    private MspProblem? _soundProblemSaid;

    /// <summary>
    /// Says why a sound was not heard.
    ///
    /// Once per reason, and naming what to do about it. "Attempting test sound" followed by
    /// nothing at all is the worst possible answer for someone who cannot see a settings
    /// window they were never told to open.
    /// </summary>
    private void SaySoundProblem(MspProblem problem)
    {
        if (IsDisposed || Disposing || _soundProblemSaid == problem) return;
        _soundProblemSaid = problem;
        Say(problem switch
        {
            MspProblem.NotHere =>
                "This MUD's sounds are not on this machine. Turn on Download sounds a MUD "
                + "offers, in the Tools menu under Reading, to fetch them.",
            // Said once, and only because the first request for a sound that has to be fetched
            // is silent by its nature: the fetch is in the background, so this is the only
            // moment anyone could be told why nothing was heard. From the next trigger on it
            // plays normally.
            MspProblem.Downloading =>
                "Fetching this MUD's sounds. They will play from the next one it asks for.",
            MspProblem.CouldNotFetch =>
                "This MUD's sounds could not be downloaded.",
            MspProblem.CannotPlay =>
                "Windows would not play this MUD's sound.",
            _ => "This MUD asked for something BlindTerm will not play as a sound.",
        });
    }

    private void ToggleMudSounds()
    {
        _settings.MudSounds = !_settings.MudSounds;
        _mudSoundsItem.Checked = _settings.MudSounds;

        if (!_settings.MudSounds)
        {
            // Silence means silence now, not once the current sound has finished.
            StopMudSounds();
        }

        try { _settingsStore.Save(_settings); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or ArgumentOutOfRangeException)
        { }

        Say(_settings.MudSounds ? "MUD sounds on" : "MUD sounds off");
    }

    /// <summary>
    /// Allows or refuses fetching a sound this machine does not have.
    ///
    /// The player is rebuilt either way, because whether it may download at all is decided
    /// when it is made: a session that has not asked for this has nothing in it that could
    /// reach the network.
    /// </summary>
    private void ToggleDownloadSounds()
    {
        _settings.DownloadSounds = !_settings.DownloadSounds;
        _downloadSoundsItem.Checked = _settings.DownloadSounds;

        StopMudSounds();

        TrySaveSettings();

        Say(_settings.DownloadSounds
            ? "Downloading MUD sounds on"
            : "Downloading MUD sounds off");
    }

    // ---- What the MUD says about itself ----

    /// <summary>
    /// The room and the character as the MUD last described them over GMCP or MSDP, rather
    /// than as they were printed.
    /// </summary>
    private readonly MudStatus _mud = new();

    /// <summary>The way back to the last breadcrumb, as compass steps.</summary>
    private readonly BreadcrumbTrail _trail = new();

    /// <summary>Stops the walk in progress, if there is one. Null when there is not.</summary>
    private CancellationTokenSource? _walkStop;

    /// <summary>
    /// How many GMCP and MSDP messages have arrived. A careful walk watches this to know
    /// it has arrived somewhere: a MUD that reports rooms answers a move with one.
    /// </summary>
    private int _mudStatusArrivals;

    /// <summary>
    /// The transcript line a careful walk's last step was sent at, so what arrived since
    /// can be read for a refusal without searching the whole session.
    /// </summary>
    private int _walkLineMark;

    /// <summary>The session log being written, when one is. Null when it is not.</summary>
    private SessionLog? _sessionLog;

    /// <summary>
    /// Records what a MUD has just said about the room or the character.
    ///
    /// It goes into the transcript where it happened, because that is where it will be looked
    /// for when reading back. Whether it is spoken as well is a separate choice, and off
    /// unless asked for: Core MUD sends the character's vitals after every single command.
    /// </summary>
    private void OnStatusReceived(GmcpMessage message)
    {
        // Media is answered by the sound setting, not the status one, and is not news
        // about the room: it is handled before either is consulted.
        if (message.IsIn("Client.Media"))
        {
            OnGmcpMedia(message);
            return;
        }
        _mudStatusArrivals++;
        if (IsDisposed || Disposing || !_settings.MudStatus) return;
        if (_mud.News(message) is not { } line) return;
        _host.AppendExternal([$"[{line}]"], quiet: !_settings.SpeakMudStatus);
    }

    /// <summary>
    /// Acts on a sound or a piece of music a MUD asked for over GMCP.
    ///
    /// It lands on the same player as a sound asked for in the text, built the same lazy
    /// way and under the same setting, so a MUD's sounds behave one way however it asks
    /// for them. A Load builds the player without playing anything: it exists so its
    /// address is somewhere the player can remember it.
    /// </summary>
    private void OnGmcpMedia(GmcpMessage message)
    {
        if (IsDisposed || Disposing || !_settings.MudSounds) return;
        if (!GmcpMediaRequest.TryParse(message, out GmcpMediaRequest? request) || request is null) return;

        _sounds ??= BuildSoundPlayer();
        _sounds.MasterVolume = _settings.SoundVolume;

        switch (request.Kind)
        {
            case GmcpMediaKind.Load:
                _sounds.LearnUrl(request.Url);
                return;
            case GmcpMediaKind.Play:
                if (request.Trigger is { } play && _sounds.Handle(play) && !_soundTimer.Enabled)
                    _soundTimer.Start();
                return;
            case GmcpMediaKind.Stop:
                bool stopped = request.Trigger is { } stop && _sounds.Handle(stop);
                if (request.BothKinds)
                    stopped = _sounds.Handle(new MspTrigger(MspKind.Music, "Off",
                        0, 1, 0, false, null, null)) || stopped;
                if (stopped && !_soundTimer.Enabled) _soundTimer.Start();
                return;
        }
    }

    private void OnStatusReceived(MsdpMessage message)
    {
        _mudStatusArrivals++;
        if (IsDisposed || Disposing || !_settings.MudStatus) return;
        string[] lines = _mud.News(message).Select(line => $"[{line}]").ToArray();
        if (lines.Length > 0)
            _host.AppendExternal(lines, quiet: !_settings.SpeakMudStatus);
    }

    /// <summary>
    /// Says where the character is and which ways out there are.
    ///
    /// This is the point of agreeing to GMCP and MSDP. The exits are structured data from the
    /// MUD, so answering "which way can I go" does not mean finding the word "Exits" in a
    /// paragraph and reading to the end of the line.
    /// </summary>
    private void SpeakRoom()
        => Say(_mud.Room ?? (_host.Kind == TerminalSessionKind.Remote
            ? "This MUD has not said what room this is."
            : "Room information comes from a MUD."));

    private void SpeakVitals()
        => Say(_mud.Vitals ?? (_host.Kind == TerminalSessionKind.Remote
            ? "This MUD has not said how the character is doing."
            : "Character information comes from a MUD."));

    private void ToggleMudStatus()
    {
        _settings.MudStatus = !_settings.MudStatus;
        _mudStatusItem.Checked = _settings.MudStatus;
        TrySaveSettings();
        Say(_settings.MudStatus
            ? "MUD room and vitals in the transcript"
            : "MUD room and vitals out of the transcript");
    }

    private void ToggleSpeakMudStatus()
    {
        _settings.SpeakMudStatus = !_settings.SpeakMudStatus;
        _speakMudStatusItem.Checked = _settings.SpeakMudStatus;
        TrySaveSettings();
        Say(_settings.SpeakMudStatus
            ? "Speaking MUD room and vitals"
            : "MUD room and vitals on request only");
    }

    /// <summary>
    /// What the connected server said about itself when it was asked, over MSSP.
    ///
    /// A dialog rather than speech: it is a page of facts, and a page of facts is something to
    /// read at your own pace with the arrow keys rather than have recited.
    /// </summary>
    private void ShowServerInformation()
    {
        IReadOnlyDictionary<string, string> status = _host.ServerStatus;
        if (status.Count == 0)
        {
            Say(_host.Kind == TerminalSessionKind.Remote
                ? "This host did not say anything about itself."
                : "Server information comes from a MUD.");
            return;
        }

        string text = string.Join(Environment.NewLine, status
            .OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase)
            .Select(entry => $"{Readable(entry.Key)}: {entry.Value}"));

        using var dialog = new Form
        {
            Text = status.TryGetValue("NAME", out string? name)
                ? $"{name} — server information"
                : "Server information",
            StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = false,
            ClientSize = new Size(520, 420),
        };
        var box = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Dock = DockStyle.Fill,
            Text = text,
            AccessibleName = "Server information",
            HideSelection = false,
        };
        var close = new Button
        {
            Text = "Close",
            DialogResult = DialogResult.Cancel,
            Dock = DockStyle.Bottom,
            AutoSize = true,
            AccessibleName = "Close server information",
        };
        dialog.Controls.Add(box);
        dialog.Controls.Add(close);
        // Escape closes it, which is what a window holding nothing to decide should do.
        dialog.CancelButton = close;
        dialog.AcceptButton = close;
        dialog.ActiveControl = box;
        dialog.ShowDialog(this);
    }

    /// <summary>MSSP names variables in shouting snake case; that is not how anyone reads.</summary>
    private static string Readable(string variable)
    {
        string spaced = variable.Replace('_', ' ').Trim();
        return spaced.Length == 0
            ? variable
            : char.ToUpperInvariant(spaced[0]) + spaced[1..].ToLowerInvariant();
    }

    private void ToggleOffCursor()
    {
        _screenNews.SpeakOffCursorChanges = !_screenNews.SpeakOffCursorChanges;
        _speakOffCursorItem.Checked = _screenNews.SpeakOffCursorChanges;
        Say(_screenNews.SpeakOffCursorChanges
            ? "Speaking background changes"
            : "Background changes silent");
    }

    /// <summary>
    /// Picks a folder and changes to it.
    ///
    /// Typing a long path at a prompt means either remembering it exactly or driving tab
    /// completion, and the folder picker is a dialog both readers navigate well. What it does
    /// is send an ordinary cd, so the shell's own directory is what changes and nothing here
    /// has to track where the session thinks it is.
    /// </summary>
    private void ChangeDirectory()
    {
        if (AppShortcuts.IsRemoteHost(_host.Kind))
        {
            Say("There is no local directory to change on a remote host");
            return;
        }
        if (ScreenMode)
        {
            Say("Not while a full-screen program is running");
            return;
        }
        if (!_host.IsRunning)
        {
            Say("The shell has exited");
            return;
        }

        using var picker = new FolderBrowserDialog
        {
            Description = "Change the terminal's directory",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
        };

        if (picker.ShowDialog(this) != DialogResult.OK) return;

        string path = picker.SelectedPath;
        _host.SendLine(ChangeDirectoryLine(_host.WindowsShellAtPrompt, path));
        Say($"Changing to {path}");
        FocusCommandLine();
    }

    /// <summary>
    /// The cd a shell understands.
    ///
    /// Quoted, because a chosen folder very often has spaces in it. Single quotes stop
    /// PowerShell expanding anything inside, and a literal one is doubled to escape it. To cmd
    /// they are part of the name, and it stays on the drive it is on unless told otherwise.
    ///
    /// PowerShell's cd reads square brackets as a pattern, so it is told the path is literal,
    /// and it lets a typographic quote end the string as well as a plain one.
    /// </summary>
    internal static string ChangeDirectoryLine(string? shell, string path) => shell switch
    {
        "cmd" => $"cd /d \"{path}\"",
        "pwsh" or "powershell" => "Set-Location -LiteralPath '"
            + string.Concat(path.Select(c => c is '\'' or '\u2018' or '\u2019' or '\u201a' or '\u201b'
                ? $"{c}{c}" : c.ToString())) + "'",
        _ => $"cd '{path.Replace("'", "''")}'",
    };

    private void CopyAll()
    {
        string text = ScreenMode && _screen is not null
            ? string.Join(Environment.NewLine, _screen)
            : _host.Transcript.Text();
        CopyToClipboard(text, "Copied");
    }

    /// <summary>
    /// Puts text on the clipboard, or says it could not.
    ///
    /// Setting the clipboard throws when another process is holding it open, which is ordinary
    /// -- a clipboard manager, or whatever the user last copied from. This runs from a menu
    /// handler on the window thread, where an exception is not a failed copy but a terminated
    /// terminal, and the person who pressed the key is owed a sentence either way.
    /// </summary>
    private void CopyToClipboard(string text, string said)
    {
        if (text.Length > 0)
        {
            try { Clipboard.SetText(text); }
            catch (ExternalException)
            {
                Say("Another program is using the clipboard. Try again.");
                return;
            }
        }
        Say(said);
    }

    /// <summary>The text on the clipboard, or nothing, having said so if another program holds it.</summary>
    private string ClipboardText()
    {
        try { return Clipboard.GetText(); }
        catch (ExternalException)
        {
            Say("Another program is using the clipboard. Try again.");
            return string.Empty;
        }
    }

    // ---- Triggers ----

    /// <summary>
    /// Compiles the trigger list as it now stands, and says what could not be compiled.
    ///
    /// Saying so matters more here than anywhere else in the app. A pattern that will not
    /// compile makes no sound, sends nothing and changes no text: it is indistinguishable
    /// from a trigger that is simply never matched, and a user who cannot see the dialog has
    /// no other way to tell the two apart.
    /// </summary>
    private void ReloadTriggers()
    {
        _triggers.Enabled = _settings.TriggersEnabled;
        _triggers.Load(_settings.Triggers);
    }

    private void ShowTriggers()
    {
        using var dialog = new TriggersForm(_settings.Triggers, _settings.TriggersEnabled);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        _settings.Triggers = [.. dialog.Triggers];
        _settings.TriggersEnabled = dialog.Active;
        _triggersActiveItem.Checked = _settings.TriggersEnabled;
        ReloadTriggers();
        TrySaveSettings();

        int on = _settings.Triggers.Count(trigger => trigger.Enabled);
        string saved = _settings.TriggersEnabled
            ? $"{_settings.Triggers.Count} triggers saved, {on} on"
            : $"{_settings.Triggers.Count} triggers saved. Triggers are off";
        Say(_triggers.Problems.Count == 0
            ? saved
            : $"{saved}. {_triggers.Problems.Count} could not be used: {string.Join(" ", _triggers.Problems)}");
    }

    private void ToggleTriggers()
    {
        _settings.TriggersEnabled = !_settings.TriggersEnabled;
        _triggersActiveItem.Checked = _settings.TriggersEnabled;
        _triggers.Enabled = _settings.TriggersEnabled;
        if (!_settings.TriggersEnabled) _triggerSounds?.StopAll();
        TrySaveSettings();

        Say(_settings.TriggersEnabled
            ? _settings.Triggers.Count == 0
                ? "Triggers on. There are none yet; Alt+Shift+T writes one"
                : $"Triggers on. {_settings.Triggers.Count(trigger => trigger.Enabled)} of "
                  + $"{_settings.Triggers.Count} are on"
            : "Triggers off");
    }

    private void ShowSettings()
    {
        using var dialog = new SettingsForm(_settings);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        AppSettings next = dialog.Settings;
        try
        {
            _settingsStore.Save(next);
            _settings.Shell = next.Shell;
            _settings.Columns = next.Columns;
            _settings.Rows = next.Rows;
            // Every field the dialog can change has to be copied back here, and this one was
            // not. The dialog saves a copy of the settings, so its version of the colours
            // reached the file and this window kept the old one -- and the next save from
            // anywhere, connecting to a MUD or turning MUD sounds off, wrote the old value
            // back over the new one. Choosing dark worked until the next thing that saved.
            _settings.Theme = next.Theme;
            _settings.AutomaticallyCheckForUpdates = next.AutomaticallyCheckForUpdates;
            _settings.UpdateCheckIntervalMinutes = next.UpdateCheckIntervalMinutes;
            _settings.MudSounds = next.MudSounds;
            _settings.SoundDirectory = next.SoundDirectory;
            _settings.SoundVolume = next.SoundVolume;
            _settings.DownloadSounds = next.DownloadSounds;
            _mudSoundsItem.Checked = _settings.MudSounds;
            _downloadSoundsItem.Checked = _settings.DownloadSounds;
            // A trigger's own sounds are scaled by the same volume, so the board follows it.
            if (_triggerSounds is not null) _triggerSounds.Volume = _settings.SoundVolume;
            // The player holds the old folder, volume and download choice, so it is built
            // again from the new ones rather than asked to change its mind.
            StopMudSounds();
            ConfigureAutomaticUpdates();
            // Last, because it can fail where the session has ended. Everything above is
            // already in the file, and this window has to hold the same or its next save puts
            // the old choices back.
            bool resized = next.Columns != _host.Engine.Columns || next.Rows != _host.Engine.Rows;
            if (resized) _host.Resize(next.Columns, next.Rows);
            Say(resized ? "Settings saved and terminal resized" : "Settings saved");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            MessageBox.Show(this, ex.Message, "Could not apply settings", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    /// <summary>
    /// The user asked for a telnet connection. The window cannot open another window, so the
    /// application does it, and a failure to connect is reported before an empty one appears.
    /// </summary>
    public event Action<TelnetTarget>? TelnetRequested;

    /// <summary>The user asked the application to open a separate SSH terminal window.</summary>
    public event Action<SshTarget>? SshRequested;

    private void ConnectToHost()
    {
        using var dialog = new TelnetConnectForm(_settings, SaveDirectorySettings, _host.Announcer);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        TelnetRequested?.Invoke(dialog.Target);
    }

    private void ConnectToSshHost()
    {
        using var dialog = new SshConnectForm(_settings);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        SshRequested?.Invoke(dialog.Target);
    }

    /// <summary>
    /// Opens the directory straight away and connects to whatever is chosen.
    ///
    /// The same browser the connect dialog offers, reached without going through a dialog
    /// asking for the address it is there to find. A listing that publishes an encrypted port
    /// is taken at its word, which is the same rule the connect dialog applies.
    /// </summary>
    private void BrowseForMuds()
    {
        using var browser = new MudBrowserForm(_settings, SaveDirectorySettings, _host.Announcer);
        if (browser.ShowDialog(this) != DialogResult.OK || browser.Chosen is not { } game) return;

        TelnetRequested?.Invoke(game.TlsPort is int tls
            ? new TelnetTarget(game.Host, tls, UseTls: true)
            : new TelnetTarget(game.Host, game.Port));
    }

    /// <summary>
    /// Keeps a MUDVerse key or endpoint entered while browsing, so it is asked for once and
    /// not once per session.
    ///
    /// The browser is inside a modal dialog and has no settings store of its own; this is the
    /// window handing it the one it already has.
    /// </summary>
    private void SaveDirectorySettings(string key, string endpoint)
    {
        _settings.MudDirectoryKey = key;
        _settings.MudDirectoryEndpoint = endpoint;
        TrySaveSettings();
    }

    private void PreviousCommand() => MoveCommand(-1);

    private void NextCommand() => MoveCommand(1);

    private void MoveCommand(int delta)
    {
        if (ScreenMode)
        {
            Say("Not while a full-screen program is running");
            return;
        }
        IReadOnlyList<CommandBlock> blocks = _host.Core.CommandBlocks.Blocks;
        if (blocks.Count == 0)
        {
            Say("No command blocks");
            return;
        }

        _commandBlockIndex = Math.Clamp(_commandBlockIndex < 0 ? (delta < 0 ? blocks.Count : -1) : _commandBlockIndex,
            -1, blocks.Count);
        int next = Math.Clamp(_commandBlockIndex + delta, 0, blocks.Count - 1);
        CommandBlock block = blocks[next];
        _commandBlockIndex = next;
        if (!block.IsResolved)
        {
            Say("Command location is not available");
            return;
        }
        FocusTranscript();
        MoveCaret(_host.Transcript.CaretOffset(block.StartLine));
        Say($"Command {next + 1} of {blocks.Count}");
    }

    private void CopyCommandOutput()
    {
        IReadOnlyList<CommandBlock> blocks = _host.Core.CommandBlocks.Blocks;
        if (blocks.Count == 0)
        {
            string latest = _host.Kind == TerminalSessionKind.Remote
                ? _latestResponse.Text(_host.Transcript)
                : _host.Transcript.Text();
            CopyToClipboard(latest, "Copied command output");
            return;
        }
        int index = _commandBlockIndex < 0 ? blocks.Count - 1 : _commandBlockIndex;
        // Clearing the screen forgets where a command was. Its output is then not the whole
        // transcript, which is what copying it would have put on the clipboard.
        if (blocks[index] is { IsResolved: false, OutputStartLine: < 0 })
        {
            Say("Command location is not available");
            return;
        }
        string text = _host.Core.CommandBlocks.CopyOutput(index, _host.Transcript);
        CopyToClipboard(text, "Copied command output");
    }

    private void ShowAbout()
    {
        using var dialog = new AboutForm();
        dialog.ShowDialog(this);
    }

    private void ConfigureAutomaticUpdates()
    {
        _updateTimer.Stop();
        if (!_settings.AutomaticallyCheckForUpdates || StoreCopy.IsInstalled) return;

        int minutes = Math.Clamp(_settings.UpdateCheckIntervalMinutes,
            AppSettings.MinimumUpdateCheckIntervalMinutes,
            AppSettings.MaximumUpdateCheckIntervalMinutes);
        _updateTimer.Interval = checked(minutes * 60 * 1000);
        _updateTimer.Start();
    }

    private async Task CheckForUpdates(bool automatic = false)
    {
        if (StoreCopy.IsInstalled)
        {
            if (automatic) return;
            Say("The Microsoft Store updates this copy. Opening it");
            ExternalLinks.Open(this, StoreCopy.UpdatesPage);
            return;
        }
        if (_checkingForUpdates) return;
        _checkingForUpdates = true;
        _checkUpdatesItem.Enabled = false;
        try
        {
            UpdateManifest? manifest = await _updates.CheckAsync();
            if (manifest is null)
            {
                if (!automatic)
                {
                    // Says what the check actually found. "Up to date" on its own was the same
                    // sentence whether the list named a newer release, named this one, or could
                    // not be read at all -- and after publishing a version that is exactly the
                    // question, so it is answered rather than assumed.
                    string offered = _updates.LastOffered ?? string.Empty;
                    Say(offered.Length == 0
                        ? $"Could not read the update list. This copy is {VersionInfo.Display}."
                        : $"{offered} is the newest release. This copy is {VersionInfo.Display}.");
                }
                return;
            }
            if (automatic && string.Equals(_offeredUpdateVersion, manifest.Version,
                    StringComparison.OrdinalIgnoreCase)) return;
            _offeredUpdateVersion = manifest.Version;

            string notes = string.IsNullOrWhiteSpace(manifest.NotesSummary)
                ? $"BlindTerm {manifest.Version} is available."
                : $"BlindTerm {manifest.Version} is available. {manifest.NotesSummary}";
            // One process holds every window, and the files cannot be replaced until it ends.
            int windows = Application.OpenForms.OfType<MainForm>().Count();
            string closing = windows > 1
                ? $" All {windows} BlindTerm windows will close, with whatever is running in them."
                : string.Empty;
            if (MessageBox.Show(this, $"{notes}\n\nDownload and install it now?{closing}", "BlindTerm update",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Information) != DialogResult.Yes) return;

            Say("Downloading update");
            string archive = await _updates.DownloadAsync(manifest);
            UpdateClient.LaunchApply(archive, Environment.ProcessId,
                AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
            Say("Update downloaded. BlindTerm will restart");
            foreach (MainForm window in Application.OpenForms.OfType<MainForm>().ToList()) window.Close();
        }
        catch (OperationCanceledException) { }
        // Everything, not a list of the exceptions expected. This runs from a timer and from
        // an async event handler, where an exception nobody caught is not a failed update but
        // a dead process -- and what it is checking is a file somebody else publishes. A
        // release manifest with a field written as null took the whole terminal down; a
        // background check for a newer version must never be able to do that.
        catch (Exception ex)
        {
            if (!automatic && !IsDisposed)
            {
                MessageBox.Show(this, ex.Message, "Could not update BlindTerm",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                Say("Update failed");
            }
        }
        finally
        {
            _checkingForUpdates = false;
            if (!IsDisposed) _checkUpdatesItem.Enabled = true;
        }
    }

    // ---- Input ----

    private void OnCommandKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.KeyCode)
        {
            case Keys.Enter:
                // Ctrl+Enter on an empty line sends the last command again: the way to
                // keep doing something -- another round of hits, another page of a long
                // look -- without retyping it. Ctrl+Enter with text on the line submits
                // the text, exactly as Enter alone does, and at a shell it is left to
                // the shell's own ways of repeating a command.
                if (e.Control && _command.Text.Length == 0 && RemoteSession)
                    ResendLastCommand();
                else
                    Submit();
                e.SuppressKeyPress = true;
                e.Handled = true;
                break;
            case Keys.Up:
                if (e.Modifiers != Keys.None) break;
                StepHistory(-1);
                e.SuppressKeyPress = true;
                e.Handled = true;
                break;
            case Keys.Down:
                if (e.Modifiers != Keys.None) break;
                StepHistory(1);
                e.SuppressKeyPress = true;
                e.Handled = true;
                break;
        }
    }

    /// <summary>Which OpenCode a line typed now would start, when that is on this machine.</summary>
    private int? OpenCodeMajor(string executable)
        => _host.AtWindowsShellPrompt ? ProgramVersion.Major(executable) : null;

    private void Submit()
    {
        // A dial in progress owns the window for the few seconds it lasts. Saying so is the
        // whole response: nothing is sent, and the line stays in the box to be sent, resent or
        // edited once there is an end to send it to.
        if (_connecting)
        {
            Say("Still connecting");
            return;
        }

        string text = _command.Text;
        // The command being sent is the latest one again, wherever Alt+Up had got to.
        _commandBlockIndex = -1;
        BeginLatestResponse();
        bool completedLineHasText = _completionInput.HasText;
        if (_completionInput.FinishLine())
        {
            EndCompletionEcho();
            // A line the terminal's own editor completed can start a program exactly as a
            // typed one can, and BlindTerm no longer holds its text to tell. It gets the same
            // startup grace, so the first keys afterwards reach the program rather than the
            // shell that is busy starting it.
            if (completedLineHasText) _foregroundProgram.SubmittedUnknownLine();
            // The terminal's editor owns the line's text now, but the box was refilled from it
            // when the completion stopped, and that is the only account of what was run. A
            // completed line can start the ssh client exactly as a typed one can.
            if (!_host.ProgramOwnsInput)
            {
                _sshLineProgram = SshCommand.IsSshLaunch(_command.Text);
                _agentLineProgram = AccessibleAgentCommand.IsAgentLaunch(_command.Text);
            }
            // The pending text and every character typed after completion already reached the
            // program. Only Return remains; resending the edit control would duplicate text.
            _host.SendLine(string.Empty, _agentLineProgram);
            _command.Clear();
            return;
        }

        if (DialledOurselves(text))
        {
            RememberHistory(text);
            _command.Clear();
            return;
        }

        // A line typed at a MUD is that MUD's to interpret. Rewriting "codex" into a command
        // line with flags on it would be nonsense there.
        bool secret = CommandAccessibility.IsSecret(_command);
        // Only a shell prompt can start an agent. Later lines are prompts sent to the agent
        // itself and must not clear the identity remembered from its launch command. An SSH
        // session reports that the far end owns input for its whole lifetime, so its explicit
        // agent launch is the reliable boundary instead of the local process tree.
        bool atShellPrompt = !_host.ProgramOwnsInput || _host.AtWindowsShellPrompt;
        if (_host.Kind == TerminalSessionKind.Ssh)
        {
            if (!_agentLineProgram && AccessibleAgentCommand.IsAgentLaunch(text))
                _agentLineProgram = true;
        }
        else if (!_host.ProgramOwnsInput)
        {
            _agentLineProgram = _host.Kind != TerminalSessionKind.Remote
                                && AccessibleAgentCommand.IsAgentLaunch(text);
            // Asked again rather than tracked to an exit, because starting a program is the
            // only thing a line submitted at an idle prompt can do: this decides where the far
            // end is for as long as that program runs, and the next such line decides again.
            _sshLineProgram = _host.Kind != TerminalSessionKind.Remote
                              && SshCommand.IsSshLaunch(text);
        }
        else if (atShellPrompt)
        {
            // A handed-over console always reports that its program owns input, even when that
            // program is a shell sitting at its prompt.
            _agentLineProgram = AccessibleAgentCommand.IsAgentLaunch(text);
        }
        // A prompt that happens to begin with an agent's name is not a launch.
        string accessible = AccessibleAgentCommand.ShellReads(
                _host.Kind, !atShellPrompt, _agentLineProgram)
            ? AccessibleAgentCommand.Adapt(text, OpenCodeMajor)
            : text;
        _foregroundProgram.Submitted(text);
        // A MUD may echo nothing, so only its own prompt with the command after it is an echo.
        _news.SuppressCommandEcho(accessible, _host.Kind == TerminalSessionKind.Remote
            ? (_pendingLiveText ?? _live.Text).TrimEnd().Split('\n')[^1]
            : null);
        // Only an agent CLI's composer is worth keeping the Return waiting for. A shell that
        // has merely started a child -- a nested cmd, ssh, a Python prompt -- reads whatever
        // arrives, and made every Return wait a quarter of a second for nothing.
        //
        // A line at a MUD is not always the MUD's to read as it stands: it can be one of
        // BlindTerm's own commands, an alias to fill in, a route to walk, or several
        // commands at once. SubmitToMud decides, and sends what is left. A line being
        // typed in secret -- a password -- is never any of those, and goes as it stands.
        if (_host.Kind == TerminalSessionKind.Remote && !secret)
            SubmitToMud(text);
        else
            _host.SendLine(accessible, _agentLineProgram);
        if (!secret) RememberHistory(text);
        _command.Clear();
    }

    /// <summary>Answers one of BlindTerm's own commands, in lines the triggers do not read.</summary>
    private void Answer(IReadOnlyList<string> lines) => _host.AppendExternal(lines, answer: true);

    /// <summary>
    /// Acts on a line typed at a MUD, which is not always the MUD's to read as it stands.
    ///
    /// In order: one of BlindTerm's own commands for aliases, triggers and the session
    /// itself, which is never sent onwards; one for timers; a
    /// route, which is walked; and otherwise an ordinary line, filled in against the
    /// aliases and split on its semicolons into the several commands it may be. Whatever
    /// is sent goes a command at a time through <see cref="SendMudCommand"/>, so the
    /// breadcrumb trail hears about every compass step however it was produced.
    /// </summary>
    private void SubmitToMud(string text)
    {
        switch (MudClientCommands.Parse(text, out string pattern, out string replacement))
        {
            case MudClientCommand.DefineAlias:
                if (_aliases.All.Count >= AppSettings.MaximumAliases && !_aliases.All.Any(alias =>
                        string.Equals(alias.Pattern, pattern, StringComparison.OrdinalIgnoreCase)))
                {
                    Answer(
                        ["There is no room for another alias. Remove one with /unalias first."]);
                    return;
                }
                _aliases.Set(pattern, replacement);
                TrySaveSettings();
                Answer([$"Alias written: {pattern} sends {replacement}"]);
                return;
            case MudClientCommand.RemoveAlias:
                if (_aliases.Remove(pattern))
                {
                    TrySaveSettings();
                    Answer([$"Alias removed: {pattern}"]);
                }
                else
                {
                    Answer([$"There is no alias {pattern}."]);
                }
                return;
            case MudClientCommand.ListAliases:
                Answer(_aliases.All.Count == 0
                    ? ["No aliases. Write one by typing /alias, a pattern, an equals sign and what to send."]
                    : [.. _aliases.All.Select(alias => $"{alias.Pattern} = {alias.Replacement}")]);
                return;
            case MudClientCommand.DefineTrigger:
                DefineTypedTrigger(pattern, replacement);
                return;
            case MudClientCommand.RemoveTrigger:
                RemoveTypedTrigger(pattern);
                return;
            case MudClientCommand.ListTriggers:
                ListTypedTriggers();
                return;
            case MudClientCommand.SessionStatus:
                SaySessionStatus();
                return;
        }

        switch (MudClientCommands.ParseTimer(text, out string timerName, out int timerSeconds,
                    out bool timerRepeat, out string timerCommand))
        {
            case MudTimerCommand.Define:
                DefineTypedTimer(timerName, timerSeconds, timerCommand, timerRepeat);
                return;
            case MudTimerCommand.Remove:
                RemoveTypedTimer(timerName);
                return;
            case MudTimerCommand.List:
                ListTypedTimers();
                return;
        }

        if (MudRoute.TryParse(text, out MudRoute? route) && route is not null)
        {
            _ = WalkRouteAsync(route);
            return;
        }

        SendMudText(text);
    }

    /// <summary>
    /// Sends a line on to the MUD the way a typed one goes: filled in against the aliases,
    /// and split on its semicolons into the several commands it may be.
    ///
    /// What a timer sends comes through here too, so a timer's line means the same thing as
    /// the line typed -- a compass step in one is recorded in the breadcrumb trail exactly
    /// as it is in the other. What a timer sends is not read as a client command: a timer
    /// that could write aliases would be a script, and BlindTerm has none.
    /// </summary>
    private void SendMudText(string text)
    {
        string line = _aliases.TryExpand(text, out string expanded) ? expanded : text;
        foreach (string part in MudCommands(line)) SendMudCommand(part);
    }

    /// <summary>
    /// The commands in a line. An empty line is one of them: it is what "Press Return to
    /// continue" asks for, and what makes a MUD show its prompt again.
    /// </summary>
    internal static string[] MudCommands(string line)
        => string.IsNullOrWhiteSpace(line)
            ? [string.Empty]
            : line.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// Sends one command to the MUD, remembering it in the breadcrumb trail first if it is
    /// a compass step. The trail is how Alt+Shift+R knows the way back, and it can only
    /// know about steps it was told about.
    /// </summary>
    private void SendMudCommand(string command)
    {
        if (Compass.TryParse(command, out string step)) _trail.Record(step);
        _host.SendLine(command);
    }

    /// <summary>
    /// Whether a trigger is one the typed commands manage: a MUD trigger whose whole job
    /// is sending a command back. The dialog manages every trigger, these included; the
    /// typed commands are the quick way to write the common one -- "when a line says I am
    /// hungry, eat" -- without leaving the keyboard or the fight it is happening in.
    /// </summary>
    private static bool IsTypedTrigger(Trigger trigger)
        => trigger.Where == TriggerWhere.Mud && trigger.Send.Length > 0;

    /// <summary>Writes a typed trigger, or rewrites the sending of the one already watching for its pattern.</summary>
    private void DefineTypedTrigger(string pattern, string send)
    {
        Trigger? existing = _settings.Triggers.FirstOrDefault(trigger =>
            IsTypedTrigger(trigger)
            && string.Equals(trigger.Pattern, pattern, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            existing.Send = send;
            existing.Enabled = true;
        }
        else
        {
            if (_settings.Triggers.Count >= AppSettings.MaximumTriggers)
            {
                Answer(
                    ["There is no room for another trigger. Remove one in Tools, Triggers first."]);
                return;
            }
            _settings.Triggers.Add(new Trigger
            {
                Pattern = pattern,
                Match = TriggerMatch.Contains,
                Where = TriggerWhere.Mud,
                Send = send,
            });
        }
        TrySaveSettings();
        ReloadTriggers();
        Answer([$"Trigger written: when a line contains {pattern}, send {send}."]);
    }

    /// <summary>Takes a typed trigger away.</summary>
    private void RemoveTypedTrigger(string pattern)
    {
        int removed = _settings.Triggers.RemoveAll(trigger =>
            IsTypedTrigger(trigger)
            && string.Equals(trigger.Pattern, pattern, StringComparison.OrdinalIgnoreCase));
        if (removed == 0)
        {
            Answer([$"There is no typed trigger watching for {pattern}."]);
            return;
        }
        TrySaveSettings();
        ReloadTriggers();
        Answer([$"Trigger removed: {pattern}"]);
    }

    /// <summary>Reads back the typed triggers: what each watches for, and what it sends.</summary>
    private void ListTypedTriggers()
    {
        var typed = _settings.Triggers.Where(IsTypedTrigger).ToList();
        Answer(typed.Count == 0
            ? ["No typed triggers. Write one by typing /trigger, what to watch for, an equals sign and what to send."]
            : [.. typed.Select(trigger => $"{trigger.Pattern} sends {trigger.Send}")]);
    }

    /// <summary>Writes a typed timer, or rewrites the one already carrying its name.</summary>
    private void DefineTypedTimer(string name, int seconds, string command, bool repeat)
    {
        bool replacing = _timers.All.Any(timer =>
            string.Equals(timer.Name, name, StringComparison.OrdinalIgnoreCase));
        if (!replacing && _timers.All.Count >= AppSettings.MaximumTimers)
        {
            Answer(
                ["There is no room for another timer. Remove one with /untimer first."]);
            return;
        }
        _timers.Set(name, seconds, command, repeat);
        _timerSchedule.Rewrite(DateTimeOffset.UtcNow);
        TrySaveSettings();
        Answer([repeat
            ? $"Timer written: {name} sends {command} every {MudTimer.DescribeInterval(seconds)}."
            : $"Timer written: {name} sends {command} once, {MudTimer.DescribeInterval(seconds)} after it starts."]);
    }

    /// <summary>Takes a typed timer away.</summary>
    private void RemoveTypedTimer(string name)
    {
        if (!_timers.Remove(name))
        {
            Answer([$"There is no timer {name}."]);
            return;
        }
        _timerSchedule.Rewrite(DateTimeOffset.UtcNow);
        TrySaveSettings();
        Answer([$"Timer removed: {name}"]);
    }

    /// <summary>Reads back the timers: when each fires, and what it sends.</summary>
    private void ListTypedTimers()
    {
        Answer(_timers.All.Count == 0
            ? ["No timers. Write one by typing /timer, a name, an interval like 45 or 2m, an equals sign and what to send."]
            : [.. _timers.All.Select(timer => timer.Repeat
                ? $"{timer.Name}: every {MudTimer.DescribeInterval(timer.Seconds)} sends {timer.Command}"
                : $"{timer.Name}: once, {MudTimer.DescribeInterval(timer.Seconds)} after connecting, sends {timer.Command}")]);
    }

    /// <summary>
    /// Sends what the timers owe.
    ///
    /// The countdowns start when this window takes up a MUD and stop when it puts one
    /// down, which the pump notices for itself: a timer belongs to being connected, and
    /// one left running in a shell window would send its commands to a prompt that has
    /// never heard of the MUD they were written for. Nothing is said as a timer fires --
    /// the MUD's answer to what it sent is the announcement, and a busy timer saying its
    /// own name over it would be noise at exactly the wrong moment.
    /// </summary>
    private void OnMudTimerTick(object? sender, EventArgs e)
    {
        if (IsDisposed || Disposing) return;
        if (_host.Kind != TerminalSessionKind.Remote)
        {
            _mudTimersArmed = false;
            return;
        }
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (!_mudTimersArmed)
        {
            _mudTimersArmed = true;
            _timerSchedule.Restart(now);
            return;
        }
        foreach (string command in _timerSchedule.CollectDue(now))
            SendMudText(command);
    }

    /// <summary>
    /// Reads back the session itself, for "/status": where it is connected, who the
    /// character is, and what the window holds for it.
    ///
    /// Everything here is a fact the window already knows, gathered in one place because
    /// finding it otherwise means opening three dialogs and a menu to answer a question
    /// asked in the middle of a fight. Mudlet's players get the same from its package
    /// commands; BlindTerm's get it typed, like everything else they manage here.
    /// </summary>
    private void SaySessionStatus()
    {
        var lines = new List<string>();

        string connected = _host.RemoteAddress is { } address
            ? $"Connected to {address}"
            : "Connected to a MUD";
        lines.Add(_host.Security.Length > 0
            ? $"{connected} over {_host.Security}."
            : $"{connected}, unencrypted.");
        if (_mud.CharacterName is { } character) lines.Add($"Character: {character}.");
        lines.Add($"Aliases: {_aliases.All.Count}. "
                  + $"Triggers: {_settings.Triggers.Count} ({_settings.Triggers.Count(IsTypedTrigger)} typed). "
                  + $"Timers: {_timers.All.Count}.");
        lines.Add(_settings.MudSounds
            ? $"MUD sounds: on, volume {_settings.SoundVolume}. Downloads: {(_settings.DownloadSounds ? "on" : "off")}."
            : "MUD sounds: off.");
        lines.Add(_sessionLog is not null
            ? $"Session log: {_sessionLog.FilePath}"
            : "Session log: off. Alt+Shift+L starts one.");

        Answer(lines);
    }

    /// <summary>
    /// Walks a route, and says how it ended.
    ///
    /// Starting a walk cancels the one in progress, the way starting to type a different
    /// route means the first one is not where the player is going any more. A walk that
    /// was replaced says nothing about stopping: its replacement is about to speak for
    /// the pair of them.
    /// </summary>
    private async Task WalkRouteAsync(MudRoute route)
    {
        CancelWalk();
        var stop = new CancellationTokenSource();
        _walkStop = stop;

        var walker = new MudWalker(
            send: step =>
            {
                _trail.Record(step);
                _walkLineMark = _host.Transcript.Count;
                _host.SendLine(step);
                return Task.CompletedTask;
            },
            waitForArrival: async cancellationToken =>
            {
                // Arrival is anything new to read: a room reported over GMCP or MSDP, or
                // text printed. Half a second of neither is the wait on a MUD that reports
                // nothing, and the walk carries on from there -- slower, and in the right
                // place on a laggy link.
                int status = _mudStatusArrivals;
                int lines = _host.Transcript.Count;
                var watch = Stopwatch.StartNew();
                while (watch.ElapsedMilliseconds < 500)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_mudStatusArrivals != status || _host.Transcript.Count > lines) return;
                    await Task.Delay(40, cancellationToken);
                }
            },
            isBlocked: WalkWasBlocked);

        MudWalkResult result;
        try
        {
            result = await walker.WalkAsync(route, stop.Token);
        }
        catch (Exception)
        {
            // A walk is a convenience laid over a connection that is still there. Whatever
            // went wrong inside it -- a transcript being rebuilt under the reading of it --
            // is not worth the session, or an exception nobody is watching for.
            if (ReferenceEquals(_walkStop, stop)) _walkStop = null;
            stop.Dispose();
            return;
        }

        bool superseded = !ReferenceEquals(_walkStop, stop);
        if (!superseded) _walkStop = null;
        stop.Dispose();

        if (IsDisposed || Disposing) return;
        if (result.Outcome == MudWalkOutcome.Stopped && superseded) return;
        Say(result.Outcome switch
        {
            MudWalkOutcome.Arrived => "Arrived",
            MudWalkOutcome.Blocked => $"Path blocked, {result.StepsAbandoned} steps abandoned",
            _ => "Walk stopped",
        });
    }

    /// <summary>
    /// Whether what arrived since a careful walk's last step refuses it. The snapshot is
    /// the locked copy, because the live line list is being appended to by the reader
    /// thread while this is read.
    /// </summary>
    private bool WalkWasBlocked()
        => _host.Transcript.Snapshot(_walkLineMark).Any(MudWalkBlock.IsBlockedLine);

    /// <summary>Stops the walk in progress, if there is one, without saying so.</summary>
    private void CancelWalk()
    {
        try { _walkStop?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Starts measuring the way back from here. The trail so far is forgotten, because
    /// here is the place to be able to come back to.
    /// </summary>
    private void DropBreadcrumb()
    {
        _trail.DropBreadcrumb();
        Say("Breadcrumb dropped. The way back starts here.");
    }

    /// <summary>
    /// Walks back along the breadcrumb trail, in one burst, and forgets it on the
    /// assumption it was made. A route that has changed since -- a door closed behind
    /// the player -- will not stop this partway, which is what the transcript is for.
    /// </summary>
    private void RetraceSteps()
    {
        IReadOnlyList<string> home = _trail.Retrace();
        if (home.Count == 0)
        {
            Say("No steps to retrace. Drop a breadcrumb with Alt+Shift+D first.");
            return;
        }
        CancelWalk();
        foreach (string step in home) _host.SendLine(step);
        _trail.Clear();
        Say($"Retracing {home.Count} steps.");
    }

    /// <summary>Stops a walk in progress. A burst route is already on its way and cannot be.</summary>
    private void StopWalkCommand()
    {
        if (_walkStop is null)
        {
            Say("No walk in progress.");
            return;
        }
        CancelWalk();
    }

    /// <summary>
    /// Starts writing this session to a log file, or stops. The file is named for the
    /// session and the moment, under the BlindTerm folder in Application Data, and what
    /// goes into it is what arrived -- never what was typed, which lives in the command
    /// line rather than the transcript. See <see cref="SessionLog"/>.
    /// </summary>
    private void ToggleSessionLog()
    {
        if (_sessionLog is not null)
        {
            _sessionLog.WriteLine($"[Log closed {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}]");
            CloseSessionLog();
            Say("Session log closed.");
            return;
        }

        if (!SessionLog.TryStart(SessionLog.DefaultDirectory,
                Text.Replace(" — BlindTerm", string.Empty), DateTimeOffset.Now,
                out SessionLog? log) || log is null)
        {
            Say("A session log could not be started.");
            return;
        }

        _sessionLog = log;
        _sessionLogItem.Checked = true;
        log.WriteLine($"BlindTerm session log. Started {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}. Window: {Text}.");
        Say($"Logging this session to {Path.GetFileName(log.FilePath)}.");
    }

    private void CloseSessionLog()
    {
        _sessionLog?.Dispose();
        _sessionLog = null;
        _sessionLogItem.Checked = false;
    }

    /// <summary>
    /// Takes "telnet host 4000" away from Windows' telnet.exe and dials it over BlindTerm's
    /// own telnet instead. See <see cref="TelnetCommand"/> for why: telnet.exe repaints a
    /// window rather than writing lines, so through a pseudo console every scroll reads as a
    /// whole new screenful of output and whatever went past between two repaints was never
    /// readable at all.
    ///
    /// The connection takes over this window, the way running a program from a prompt does,
    /// rather than opening another one. Only an idle shell prompt is answered this way:
    /// inside ssh, a Python prompt or a MUD, the line was typed at something else and is
    /// that program's to interpret.
    /// </summary>
    private bool DialledOurselves(string text)
    {
        if (!_host.CanConnectOver) return false;
        if (_foregroundProgram.Active) return false;
        if (TelnetCommand.Parse(text) is not TelnetTarget target) return false;

        // The command itself is written back the way a shell would echo it, and suppressed
        // for speech the same way, having just been read out as it was typed.
        _news.SuppressCommandEcho(text);
        _ = ConnectOver(text, target);
        return true;
    }

    /// <summary>How long to wait for a host to answer before giving up and saying so.</summary>
    private const int ConnectTimeoutSeconds = 20;

    /// <summary>
    /// Dials a host into this window and reports the outcome through the transcript, so that
    /// the answer to "what happened to my command" is there to read afterwards rather than
    /// having been spoken once and lost.
    /// </summary>
    private async Task ConnectOver(string typed, TelnetTarget target)
    {
        string address = target.Address;
        _host.AppendExternal([typed, target.UseTls
            ? $"Connecting to {target.Host} port {target.Port}, encrypted..."
            : $"Connecting to {address}..."]);
        // Nothing here touches focus or the enabled state of the command box. Disabling the
        // focused control hands focus to the next one, which Windows announces, and taking it
        // back afterwards announces that too -- so dialling a host read as a trip through the
        // output pane and back for no reason. The dial is refused for the few seconds it runs
        // instead, and the caret stays exactly where it was typed.
        _connecting = true;

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(ConnectTimeoutSeconds));
            await _host.ConnectOverAsync(target, timeout.Token);
        }
        catch (TelnetCertificateException certificate)
        {
            if (IsDisposed || Disposing) return;
            _connecting = false;
            // The transcript keeps the whole objection, because a certificate is exactly the
            // sort of thing somebody wants to read back through afterwards rather than take
            // from a dialog they have already dismissed.
            _host.AppendExternal([.. certificate.Message.Split(Environment.NewLine)]);
            if (!TerminalWindows.AcceptCertificate(this, certificate))
            {
                _host.AppendExternal([$"Did not connect to {address}."]);
                return;
            }
            await ConnectOver(typed, certificate.Anyway);
            return;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException
                                   or IOException or ArgumentException or InvalidOperationException
                                   or ObjectDisposedException
                                   or System.Security.Authentication.AuthenticationException)
        {
            if (IsDisposed || Disposing) return;
            string reason = ex is OperationCanceledException
                ? $"{target.Host} did not answer within {ConnectTimeoutSeconds} seconds."
                : ex.Message;
            // The shell is untouched and still at its prompt, so there is nothing to restore.
            _host.AppendExternal([$"Could not connect to {address}. {reason}"]);
            return;
        }
        finally
        {
            _connecting = false;
        }

        if (IsDisposed || Disposing) return;

        // Said once, into the transcript, at the only moment it is knowable: which encryption
        // was actually negotiated, rather than which was asked for. A checkbox ticked in a
        // dialog is not evidence, and there is nowhere else in a terminal to look this up.
        string security = _host.Security;
        if (security.Length > 0) _host.AppendExternal([$"Connected to {target.Host} over {security}."]);

        _settings.RememberTelnetHost(address);
        TrySaveSettings();

        // Kept so the window can say what it was showing again once the connection ends.
        _shellTitle = Text;
        Text = $"{address} — BlindTerm";
        _mud.Reset();
        _trail.Clear();
        _telnetHistory.Clear();
    }

    /// <summary>
    /// Whether a connection dialled from this window's prompt is still being opened. What is
    /// typed meanwhile belongs to neither end: the shell is about to be covered, and the host
    /// has not answered yet.
    /// </summary>
    private bool _connecting;

    /// <summary>The window title before a connection took the window over.</summary>
    private string? _shellTitle;

    /// <summary>A remembered address is a convenience; failing to write one is not an error.</summary>
    private void TrySaveSettings()
    {
        try { _settingsStore.Save(_settings); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or ArgumentOutOfRangeException)
        { }
    }

    private void StepHistory(int delta)
    {
        // What is in the line now goes with the step: text typed there turns the arrows
        // into a search through the lines that begin with it, and an empty line steps
        // the whole history as it always has.
        if (CurrentHistory.Step(delta, _command.Text) is not { } recalled) return;

        // The recalled line is this window's and the far end has never seen it. If Tab had
        // handed the line to the shell's own editor, that has to be given up here: left
        // owning it, the next Return would send the terminator alone and run the empty line
        // still sitting over there, so a command that had been typed and recalled simply would
        // not run -- and every arrow would go to an editor whose cursor is somewhere else,
        // which is what a shell answers with its bell.
        EndCompletionEcho();
        _completionInput.TakeBack();

        _command.Text = recalled;
        _command.SelectionStart = _command.TextLength;
    }

    /// <summary>
    /// Sends the last command again, through the whole of Submit -- aliases, routes and
    /// all -- so a repeated command means the same thing the second time as the first.
    /// </summary>
    private void ResendLastCommand()
    {
        string? last = CurrentHistory.Last;
        if (last is null)
        {
            Say("Nothing to send again yet.");
            return;
        }
        _command.Text = last;
        Submit();
    }

    private void RememberHistory(string text) => CurrentHistory.Remember(text);

    private CommandHistory CurrentHistory
        => _host.Kind == TerminalSessionKind.Remote ? _telnetHistory : _history;

    /// <summary>
    /// Claims keys before the framework can act on them. In screen mode that is nearly all of
    /// them: Tab would move focus, arrows would move between controls, Escape would close the
    /// window, and every one of those belongs to the program instead.
    /// </summary>
    protected override bool ProcessCmdKey(ref Message message, Keys keyData)
    {
        // Pressing Alt activates the bar without changing the focused control. In particular,
        // Down must open the selected menu, not become terminal navigation or command history.
        if (_menuActive) return base.ProcessCmdKey(ref message, keyData);

        if (_passThroughNext)
        {
            // Pressing the same command again is the way back out. Without one there is nowhere
            // obvious to turn: the bare modifier has to be held for an Alt chord to arrive, and
            // that is also the key that opens the menu bar, so an arming that was not meant
            // swallowed Alt and left the menu out of reach with nothing said about it.
            if (keyData == AppShortcuts.PassNext)
            {
                _passThroughNext = false;
                Say("Pass through cancelled");
                return true;
            }

            // A modifier on its own is not the key being passed. Alt arrives as a press of its
            // own before the chord it belongs to, and consuming the arm there -- or letting that
            // bare Alt open the menu bar, which then eats the chord -- is what stopped an Alt
            // chord being passed at all. Hold the arm and swallow the modifier, so the chord
            // that follows still finds it armed.
            if (KeyTranslator.IsBareModifier(keyData)) return true;

            // Disarmed whatever other key arrived. It used to stay armed when the next key had
            // no terminal translation -- a plain letter, say -- so "pass the next key to the
            // program" waited instead for the next key that happened to have one, which could
            // be minutes later and a completely different key from the one meant.
            _passThroughNext = false;

            byte[]? passed = KeyTranslator.Translate(keyData, _host.Engine.ApplicationCursorKeys);
            if (passed is not null)
            {
                _host.Send(passed);
                return true;
            }
            // Nothing to translate, so this is ordinary typing: fall through to the paths
            // below, which is where a character reaches the program.
        }

        // Alt belongs to BlindTerm and its menu everywhere, so there is always a way back out.
        // Pass Next is checked first so an occasional Meta/Alt chord can still reach the program.
        if (AppShortcuts.IsApplicationChord(keyData))
            return base.ProcessCmdKey(ref message, keyData);

        switch (AppShortcuts.ScreenTab(keyData, ScreenMode, _reviewing))
        {
            case AppShortcuts.ScreenTabTarget.Output:
            case AppShortcuts.ScreenTabTarget.Input:
                ToggleReview();
                return true;
        }

        if (_openCodeOverlay?.HasPromptNavigation == true && _command.Focused
            && _command.TextLength == 0 && keyData is Keys.Tab or (Keys.Shift | Keys.Tab))
        {
            EndCompletionEcho();
            _host.Send(KeyTranslator.Translate(keyData, _host.Engine.ApplicationCursorKeys)!);
            return true;
        }

        switch (AppShortcuts.LineTab(
            keyData, ScreenMode, _command.Focused, _transcript.Focused))
        {
            case AppShortcuts.ScreenTabTarget.Output:
                FocusOutputAtLatestResponse();
                return true;
            case AppShortcuts.ScreenTabTarget.Input:
                FocusCommandLine();
                return true;
        }

        // Inline programs never enter alternate-screen mode. With their input field focused,
        // Ctrl+C, Ctrl+X, Ctrl+Z and other control commands belong to them until the shell's
        // completed-command marker says they exited. Output focus keeps native selection keys.
        // A handoff is itself the foreground app.
        bool foregroundLineProgram = !ScreenMode && _foregroundProgram.Active;
        bool commandFocused = _command.Focused;
        if (!foregroundLineProgram) _agentLineProgram = false;

        if (!_completionInput.Active &&
            AppShortcuts.AgentAnswerDigit(
                keyData, foregroundLineProgram && _agentLineProgram,
                AgentChoicePrompt.IsVisible(_live.Text, _host.Transcript.Lines), commandFocused,
                _command.TextLength == 0) is char answer)
        {
            _host.Send([(byte)answer]);
            return true;
        }

        if (AppShortcuts.ShouldRecallRemoteHistory(keyData, RemoteSession, commandFocused))
        {
            StepHistory((keyData & Keys.KeyCode) == Keys.Up ? -1 : 1);
            return true;
        }

        if (!CommandAccessibility.IsSecret(_command) &&
            AppShortcuts.ShouldSendCompletionTab(
                keyData, !ScreenMode && _host.IsRunning, commandFocused))
        {
            // A line the shell has not run yet is the last chance to ask an agent CLI for its
            // linear interface: once the shell's editor owns the line, Enter is all BlindTerm
            // sends and there is nothing left to rewrite. Doing it here is what lets Tab
            // complete at the prompt without completion and an accessible launch becoming a
            // choice between the two. A program reading the line, or a MUD, gets what was
            // typed -- that text is theirs to interpret.
            bool shellReadsTheLine = !foregroundLineProgram
                && _host.Kind != TerminalSessionKind.Remote;
            string pending = shellReadsTheLine
                ? AccessibleAgentCommand.Adapt(_command.Text, OpenCodeMajor)
                : _command.Text;

            // The unfinished line as it stands now is the prompt alone: everything typed is
            // still held here. That is the anchor the completed line is read back against.
            if (_completionInput.Active) _completionEcho.ExpectAnother();
            else _completionEcho.Expect(_live.Text);
            _host.Send(_completionInput.Begin(pending));
            // The terminal's rendered line is authoritative once it has completed the text.
            // The box is refilled from it when the redrawing stops, and mirrors typing after
            // that; Shift+Tab moves to the output.
            _command.Clear();
            _completionEchoTimer.Stop();
            _completionEchoTimer.Start();
            return true;
        }

        if (_completionInput.Active && !ScreenMode && commandFocused)
        {
            Keys key = keyData & Keys.KeyCode;
            // Every modified Tab remains focus navigation. In particular, Shift+Tab must move
            // from input to output instead of becoming a CLI-specific chord.
            if (key == Keys.Tab) return base.ProcessCmdKey(ref message, keyData);

            if (IsPasteChord(keyData))
            {
                if (ClipboardText() is { Length: > 0 } pasted)
                    _host.Send(KeyTranslator.Paste(pasted, _host.Engine.BracketedPaste));
                return base.ProcessCmdKey(ref message, keyData);
            }

            if (key != Keys.Enter)
            {
                byte[]? streamed = KeyTranslator.Translate(
                    keyData, _host.Engine.ApplicationCursorKeys);
                if (streamed is not null)
                {
                    _host.Send(streamed);
                    return MirrorsNativeCommandEdit(keyData)
                        ? base.ProcessCmdKey(ref message, keyData)
                        : true;
                }
            }
        }

        // An empty command line is a remote control for whatever is running; one with text in
        // it is an edit box. Arrows drive a model picker in the first case and move the caret
        // through what has been typed in the second.
        if (AppShortcuts.ShouldPassControlChord(keyData, foregroundLineProgram, commandFocused)
            || AppShortcuts.ShouldPassNavigationKey(keyData, foregroundLineProgram, commandFocused,
                                                    _command.TextLength == 0, RemoteSession))
        {
            byte[]? control = KeyTranslator.Translate(keyData, _host.Engine.ApplicationCursorKeys);
            if (control is not null)
            {
                _host.Send(control);
                return true;
            }
        }

        // While the screen is frozen for reading, the keyboard belongs to the text box again,
        // which is the only way to read a full-screen program line by line.
        if (!LivePassthrough) return base.ProcessCmdKey(ref message, keyData);

        // A paste in a full-screen program is the one thing typing alone cannot do. It reaches
        // the program as pasted text rather than as the keys Ctrl+V names, and it is wrapped in
        // bracketed-paste markers when the program has asked for them (vim does), so a pasted
        // block is taken as one chunk instead of as keys to re-indent one at a time.
        if (IsPasteChord(keyData))
        {
            if (ClipboardText() is { Length: > 0 } pasted)
                _host.Send(KeyTranslator.Paste(pasted, _host.Engine.BracketedPaste));
            return true;
        }

        if (KeyboardEchoProxy.IsTerminalNavigation(keyData))
        {
            byte[]? navigation = KeyTranslator.Translate(keyData, _host.Engine.ApplicationCursorKeys);
            if (navigation is not null) _host.Send(navigation);
            return true;
        }

        byte[]? bytes = KeyTranslator.Translate(keyData, _host.Engine.ApplicationCursorKeys);
        if (bytes is null) return base.ProcessCmdKey(ref message, keyData);

        _host.Send(bytes);
        // Let the native proxy process ordinary edit navigation and editing after the same key
        // has been sent to nano. This gives NVDA/JAWS a real caret event and preserves their
        // configured character/word/no-echo behavior. Terminal-only chords remain intercepted.
        return !KeyboardEchoProxy.IsNativeEditKey(keyData)
            || base.ProcessCmdKey(ref message, keyData);
    }

    /// <summary>
    /// Ordinary typing in screen mode. Translate handles the keys with a name; everything
    /// that is simply a character arrives here, already resolved for shift and the keyboard
    /// layout.
    /// </summary>
    protected override void OnKeyPress(KeyPressEventArgs e)
    {
        bool movedFromOutput = AppShortcuts.ShouldMoveTypingToInput(
            e.KeyChar, ScreenMode, _transcript.Focused, _command.Enabled);
        if (movedFromOutput) FocusCommandLine();

        if (!ScreenMode && _command.Focused &&
            _completionInput.Character(e.KeyChar) is byte[] streamed)
        {
            _host.Send(streamed);
            if (movedFromOutput)
            {
                _command.SelectedText = e.KeyChar.ToString();
                e.Handled = true;
            }
            // The native edit still receives the character for keyboard echo and local review.
            return;
        }

        if (movedFromOutput)
        {
            // The key message was addressed to the output control before focus moved. Insert
            // it explicitly so the first character is not lost or turned into the read-only
            // text box's error beep.
            _command.SelectedText = e.KeyChar.ToString();
            e.Handled = true;
            return;
        }

        if (LivePassthrough && !char.IsControl(e.KeyChar))
        {
            _host.Send(_typed.Encode(e.KeyChar));
            // Do not mark the event handled. The proxy is a real edit control, so it updates its
            // local line and NVDA can apply the user's keyboard-echo preference normally.
            return;
        }
        base.OnKeyPress(e);
    }

    private static bool IsPasteChord(Keys keyData)
    {
        Keys key = keyData & Keys.KeyCode;
        bool controlPaste = key == Keys.V && (keyData & Keys.Control) == Keys.Control
                            && (keyData & Keys.Alt) != Keys.Alt;
        bool insertPaste = key == Keys.Insert && (keyData & Keys.Shift) == Keys.Shift
                           && (keyData & (Keys.Control | Keys.Alt)) == Keys.None;
        return controlPaste || insertPaste;
    }

    /// <summary>Stops waiting for a completion that is no longer worth reading back.</summary>
    private void EndCompletionEcho()
    {
        _completionEchoTimer.Stop();
        _completionEcho.Cancel();
    }

    private static bool MirrorsNativeCommandEdit(Keys keyData)
        => (keyData & Keys.Alt) != Keys.Alt && (keyData & Keys.KeyCode) is
            Keys.Left or Keys.Right or Keys.Home or Keys.End or Keys.Back or Keys.Delete;

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);

        // A window BlindTerm was asked for arrives with the foreground already; one Windows
        // opened for a handed-over console does not, and has to take it.
        if (_host.IsHandoff) WindowActivation.TakeForeground(this, _command);
        else _command.Focus();

        OfferDefaultTerminal();
        if (_settings.AutomaticallyCheckForUpdates)
            BeginInvoke(async () => await CheckForUpdates(automatic: true));
    }

    /// <summary>
    /// The startup offer, once. It runs after the window is up and focused so the dialog has
    /// an owner to be modal to, and so a screen reader announces the terminal first and the
    /// question second rather than the other way round.
    /// </summary>
    private void OfferDefaultTerminal()
    {
        if (_askedAboutDefaultTerminal || _host.IsHandoff) return;
        _askedAboutDefaultTerminal = true;
        if (!DefaultTerminalPrompt.ShouldAsk(_settings)) return;

        BeginInvoke(() =>
        {
            if (IsDisposed) return;
            string? spoken = DefaultTerminalPrompt.AskAndApply(this, _settings, _settingsStore);
            RefreshDefaultTerminalItem();
            if (spoken is not null) Say(spoken);
        });
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _soundTimer.Dispose();
        _mudTimerPump.Dispose();
        _sounds?.Dispose();
        _triggerSounds?.Dispose();
        _soundDownloads?.Dispose();
        _reviewFocusSpeechTimer.Dispose();
        _completionEchoTimer.Dispose();
        _transcriptMirrorTimer.Dispose();
        _updateTimer.Dispose();
        _updates.Dispose();
        CancelWalk();
        _sessionLog?.Dispose();
        _host.Dispose();
        base.OnFormClosed(e);
    }
}
