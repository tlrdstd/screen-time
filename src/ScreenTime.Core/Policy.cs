using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;

namespace ScreenTime;

public sealed record Window(TimeSpan From, TimeSpan To);

// DailyMinutes and Week are keyed by every day of the week; 1440 minutes means unlimited.
public sealed record Rules(Dictionary<DayOfWeek, int> DailyMinutes, Dictionary<DayOfWeek, Window[]> Week)
{
    private sealed record Payload(JsonElement DailyMinutes, Dictionary<string, Range?[]?>? Week);
    private sealed record Range(string? From, string? To);

    public static Rules? Parse(string payload)
    {
        if (JsonSerializer.Deserialize<Payload>(payload, Messages.Json) is not { Week: { } week } parsed)
            return null;
        var limits = parsed.DailyMinutes.ValueKind switch
        {
            JsonValueKind.Object => parsed.DailyMinutes.Deserialize<Dictionary<string, int>>(Messages.Json),
            // One-time upgrade step: rules cached before per-weekday limits hold one number for every day.
            // Remove in the next cleanup.
            JsonValueKind.Number when parsed.DailyMinutes.TryGetInt32(out var all) =>
                week.Keys.ToDictionary(day => day, _ => all),
            _ => null,
        };
        var minutes = new Dictionary<DayOfWeek, int>();
        var result = new Dictionary<DayOfWeek, Window[]>();
        foreach (var day in Enum.GetValues<DayOfWeek>())
        {
            var name = day.ToString().ToLowerInvariant();
            if (!week.TryGetValue(name, out var ranges) || ranges is null ||
                limits is null || !limits.TryGetValue(name, out var limit) || limit is < 0 or > 1440)
                return null;
            minutes.Add(day, limit);
            var windows = new List<Window>();
            foreach (var range in ranges)
            {
                if (ReadTime(range?.From) is not { } from || ReadTime(range?.To) is not { } to || from >= to)
                    return null;
                windows.Add(new(from, to));
            }
            result.Add(day, windows.OrderBy(w => w.From).ToArray());
        }
        return new(minutes, result);
    }

    // Home Assistant marks the end of the day as 24:00:00 or 23:59:59.999999.
    private static TimeSpan? ReadTime(string? text) =>
        text is "24:00:00" or "23:59:59.999999" ? TimeSpan.FromDays(1) :
        TimeSpan.TryParseExact(text, [@"hh\:mm\:ss", @"hh\:mm\:ss\.FFFFFFF"], CultureInfo.InvariantCulture, out var time) ?
            time : null;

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

    public DateTime? NextOpening(DateTime after)
    {
        for (var offset = 0; offset <= 7; offset++)
        {
            var date = after.Date.AddDays(offset);
            foreach (var window in Week[date.DayOfWeek])
            {
                if (date + window.From > after)
                    return date + window.From;
            }
        }
        return null;
    }
}

// Ended means Lock now ended the day's regular time; only later grants unlock until midnight.
// Apps holds the counted seconds per foreground executable; time with no known app is left out.
public sealed record DayUsage(DateOnly Date, double Used = 0, double Regular = 0,
    double Extra = 0, bool Ended = false, ImmutableDictionary<string, double>? Apps = null);

public sealed record SavedUsage(string? RulesPayload, DayUsage Usage)
{
    public static (Rules? Rules, SavedUsage State) Restore(string payload)
    {
        var saved = JsonSerializer.Deserialize<SavedUsage>(payload, Messages.Json)!;
        var rules = saved.RulesPayload is null ? null : Rules.Parse(saved.RulesPayload) ??
            throw new JsonException("Invalid stored rules.");
        return (rules, saved);
    }
}

// Clock is monotonic seconds; a gap over 2 seconds (sleep, a stalled service) is not counted.
public readonly record struct UsageSample(DateTime Wall, double Clock, uint? Session)
{
    public double Since(UsageSample previous)
    {
        var seconds = Clock - previous.Clock;
        if (Session is null || Session != previous.Session || seconds is <= 0 or > 2)
            return 0;
        if (Wall.Date == previous.Wall.Date)
            return seconds;
        return Wall.Date == previous.Wall.Date.AddDays(1) ? Math.Min(seconds, Wall.TimeOfDay.TotalSeconds) : 0;
    }
}

