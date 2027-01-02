using System.Globalization;
using System.Text.Json;

namespace ScreenTime;

public sealed record Window(TimeSpan From, TimeSpan To);

public sealed record Rules(int DailyMinutes, Dictionary<DayOfWeek, Window[]> Week)
{
    public static Rules? Parse(string payload)
    {
        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("dailyMinutes", out var limit) ||
            limit.ValueKind != JsonValueKind.Number ||
            !limit.TryGetInt32(out var minutes) || minutes is < 0 or > 1440 ||
            !root.TryGetProperty("week", out var week) || week.ValueKind != JsonValueKind.Object)
            return null;

        var result = new Dictionary<DayOfWeek, Window[]>();
        foreach (var day in Enum.GetValues<DayOfWeek>())
        {
            if (!week.TryGetProperty(day.ToString().ToLowerInvariant(), out var ranges) ||
                ranges.ValueKind != JsonValueKind.Array)
                return null;
            var windows = new List<Window>();
            foreach (var range in ranges.EnumerateArray())
            {
                if (!ReadTime(range, "from", out var from) || !ReadTime(range, "to", out var to) ||
                    from < TimeSpan.Zero || to > TimeSpan.FromDays(1) || from >= to)
                    return null;
                windows.Add(new(from, to));
            }
            result.Add(day, windows.OrderBy(w => w.From).ToArray());
        }
        return new(minutes, result);
    }

    private static bool ReadTime(JsonElement range, string name, out TimeSpan time)
    {
        time = default;
        if (range.ValueKind != JsonValueKind.Object ||
            !range.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            return false;
        var text = value.GetString();
        if (text is "24:00:00" or "23:59:59.999999")
        {
            time = TimeSpan.FromDays(1);
            return true;
        }
        return TimeSpan.TryParseExact(text, [@"hh\:mm\:ss", @"hh\:mm\:ss\.FFFFFFF"],
            CultureInfo.InvariantCulture, out time);
    }

    public bool Allows(DateTime local) => Week[local.DayOfWeek]
        .Any(w => local.TimeOfDay >= w.From && local.TimeOfDay < w.To);

    // End of the allowed span containing `local`, joining back-to-back windows across midnight.
    public DateTime? AllowedUntil(DateTime local)
    {
        if (!Allows(local))
            return null;
        for (var (t, i) = (local, 0); i < 64; i++)
        {
            var window = Week[t.DayOfWeek].FirstOrDefault(w => t.TimeOfDay >= w.From && t.TimeOfDay < w.To);
            if (window is null)
                return t;
            t = t.Date + window.To;
        }
        return null;
    }

    public DateTime? NextOpening(DateTime after, TimeZoneInfo timeZone)
    {
        for (var offset = 0; offset <= 7; offset++)
        {
            var date = after.Date.AddDays(offset);
            foreach (var window in Week[date.DayOfWeek])
            {
                var start = date + window.From;
                if (IsSkipped(start, timeZone))
                {
                    var end = (date + window.To).AddTicks(-1);
                    if (IsSkipped(end, timeZone))
                        continue;
                    // Find the first reachable instant inside a window that starts in a clock gap.
                    while (end.Ticks - start.Ticks > 1)
                    {
                        var middle = start.AddTicks((end.Ticks - start.Ticks) / 2);
                        if (IsSkipped(middle, timeZone))
                            start = middle;
                        else
                            end = middle;
                    }
                    start = end;
                }
                if (start > after)
                    return start;
            }
        }
        return null;
    }

    private static bool IsSkipped(DateTime wall, TimeZoneInfo timeZone) =>
        timeZone.IsInvalidTime(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified));
}

public sealed record DayUsage(DateOnly Date, double Used = 0, double Regular = 0,
    double Extra = 0, DateTime? ManualLock = null);

public sealed record SavedUsage(string? RulesPayload, DayUsage Usage)
{
    public static (Rules? Rules, SavedUsage State) Restore(string payload)
    {
        var saved = JsonSerializer.Deserialize<SavedUsage>(payload, Messages.Json);
        if (saved?.Usage is not { Used: >= 0, Regular: >= 0, Extra: >= 0 and <= 86400 } ||
            saved.Usage.Regular > saved.Usage.Used)
            throw new JsonException("Invalid stored usage.");
        var rules = saved.RulesPayload is null ? null : Rules.Parse(saved.RulesPayload) ??
            throw new JsonException("Invalid stored rules.");
        return (rules, saved);
    }
}

