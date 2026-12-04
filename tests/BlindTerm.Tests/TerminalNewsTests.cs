using BlindTerm.Core;
using BlindTerm.Core.Speech;

namespace BlindTerm.Tests;

/// <summary>
/// What the window says as a terminal changes, decided over whole batches rather than per
/// source. These are the announcements a user actually hears, in order.
/// </summary>
public class TerminalNewsTests
{
    [Theory]
    [InlineData("\x1b[1;48;2;35;52;75m", "\x1b[48;2;20;20;20m")]
    [InlineData("\x1b[1;7m", "\x1b[0m")]
    public void OpenCodeMiniAnnouncesChangingSelectionWithoutRepeatingIt(string selected, string plain)
    {
        var core = new TerminalCore(80, 25);
        var news = new TerminalNews();
        var spoken = new List<string>();
        core.Updated += update => spoken.AddRange(news.News(update));

        string heading = $"\x1b[2;3H{plain}\x1b[1mCommands\x1b[22m\x1b[2;76Hesc\x1b[4;3HSearch\x1b[0m";
        string first = $"\x1b[6;3H{selected}Open editor\x1b[0m\x1b[7;3H{plain}Show status\x1b[0m\x1b[H";
        string second = $"\x1b[6;3H{plain}Open editor\x1b[0m\x1b[7;3H{selected}Show status\x1b[0m\x1b[H";
        core.Feed(System.Text.Encoding.UTF8.GetBytes(heading + first));
        core.Feed(System.Text.Encoding.UTF8.GetBytes(first));
        core.Feed(System.Text.Encoding.UTF8.GetBytes(second));

        Assert.Equal(["Commands. Open editor", "Show status"], spoken);
    }

    [Fact]
    public void OpenCodeMiniPermissionSpeaksPurposeAndKeepsChoicesAvailableForReview()
    {
        var core = new TerminalCore(80, 25);
        var news = new TerminalNews();
        var spoken = new List<string>();
        TerminalUpdate? last = null;
        core.Updated += update =>
        {
            last = update;
            spoken.AddRange(news.News(update));
        };

        core.Feed("\x1b[2;3H△ Permission required\x1b[4;3H# Shell command\x1b[7;1H\x1b[48;2;32;32;32m  \x1b[48;2;35;52;75m Allow once \x1b[48;2;32;32;32m  Always allow   Reject\x1b[7;46Hselect  enter confirm  esc reject\x1b[0m\x1b[H"u8);
        Assert.Empty(spoken);
        core.Feed("\x1b[5;3H$ Write-Output probe\x1b[H"u8);
        core.Feed("\x1b[7;3H\x1b[48;2;32;32;32m Allow once   \x1b[48;2;35;52;75mAlways allow\x1b[0m\x1b[H"u8);

        Assert.Equal(["Permission required. Shell command. Write-Output probe. Allow once", "Always allow"], spoken);
        Assert.Contains("Reject", last!.OpenCodeOverlay!.ReviewText);
    }

    [Fact]
    public void OpenCodeMiniMonochromeQuestionReadsTheChoiceAndClearsOnDismiss()
    {
        var core = new TerminalCore(80, 25);
        var news = new TerminalNews();
        var spoken = new List<string>();
        TerminalUpdate? last = null;
        core.Updated += update =>
        {
            last = update;
            spoken.AddRange(news.News(update));
        };

        core.Feed("\x1b[2;3H* Questions\x1b[3;3HWhat color?\x1b[5;3H>1. Sapphire\x1b[6;3H 2. Jasper\x1b[8;3Hup/down select  enter choose  tab next  esc dismiss\x1b[H"u8);
        core.Feed("\x1b[5;3H \x1b[6;3H>\x1b[H"u8);
        Assert.Equal(["Questions. What color? 1. Sapphire", "2. Jasper"], spoken);
        Assert.Contains("Selected: 2. Jasper", last!.OpenCodeOverlay!.ReviewText);

        core.Feed("\x1b[2J\x1b[H"u8);
        Assert.Null(last!.OpenCodeOverlay);
    }

    [Fact]
    public void OpenCodeMiniNarrowPermissionReadsWrappedButtonsWithoutAnEnterHint()
    {
        var core = new TerminalCore(23, 18);
        var news = new TerminalNews();
        var spoken = new List<string>();
        core.Updated += update => spoken.AddRange(news.News(update));

        core.Feed("\x1b[2;1H! Permission\x1b[3;1H# Shell command\x1b[4;1H$ echo  probe\x1b[5;1H\x1b[7mAllow once\x1b[0m   Reject\x1b[6;1Hpgup/pgdn scroll\x1b[H"u8);
        core.Feed("\x1b[5;1HAllow once   \x1b[7mReject\x1b[0m\x1b[H"u8);

        Assert.Equal(["Permission. Shell command. echo  probe. Allow once", "Reject"], spoken);
    }