public sealed class Policy(Rules? rules, DayUsage usage)
{
    public Rules? Rules { get; set; } = rules;
    public DayUsage Usage { get; private set; } = usage;

    public void Advance(DateTime local)
    {
        var date = DateOnly.FromDateTime(local);
        if (Usage.Date != date)
            Usage = new(date);
    }

    private int Limit => Rules?.DailyMinutes[Usage.Date.DayOfWeek] ?? 0;

    private double RegularLeft => Rules is null || Usage.Ended ? 0 : Math.Max(0, Limit * 60 - Usage.Regular);

    public double Remaining => Rules is null ? 0 :
        RegularLeft + Usage.Extra;

    public bool DailyUnlimited => Rules is null || (Limit >= 1440 && !Usage.Ended);

    // Seconds until the screen locks (limit or end of allowed hours, plus extra time); null if no lock is coming.
    public double? SecondsLeft(DateTime local)
    {
        if (Rules is not { } rules)
            return null;
        if (ShouldLock(local))
            return 0;

        double ScheduledSeconds(DateTime at) => rules.Allows(at)
            ? (rules.AllowedUntil(at) - at)?.TotalSeconds ?? double.PositiveInfinity : 0;

        var budget = DailyUnlimited ? double.PositiveInfinity : RegularLeft;
        var seconds = Math.Min(ScheduledSeconds(local), budget) + Usage.Extra;
        var midnight = local.Date.AddDays(1);
        var untilMidnight = (midnight - local).TotalSeconds;
        if (seconds >= untilMidnight)
        {
            var nextLimit = rules.DailyMinutes[midnight.DayOfWeek];
            var nextBudget = nextLimit == 1440 ? double.PositiveInfinity : nextLimit * 60;
            seconds = untilMidnight + Math.Min(ScheduledSeconds(midnight), nextBudget);
        }
        return double.IsPositiveInfinity(seconds) ? null : seconds;
    }

    public bool ShouldLock(DateTime local) => Rules is not null &&
        Usage.Extra <= 0 && (!Rules.Allows(local) || RegularLeft <= 0);

    public void RecordUsage(UsageSample previous, UsageSample current, string? app = null)
    {
        Advance(current.Wall);
        var start = previous.Wall.Date == current.Wall.Date ? previous.Wall : current.Wall.Date;
        Count(start, current.Since(previous), app);
    }

    public void Count(DateTime local, double seconds, string? app = null)
    {
        if (seconds <= 0 || Rules is null)
            return;
        var regular = Rules.Allows(local) ? Math.Min(RegularLeft, seconds) : 0;
        var extra = Math.Min(Usage.Extra, seconds - regular);
        var counted = regular + extra;
        if (counted <= 0)
            return;
        var apps = Usage.Apps ?? ImmutableDictionary<string, double>.Empty;
        Usage = Usage with { Used = Usage.Used + counted,
            Regular = Usage.Regular + regular, Extra = Usage.Extra - extra,
            Apps = app is null ? Usage.Apps : apps.SetItem(app, apps.GetValueOrDefault(app) + counted) };
    }

    public void Lock() => Usage = Usage with { Ended = true, Extra = 0 };

    public void Grant(int minutes) => Usage = Usage with
    {
        Extra = Math.Min(86400, Usage.Extra + minutes * 60)
    };

    // The first allowed moment on a day with minutes left: today, or a later day with a limit above zero.
    public DateTime? NextUnlock(DateTime local)
    {
        if (Rules is not { } rules)
            return null;
        for (var offset = RegularLeft > 0 ? 0 : 1; offset <= 7; offset++)
        {
            var date = local.Date.AddDays(offset);
            var start = offset == 0 ? local : date;
            var open = rules.Allows(start) ? start : rules.NextOpening(start);
            if (rules.DailyMinutes[date.DayOfWeek] > 0 && open?.Date == date)
                return open;
        }
        return null;
    }
}
