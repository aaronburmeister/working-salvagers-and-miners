using System;
using System.IO;

namespace WorkingSalvagersAndMiners;

/// <summary>
/// Keeps track of what the crews are doing in a text file, so that the console stays readable. It's next to the game's saves.
/// It isn't in the mod's own folder, because then it would be uploaded along with the mod.
/// </summary>
public static class ModLog
{
#if SERVER
    public const string FileName = "WorkingSalvagersAndMiners_server_log.txt";
#else
    public const string FileName = "WorkingSalvagersAndMiners_log.txt";
#endif
    private const long MaxSize = 1024 * 1024;

    private static string path;

    /// <summary>Starts writing to a file in this folder, after what's there from earlier sessions.</summary>
    public static void Open(string folder)
    {
        path = Path.Combine(folder, FileName);
        Write($"{Environment.NewLine}===== {DateTime.Now:yyyy-MM-dd HH:mm:ss} =====", withTime: false);
    }

    public static void Write(string message, bool withTime = true)
    {
        if (path == null) { return; }
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length > MaxSize) { File.Move(path, OldPath, overwrite: true); }
            File.AppendAllText(path, (withTime ? $"[{DateTime.Now:HH:mm:ss}] " : "") + message + Environment.NewLine);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The mod works fine without it. Another copy of the game may be writing to it right now, so keep trying.
        }
    }

    private static string OldPath => Path.ChangeExtension(path, null) + "_old.txt";
}