    [Fact]
    public void APromptIsNotReadAgainWhenAConnectionTakesTheWindowOver()
    {
        // Exactly what typing "telnet host 4000" at a shell prompt does: the window writes the
        // command and a progress line itself, then the takeover sends the cursor off the
        // prompt row -- which turns the prompt into a transcript line holding the same words
        // the user was already told about.
        var core = new TerminalCore(80, 25);
        var news = new TerminalNews();
        var spoken = new List<string>();
        core.Updated += update => spoken.AddRange(news.News(update));

        core.Feed("PS C:\\> "u8);

        news.SuppressCommandEcho("telnet host 4000");
        spoken.AddRange(news.News(core.AppendExternal(["telnet host 4000", "Connecting to host:4000..."])));

        core.Feed("\r\n"u8);
        core.Feed("Welcome to Core MUD\r\n"u8);

        Assert.Equal(["PS C:\\>", "Connecting to host:4000...", "Welcome to Core MUD"], spoken);
    }

    [Fact]
    public void AnOrdinaryPromptIsStillAnnouncedOnce()
    {
        var core = new TerminalCore(80, 25);
        var news = new TerminalNews();
        var spoken = new List<string>();
        core.Updated += update => spoken.AddRange(news.News(update));

        core.Feed("hello\r\n"u8);
        core.Feed("PS C:\\> "u8);

        Assert.Equal(["hello", "PS C:\\>"], spoken);
    }

    [Fact]
    public void AMudPromptIsNotReadBackBeforeEveryReply()
    {
        // A MUD reprints its prompt after each reply, so the row the prompt was read from
        // becomes a transcript line once per command. Hearing ">" before every answer is the
        // loudest kind of nothing.
        var core = new TerminalCore(80, 25);
        var news = new TerminalNews();
        var spoken = new List<string>();
        core.Updated += update => spoken.AddRange(news.News(update));

        core.Feed("Welcome\r\n> "u8);

        // The MUD does not echo what is typed, so its reply opens with the newline that ends
        // the prompt row -- and that is exactly what turns the prompt into a transcript line
        // holding the same character the user has already been told they are sitting at.
        news.SuppressCommandEcho("look");
        core.Feed("\r\nA room.\r\n> "u8);
        news.SuppressCommandEcho("who");
        core.Feed("\r\nNobody here.\r\n> "u8);

        Assert.Equal(["Welcome", ">", "A room.", "Nobody here."], spoken);
    }

    [Fact]
    public void LinesTheAppWritesDoNotMakeThePromptNewAgain()
    {
        var news = new TerminalNews();
        Assert.Equal(["Password:"], news.News(new TerminalUpdate { LiveText = "Password:" }));

        var written = new TerminalUpdate { External = true };
        written.NewLines.Add("[Disconnected]");
        Assert.Equal(["[Disconnected]"], news.News(written));

        // The far end has not printed anything since, so there is nothing new to say about it.
        Assert.Empty(news.News(new TerminalUpdate { LiveText = "Password:" }));
    }

    [Fact]
    public void AQuietLineIsRecordedWithoutBeingRead()
    {
        // Where a MUD's account of the room and the character goes: into the transcript at the
        // moment it happened, without being read out over whatever caused it.
        var news = new TerminalNews();
        var quiet = new TerminalUpdate { External = true, Quiet = true };
        quiet.NewLines.Add("[Apartment, South Dome. Exits: north.]");

        Assert.Empty(news.News(quiet));

        // And it is not owed later either: the line has been seen, it was simply not spoken.
        var again = new TerminalUpdate { External = true };
        again.NewLines.Add("[Apartment, South Dome. Exits: north.]");
        Assert.Empty(news.News(again));
    }

    [Fact]
    public void AWrappedPromptIsSuppressedByItsLastRowOnly()
    {
        // Live text can be several rows. Only the last of them becomes the transcript line
        // that would otherwise repeat.
        var news = new TerminalNews();
        var update = new TerminalUpdate { LiveText = "Choose one of:\nWhich?" };
        Assert.Equal(["Choose one of:\nWhich?"], news.News(update));

        var committed = new TerminalUpdate();
        committed.NewLines.Add("Which?");
        Assert.Empty(news.News(committed));
    }
}
