using System.Text.Json;

namespace ScreenTime;

public sealed record TimeRequest(Guid Id, string Child, int Minutes, DateTimeOffset Requested, DateTimeOffset Expires,
    string? Reason = null)
{
    public static TimeRequest Create(string child, int minutes, DateTimeOffset now, string? reason = null) =>
        new(Guid.NewGuid(), child, minutes, now, now.AddHours(1), Messages.CleanReason(reason));
}
public sealed record Decision(Guid Id, bool Approved, int Minutes);

// Published for Home Assistant history; Minutes is the granted amount for approvals.
public sealed record RequestEvent(string Type, Guid Id, string Child, int Minutes, int RequestedMinutes,
    string? Reason, DateTimeOffset Requested, DateTimeOffset At)
{
    public static RequestEvent For(string type, TimeRequest request, DateTimeOffset at, int? minutes = null) =>
        new(type, request.Id, request.Child, minutes ?? request.Minutes, request.Minutes, request.Reason, request.Requested, at);
}
public enum RequestOutcome { Approved, Denied, Expired, Unavailable }
public sealed record RequestResult(RequestOutcome Outcome, int Minutes, DateTimeOffset At);

// The pending request and the latest result, shown by the tray and the lock screen. Each view ignores results
// from before it appeared, so a new warning or lock screen never shows an old answer.
public sealed record RequestState(int? Pending = null, RequestResult? Result = null, bool Available = true)
{
    public static readonly TimeSpan ResultLifetime = TimeSpan.FromMinutes(2);

    public string Text(DateTimeOffset since) => Pending is { } minutes ? $"Requested {minutes} minutes. Waiting for approval." :
        Result is { } result && result.At >= since ? result.Outcome switch
        {
            RequestOutcome.Approved => $"Approved {result.Minutes} minutes.",
            RequestOutcome.Denied => "Denied.",
            RequestOutcome.Expired => "Request expired.",
            _ => "Home Assistant is unavailable."
        } :
        Available ? "" : "Home Assistant is unavailable.";
}

public sealed record ScreenStatus(DateTime? NextUnlock, RequestState Request, bool CanRequest, int RequestAcknowledgements)
{
    // A live countdown within a day; otherwise the day and time of the next scheduled unlock.
    public string Unlock(DateTime now) => NextUnlock is not { } next || next <= now ? "" :
        next - now is var left && left < TimeSpan.FromDays(1) ? $"Unlocks in {(int)left.TotalHours}:{left:mm\\:ss}" :
        $"Unlocks {next.ToString("dddd h:mm tt", System.Globalization.CultureInfo.CurrentCulture)}";
}
public sealed record HelperMessage(bool Ready = false, int Minutes = 0, string? Reason = null);

// Sent to the child's tray; minutes are rounded up so "1 min" means under a minute is left.
public sealed record TrayStatus(string Child, int UsedMinutes, int? DailyLeftMinutes, int? LeftMinutes,
    DateTime? AllowedUntil, bool Locked, RequestState Request, bool CanRequest, int RequestAcknowledgements)
{
    public static readonly int[] WarningMinutes = [10, 5, 1];

    public static string Duration(int minutes) =>
        minutes < 60 ? $"{minutes} min" : minutes % 60 == 0 ? $"{minutes / 60} h" : $"{minutes / 60} h {minutes % 60} min";

    public static string Clock(DateTime time) => time.ToString("h:mm tt", System.Globalization.CultureInfo.CurrentCulture);

    public string Tooltip
    {
        get
        {
            if (Locked)
                return "Time's up";
            var until = AllowedUntil is { } end ? Clock(end) : null;
            return DailyLeftMinutes is not { } left ? (until is null ? "No limit today" : $"Unlimited until {until}") :
                $"{Duration(left)} left today" + (until is null ? "" : $" · allowed until {until}");
        }
    }

    // The smallest warning threshold crossed between two readings, if a warning should be shown.
    public static int? Warning(int? previousLeft, TrayStatus current)
    {
        if (current is not { LeftMinutes: > 0 and var left, Locked: false, Request.Pending: null } || previousLeft is not { } before)
            return null;
        var crossed = WarningMinutes.Where(t => left <= t && before > t).ToArray();
        return crossed.Length == 0 ? null : crossed.Min();
    }
}

public static class Messages
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static bool IsRequestMinutes(int minutes) => minutes is 15 or 30 or 60;
    public const int MaxGrantMinutes = 120;

    public static string? CleanReason(string? reason)
    {
        var text = new string((reason ?? "").Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        return text.Length == 0 ? null : text.Length > 100 ? text[..100].TrimEnd() : text;
    }

    public static Decision? ReadDecision(string payload, TimeRequest? pending, DateTimeOffset now)
    {
        if (pending is null || now >= pending.Expires)
            return null;
        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
            !id.TryGetGuid(out var requestId) || requestId != pending.Id ||
            !root.TryGetProperty("approved", out var approved) ||
            approved.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return null;
        // An approval may grant a different amount than requested; without minutes it grants the request.
        var minutes = pending.Minutes;
        if (approved.GetBoolean() && root.TryGetProperty("minutes", out var amount) &&
            (amount.ValueKind != JsonValueKind.Number || !amount.TryGetInt32(out minutes) || minutes is < 1 or > MaxGrantMinutes))
            return null;
        return new(requestId, approved.GetBoolean(), minutes);
    }
}
