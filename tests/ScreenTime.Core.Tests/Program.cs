using System.Text.Json;
using ScreenTime;

const string payload = """
    {"dailyMinutes":1,"week":{
      "monday":[{"from":"08:00:00","to":"09:00:00"},{"from":"15:00:00","to":"17:00:00"}],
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
        Check(!rules.Allows(monday.AddHours(1)), "Exclusive close");
        Check(rules.Allows(tuesday.AddDays(1).AddTicks(-1)), "Home Assistant end-of-day sentinel");
        Check(Rules.Parse(payload.Replace("\"sunday\":[]", "\"sunday\":null")) is null, "Reject incomplete week");
    }),
    ("Exhaustion, cached restart, next day", () =>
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
        policy.Advance(tuesday);
        Check(!policy.ShouldLock(tuesday) && policy.Usage.Used == 0, "Rollover unlocks");
    }),
    ("Manual lock and granted active time", () =>
    {
        var policy = Start();
        policy.Grant(30);
        policy.Lock(monday.AddMinutes(1));
        Check(policy.ShouldLock(monday.AddMinutes(2)), "Lock supersedes prior grant");
        var nextBlock = monday.AddHours(7);
        Check(policy.NextUnlock(monday.AddMinutes(2)) == nextBlock, "Next configured opening");
        policy.Advance(nextBlock);
        Check(!policy.ShouldLock(nextBlock), "Manual lock expires at opening");
        var afterHours = monday.AddHours(10);
        policy.Lock(afterHours);
        policy.Grant(15);
        Check(!policy.ShouldLock(afterHours), "Grant clears lock outside allowed hours");
        policy.Count(afterHours, 60);
        Check(policy.Usage.Extra == 840 && policy.Usage.Regular == 0, "Only grant is spent outside hours");
        policy.Advance(tuesday);
        Check(policy.Usage.Extra == 0, "Daily grant expiry");
    }),
    ("Inactive, locked, suspended and midnight intervals do not count", () =>
    {
        var sample = new UsageSample(monday, 100, 2, 1);
        Check(new UsageSample(monday.AddSeconds(0.25), 100.25, 2, 1).Since(sample) == 0.25,
            "Same unlocked console interval");
        Check(new UsageSample(monday.AddSeconds(0.25), 100.25, 2, null).Since(sample) == 0,
            "Ineligible or locked console");
        Check(new UsageSample(monday.AddSeconds(0.25), 100.25, 2, 2).Since(sample) == 0, "User switch");
        Check(new UsageSample(monday.AddHours(3), 100.5, 4, 1).Since(sample) == 0, "Suspend/resume");
        Check(new UsageSample(tuesday, 100.5, 2, 1).Since(sample) == 0, "Midnight boundary");
    }),
    ("Decisions must match an unexpired outstanding request", () =>
    {
        var now = new DateTimeOffset(monday, TimeSpan.Zero);
        var pending = new TimeRequest(Guid.NewGuid(), "Child", 30, now.AddMinutes(2));
        var wire = JsonSerializer.Serialize(new Decision(pending.Id, true), Messages.Json);
        Check(Messages.ReadDecision(wire, pending, now) is { Approved: true }, "Matched approval");
        Check(Messages.ReadDecision(wire, null, now) is null, "Duplicate after consumption");
        Check(Messages.ReadDecision(wire, pending, pending.Expires) is null, "Expired approval");
        Check(Messages.ReadDecision(wire, pending with { Id = Guid.NewGuid() }, now) is null, "Wrong request");
        Check(Messages.ReadDecision(wire.Replace("true", "\"true\""), pending, now) is null, "Non-boolean");
    })
};

foreach (var (name, run) in tests)
{
    run();
    Console.WriteLine($"PASS: {name}");
}

static void Check(bool condition, string description)
{
    if (!condition)
        throw new InvalidOperationException(description);
}
