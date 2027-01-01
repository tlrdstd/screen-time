using System.Text.Json;

namespace ScreenTime;

public sealed record AppRelease(string Version, string Url, string Summary, string ZipUrl, string HashUrl)
{
    public const string ZipName = "screen-time-win-x64.zip";

    public static AppRelease? Parse(string payload)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        var tag = Text(root, "tag_name");
        var url = Text(root, "html_url");
        if (tag is null || ParseVersion(tag) is null || url is null ||
            !root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return null;
        var downloads = assets.EnumerateArray().Where(a => Text(a, "name") is not null && Text(a, "browser_download_url") is not null)
            .GroupBy(a => Text(a, "name")!).ToDictionary(g => g.Key, g => Text(g.First(), "browser_download_url")!);
        var summary = Text(root, "body") ?? "";
        return downloads.TryGetValue(ZipName, out var zip) && downloads.TryGetValue($"{ZipName}.sha256", out var hash) ?
            new(tag.TrimStart('v'), url, summary.Length > 250 ? summary[..250] : summary, zip, hash) : null;
    }

    public static bool IsNewer(string latest, string installed) =>
        ParseVersion(latest) is { } next && (ParseVersion(installed) is not { } current || next > current);

    public static string? ParseHash(string payload) =>
        payload.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() is { Length: 64 } hash &&
        hash.All(Uri.IsHexDigit) ? hash.ToLowerInvariant() : null;

    private static System.Version? ParseVersion(string value)
    {
        var text = value.TrimStart('v');
        return text.Split('.') is { Length: 3 } parts && parts.All(p => p.Length > 0 && p.All(char.IsAsciiDigit)) &&
            System.Version.TryParse(text, out var version) ? version : null;
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : null;
}