public readonly record struct UsageSample(DateTime Wall, double AwakeSeconds, int Transition, uint? Session)
{
    public double Since(UsageSample previous)
    {
        var seconds = AwakeSeconds - previous.AwakeSeconds;
        if (Session is null || Session != previous.Session || Transition != previous.Transition ||
            seconds is <= 0 or > 2)
            return 0;
        if (Wall.Date == previous.Wall.Date)
            return seconds;
        return Wall.Date == previous.Wall.Date.AddDays(1) ? Math.Min(seconds, Wall.TimeOfDay.TotalSeconds) : 0;
    }
}

public sealed class Policy(Rules? rules, DayUsage usage, TimeZoneInfo? timeZone = null)
{
    private readonly TimeZoneInfo scheduleZone = timeZone ?? TimeZoneInfo.Local;
    public Rules? Rules { get; set; } = rules;
    public DayUsage Usage { get; private set; } = usage;

    public void Advance(DateTime local)
    {
        var date = DateOnly.FromDateTime(local);
        if (Usage.Date != date)
            Usage = new(date, ManualLock: Usage.ManualLock);

        if (Usage.ManualLock is { } locked && Rules?.NextOpening(locked, scheduleZone) is { } opening &&
            local >= opening)
            Usage = Usage with { ManualLock = null };
    }

    public double Remaining => Rules is null ? 0 :
        Math.Max(0, Rules.DailyMinutes * 60 - Usage.Regular) + Usage.Extra;

    public bool DailyUnlimited => Rules is null || Rules.DailyMinutes >= 1440;

    // Seconds until the screen locks (limit or end of allowed hours, plus extra time); null if no lock is coming.
    public double? SecondsLeft(DateTime local)
    {
        if (Rules is null)
            return null;
        if (ShouldLock(local))
            return 0;
        var window = Rules.Allows(local) ? (Rules.AllowedUntil(local) - local)?.TotalSeconds ?? double.PositiveInfinity : 0;
        var budget = DailyUnlimited ? double.PositiveInfinity : Math.Max(0, Rules.DailyMinutes * 60 - Usage.Regular);
        var regular = Math.Min(window, budget);
        return double.IsPositiveInfinity(regular) ? null : regular + Usage.Extra;
    }

    public bool ShouldLock(DateTime local) => Rules is not null &&
        (Usage.ManualLock is not null || (Usage.Extra <= 0 &&
            (!Rules.Allows(local) || Usage.Regular >= Rules.DailyMinutes * 60)));

    public void RecordUsage(UsageSample previous, UsageSample current)
    {
        Advance(current.Wall);
        var start = previous.Wall.Date == current.Wall.Date ? previous.Wall : current.Wall.Date;
        Count(start, current.Since(previous));
    }

    public void Count(DateTime local, double seconds)
    {
        if (seconds <= 0 || Rules is null || Usage.ManualLock is not null)
            return;
        var regular = Rules.Allows(local) ?
            Math.Clamp(Rules.DailyMinutes * 60 - Usage.Regular, 0, seconds) : 0;
        var extra = Math.Min(Usage.Extra, seconds - regular);
        Usage = Usage with { Used = Usage.Used + regular + extra,
            Regular = Usage.Regular + regular, Extra = Usage.Extra - extra };
    }

    public void Lock(DateTime local) => Usage = Usage with { ManualLock = local, Extra = 0 };

    public void Grant(int minutes) => Usage = Usage with
    {
        Extra = Math.Min(86400, Usage.Extra + minutes * 60),
        ManualLock = null
    };

    public DateTime? NextUnlock(DateTime local)
    {
        if (Rules is not { DailyMinutes: > 0 } rules)
            return null;
        var candidate = Usage.ManualLock is { } locked ? rules.NextOpening(locked, scheduleZone) : null;
        if (Usage.ManualLock is not null && candidate is null)
            return null;
        var earliest = Usage.Regular >= rules.DailyMinutes * 60 ? local.Date.AddDays(1) : local;
        if (candidate > earliest)
            earliest = candidate.Value;
        return rules.Allows(earliest) ? earliest : rules.NextOpening(earliest, scheduleZone);
    }
}
