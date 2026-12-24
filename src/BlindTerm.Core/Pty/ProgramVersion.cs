using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace BlindTerm.Core.Pty;

/// <summary>
/// The major version of a command-line program on this machine, asked of the program itself.
///
/// An agent CLI can move its accessible interface between major versions, so the file a shell
/// would run is the only thing that can say which spelling it understands. The answer is kept
/// until that file changes, because the question is asked on the UI thread. A non-answer is
/// not kept: a cold program -- a large binary meeting an antivirus scanner, a background
/// service starting with it -- can miss the patience exactly once, and remembering that miss
/// would leave every launch in the session unadapted for no reason but the first one's luck.
/// </summary>
public static partial class ProgramVersion
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);

    private static readonly ConcurrentDictionary<(string Path, DateTime Written), int?> Known = new();

    /// <param name="program">A bare name, searched for on PATH, or a full path.</param>
    /// <returns>Null when the program cannot be found, or does not say in time.</returns>
    public static int? Major(string program)
    {
        string? path = Path.IsPathFullyQualified(program) ? program : CommandLine.Find(program);
        if (path is null || !File.Exists(path)) return null;

        var key = (path, File.GetLastWriteTimeUtc(path));
        if (Known.TryGetValue(key, out int? known)) return known;

        int? asked = Ask(path);
        if (asked is not null) Known[key] = asked;
        return asked;
    }

    internal static int? ParseMajor(string output)
        => Version().Match(output) is { Success: true } match
           && int.TryParse(match.Groups[1].ValueSpan, out int major) ? major : null;

    private static int? Ask(string path)
    {
        try
        {
            // A shim is run by cmd.exe, and without /d cmd runs the user's AutoRun command first:
            // whatever that prints would be read as this program's version.
            bool shim = Path.GetExtension(path).ToLowerInvariant() is ".cmd" or ".bat";
            var start = shim
                ? new ProcessStartInfo("cmd.exe", $"/d /s /c \"\"{path}\" --version\"")
                : new ProcessStartInfo(path, "--version");
            start.CreateNoWindow = true;
            start.UseShellExecute = false;
            start.RedirectStandardInput = true;
            start.RedirectStandardOutput = true;
            using var process = Process.Start(start);
            if (process is null) return null;

            process.StandardInput.Close();
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            if (output.Wait(Patience)) return ParseMajor(output.Result);

            process.Kill(entireProcessTree: true);
            return null;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException
                                   or InvalidOperationException or AggregateException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"(?<![\d.])(\d+)\.\d+\.\d+", RegexOptions.CultureInvariant)]
    private static partial Regex Version();
}
