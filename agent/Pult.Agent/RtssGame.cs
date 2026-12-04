using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;

namespace Pult.Agent;

/// <summary>
/// The game RivaTuner Statistics Server is drawing frames for, named for people:
/// its window title, else the product name of its file, else the file name.
/// </summary>
internal static class RtssGame
{
    private static readonly ConcurrentDictionary<(int Pid, string Path), string?> names = new();

    public static string? Current()
    {
        var app = ActiveApp();
        if (app is not { } found) return null;
        if (names.Count > 64) names.Clear();
        return names.GetOrAdd(found, key => NameOf(key.Pid, key.Path));
    }

    /// <summary>RTSSSharedMemoryV2: the application entry that rendered most recently, preferring the foreground one.</summary>
    private static (int Pid, string Path)? ActiveApp()
    {
        const uint signature = 0x52545353; // 'RTSS'
        const int nameOffset = 4, nameLength = 260, time1Offset = 272, framesOffset = 276;
        try
        {
            using var mapping = MemoryMappedFile.OpenExisting("RTSSSharedMemoryV2", MemoryMappedFileRights.Read);
            using var view = mapping.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            if (view.Capacity < 20 || view.ReadUInt32(0) != signature || view.ReadUInt32(4) < 0x20000)
                return null;
            var entrySize = view.ReadUInt32(8);
            var arrayOffset = view.ReadUInt32(12);
            var count = view.ReadUInt32(16);
            if (entrySize < framesOffset + 4 || count > 1024 || arrayOffset + (long)entrySize * count > view.Capacity)
                return null;

            var foreground = ForegroundProcess();
            var now = (uint)Environment.TickCount;
            (int Pid, long Entry, uint Time)? best = null;
            for (var index = 0; index < count; index++)
            {
                long entry = arrayOffset + (long)index * entrySize;
                var pid = (int)view.ReadUInt32(entry);
                var time = view.ReadUInt32(entry + time1Offset);
                // RTSS stamps frames with its own clock read, which can be a few ms ahead of ours: compare signed.
                var age = unchecked((int)(now - time));
                if (pid <= 0 || time == 0 || view.ReadUInt32(entry + framesOffset) == 0 || Math.Abs(age) > 5000)
                    continue; // Hooked but not drawing frames now.
                if (pid == foreground) { best = (pid, entry, uint.MaxValue); break; }
                if (best is null || time > best.Value.Time) best = (pid, entry, time);
            }
            if (best is not { } chosen) return null;
            var bytes = new byte[nameLength];
            view.ReadArray(chosen.Entry + nameOffset, bytes, 0, nameLength);
            var end = Array.IndexOf(bytes, (byte)0);
            var path = Encoding.Default.GetString(bytes, 0, end < 0 ? nameLength : end);
            return (chosen.Pid, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // RTSS is optional and may be closed.
        }
    }

    private static string? NameOf(int pid, string path)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (CleanTitle(process.MainWindowTitle) is { } title) return title;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { }
        try
        {
            if (File.Exists(path))
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                if (CleanTitle(info.ProductName) is { } product) return product;
                if (CleanTitle(info.FileDescription) is { } description) return description;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return CleanTitle(Path.GetFileNameWithoutExtension(path));
    }

    /// <summary>"Cyberpunk 2077 (C) 2020 by CD Projekt RED" → "Cyberpunk 2077"; trims and caps the length.</summary>
    internal static string? CleanTitle(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        foreach (var marker in new[] { " (C)", " (c)", " ©", "©", " (TM)", "™", " (R)", "®" })
        {
            var at = text.IndexOf(marker, StringComparison.Ordinal);
            if (at > 0) text = text[..at];
        }
        text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim(' ', '-', '–', '|', ':');
        if (text.Length == 0) return null;
        return text.Length > 48 ? text[..48].TrimEnd() + "…" : text;
    }

    private static int ForegroundProcess()
    {
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero) return 0;
        GetWindowThreadProcessId(window, out var pid);
        return (int)pid;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
}
