using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using MQTTnet;
using MQTTnet.Protocol;

namespace ScreenTime;

internal sealed class Broker : IDisposable
{
    private readonly MqttClientFactory factory = new();
    private readonly IMqttClient client;
    private readonly MqttClientOptions options;
    private readonly Configuration config;
    private readonly string root;
    private readonly ConcurrentQueue<(string Topic, string Payload)> inbound = new();
    private volatile bool ready;
    private Snapshot? latest;
    private string? update;

    private readonly ConcurrentQueue<RequestEvent> events = new();
    private sealed record Snapshot(string Child, int Used, int Remaining, bool Locked, TimeRequest? Pending);

    internal Broker(Configuration config)
    {
        this.config = config;
        root = $"screen-time/{config.DeviceId}";
        client = factory.CreateMqttClient();
        var builder = new MqttClientOptionsBuilder()
            .WithClientId($"screen-time-{config.DeviceId}")
            .WithTcpServer(config.Broker, config.Port)
            .WithCleanSession()
            .WithWillTopic($"{root}/availability").WithWillPayload("offline").WithWillRetain()
            .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);
        if (config.Tls)
            builder.WithTlsOptions(t => t.UseTls());
        if (config.Username is not null)
            builder.WithCredentials(config.Username, config.Password);
        options = builder.Build();
        client.DisconnectedAsync += _ =>
        {
            ready = false;
            return Task.CompletedTask;
        };
        client.ApplicationMessageReceivedAsync += args =>
        {
            var message = args.ApplicationMessage;
            if (!message.Topic.StartsWith($"{root}/", StringComparison.Ordinal))
                return Task.CompletedTask;
            var topic = message.Topic[(root.Length + 1)..];
            if ((topic == "rules" || !message.Retain) && message.Payload.Length <= 32_768)
                inbound.Enqueue((topic, message.ConvertPayloadToString()));
            return Task.CompletedTask;
        };
    }

    internal bool Available => ready && client.IsConnected;
    internal bool TryRead(out (string Topic, string Payload) message) => inbound.TryDequeue(out message);

    internal void SetState(double used, double remaining, bool locked, TimeRequest? pending) =>
        Volatile.Write(ref latest, new(config.Child, (int)(used / 60), (int)Math.Ceiling(remaining / 60), locked, pending));

    // Events wait in memory while Home Assistant is unreachable; the oldest are dropped past 100.
    internal void Event(RequestEvent value)
    {
        events.Enqueue(value);
        while (events.Count > 100)
            events.TryDequeue(out _);
    }

    internal void SetUpdate(string value) => Volatile.Write(ref update, value);

    internal async Task<bool> Request(TimeRequest request, CancellationToken token)
    {
        if (!Available)
            return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            await Publish($"{root}/request", JsonSerializer.Serialize(request, Messages.Json), false, timeout.Token);
            return true;
        }
        catch (Exception e) when (!token.IsCancellationRequested && IsConnectionError(e))
        {
            Program.Log($"Could not send time request: {e.Message}");
            return false;
        }
    }

    internal async Task Run(CancellationToken token)
    {
        Snapshot? sent = null;
        string? sentUpdate = null;
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                if (!client.IsConnected || !ready)
                {
                    if (!client.IsConnected)
                    {
                        var result = await client.ConnectAsync(options, timeout.Token);
                        if (!client.IsConnected)
                            throw new IOException($"Broker rejected connection: {result.ResultCode}");
                    }
                    var subscriptions = factory.CreateSubscribeOptionsBuilder()
                        .WithTopicFilter($"{root}/rules", MqttQualityOfServiceLevel.AtLeastOnce)
                        .WithTopicFilter($"{root}/lock")
                        .WithTopicFilter($"{root}/grant")
                        .WithTopicFilter($"{root}/approve")
                        .WithTopicFilter($"{root}/deny")
                        .WithTopicFilter($"{root}/install")
                        .WithTopicFilter($"{root}/decision", MqttQualityOfServiceLevel.AtLeastOnce);
                    var resultSubscriptions = await client.SubscribeAsync(subscriptions.Build(), timeout.Token);
                    if (resultSubscriptions.Items.Any(item => (int)item.ResultCode >= 128))
                        throw new IOException("Broker rejected a screen time subscription.");
                    await Discover(timeout.Token);
                    sent = null;
                    sentUpdate = null;
                }
                var state = Volatile.Read(ref latest);
                if (state is not null && state != sent)
                {
                    await Publish($"{root}/state", JsonSerializer.Serialize(state, Messages.Json), true, timeout.Token);
                    sent = state;
                }
                var updateState = Volatile.Read(ref update);
                if (updateState is not null && updateState != sentUpdate)
                {
                    await Publish($"{root}/update", updateState, true, timeout.Token);
                    sentUpdate = updateState;
                }
                while (events.TryPeek(out var next))
                {
                    await Publish($"{root}/event", JsonSerializer.Serialize(next, Messages.Json), false, timeout.Token);
                    events.TryDequeue(out _);
                }
                if (!ready)
                {
                    await Publish($"{root}/availability", "online", true, timeout.Token);
                    ready = true;
                }
                await Task.Delay(500, token);
            }
            catch (Exception e) when (!token.IsCancellationRequested && IsConnectionError(e))
            {
                ready = false;
                Program.Log($"MQTT unavailable: {e.Message}");
                await Task.Delay(TimeSpan.FromSeconds(5), token);
            }
        }
    }

    internal async Task Stop()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            if (client.IsConnected)
            {
                await Publish($"{root}/availability", "offline", true, timeout.Token);
                await client.DisconnectAsync(factory.CreateClientDisconnectOptionsBuilder().Build(), timeout.Token);
            }
        }
        catch (Exception e) when (IsConnectionError(e))
        {
            Program.Log($"MQTT shutdown: {e.Message}");
        }
    }

    private async Task Discover(CancellationToken token)
    {
        await Entity("sensor", "used", "Time used today",
            new() { ["value_template"] = "{{ value_json.used }}", ["unit_of_measurement"] = "min",
                ["state_class"] = "total_increasing", ["icon"] = "mdi:timer-sand" }, token);
        await Entity("sensor", "remaining", "Time remaining",
            new() { ["value_template"] = "{{ value_json.remaining }}", ["unit_of_measurement"] = "min",
                ["icon"] = "mdi:timer-outline" }, token);
        await Entity("binary_sensor", "locked", "Screen locked",
            new() { ["value_template"] = "{{ 'ON' if value_json.locked else 'OFF' }}", ["icon"] = "mdi:lock" }, token);
        await Entity("button", "lock", "Lock now",
            new() { ["command_topic"] = $"{root}/lock", ["payload_press"] = "LOCK" }, token);
        await Entity("number", "grant", "Grant extra time",
            new() { ["command_topic"] = $"{root}/grant", ["min"] = 0, ["max"] = Messages.MaxGrantMinutes, ["step"] = 1,
                ["mode"] = "box", ["optimistic"] = true, ["unit_of_measurement"] = "min", ["retain"] = false }, token);
        await Entity("sensor", "pending_request", "Pending request", new()
        {
            ["value_template"] = "{{ (value_json.pending.minutes ~ ' minutes') if value_json.pending else 'None' }}",
            ["json_attributes_topic"] = $"{root}/state",
            ["json_attributes_template"] = "{{ dict(value_json.pending or {}, child=value_json.child) | to_json }}"
        }, token);
        foreach (var (key, name) in new[] { ("approve", "Approve request"), ("deny", "Deny request") })
            await Entity("button", key, name, new()
            {
                ["default_entity_id"] = $"button.screen_time_{Slug}_{key}_request",
                ["command_topic"] = $"{root}/{key}", ["payload_press"] = "PRESS", ["retain"] = false
            }, token);
        await Entity("update", "update", "Screen Time app", new()
        {
            ["state_topic"] = $"{root}/update", ["command_topic"] = $"{root}/install",
            ["payload_install"] = "install", ["retain"] = false
        }, token);
    }

    private Task Entity(string component, string key, string name, Dictionary<string, object> data,
        CancellationToken token)
    {
        data["name"] = name;
        data.TryAdd("default_entity_id", $"{component}.screen_time_{Slug}_{key}");
        data["unique_id"] = $"{config.DeviceId}_{key}";
        data["availability_topic"] = $"{root}/availability";
        data["device"] = new { identifiers = new[] { $"screen-time-{config.DeviceId}" },
            name = $"{config.Child} screen time" };
        if (component is "sensor" or "binary_sensor")
            data["state_topic"] = $"{root}/state";
        return Publish($"homeassistant/{component}/screen_time_{config.DeviceId}/{key}/config",
            JsonSerializer.Serialize(data, Messages.Json), true, token);
    }

    private string Slug => config.DeviceId.Replace('-', '_').ToLowerInvariant();

    private async Task Publish(string topic, string payload, bool retain, CancellationToken token)
    {
        var message = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).WithRetainFlag(retain).Build();
        var result = await client.PublishAsync(message, token);
        if (!result.IsSuccess)
            throw new IOException($"Broker rejected {topic}: {result.ReasonCode}");
    }

    private static bool IsConnectionError(Exception e) =>
        e is IOException or OperationCanceledException or MQTTnet.Exceptions.MqttCommunicationException or
            MQTTnet.Exceptions.MqttProtocolViolationException;

    public void Dispose() => client.Dispose();
}
