using System.Diagnostics;
using System.IO.Compression;

namespace BlindTerm.Core.Updates;

/// <summary>Runs in a short-lived child process while the main window is closed.</summary>
public static class UpdateApplier
{
    public static int Run(string[] args)
    {
        if (args.Length != 4 || !int.TryParse(args[0], out int pid)) return 2;
        string install = Path.GetFullPath(args[1]);
        string archive = Path.GetFullPath(args[2]);

        try
        {
            // Checked before it is reduced to a name. Comparing the basename with itself, as
            // this once did, is a check that cannot fail, so a caller naming a path was read
            // as the file at the end of it rather than refused.
            ValidatePaths(install, archive, args[3]);
            string executableName = Path.GetFileName(args[3]);
            WaitForProcess(pid);
            string staging = Path.Combine(Path.GetTempPath(), "BlindTerm-stage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                ZipFile.ExtractToDirectory(archive, staging, overwriteFiles: true);
                string source = FindPayloadRoot(staging, executableName);
                ReplaceContents(install, source, executableName);
                return 0;
            }
            finally
            {
                // Whether or not it worked. A replacement that failed has been put back, and the
                // window that was closed for it is owed to its user either way.
                Restart(install, executableName);
                UpdateClient.TryDelete(staging);
                UpdateClient.TryDelete(Path.GetDirectoryName(archive) ?? string.Empty);
            }
        }
        catch
        {
            return 1;
        }
    }

    /// <summary>
    /// Starts BlindTerm again, as the person using it rather than as an administrator.
    ///
    /// An installed copy lives in Program Files, so this worker is elevated, and a program it
    /// starts is elevated too: every shell opened in BlindTerm after an update would have been
    /// an administrator's. Explorer runs as the user and passes that on.
    /// </summary>
    private static void Restart(string install, string executableName)
    {
        string executable = Path.Combine(install, executableName);
        if (!File.Exists(executable)) return;
        try
        {
            Process.Start(Environment.IsPrivilegedProcess
                ? new ProcessStartInfo("explorer.exe", $"\"{executable}\"")
                : new ProcessStartInfo(executable) { UseShellExecute = true, WorkingDirectory = install });
        }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static void ValidatePaths(string install, string archive, string executableName)
    {
        string root = Path.GetPathRoot(install) ?? string.Empty;
        if (string.Equals(install.TrimEnd(Path.DirectorySeparatorChar), root.TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase) || !Directory.Exists(install))
            throw new InvalidDataException("The update target is not a valid application directory.");
        if (string.IsNullOrWhiteSpace(executableName) || executableName != Path.GetFileName(executableName) ||
            executableName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("The update executable name is invalid.");
        if (!File.Exists(archive) || !archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The update archive is invalid.");

        string temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string parent = Path.GetFullPath(Path.GetDirectoryName(archive) ?? string.Empty);
        if (!parent.StartsWith(temp, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(parent).StartsWith("BlindTerm-update-", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The update archive is not in a BlindTerm staging directory.");
    }

    private static void WaitForProcess(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            if (!process.WaitForExit(30_000)) process.Kill(entireProcessTree: true);
        }
        catch (ArgumentException) { }
    }

    private static string FindPayloadRoot(string staging, string executableName)
    {
        if (File.Exists(Path.Combine(staging, executableName))) return staging;
        string[] directories = Directory.GetDirectories(staging);
        if (directories.Length == 1 && File.Exists(Path.Combine(directories[0], executableName))) return directories[0];
        throw new InvalidDataException("The update archive has no application executable.");
    }

    /// <summary>
    /// Puts the new files in place of the old ones of the same name, or puts everything back.
    ///
    /// Only names the update brings are touched. The folder can hold more than BlindTerm: the
    /// uninstaller, and in a portable copy whatever its owner keeps beside it.
    /// </summary>
    internal static void ReplaceContents(string install, string source, string executableName)
    {
        string backup = install.TrimEnd(Path.DirectorySeparatorChar) + ".previous-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        Directory.CreateDirectory(backup);
        bool installed = false;
        var placed = new List<string>();
        try
        {
            foreach (string path in Directory.GetFileSystemEntries(source))
            {
                string name = Path.GetFileName(path);
                if (Preserved(name)) continue;
                string target = Path.Combine(install, name);
                if (Path.Exists(target)) MoveEntry(target, Path.Combine(backup, name));
                placed.Add(target);
                MoveEntry(path, target);
            }
            installed = true;
        }
        catch
        {
            try
            {
                foreach (string path in placed)
                {
                    UpdateClient.TryDelete(path);
                    File.Delete(path);
                }
                foreach (string path in Directory.GetFileSystemEntries(backup))
                    MoveEntry(path, Path.Combine(install, Path.GetFileName(path)));
                Directory.Delete(backup);
            }
            catch
            {
                // Keep the backup if rollback itself encountered a locked file.
            }
            throw;
        }
        finally
        {
            if (installed) UpdateClient.TryDelete(backup);
        }
    }

    private static bool Preserved(string name)
        => name.Equals("settings.json", StringComparison.OrdinalIgnoreCase)
           || name.Equals(".windows-installed", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Moves a file, or a folder a file at a time: Windows will not move a folder to another
    /// drive, and the update is unpacked on the one that holds the temporary folder.
    /// </summary>
    private static void MoveEntry(string source, string target)
    {
        if (!Directory.Exists(source))
        {
            File.Move(source, target, overwrite: true);
            return;
        }
        Directory.CreateDirectory(target);
        foreach (string path in Directory.GetFileSystemEntries(source))
            MoveEntry(path, Path.Combine(target, Path.GetFileName(path)));
        Directory.Delete(source);
    }
}
