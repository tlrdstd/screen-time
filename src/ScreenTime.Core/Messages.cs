using System.Text.Json;

namespace ScreenTime;

public sealed record TimeRequest(Guid Id, string Child, int Minutes, DateTimeOffset Requested, DateTimeOffset Expires,
    string? Reason = null)
{
    public static TimeRequest Create(string child, int minutes, DateTimeOffset now, string? reason = null) =>
        new(Guid.NewGuid(), child, minutes, now, now.AddHours(1), Messages.CleanReason(reason));
}
// By names the parent who decided, for Home Assistant history.
public sealed record Decision(Guid Id, bool Approved, int Minutes, string? By = null);

// Published for Home Assistant history; Minutes is the granted amount for approvals and By the deciding parent.
public sealed record RequestEvent(string Type, Guid Id, string Child, int Minutes, int RequestedMinutes,
    string? Reason, DateTimeOffset Requested, DateTimeOffset At, string? By = null)
{
    public static RequestEvent For(string type, TimeRequest request, DateTimeOffset at, int? minutes = null, string? by = null) =>
        new(type, request.Id, request.Child, minutes ?? request.Minutes, request.Minutes, request.Reason, request.Requested, at, by);
}
public enum RequestOutcome { Approved, Denied, Expired, Unavailable }
public sealed record RequestResult(RequestOutcome Outcome, int Minutes, DateTimeOffset At);

// The pending request and the latest result, sent to the tray and the lock screen, which format their own text.
// Each view ignores results from before it appeared, so a new warning or lock screen never shows an old answer.
public sealed record RequestState(int? Pending = null, RequestResult? Result = null, bool Available = true)
{
    public static readonly TimeSpan ResultLifetime = TimeSpan.FromMinutes(2);

    // The result a view should show: only one that arrived after the view appeared.
    public RequestResult? ResultSince(DateTimeOffset since) => Result is { } result && result.At >= since ? result : null;
}

public sealed record ScreenStatus(DateTime? NextUnlock, RequestState Request, bool CanRequest)
{
    // A live countdown within a day; otherwise the day and time of the next scheduled unlock.
    public string Unlock(DateTime now) => NextUnlock is not { } next || next <= now ? "" :
        next - now is var left && left < TimeSpan.FromDays(1) ? $"Unlocks in {(int)left.TotalHours}:{left:mm\\:ss}" :
        $"Unlocks {next.ToString("dddd h:mm tt", System.Globalization.CultureInfo.CurrentCulture)}";
}
// A request from the tray or lock screen, or with App set, the tray's foreground executable ("" for none).
public sealed record HelperMessage(int Minutes, string? Reason = null, string? App = null);

// Sent to the child's tray; minutes are rounded up so "1 min" means under a minute is left.
public sealed record TrayStatus(string Child, int UsedMinutes, int? DailyLeftMinutes, int? LeftMinutes,
    DateTime? AllowedUntil, bool Locked, RequestState Request, bool CanRequest)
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

    // Whole minutes per app, largest first, for Home Assistant; apps under a minute are left out.
    public static string AppUsage(IReadOnlyDictionary<string, double>? apps) => JsonSerializer.Serialize(new
    {
        apps = new OrderedDictionary<string, int>((apps ?? new Dictionary<string, double>())
            .Where(a => a.Value >= 60).OrderByDescending(a => a.Value).ThenBy(a => a.Key, StringComparer.OrdinalIgnoreCase)
            .Select(a => KeyValuePair.Create(a.Key, (int)(a.Value / 60))))
    }, Json);

    public static string? CleanReason(string? reason)
    {
        var text = new string((reason ?? "").Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        return text.Length == 0 ? null : text.Length > 100 ? text[..100].TrimEnd() : text;
    }

    private sealed record DecisionPayload(Guid? Id, bool? Approved, int? Minutes, string? By);

    public static Decision? ReadDecision(string payload, TimeRequest? pending, DateTimeOffset now)
    {
        if (pending is null || now >= pending.Expires ||
            JsonSerializer.Deserialize<DecisionPayload>(payload, Json) is not { Id: { } id, Approved: { } approved } decision ||
            id != pending.Id)
            return null;
        // An approval may grant a different amount than requested; without minutes it grants the request.
        var minutes = approved ? decision.Minutes ?? pending.Minutes : pending.Minutes;
        return minutes is < 1 or > MaxGrantMinutes ? null : new(id, approved, minutes, CleanReason(decision.By));
    }
}
