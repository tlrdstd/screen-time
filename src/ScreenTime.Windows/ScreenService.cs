using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;

namespace ScreenTime;

internal sealed class ScreenService : ServiceBase
{
    private static readonly string DataDirectory =
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "data"));
    private static readonly string StatePath = Path.Combine(DataDirectory, "state.json");
    private CancellationTokenSource? stopping;
    private Task? running;

    internal ScreenService()
    {
        ServiceName = Program.ServiceName;
        CanShutdown = true;
    }

    protected override void OnStart(string[] args)
    {
        var config = Configuration.Load(Path.Combine(DataDirectory, "config.json"));
        var child = (SecurityIdentifier)new NTAccount(config.Account).Translate(typeof(SecurityIdentifier));
        stopping = new();
        var token = stopping.Token;
        running = Task.Run(async () =>
        {
            try
            {
                await Run(config, child, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception e)
            {
                Program.Log($"Screen time service stopped: {e}", EventLogEntryType.Error);
                ExitCode = 1;
                Stop();
            }
        });
    }

    private static double Clock() => Environment.TickCount64 / 1000d;

    protected override void OnShutdown() => OnStop();

    protected override void OnStop()
    {
        stopping?.Cancel();
        if (ExitCode == 0 && running?.Wait(TimeSpan.FromSeconds(8)) == false)
            Program.Log("Timed out waiting for the screen time service to stop.");
        stopping?.Dispose();
    }

    private async Task Run(Configuration config, SecurityIdentifier child, CancellationToken token)
    {
        var (rules, saved) = Load();
        if (rules is null)
            Program.Log("No valid cached rules; the screen will not lock until Home Assistant supplies rules.");
        var policy = new Policy(rules, saved.Usage);
        var rawRules = saved.RulesPayload;
        var lastSave = 0d;
        using var broker = new Broker(config);
        using var mqttStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        policy.Advance(DateTime.Now);
        broker.SetState(policy.Usage.Used, policy.Remaining, policy.Rules is not null && policy.DailyUnlimited, false, null);
        var mqtt = broker.Run(mqttStop.Token);
        using var updater = new Updater(broker);
        var updates = updater.Run(mqttStop.Token);
        var reportedStart = false;
        using var screen = new Supervisor(child, tray: false);
        using var trayApp = new Supervisor(child, tray: true);
        TimeRequest? pending = null;
        var pendingFromLockScreen = false;
        RequestResult? result = null;
        UsageSample previous = default;

        // Clears the pending request, tells Home Assistant how it ended, and records what the child sees.
        void Resolve(string type, RequestOutcome? outcome = null, int minutes = 0, string? by = null)
        {
            var now = DateTimeOffset.UtcNow;
            if (pending is not null)
                broker.Event(RequestEvent.For(type, pending, now, type == "approved" ? minutes : null, by));
            pending = null;
            result = outcome is { } shown ? new(shown, minutes, now) : null;
        }

        // Requests come from the lock screen or the tray; only one can be pending.
        async Task RequestTime(HelperMessage asked, bool fromLockScreen)
        {
            if (pending is not null || policy.Rules is null)
                return;
            var request = TimeRequest.Create(config.Child, asked.Minutes, DateTimeOffset.UtcNow, asked.Reason);
            if (await broker.Request(request, token))
            {
                pending = request;
                pendingFromLockScreen = fromLockScreen;
                broker.Event(RequestEvent.For("requested", request, request.Requested));
            }
            else
                result = new(RequestOutcome.Unavailable, 0, DateTimeOffset.UtcNow);
        }

        void Save()
        {
            var state = new SavedUsage(rawRules, policy.Usage);
            if (state == saved)
                return;
            try
            {
                var temporary = $"{StatePath}.tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(state, Messages.Json));
                File.Move(temporary, StatePath, true);
                saved = state;
            }
            catch (IOException e)
            {
                Program.Log($"Could not persist screen time: {e.Message}", EventLogEntryType.Error);
            }
        }

        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            do
            {
                if (mqtt.IsCompleted)
                    await mqtt;
                var wall = DateTime.Now;
                var now = DateTimeOffset.UtcNow;
                var clock = Clock();
                var session = Sessions.EligibleConsole(child);
                var sample = new UsageSample(wall, clock, session);
                // The tray runs for the whole child session, including while Windows or the lock screen is showing.
                var tray = trayApp.Keep(session ?? trayApp.Current?.Session, clock, token, launch: session is not null);
                policy.RecordUsage(previous, sample, tray?.Session == session ? tray?.App : null);

                if (pending is not null && now >= pending.Expires)
                    Resolve("expired", RequestOutcome.Expired);
                if (result is not null && now - result.At >= RequestState.ResultLifetime)
                    result = null;
                while (broker.TryRead(out var message))
                {
                    try
                    {
                        switch (message.Topic)
                        {
                            case "rules" when Rules.Parse(message.Payload) is { } replacement:
                                policy.Rules = replacement;
                                rawRules = message.Payload;
                                policy.Advance(wall);
                                Save();
                                break;
                            case "lock" when message.Payload == "LOCK" && policy.Rules is not null:
                                policy.Lock();
                                Resolve("cancelled");
                                Save();
                                break;
                            case "grant" when int.TryParse(message.Payload, NumberStyles.None, CultureInfo.InvariantCulture,
                                out var minutes) && minutes is >= 1 and <= Messages.MaxGrantMinutes && policy.Rules is not null:
                                policy.Grant(minutes);
                                Resolve("cancelled", RequestOutcome.Approved, minutes);
                                Save();
                                break;
                            // Decisions for a request that is no longer pending are ignored quietly.
                            case "decision":
                                if (Messages.ReadDecision(message.Payload, pending, now) is not { } answer)
                                    break;
                                if (answer.Approved)
                                {
                                    policy.Grant(answer.Minutes);
                                    Resolve("approved", RequestOutcome.Approved, answer.Minutes, answer.By);
                                    Save();
                                }
                                else
                                    Resolve("denied", RequestOutcome.Denied, by: answer.By);
                                break;
                            case "install" when message.Payload == "install":
                                updater.RequestInstall();
                                break;
                            default:
                                Program.Log($"Ignored invalid screen time {message.Topic} message.");
                                break;
                        }
                    }
                    catch (JsonException e)
                    {
                        Program.Log($"Ignored malformed screen time {message.Topic} message: {e.Message}");
                    }
                }

                var shouldLock = policy.ShouldLock(wall);
                var helper = screen.Keep(shouldLock ? session : null, clock, token);
                if (helper?.TakeRequest() is { } screenRequest)
                    await RequestTime(screenRequest, fromLockScreen: true);
                if (tray?.TakeRequest() is { } trayRequest)
                    await RequestTime(trayRequest, fromLockScreen: false);
                // A lock screen request is moot once the screen unlocks; a tray request stays pending.
                if (!shouldLock && pending is not null && pendingFromLockScreen)
                    Resolve("cancelled");

                var requestState = new RequestState(pending?.Minutes, result, broker.Available, pending?.Reason);
                var canRequest = requestState.Pending is null && requestState.Available;
                helper?.SetStatus(new ScreenStatus(policy.NextUnlock(wall), requestState, canRequest));
                if (tray is not null)
                {
                    var left = policy.SecondsLeft(wall);
                    tray.SetStatus(new TrayStatus(config.Child, (int)(policy.Usage.Used / 60),
                        policy.DailyUnlimited ? null : (int)Math.Ceiling(policy.Remaining / 60),
                        left is { } seconds ? (int)Math.Ceiling(seconds / 60) : null,
                        shouldLock ? null : policy.Rules?.AllowedUntil(wall), shouldLock, requestState,
                        canRequest && policy.Rules is not null));
                }
                previous = shouldLock || screen.Current is not null ? sample with { Session = null } : sample;
                // Locked means the service is enforcing a lock on the child's active session.
                broker.SetState(policy.Usage.Used, policy.Remaining, policy.Rules is not null && policy.DailyUnlimited,
                    shouldLock && session is not null, pending);
                broker.SetApps(Messages.AppUsage(policy.Usage.Apps));
                if (clock - lastSave >= 5)
                {
                    Save();
                    lastSave = clock;
                }
                if (!reportedStart)
                {
                    Updater.ReportStarted();
                    reportedStart = true;
                }
            } while (await timer.WaitForNextTickAsync(token));
        }
        finally
        {
            Save();
            mqttStop.Cancel();
            try { await mqtt; }
            catch (OperationCanceledException) when (mqttStop.IsCancellationRequested) { }
            finally
            {
                await updates;
                await broker.Stop();
            }
        }
    }

    private static (Rules? Rules, SavedUsage State) Load()
    {
        try
        {
            if (File.Exists(StatePath))
                return SavedUsage.Restore(File.ReadAllText(StatePath));
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            Program.Log($"Could not read persisted screen time: {e.Message}", EventLogEntryType.Error);
        }
        return (null, new(null, new(DateOnly.FromDateTime(DateTime.Now))));
    }
}
