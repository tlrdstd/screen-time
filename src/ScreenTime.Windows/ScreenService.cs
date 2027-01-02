using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.AccessControl;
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
    private int transition;

    internal ScreenService()
    {
        ServiceName = Program.ServiceName;
        CanHandleSessionChangeEvent = true;
        CanHandlePowerEvent = true;
        CanShutdown = true;
    }

    protected override void OnStart(string[] args)
    {
        AllowUsersToRunApp();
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

    // The tray runs as the child, who needs to read and run the app but nothing else under ScreenTime.
    // The updater installs a fresh app folder, so this is reapplied at every start.
    private static void AllowUsersToRunApp()
    {
        try
        {
            var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            var app = new DirectoryInfo(AppContext.BaseDirectory);
            foreach (var (folder, inherit) in new[] { (app.Parent!, InheritanceFlags.None),
                (app, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit) })
            {
                var security = folder.GetAccessControl();
                var rule = new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute, inherit,
                    PropagationFlags.None, AccessControlType.Allow);
                var present = security.GetAccessRules(true, false, typeof(SecurityIdentifier))
                    .OfType<FileSystemAccessRule>().Any(r => r.IdentityReference == users &&
                        r.AccessControlType == AccessControlType.Allow && r.InheritanceFlags == inherit &&
                        r.PropagationFlags == PropagationFlags.None &&
                        (r.FileSystemRights & FileSystemRights.ReadAndExecute) == FileSystemRights.ReadAndExecute);
                if (present)
                    continue;
                security.AddAccessRule(rule);
                folder.SetAccessControl(security);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Program.Log($"Could not let the child's account run the tray: {e.Message}");
        }
    }

    protected override void OnSessionChange(SessionChangeDescription change) =>
        Interlocked.Increment(ref transition);

    protected override bool OnPowerEvent(PowerBroadcastStatus status)
    {
        Interlocked.Increment(ref transition);
        return true;
    }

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
        broker.SetState(policy.Usage.Used, policy.Remaining, false, null);
        var mqtt = broker.Run(mqttStop.Token);
        using var updater = new Updater(broker);
        var updates = updater.Run(mqttStop.Token);
        var reportedStart = false;
        Helper? helper = null, tray = null;
        var trayAfter = 0d;
        var trayWarnAfter = DateTime.MinValue;
        TimeRequest? pending = null;
        var pendingWhileLocked = false;
        var statusUntil = 0d;
        var requestStatus = "";
        var requestAcknowledgements = 0;
        var showApprovalUntil = 0d;
        UsageSample previous = default;
        var launchAfter = 0d;
        DateTime? lastLock = saved.Usage.ManualLock;

        // Clears the pending request and tells Home Assistant how it ended.
        void Resolve(string type, int? minutes = null)
        {
            if (pending is not null)
                broker.Event(RequestEvent.For(type, pending, DateTimeOffset.UtcNow, minutes));
            pending = null;
            statusUntil = Sessions.AwakeSeconds() + 120;
        }

        // Requests come from the lock screen or the tray; only one can be pending.
        async Task RequestTime(HelperMessage asked, bool locked)
        {
            requestAcknowledgements++;
            if (pending is not null || policy.Rules is null)
                return;
            var request = TimeRequest.Create(config.Child, asked.Minutes, DateTimeOffset.UtcNow, asked.Reason);
            if (await broker.Request(request, token))
            {
                pending = request;
                pendingWhileLocked = locked;
                broker.Event(RequestEvent.For("requested", request, request.Requested));
                Program.Log($"Published screen time request {request.Id} for {asked.Minutes} minutes" +
                    $" from the {(locked ? "lock screen" : "tray")}.", EventLogEntryType.Information);
                requestStatus = $"Requested {asked.Minutes} minutes. Waiting for approval.";
            }
            else
            {
                requestStatus = "Home Assistant is unavailable.";
                statusUntil = Sessions.AwakeSeconds() + 120;
            }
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
                var epoch = Volatile.Read(ref transition);
                var wall = DateTime.Now;
                var now = DateTimeOffset.UtcNow;
                var awake = Sessions.AwakeSeconds();
                var session = Sessions.EligibleConsole(child);
                var sample = new UsageSample(wall, awake, epoch, session);
                policy.RecordUsage(previous,
                    epoch == Volatile.Read(ref transition) ? sample : sample with { Session = null });

                if (pending is not null && now >= pending.Expires)
                {
                    Resolve("expired");
                    requestStatus = "Request expired.";
                }
                for (var i = 0; i < 32 && broker.TryRead(out var message); i++)
                {
                    try
                    {
                        var decision = message switch
                        {
                            ("decision", var payload) => Messages.ReadDecision(payload, pending, now),
                            ("approve" or "deny", "PRESS") when pending is not null =>
                                new Decision(pending.Id, message.Topic == "approve", pending.Minutes),
                            _ => null
                        };
                        switch (message.Topic)
                        {
                            case "rules" when Rules.Parse(message.Payload) is { } replacement:
                                policy.Rules = replacement;
                                rawRules = message.Payload;
                                policy.Advance(wall);
                                Save();
                                break;
                            case "lock" when message.Payload == "LOCK" && policy.Rules is not null:
                                policy.Lock(wall);
                                Resolve("cancelled");
                                showApprovalUntil = 0;
                                requestStatus = "";
                                break;
                            case "grant" when int.TryParse(message.Payload, NumberStyles.None,
                                CultureInfo.InvariantCulture, out var minutes) && minutes is >= 0 and <= Messages.MaxGrantMinutes:
                                if (minutes > 0 && policy.Rules is not null)
                                {
                                    policy.Grant(minutes);
                                    requestStatus = $"Approved {minutes} minutes.";
                                    Resolve("cancelled");
                                    Save();
                                }
                                break;
                            case "decision" or "approve" or "deny" when decision is { } answer:
                                if (answer.Approved)
                                {
                                    policy.Grant(answer.Minutes);
                                    Save();
                                    showApprovalUntil = awake + 0.75;
                                }
                                requestStatus = answer.Approved ? $"Approved {answer.Minutes} minutes." : "Denied.";
                                Resolve(answer.Approved ? "approved" : "denied", answer.Approved ? answer.Minutes : null);
                                break;
                            case "decision" or "approve" or "deny":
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
                var showingApproval = !shouldLock && awake < showApprovalUntil &&
                    helper is { Ready: true, Releasing: false } && session == helper.Session;
                var wantHelper = session is not null && shouldLock;
                if (helper is not null)
                {
                    if (!helper.Releasing && (helper.Exited || helper.Failed) && wantHelper && session == helper.Session)
                    {
                        Program.Log("The lock screen stopped unexpectedly; retrying.");
                        launchAfter = awake + 5;
                    }
                    if ((!wantHelper && !showingApproval) || session != helper.Session || helper.Failed)
                        helper.Release();
                    if (helper.Exited)
                    {
                        helper.Dispose();
                        helper = null;
                    }
                }
                if (wantHelper && helper is null && awake >= launchAfter &&
                    Sessions.EligibleConsole(child) == session)
                {
                    try
                    {
                        helper = new Helper(session!.Value, token);
                    }
                    catch (Exception e) when (e is Win32Exception or IOException or ArgumentException)
                    {
                        Program.Log($"Could not launch the lock screen: {e.Message}", EventLogEntryType.Error);
                        launchAfter = awake + 5;
                    }
                }
                if (helper is { Releasing: false })
                {
                    if (helper.TakeRequest() is { } asked)
                    {
                        if (shouldLock)
                            await RequestTime(asked, true);
                        else
                            requestAcknowledgements++;
                    }
                    var reason = showingApproval ? "" :
                        policy.Usage.ManualLock is not null ? "Locked by a parent." :
                        policy.Rules?.Allows(wall) == true ? "Daily limit reached." : "Outside allowed hours.";
                    helper.SetStatus(new ScreenStatus(config.Child, reason, shouldLock ? policy.NextUnlock(wall) : null,
                        !broker.Available && requestStatus.Length == 0 ? "Home Assistant is unavailable." : requestStatus,
                        shouldLock && pending is null && broker.Available, requestAcknowledgements));
                }
                // The tray runs for the whole child session, including while Windows or the lock screen is showing.
                if (tray is not null)
                {
                    if (tray.Failed || (session is not null && session != tray.Session))
                        tray.Release();
                    if (tray.ExitCode is { } exitCode)
                    {
                        if (!tray.Releasing && DateTime.UtcNow >= trayWarnAfter)
                        {
                            var quickly = DateTime.UtcNow - tray.Started < TimeSpan.FromSeconds(10) ? "immediately" : "unexpectedly";
                            Program.Log($"The tray exited {quickly} (exit code {exitCode}).");
                            trayWarnAfter = DateTime.UtcNow.AddMinutes(10);
                        }
                        tray.Dispose();
                        tray = null;
                        trayAfter = awake + 5;
                    }
                }
                if (session is not null && tray is null && awake >= trayAfter)
                {
                    try
                    {
                        tray = new Helper(session.Value, token, child);
                    }
                    catch (Exception e) when (e is Win32Exception or IOException or ArgumentException or
                        UnauthorizedAccessException)
                    {
                        Program.Log($"Could not launch the tray: {e.Message}", EventLogEntryType.Error);
                        trayAfter = awake + 30;
                    }
                }
                if (tray is { Releasing: false })
                {
                    if (tray.TakeRequest() is { } asked)
                        await RequestTime(asked, shouldLock);
                    var left = policy.SecondsLeft(wall);
                    tray.SetStatus(new TrayStatus(config.Child, (int)(policy.Usage.Used / 60),
                        policy.DailyUnlimited ? null : (int)Math.Ceiling(policy.Remaining / 60),
                        left is { } seconds ? (int)Math.Ceiling(seconds / 60) : null,
                        shouldLock ? null : policy.Rules?.AllowedUntil(wall), shouldLock,
                        !broker.Available && requestStatus.Length == 0 ? "Home Assistant is unavailable." : requestStatus,
                        pending is null && broker.Available && policy.Rules is not null, pending is not null,
                        requestAcknowledgements));
                }
                // A lock screen request is moot once the screen unlocks; a tray request stays pending.
                if (!shouldLock && pending is not null && pendingWhileLocked)
                {
                    Resolve("cancelled");
                    requestStatus = "";
                }
                if (pending is null && awake >= statusUntil && !showingApproval)
                    requestStatus = "";
                previous = shouldLock || helper is not null ? sample with { Session = null } : sample;
                broker.SetState(policy.Usage.Used, policy.Remaining,
                    helper is { Ready: true } && session == helper.Session, pending);
                if (awake - lastSave >= 5 || lastLock != policy.Usage.ManualLock)
                {
                    Save();
                    lastSave = awake;
                    lastLock = policy.Usage.ManualLock;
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
            helper?.Dispose();
            tray?.Dispose();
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
