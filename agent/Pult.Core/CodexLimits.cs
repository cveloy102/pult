using System.Text;
using System.Text.Json;

namespace Pult.Core;

/// <summary>One usage window of a Codex plan: how much is used and when it starts over.</summary>
public sealed record LimitWindow(double UsedPercent, int WindowMinutes, DateTimeOffset ResetsAt);

/// <summary>The latest Codex plan limits Codex itself wrote to its session log, and when it wrote them.</summary>
public sealed record CodexLimits(DateTimeOffset UpdatedAt, string? Plan, LimitWindow? FiveHour, LimitWindow? Weekly);

/// <summary>
/// Reads Codex plan limits from Codex's own session logs (~/.codex/sessions/YYYY/MM/DD/rollout-*.jsonl).
/// Codex writes a token_count event with rate_limits after each reply; nothing here talks to OpenAI.
/// </summary>
public sealed class CodexLimitsReader(string sessionsRoot)
{
    /// <summary>Enough for the last few events of a long session; a token_count line is about 1–2 KiB.</summary>
    private const int TailBytes = 256 * 1024;
    /// <summary>A session started a few days ago may still be the one writing today.</summary>
    private const int DayFolders = 3;

    private (string Path, long Length, DateTime Written)? source;
    private CodexLimits? cached;

    public static CodexLimitsReader ForCurrentUser() =>
        new(Path.Combine(Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } home
            ? home : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex"), "sessions"));

    /// <summary>The latest limits, or null when Codex has not written any here. Cheap when nothing changed.</summary>
    public CodexLimits? Read()
    {
        try
        {
            var newest = NewestLog();
            if (newest is null) return cached;
            var key = (newest.FullName, newest.Length, newest.LastWriteTimeUtc);
            if (source == key) return cached;
            var found = LastLimits(newest.FullName, newest.Length);
            source = key;
            // A new session has no limits until its first reply: keep the previous session's.
            if (found is not null) cached = found;
            return cached;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return cached;
        }
    }

    private FileInfo? NewestLog()
    {
        if (!Directory.Exists(sessionsRoot)) return null;
        var days = Directory.EnumerateDirectories(sessionsRoot)
            .SelectMany(year => Directory.EnumerateDirectories(year))
            .SelectMany(month => Directory.EnumerateDirectories(month))
            .OrderByDescending(day => day, StringComparer.Ordinal)
            .Take(DayFolders);
        return days.SelectMany(day => new DirectoryInfo(day).EnumerateFiles("*.jsonl"))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .FirstOrDefault();
    }

    private static CodexLimits? LastLimits(string path, long length)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var start = Math.Max(0, length - TailBytes);
        stream.Seek(start, SeekOrigin.Begin);
        var buffer = new byte[length - start];
        stream.ReadExactly(buffer);
        var lines = Encoding.UTF8.GetString(buffer).Split('\n');
        // The first line may be cut by the seek; it fails to parse and is skipped.
        for (var index = lines.Length - 1; index >= 0; index--)
        {
            if (!lines[index].Contains("\"rate_limits\"", StringComparison.Ordinal)) continue;
            if (Parse(lines[index]) is { } limits) return limits;
        }
        return null;
    }

    /// <summary>Parses one session log line; null unless it is a token_count event with Codex limits.</summary>
    public static CodexLimits? Parse(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object ||
                !payload.TryGetProperty("rate_limits", out var limits) || limits.ValueKind != JsonValueKind.Object)
                return null;
            if (limits.TryGetProperty("limit_id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() != "codex")
                return null;
            LimitWindow? fiveHour = null, weekly = null;
            foreach (var name in new[] { "primary", "secondary" })
            {
                if (Window(limits, name) is not { } window) continue;
                // Sort by length rather than trusting primary/secondary to mean 5 hours/week.
                if (window.WindowMinutes <= 24 * 60) fiveHour ??= window; else weekly ??= window;
            }
            if (fiveHour is null && weekly is null) return null;
            var updated = root.TryGetProperty("timestamp", out var stamp) && stamp.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(stamp.GetString(), out var parsed) ? parsed : DateTimeOffset.UtcNow;
            var plan = limits.TryGetProperty("plan_type", out var type) && type.ValueKind == JsonValueKind.String ? type.GetString() : null;
            return new(updated.ToUniversalTime(), plan, fiveHour, weekly);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static LimitWindow? Window(JsonElement limits, string name)
    {
        if (!limits.TryGetProperty(name, out var window) || window.ValueKind != JsonValueKind.Object) return null;
        if (!window.TryGetProperty("used_percent", out var used) || !used.TryGetDouble(out var percent) ||
            !window.TryGetProperty("window_minutes", out var minutes) || !minutes.TryGetInt32(out var length) ||
            !window.TryGetProperty("resets_at", out var resets) || !resets.TryGetInt64(out var seconds))
            return null;
        if (length <= 0 || seconds <= 0) return null;
        return new(Math.Clamp(percent, 0, 100), length, DateTimeOffset.FromUnixTimeSeconds(seconds));
    }
}
