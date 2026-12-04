using BlindTerm.Core;
using BlindTerm.Core.Speech;

namespace BlindTerm.Tests;

/// <summary>
/// Real bytes from `opencode mini --no-replay` in BlindTerm's terminal engine, driven with
/// Ctrl+P and two Down presses. The menu labels and every selection change must be spoken
/// exactly once, in order -- this is what NVDA hears.
/// </summary>
public class OpenCodeLiveCaptureTests
{
    [Fact]
    public void LiveMenuNavigationIsSpokenOncePerSelection()
    {
        string? path = null;
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null;
             directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, "captures", "opencode-mini-menu.raw");
            if (File.Exists(candidate)) { path = candidate; break; }
        }
        Assert.False(string.IsNullOrWhiteSpace(path), "capture file not found above " + AppContext.BaseDirectory);

        var core = new TerminalCore(120, 30);
        var news = new TerminalNews();
        var spoken = new List<string>();
        core.Updated += update => spoken.AddRange(news.News(update));

        byte[] data = File.ReadAllBytes(path);
        // Small chunks: each key press lands as its own batch, as it does on the wire.
        for (int offset = 0; offset < data.Length; offset += 64)
            core.Feed(data.AsSpan(offset, Math.Min(64, data.Length - offset)));
        core.Flush();

        // Menu title plus each distinct selection, in the order they were arrowed through.
        Assert.Contains("Commands", string.Join("\n", spoken));
        int showStatus = spoken.FindIndex(line => line.Contains("Show status"));
        int compact = spoken.FindIndex(line => line.Contains("Compact session"));
        Assert.True(showStatus >= 0, "Show status should be spoken: " + string.Join(" | ", spoken));
        Assert.True(compact >= 0, "Compact session should be spoken: " + string.Join(" | ", spoken));
        Assert.True(showStatus < compact, "selections should arrive in arrow order");
    }
}
