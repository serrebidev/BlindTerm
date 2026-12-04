using System.Text.RegularExpressions;

namespace BlindTerm.Core.Vt;

/// <summary>What Mini displays above its inline input while choosing a command or answering a prompt.</summary>
public sealed record OpenCodeMiniOverlay(
    string Title, string Details, string Selection, string ReviewText, bool AwaitingPrompt)
{
    private static readonly Regex MenuHeading = new(
        @"^(?<title>Commands|Select agent|Select variant|Settings|Select model|Select subagent|Pending prompts)(?: \d+(?:/\d+)?)? {2,}.*\besc$",
        RegexOptions.CultureInvariant);
    private static readonly Regex NumberedOption = new(@"^>?\s*\d+\.", RegexOptions.CultureInvariant);
    private static readonly Regex PermissionOptions = new(
        @"^(?:Allow once|Always allow|Reject|Confirm|Cancel)(?: {2,}|$)", RegexOptions.CultureInvariant);
    private static readonly Regex Columns = new(@" {2,}", RegexOptions.CultureInvariant);
    private static readonly char[] Frame = [' ', '█', '▀', '▄', '│', '┃'];

    internal static OpenCodeMiniOverlay? Read(TerminalEngine engine)
    {
        for (int row = engine.ScreenEnd - 1; row >= engine.ScreenTop; row--)
        {
            var style = engine.TextStyle(row);
            if (!(style.Bold && style.First is 'C' or 'S' or 'P') && style.First is not ('△' or '◆' or '*' or '!'))
                continue;
            string line = engine.RowText(row).Trim();
            if (style.Bold && MenuHeading.Match(line) is { Success: true } match)
                return ReadPanel(engine, row, match.Groups["title"].Value, menu: true);

            if (line is "◆ Questions" or "* Questions"
                or "△ Permission required" or "! Permission required" or "△ Permission" or "! Permission"
                or "△ Reject permission" or "! Reject permission" or "△ Reject" or "! Reject"
                or "△ Always allow" or "! Always allow")
                return ReadPanel(engine, row, line[2..], menu: false);
        }
        return null;
    }

    private static OpenCodeMiniOverlay? ReadPanel(TerminalEngine engine, int heading, string title, bool menu)
    {
        var baseStyle = engine.TextStyle(heading);
        var review = new List<string> { title };
        var details = new List<string>();
        string selection = string.Empty;
        bool controls = menu;
        bool permission = title is "Permission required" or "Permission" or "Always allow";
        for (int row = heading + 1; row < engine.ScreenEnd; row++)
        {
            string raw = engine.RowText(row).Trim();
            if (raw.StartsWith('▀') || raw.StartsWith('▄')) break;
            if (raw.EndsWith("ctrl+p menu", StringComparison.Ordinal)) return null;
            string line = raw.Trim(Frame);
            if (line.Length == 0) continue;
            bool questionChoice = title == "Questions" && NumberedOption.IsMatch(line);
            bool promptControls = line.Contains("esc ", StringComparison.Ordinal)
                && (line.Contains("enter ", StringComparison.Ordinal) || line.Contains("tab ", StringComparison.Ordinal));
            bool permissionChoice = permission && PermissionOptions.IsMatch(line);
            string readable = menu || questionChoice || permissionChoice || promptControls
                ? Columns.Replace(line, ", ") : line;
            review.Add(readable);
            controls |= questionChoice || permissionChoice || promptControls;
            var style = engine.TextStyle(row);
            bool differentBackground = (style.Mode, style.Color) != (baseStyle.Mode, baseStyle.Color);

            if (menu && style.Bold && (style.Inverse || differentBackground))
                selection = Columns.Split(line, 2)[0];
            else if (menu && line is "No results found" or "Models loading")
                selection = line;
            else if (questionChoice && (style.Inverse || differentBackground || line.StartsWith('>')))
                selection = readable.TrimStart('>', ' ');
            else if (permissionChoice && engine.HighlightedText(row, promptControls) is { Length: > 0 } choice)
                selection = choice;
            else if (!menu && !controls)
                details.Add(readable.TrimStart('#', '$', ' '));
        }
        if (!controls) return null;
        if (selection.Length > 0) review.Insert(1, $"Selected: {selection}");
        string detail = string.Join(" ", details.Select(EndSentence));
        // ConPTY can deliver the choices before it redraws the actual question or command.
        bool awaitingPrompt = (title == "Questions" || permission) && details.Count == 0
            || permission && details is ["Shell command"];
        return new(title, detail, selection, string.Join("\n", review), awaitingPrompt);
    }

    private static string EndSentence(string text)
        => text.EndsWith('.') || text.EndsWith('?') || text.EndsWith('!') ? text : text + ".";

    public bool HasPromptNavigation => Title is
        "Questions" or "Permission required" or "Permission" or "Always allow";
}
