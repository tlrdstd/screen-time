using System.Text.Json;
using ScreenTime;

const string payload = """
    {"dailyMinutes":1,"week":{
      "monday":[{"from":"08:00:00","to":"09:00:00"},{"from":"15:00:00","to":"17:00:00"},
                {"from":"23:00:00","to":"23:59:59.999999"}],
      "tuesday":[{"from":"00:00:00","to":"23:59:59.999999"}],
      "wednesday":[],"thursday":[],"friday":[],"saturday":[],"sunday":[]}}
    """;
var monday = new DateTime(2026, 12, 28, 8, 0, 0);
var tuesday = monday.Date.AddDays(1);
var rules = Rules.Parse(payload)!;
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
        Check(cached is { DailyMinutes: 1 } && !cached.Allows(monday.AddHours(1)) &&
            cached.Allows(monday.AddHours(7)), "Cached schedule survives without the broker");
    }),
    ("An active session starts a fresh allowance at local midnight", () =>
    {
        var policy = Start();
        var before = new UsageSample(tuesday.AddMilliseconds(-250), 100, 2, 1);
        policy.Grant(15);
        policy.Count(before.Wall, 60.5);
        Check(policy.Usage.Used == 60.5 && policy.Usage.Extra == 899.5, "Previous day's state");
        policy.RecordUsage(before, new(tuesday, 100.25, 2, 1));
        Check(policy.Usage == new DayUsage(DateOnly.FromDateTime(tuesday)) &&
            !policy.ShouldLock(tuesday), "Exactly midnight resets usage and expires the unused grant");

        var straddling = Start();
        straddling.Count(before.Wall, 60);
        straddling.RecordUsage(before, new(tuesday.AddMilliseconds(250), 100.5, 2, 1));
        Check(straddling.Usage.Used == 0.25 && straddling.Usage.Regular == 0.25,
            "The portion after midnight counts on the new day only");
    }),
    ("Manual lock overrides extra time until the next opening", () =>
    {
        var policy = Start();
        policy.Grant(30);
        policy.Lock(monday.AddMinutes(1));
        Check(policy.ShouldLock(monday.AddMinutes(2)) && policy.Usage.Extra == 0, "Lock supersedes prior grant");
        var nextBlock = monday.AddHours(7);
        Check(policy.NextUnlock(monday.AddMinutes(2)) == nextBlock, "Next configured opening");
        policy.Advance(nextBlock.AddTicks(-1));
        Check(policy.ShouldLock(nextBlock.AddTicks(-1)), "Still locked just before opening");
        policy.Advance(nextBlock);
        Check(!policy.ShouldLock(nextBlock), "Manual lock expires at opening");
    }),
    ("A new grant clears manual lock and is spent outside allowed hours", () =>
    {
        var policy = Start();
        var afterHours = monday.AddHours(10);
        policy.Lock(afterHours);
        policy.Grant(15);
        Check(policy.Usage.ManualLock is null && !policy.ShouldLock(afterHours), "Grant clears lock immediately");
        policy.Count(afterHours, 899.75);
        Check(policy.Usage.Extra == 0.25 && policy.Usage.Regular == 0, "Only the grant is spent outside hours");
        policy.Count(afterHours, 0.25);
        Check(policy.ShouldLock(afterHours), "Outside hours lock again as soon as the grant runs out");
    }),
    ("Sleep/resume resets the baseline; only new unlocked intervals count", () =>
    {
        var sample = new UsageSample(monday, 100, 2, 1);
        var resumed = new UsageSample(monday.AddHours(3), 100.5, 4, 1);
        var policy = Start();
        policy.Grant(15);
        policy.RecordUsage(sample, resumed);
        Check(policy.Usage.Used == 0, "Discard the interval across suspend/resume");
        policy.RecordUsage(resumed, resumed with { Wall = resumed.Wall.AddMilliseconds(250), AwakeSeconds = 100.75 });
        Check(policy.Usage.Used == 0.25, "Count from the new monotonic baseline only");
    }),
    ("An inactive or different console does not accrue time", () =>
    {
        var sample = new UsageSample(monday, 100, 2, 1);
        Check(new UsageSample(monday.AddSeconds(0.25), 100.25, 2, 1).Since(sample) == 0.25,
            "Same unlocked console interval");
        Check(new UsageSample(monday.AddSeconds(0.25), 100.25, 2, null).Since(sample) == 0,
            "Ineligible or locked console");
        Check(new UsageSample(monday.AddSeconds(0.25), 100.25, 2, 2).Since(sample) == 0, "User switch");
    }),
    ("Spring-forward skips nonexistent openings and clips a window that survives the jump", () =>
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var before = new DateTime(2026, 3, 8, 1, 59, 59);
        var after = before.Date.AddHours(3);
        var dstRules = Rules.Parse(payload.Replace("\"sunday\":[]", """
            "sunday":[{"from":"02:00:00","to":"02:15:00"},{"from":"02:30:00","to":"03:30:00"}]
            """))!;
        var policy = new Policy(dstRules, new(DateOnly.FromDateTime(before)), zone);
        policy.Lock(before.AddMinutes(-1));
        policy.Advance(before);
        Check(policy.ShouldLock(before) && policy.NextUnlock(before) == after, "First reachable opening is 3 a.m.");
        policy.Advance(after);
        Check(!policy.ShouldLock(after) && policy.Usage.ManualLock is null, "Lock expires at the reachable opening");
        Check(policy.ShouldLock(after.AddMinutes(30)), "The local end remains exclusive");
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
        var unlimited = new Policy(rules with { DailyMinutes = 1440 }, new(DateOnly.FromDateTime(monday)));
        Check(unlimited.DailyUnlimited && unlimited.SecondsLeft(monday.AddMinutes(30)) == 1800, "Schedule end first");
        var always = new Policy(new(1440, Enum.GetValues<DayOfWeek>().ToDictionary(d => d,
            _ => new[] { new Window(TimeSpan.Zero, TimeSpan.FromDays(1)) })), new(DateOnly.FromDateTime(monday)));
        Check(always.SecondsLeft(monday) is null, "No upcoming lock");
        policy.Grant(15);
        Check(policy.SecondsLeft(monday.AddHours(2)) == 900, "Extra time outside allowed hours");
        policy.Lock(monday);
        Check(policy.SecondsLeft(monday) == 0, "Locked");
    }),
    ("Tray text and warnings", () =>
    {
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        var status = new TrayStatus("Example Child", 80, 38, 38, monday.Date.AddHours(20), false, "", true, false, 0);
        Check(status.Tooltip == "38 min left today \u00b7 allowed until 8:00 PM", status.Tooltip);
        Check((status with { DailyLeftMinutes = null }).Tooltip == "Unlimited until 8:00 PM", "Unlimited");
        Check((status with { DailyLeftMinutes = null, AllowedUntil = null }).Tooltip == "No limit today", "No limit");
        Check(TrayStatus.Duration(80) == "1 h 20 min" && TrayStatus.Duration(120) == "2 h", "Durations");
        int? Warn(int? before, int? left, bool pending = false) =>
            TrayStatus.Warning(before, status with { LeftMinutes = left, Pending = pending });
        Check(Warn(11, 10) == 10 && Warn(6, 5) == 5 && Warn(2, 1) == 1, "Each threshold");
        Check(Warn(12, 4) == 5, "Skipped thresholds show the nearest one");
        Check(Warn(10, 10) is null && Warn(null, 4) is null, "Only when crossing");
        Check(Warn(11, 10, pending: true) is null && Warn(11, null) is null, "Not while pending or unlimited");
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
        Check(Messages.ReadDecision(wire.Replace("true", "\"true\""), pending, now) is null, "Non-boolean");
    }),
    ("Approvals may grant a different amount and reasons are optional", () =>
    {
        var now = new DateTimeOffset(monday, TimeSpan.Zero);
        var pending = TimeRequest.Create("Child", 60, now, "  Zoom\ncall  ");
        var id = pending.Id;
        Check(pending.Reason == "Zoom call" && TimeRequest.Create("Child", 60, now, " ").Reason is null, "Reason trimmed");
        Check(TimeRequest.Create("Child", 60, now, new string('x', 150)).Reason!.Length == 100, "Reason capped");
        Check(JsonSerializer.Serialize(pending, Messages.Json).Contains("\"reason\":\"Zoom call\""), "Reason published");
        Check(Messages.ReadDecision($$"""{"id":"{{id}}","approved":true}""", pending, now) is { Minutes: 60 },
            "Legacy approval grants the request");
        Check(Messages.ReadDecision($$"""{"id":"{{id}}","approved":true,"minutes":30}""", pending, now) is { Minutes: 30 },
            "Partial approval");
        Check(Messages.ReadDecision($$"""{"id":"{{id}}","approved":true,"minutes":0}""", pending, now) is null &&
            Messages.ReadDecision($$"""{"id":"{{id}}","approved":true,"minutes":"30"}""", pending, now) is null &&
            Messages.ReadDecision($$"""{"id":"{{id}}","approved":true,"minutes":121}""", pending, now) is null,
            "Invalid minutes");
        Check(Messages.ReadDecision($$"""{"id":"{{id}}","approved":false}""", pending, now) is { Approved: false }, "Deny");
        var approved = RequestEvent.For("approved", pending, now, 30);
        Check(approved is { Minutes: 30, RequestedMinutes: 60, Reason: "Zoom call" }, "Approval event");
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

static void Check(bool condition, string description)
{
    if (!condition)
        throw new InvalidOperationException(description);
}
