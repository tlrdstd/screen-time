using System.Text.Json;
using ScreenTime;

const string payload = """
    {"dailyMinutes":{"monday":1,"tuesday":1,"wednesday":1,"thursday":1,"friday":1,"saturday":1,"sunday":1},"week":{
      "monday":[{"from":"08:00:00","to":"09:00:00"},{"from":"15:00:00","to":"17:00:00"},
                {"from":"23:00:00","to":"23:59:59.999999"}],
      "tuesday":[{"from":"00:00:00","to":"23:59:59.999999"}],
      "wednesday":[],"thursday":[],"friday":[],"saturday":[],"sunday":[]}}
    """;
var monday = new DateTime(2026, 12, 28, 8, 0, 0);
var tuesday = monday.Date.AddDays(1);
var rules = Rules.Parse(payload)!;
Dictionary<DayOfWeek, int> Every(int minutes) => Enum.GetValues<DayOfWeek>().ToDictionary(d => d, _ => minutes);
Policy Start() => new(rules, new(DateOnly.FromDateTime(monday)));

var tests = new (string Name, Action Run)[]
{
    ("Home Assistant schedule boundaries", () =>
    {
        Check(!rules.Allows(monday.AddTicks(-1)), "Before opening");
        Check(rules.Allows(monday), "Inclusive opening");
        Check(rules.Allows(monday.AddHours(1).AddTicks(-1)), "Immediately before close");
        Check(!rules.Allows(monday.AddHours(1)), "Exclusive close");
        Check(Rules.Parse(payload.Replace("\"sunday\":[]", "\"sunday\":null")) is null, "Reject incomplete week");
    }),
    ("Home Assistant's split overnight window stays open at midnight", () =>
    {
        var overnight = Rules.Parse(payload.Replace(
            "\"tuesday\":[{\"from\":\"00:00:00\",\"to\":\"23:59:59.999999\"}]",
            "\"tuesday\":[{\"from\":\"00:00:00\",\"to\":\"01:00:00\"}]"))!;
        Check(!overnight.Allows(tuesday.AddHours(-1).AddTicks(-1)), "Before overnight start");
        Check(overnight.Allows(tuesday.AddHours(-1)), "At overnight start");
        Check(overnight.Allows(tuesday.AddTicks(-1)), "Home Assistant end-of-day sentinel");
        Check(overnight.Allows(tuesday), "Second half starts exactly at midnight");
        Check(!overnight.Allows(tuesday.AddHours(1)), "At overnight end");
    }),
    ("Exhaustion and cached rules survive an offline restart", () =>
    {
        var policy = Start();
        policy.Count(monday, 59.75);
        Check(!policy.ShouldLock(monday) && policy.Remaining == 0.25, "Not locked early");
        policy.Count(monday.AddSeconds(60), 0.25);
        var wire = JsonSerializer.Serialize(new SavedUsage(payload, policy.Usage), Messages.Json);
        var (cached, restored) = SavedUsage.Restore(wire);
        policy = new(cached, restored.Usage);
        Check(policy.ShouldLock(monday) && policy.Usage.Used == 60, "Exhaustion survives offline restart");
        Check(policy.NextUnlock(monday) == tuesday, "Another block today does not reset time");
        Check(cached?.DailyMinutes.SequenceEqual(Every(1)) == true && !cached.Allows(monday.AddHours(1)) &&
            cached.Allows(monday.AddHours(7)), "Cached schedule survives without the broker");
    }),
    ("Each weekday has its own limit", () =>
    {
        string Limits(int tuesdayMinutes) => payload
            .Replace("\"tuesday\":1,", $"\"tuesday\":{tuesdayMinutes},").Replace("\"sunday\":1}", "\"sunday\":1440}");
        var weekly = new Policy(Rules.Parse(Limits(2)), new(DateOnly.FromDateTime(monday)));
        weekly.Count(monday, 60);
        Check(weekly.ShouldLock(monday) && weekly.NextUnlock(monday) == tuesday, "Monday's limit");
        weekly.Advance(tuesday);
        Check(!weekly.ShouldLock(tuesday) && weekly.Remaining == 120 && !weekly.DailyUnlimited,
            "Midnight starts the next day's limit");
        weekly.Advance(monday.AddDays(6));
        Check(weekly.DailyUnlimited, "1440 means unlimited on that day");

        var skipped = new Policy(Rules.Parse(Limits(0).Replace("\"wednesday\":[]",
            "\"wednesday\":[{\"from\":\"10:00:00\",\"to\":\"11:00:00\"}]")), new(DateOnly.FromDateTime(monday)));
        skipped.Count(monday, 60);
        Check(skipped.NextUnlock(monday) == tuesday.AddDays(1).AddHours(10), "A day without minutes stays locked");
        Check(Rules.Parse(Limits(1441)) is null && Rules.Parse(Limits(1).Replace(",\"sunday\":1440", "")) is null,
            "Reject out-of-range or missing days");
    }),
    ("An active session starts a fresh allowance at local midnight", () =>
    {
        var policy = Start();
        var before = new UsageSample(tuesday.AddMilliseconds(-250), 100, 1);
        policy.Grant(15);
        policy.Count(before.Wall, 60.5);
        Check(policy.Usage.Used == 60.5 && policy.Usage.Extra == 899.5, "Previous day's state");
        policy.RecordUsage(before, new(tuesday, 100.25, 1));
        Check(policy.Usage == new DayUsage(DateOnly.FromDateTime(tuesday)) &&
            !policy.ShouldLock(tuesday), "Exactly midnight resets usage and expires the unused grant");

        var straddling = Start();
        straddling.Count(before.Wall, 60);
        straddling.RecordUsage(before, new(tuesday.AddMilliseconds(250), 100.5, 1));
        Check(straddling.Usage.Used == 0.25 && straddling.Usage.Regular == 0.25,
            "The portion after midnight counts on the new day only");
    }),
    ("Lock now ends the day's screen time", () =>
    {
        var policy = Start();
        policy.Count(monday, 30);
        policy.Grant(30);
        policy.Lock();
        Check(policy.ShouldLock(monday.AddMinutes(1)) && policy.Remaining == 0, "Lock ends regular and extra time");
        Check(policy.NextUnlock(monday.AddMinutes(1)) == tuesday, "Later openings today stay locked");
        policy.Grant(20);
        Check(!policy.ShouldLock(monday.AddMinutes(1)) && policy.Remaining == 20 * 60,
            "A grant after Lock now gives exactly its minutes");
        policy.Count(monday.AddMinutes(1), 20 * 60);
        Check(policy.ShouldLock(monday.AddMinutes(21)), "Locked again when the grant runs out");
        policy.Advance(tuesday);
        Check(!policy.ShouldLock(tuesday) && policy.Remaining == 60, "The next day starts fresh");
    }),
    ("A new grant clears Lock now and is spent outside allowed hours", () =>
    {
        var policy = Start();
        var afterHours = monday.AddHours(10);
        policy.Lock();
        policy.Grant(15);
        Check(!policy.ShouldLock(afterHours), "Grant clears lock immediately");
        policy.Count(afterHours, 899.75);
        Check(policy.Usage.Extra == 0.25 && policy.Usage.Regular == 0, "Only the grant is spent outside hours");
        policy.Count(afterHours, 0.25);
        Check(policy.ShouldLock(afterHours), "Outside hours lock again as soon as the grant runs out");
    }),
    ("Sleep/resume resets the baseline; only new unlocked intervals count", () =>
    {
        var sample = new UsageSample(monday, 100, 1);
        var resumed = new UsageSample(monday.AddHours(3), 100 + 3 * 3600, 1);
        var policy = Start();
        policy.Grant(15);
        policy.RecordUsage(sample, resumed);
        Check(policy.Usage.Used == 0, "Discard the interval across suspend/resume");
        policy.RecordUsage(resumed, resumed with { Wall = resumed.Wall.AddMilliseconds(250), Clock = resumed.Clock + 0.25 });
        Check(policy.Usage.Used == 0.25, "Count from the new monotonic baseline only");
    }),
    ("An inactive or different console does not accrue time", () =>
    {
        var sample = new UsageSample(monday, 100, 1);
        Check(new UsageSample(monday.AddSeconds(0.25), 100.25, 1).Since(sample) == 0.25,
            "Same unlocked console interval");
        Check(new UsageSample(monday.AddSeconds(0.25), 100.25, null).Since(sample) == 0,
            "Ineligible or locked console");
        Check(new UsageSample(monday.AddSeconds(0.25), 100.25, 2).Since(sample) == 0, "User switch");
    }),
    ("Per-app time is exactly the counted time", () =>
    {
        var policy = Start();
        var sample = new UsageSample(monday, 100, 1);
        policy.RecordUsage(sample, new(monday.AddSeconds(0.25), 100.25, 1), "msedge");
        policy.RecordUsage(sample, new(monday.AddSeconds(0.25), 100.25, null), "msedge");
        policy.Count(monday, 10, null);
        policy.Count(monday, 120, "game");
        Check(policy.Usage.Apps is { Count: 2 } apps && apps["msedge"] == 0.25 && apps["game"] == 49.75 &&
            policy.Usage.Used == 60, "Only counted seconds, capped by the limit, with unknown apps unattributed");
        policy.Count(monday.AddHours(2), 30, "game");
        Check(policy.Usage.Apps!["game"] == 49.75, "Nothing outside allowed hours without extra time");
        policy.Grant(1);
        policy.Count(monday.AddHours(2), 30, "game");
        Check(policy.Usage.Apps!["game"] == 79.75, "Extra time counts");
        policy.Advance(tuesday);
        Check(policy.Usage.Apps is null, "Resets at midnight");
    }),
    ("Saved state without app usage still restores", () =>
    {
        var (_, old) = SavedUsage.Restore("""{"rulesPayload":null,"usage":{"date":"2026-12-28","used":30,"regular":30}}""");
        Check(old.Usage is { Used: 30, Apps: null }, "Old state");
        var policy = Start();
        policy.Count(monday, 30, "msedge");
        var (_, round) = SavedUsage.Restore(JsonSerializer.Serialize(new SavedUsage(payload, policy.Usage), Messages.Json));
        Check(round.Usage.Apps?["msedge"] == 30, "Apps survive a restart");
    }),
    ("App summary lists whole minutes, largest first", () =>
    {
        var apps = System.Collections.Immutable.ImmutableDictionary<string, double>.Empty
            .Add("msedge", 61).Add("Minecraft", 185).Add("notepad", 59);
        Check(Messages.AppUsage(apps) == """{"apps":{"Minecraft":3,"msedge":1}}""", Messages.AppUsage(apps));
        Check(Messages.AppUsage(null) == """{"apps":{}}""", "No apps");
        var close = System.Collections.Immutable.ImmutableDictionary<string, double>.Empty.Add("a", 60).Add("b", 119);
        Check(Messages.AppUsage(close) == """{"apps":{"b":1,"a":1}}""", "Ranked by seconds before rounding");
    }),
    ("Releases are newer only with complete verified downloads", () =>
    {
        var release = AppRelease.Parse("""
            {"tag_name":"v1.2.10","html_url":"https://example.com/r","assets":[
             {"name":"screen-time-win-x64.zip","browser_download_url":"https://example.com/z"},
             {"name":"screen-time-win-x64.zip.sha256","browser_download_url":"https://example.com/h"}]}
            """);
        Check(release is { Version: "1.2.10", ZipUrl: "https://example.com/z", HashUrl: "https://example.com/h" }, "Complete release");
        Check(AppRelease.IsNewer("1.2.10", "1.2.9") && !AppRelease.IsNewer("1.2.9", "1.2.10"), "Numeric, no downgrade");
        Check(!AppRelease.IsNewer("v1.3.0-beta", "1.2.10"), "Reject non-release tags");
        Check(AppRelease.Parse("""{"tag_name":"v1.3.0","html_url":"https://example.com","assets":[]}""") is null, "Require files");
        Check(AppRelease.ParseHash($"{new string('A', 64)}  x.zip") == new string('a', 64) && AppRelease.ParseHash("bad") is null, "Checksum");
    }),
    ("Time left joins allowed windows and counts extra time", () =>
    {
        Check(rules.AllowedUntil(monday.AddMinutes(30)) == monday.AddHours(1), "Window end");
        Check(rules.AllowedUntil(monday.Date.AddHours(23.5)) == tuesday.AddDays(1), "Joined across midnight");
        Check(rules.AllowedUntil(monday.AddHours(2)) is null, "Outside allowed hours");
        var policy = Start();
        Check(policy.SecondsLeft(monday) == 60, "Daily limit first");
        var unlimited = new Policy(rules with { DailyMinutes = Every(1440) }, new(DateOnly.FromDateTime(monday)));
        Check(unlimited.DailyUnlimited && unlimited.SecondsLeft(monday.AddMinutes(30)) == 1800, "Schedule end first");
        var always = new Policy(new(Every(1440), Enum.GetValues<DayOfWeek>().ToDictionary(d => d,
            _ => new[] { new Window(TimeSpan.Zero, TimeSpan.FromDays(1)) })), new(DateOnly.FromDateTime(monday)));
        Check(always.SecondsLeft(monday) is null, "No upcoming lock");
        policy.Grant(15);
        Check(policy.SecondsLeft(monday.AddHours(2)) == 900, "Extra time outside allowed hours");
        policy.Lock();
        Check(policy.SecondsLeft(monday) == 0, "Locked");
    }),
    ("Forecast sees a zero-limit day at midnight", () =>
    {
        var limits = Every(1440);
        limits[DayOfWeek.Tuesday] = 0;
        var policy = new Policy(rules with { DailyMinutes = limits }, new(DateOnly.FromDateTime(monday)));
        Check(policy.SecondsLeft(tuesday.AddMinutes(-5)) == 300, "Tuesday locks at midnight");
    }),
    ("Forecast uses the new day's fresh allowance", () =>
    {
        var limits = Every(20);
        limits[DayOfWeek.Monday] = 5;
        var policy = new Policy(rules with { DailyMinutes = limits }, new(DateOnly.FromDateTime(monday)));
        Check(policy.SecondsLeft(tuesday.AddMinutes(-5)) == 1500, "Five minutes today plus twenty tomorrow");
    }),
    ("Forecast does not carry extra time past midnight", () =>
    {
        var policy = Start();
        policy.Grant(15);
        Check(policy.SecondsLeft(tuesday.AddMinutes(-5)) == 360, "Five minutes to midnight plus Tuesday's one minute");
    }),
    ("Tray tooltip and durations", () =>
    {
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        var status = new TrayStatus("Example Child", 80, 38, 38, monday.Date.AddHours(20), false, new(), true);
        Check(status.Tooltip == "38 min left today \u00b7 allowed until 8:00 PM", status.Tooltip);
        Check((status with { DailyLeftMinutes = null }).Tooltip == "Unlimited until 8:00 PM", "Unlimited");
        Check((status with { DailyLeftMinutes = null, AllowedUntil = null }).Tooltip == "No limit today", "No limit");
        Check(TrayStatus.Duration(80) == "1 h 20 min" && TrayStatus.Duration(120) == "2 h", "Durations");
    }),
    ("Tray countdown shows at 15 and 2 minutes, even while waiting", () =>
    {
        var status = new TrayStatus("Example Child", 20, 30, 901, null, false, new(), true);
        var start = status with { LeftSeconds = 900 };
        var beforeReminder = status with { LeftSeconds = 121 };
        var reminder = status with { LeftSeconds = 120, Request = new(15), CanRequest = false };
        Check(status.CountdownStage == 0 && start.CountdownStage == 1, "15-minute threshold");
        Check(beforeReminder.CountdownStage == 1 && reminder.CountdownStage == 2, "2-minute threshold while pending");
        Check((reminder with { DailyLeftMinutes = null }).CountdownStage == 0, "Not on unlimited days");
        Check((reminder with { LeftSeconds = 0 }).CountdownStage == 0 &&
            (reminder with { Locked = true }).CountdownStage == 0, "Not at zero or when locked");
        Check(start.Countdown == "15:00" && (start with { LeftSeconds = 899 }).Countdown == "14:59" &&
            reminder.Countdown == "2:00" && (status with { LeftSeconds = 3723 }).Countdown == "1:02:03",
            "Live clock format");
    }),
    ("Request status ignores results from before a view appeared", () =>
    {
        var at = new DateTimeOffset(monday, TimeSpan.Zero);
        var denied = new RequestState(Result: new(RequestOutcome.Denied, 30, at));
        Check(denied.ResultSince(at.AddSeconds(-1)) == denied.Result, "Result after the view appeared");
        Check(denied.ResultSince(at) == denied.Result, "Result at the moment the view appeared");
        Check(denied.ResultSince(at.AddSeconds(1)) is null, "Stale result hidden from a newer view");
    }),
    ("Lock screen shows the next local unlock", () =>
    {
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        var next = monday.Date.AddHours(7);
        var screen = new ScreenStatus(next, new(), true);
        Check(screen.Unlock(next.AddHours(-1)) == "Unlocks at 7:00 AM", "Same day");
        Check(screen.Unlock(next.Date.AddMinutes(-1)) == "Unlocks at 7:00 AM tomorrow", "Tomorrow across midnight");
        Check(screen.Unlock(next.AddDays(-2)) == "Unlocks at 7:00 AM on Monday", "Later weekday");
        Check((screen with { NextUnlock = null }).Unlock(monday) == "No unlock scheduled", "No opening");
        Check(screen.Unlock(next) == "Unlocking soon", "Opening is due");
    }),
    ("Decisions must match an unexpired outstanding request", () =>
    {
        var now = new DateTimeOffset(monday, TimeSpan.Zero);
        var pending = TimeRequest.Create("Child", 30, now);
        var wire = JsonSerializer.Serialize(new Decision(pending.Id, true, 30), Messages.Json);
        Check(pending.Requested == now && pending.Expires == now.AddHours(1), "Request timestamps span 60 minutes");
        Check(Messages.ReadDecision(wire, pending, now) is { Approved: true }, "Matched approval");
        Check(Messages.ReadDecision(wire, pending, now.AddMinutes(59)) is { Approved: true }, "Late approval");
        Check(Messages.ReadDecision(wire, null, now) is null, "Duplicate after consumption");
        Check(Messages.ReadDecision(wire, pending, pending.Expires) is null, "Expired approval");
        Check(Messages.ReadDecision(wire, pending with { Id = Guid.NewGuid() }, now) is null, "Wrong request");
        Check(Rejected(() => Messages.ReadDecision(wire.Replace("true", "\"true\""), pending, now)), "Non-boolean");
    }),
    ("Approvals may grant a different amount and reasons are optional", () =>
    {
        var now = new DateTimeOffset(monday, TimeSpan.Zero);
        var pending = TimeRequest.Create("Child", 60, now, "  Zoom\ncall  ");
        var id = pending.Id;
        Check(pending.Reason == "Zoom call" && TimeRequest.Create("Child", 60, now, " ").Reason is null, "Reason trimmed");
        Check(TimeRequest.Create("Child", 60, now, new string('x', 150)).Reason!.Length == 100, "Reason capped");
        Check(JsonSerializer.Serialize(pending, Messages.Json).Contains("\"reason\":\"Zoom call\""), "Reason published");
        Check(Messages.ReadDecision($$"""{"id":"{{id}}","approved":true}""", pending, now) is null,
            "Approval without minutes is rejected");
        Check(Messages.ReadDecision($$"""{"id":"{{id}}","approved":true,"minutes":30}""", pending, now) is { Minutes: 30 },
            "Partial approval");
        Check(Messages.ReadDecision($$"""{"id":"{{id}}","approved":true,"minutes":0}""", pending, now) is null &&
            Rejected(() => Messages.ReadDecision($$"""{"id":"{{id}}","approved":true,"minutes":1.5}""", pending, now)) &&
            Messages.ReadDecision($$"""{"id":"{{id}}","approved":true,"minutes":121}""", pending, now) is null,
            "Invalid minutes");
        Check(Messages.ReadDecision($$"""{"id":"{{id}}","approved":false}""", pending, now) is { Approved: false }, "Deny");
        var approved = RequestEvent.For("approved", pending, now, 30);
        Check(approved is { Minutes: 30, RequestedMinutes: 60, Reason: "Zoom call" }, "Approval event");
        var decided = JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(RequestEvent.For("denied", pending, now,
            by: Messages.ReadDecision($$"""{"id":"{{id}}","approved":false,"by":" Example Parent "}""", pending, now)!.By), Messages.Json));
        Check(decided.GetProperty("by").GetString() == "Example Parent", "The acting parent reaches the outcome event");
    })
};

var failed = 0;
foreach (var (name, run) in tests)
{
    try
    {
        run();
        Console.WriteLine($"PASS: {name}");
    }
    catch (Exception e)
    {
        failed++;
        Console.Error.WriteLine($"FAIL: {name}: {e.Message}");
    }
}
Console.WriteLine($"{tests.Length - failed} passed, {failed} failed");
return failed == 0 ? 0 : 1;

static bool Rejected(Func<object?> read)
{
    try { return read() is null; }
    catch (JsonException) { return true; }
}

static void Check(bool condition, string description)
{
    if (!condition)
        throw new InvalidOperationException(description);
}
