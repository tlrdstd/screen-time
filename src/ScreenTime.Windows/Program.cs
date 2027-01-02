using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;

namespace ScreenTime;

internal sealed record Configuration(string DeviceId, string Child, string Account,
    string Broker, int Port = 8883, bool Tls = true, string? Username = null, string? Password = null)
{
    internal static Configuration Load(string path)
    {
        var config = JsonSerializer.Deserialize<Configuration>(File.ReadAllText(path), Messages.Json);
        if (config is null || string.IsNullOrWhiteSpace(config.DeviceId) || config.DeviceId.Length > 32 ||
            config.DeviceId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) ||
            string.IsNullOrWhiteSpace(config.Child) || string.IsNullOrWhiteSpace(config.Account) ||
            string.IsNullOrWhiteSpace(config.Broker) || config.Port is < 1 or > 65535)
            throw new InvalidDataException("Invalid screen time configuration.");
        return config;
    }
}

internal static class Program
{
    internal const string ServiceName = "ScreenTime";

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--tray", var trayPipe] && Guid.TryParseExact(trayPipe, "N", out _))
            return Tray.Run(trayPipe);
        if (args is ["--helper", var pipe] && Guid.TryParseExact(pipe, "N", out _))
            return Screen.Run(pipe);
        using var identity = WindowsIdentity.GetCurrent();
        if (!identity.IsSystem)
            return 1;
        if (args.Length != 0)
            return 1;
        ServiceBase.Run(new ScreenService());
        return 0;
    }

    internal static void Log(string message, EventLogEntryType type = EventLogEntryType.Warning)
    {
        // The tray runs as the child, who may not be allowed to write to the event log.
        try { EventLog.WriteEntry(ServiceName, message, type); }
        catch (Exception) when (!WindowsIdentity.GetCurrent().IsSystem) { }
    }
}
