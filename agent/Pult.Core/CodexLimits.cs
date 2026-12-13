using System.Text.Json;

namespace Pult.Core;

public sealed record LimitWindow(double UsedPercent, int WindowMinutes, DateTimeOffset? ResetsAt);

public sealed record CodexLimits(DateTimeOffset UpdatedAt, string? Plan, LimitWindow? FiveHour, LimitWindow? Weekly)
{
    public string Source => "account";

    public static CodexLimits? FromAccountResponse(JsonElement result, DateTimeOffset updatedAt)
    {
        if (result.ValueKind != JsonValueKind.Object) return null;
        JsonElement limits = default;
        if (result.TryGetProperty("rateLimitsByLimitId", out var byId) && byId.ValueKind == JsonValueKind.Object)
            byId.TryGetProperty("codex", out limits);
        if (limits.ValueKind != JsonValueKind.Object && result.TryGetProperty("rateLimits", out var fallback) &&
            fallback.ValueKind == JsonValueKind.Object && ReadString(fallback, "limitId") is null or "codex")
            limits = fallback;
        if (limits.ValueKind != JsonValueKind.Object) return null;

        var primary = ReadWindow(limits, "primary");
        var secondary = ReadWindow(limits, "secondary");
        var fiveHour = FindWindow(300);
        var weekly = FindWindow(10080);
        if (fiveHour is null && weekly is null) return null;
        return new(updatedAt.ToUniversalTime(), ReadString(limits, "planType"), fiveHour, weekly);

        LimitWindow? FindWindow(int minutes) =>
            primary?.WindowMinutes == minutes ? primary : secondary?.WindowMinutes == minutes ? secondary : null;
    }

    private static LimitWindow? ReadWindow(JsonElement limits, string name)
    {
        if (!limits.TryGetProperty(name, out var window) || window.ValueKind != JsonValueKind.Object ||
            !window.TryGetProperty("usedPercent", out var used) || used.ValueKind != JsonValueKind.Number ||
            !used.TryGetDouble(out var percent) || !double.IsFinite(percent) || percent < 0 ||
            !window.TryGetProperty("windowDurationMins", out var minutes) || minutes.ValueKind != JsonValueKind.Number ||
            !minutes.TryGetInt32(out var length))
            return null;

        DateTimeOffset? resetsAt = null;
        if (window.TryGetProperty("resetsAt", out var reset) && reset.ValueKind != JsonValueKind.Null)
        {
            if (reset.ValueKind != JsonValueKind.Number || !reset.TryGetInt64(out var seconds) ||
                seconds <= 0 || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
                return null;
            resetsAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        return new(Math.Min(percent, 100), length, resetsAt);
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
