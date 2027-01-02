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
public sealed record ScreenStatus(string Child, string Reason, DateTime? NextUnlock,
    string RequestStatus, bool CanRequest, int RequestAcknowledgements);
public sealed record HelperMessage(bool Ready = false, int Minutes = 0);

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
