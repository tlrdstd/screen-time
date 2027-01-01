using System.Text.Json;

namespace ScreenTime;

public sealed record TimeRequest(Guid Id, string Child, int Minutes, DateTimeOffset Requested, DateTimeOffset Expires)
{
    public static TimeRequest Create(string child, int minutes, DateTimeOffset now) =>
        new(Guid.NewGuid(), child, minutes, now, now.AddHours(1));
}
public sealed record Decision(Guid Id, bool Approved);
public sealed record ScreenStatus(string Child, string Reason, DateTime? NextUnlock,
    string RequestStatus, bool CanRequest, int RequestAcknowledgements);
public sealed record HelperMessage(bool Ready = false, int Minutes = 0);

public static class Messages
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static bool IsRequestMinutes(int minutes) => minutes is 15 or 30 or 60;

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
        return new(requestId, approved.GetBoolean());
    }
}
