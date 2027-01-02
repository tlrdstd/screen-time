using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace ScreenTime;

internal sealed class Updater(Broker broker) : IDisposable
{
    private const string LatestRelease = "https://api.github.com/repos/tlrdstd/screen-time/releases/latest";
    private static readonly string Root =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ScreenTime");
    private static readonly string Folder = Path.Combine(Root, "updates");
    internal static readonly string Installed = (Assembly.GetEntryAssembly()?
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0").Split('+')[0];
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromMinutes(5) };
    private AppRelease? latest;
    private string? failed;
    private int installRequested;

    internal void RequestInstall() => Interlocked.Exchange(ref installRequested, 1);

    internal async Task Run(CancellationToken token)
    {
        try
        {
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"screen-time/{Installed}");
            Secure();
            var failedPath = Path.Combine(Folder, "failed-version");
            failed = File.Exists(failedPath) ? File.ReadAllText(failedPath).Trim() : null;
            for (var nextCheck = DateTime.UtcNow; ; await Task.Delay(TimeSpan.FromSeconds(1), token))
            {
                var install = Interlocked.Exchange(ref installRequested, 0) == 1;
                // An install always re-checks so it never installs a stale cached release.
                if (install || DateTime.UtcNow >= nextCheck)
                {
                    nextCheck = DateTime.UtcNow.AddHours(1);
                    try { latest = AppRelease.Parse(await http.GetStringAsync(LatestRelease, token)); }
                    catch (Exception e) when (!token.IsCancellationRequested)
                    {
                        Program.Log($"Could not check for Screen Time updates: {e.Message}");
                    }
                    Publish(false);
                }
                if (install && Available is { } release)
                {
                    try
                    {
                        Publish(true);
                        await Install(release, token);
                        return;
                    }
                    catch (Exception e) when (!token.IsCancellationRequested)
                    {
                        Program.Log($"Could not install Screen Time {release.Version}: {e.Message}", EventLogEntryType.Error);
                        Publish(false);
                    }
                }
            }
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            // Update problems must never stop screen time enforcement.
            Program.Log($"Automatic updates stopped: {e}", EventLogEntryType.Error);
        }
        catch (OperationCanceledException) { }
    }

    private AppRelease? Available =>
        latest is { } release && release.Version != failed && AppRelease.IsNewer(release.Version, Installed) ? release : null;

    private void Publish(bool installing) => broker.SetUpdate(JsonSerializer.Serialize(new
    {
        installed_version = Installed, latest_version = Available?.Version ?? Installed, title = "Screen Time",
        release_summary = Available?.Summary ?? "", release_url = latest?.Url ?? "https://github.com/tlrdstd/screen-time/releases", in_progress = installing
    }));

    private async Task Install(AppRelease release, CancellationToken token)
    {
        Secure();
        var expected = AppRelease.ParseHash(await http.GetStringAsync(release.HashUrl, token)) ??
            throw new InvalidDataException("The release checksum is invalid.");
        var zip = Path.Combine(Folder, AppRelease.ZipName);
        await using (var download = await http.GetStreamAsync(release.ZipUrl, token))
        await using (var file = File.Create(zip))
            await download.CopyToAsync(file, token);
        await using (var file = File.OpenRead(zip))
            if (Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token)) != expected)
                throw new InvalidDataException("The downloaded release does not match its checksum.");
        var staging = Path.Combine(Folder, "staging");
        if (Directory.Exists(staging))
            Directory.Delete(staging, true);
        ZipFile.ExtractToDirectory(zip, staging);

        // Run the installed updater from outside the app folder so it can replace that folder.
        var script = Path.Combine(Folder, "update.ps1");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "update.ps1"), script, true);
        var start = new ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Folder };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
            script, "-Source", Path.Combine(staging, "win-x64"), "-Version", release.Version })
            start.ArgumentList.Add(argument);
        using var updater = Process.Start(start) ?? throw new InvalidOperationException("Could not start the updater.");
        Program.Log($"Installing Screen Time {release.Version}.", EventLogEntryType.Information);
    }

    internal static void ReportStarted()
    {
        try
        {
            Secure();
            File.WriteAllText(Path.Combine(Folder, "started-version"), Installed);
        }
        catch (Exception e)
        {
            Program.Log($"Could not record the running Screen Time version: {e.Message}");
        }
    }

    // Standard users can create folders in ProgramData, so replace any folder this service did not create.
    private static void Secure()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            security.AddAccessRule(new(new SecurityIdentifier(sid, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
                AccessControlType.Allow));
        foreach (var folder in new[] { new DirectoryInfo(Root), new DirectoryInfo(Folder) })
        {
            for (var attempt = 0; !Trusted(folder); attempt++)
            {
                if (attempt == 2)
                    throw new UnauthorizedAccessException($"{folder.FullName} is not owned by the system.");
                if (folder.Exists)
                    folder.Delete(true);
                folder.Create(security);
                folder.Refresh();
            }
            folder.SetAccessControl(security);
        }
    }

    private static bool Trusted(DirectoryInfo folder) =>
        folder.Exists && !folder.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
        folder.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner &&
        (owner.IsWellKnown(WellKnownSidType.LocalSystemSid) || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));

    public void Dispose() => http.Dispose();
}
