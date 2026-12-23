using System.Text.Json;

namespace Intercoll.RepaymentOps.Api;

public sealed record FreshnessReport(
    string Country,
    string TimeZoneId,
    bool IsStale,
    IReadOnlyList<string> Warnings);

public sealed class SourceFreshnessWatcher
{
    private readonly CountryRulePackLoader _packs;
    private readonly string _watchFile;
    private readonly IConfiguration? _configuration;

    public SourceFreshnessWatcher(
        CountryRulePackLoader packs,
        IConfiguration? configuration = null,
        string? watchFilePath = null)
    {
        _packs = packs;
        _configuration = configuration;
        _watchFile = string.IsNullOrWhiteSpace(watchFilePath)
            ? ResolveDefaultWatchFile()
            : watchFilePath;
    }

    public FreshnessReport Check(string? countryOverride = null, string? timeZoneOverride = null)
    {
        var country = (countryOverride
            ?? _configuration?["RepaymentOps:Country"]
            ?? CountryRulePackLoader.DefaultCountry).Trim().ToLowerInvariant();
        var tz = ResolveTimeZone(timeZoneOverride ?? _configuration?["RepaymentOps:TimeZone"]);
        var warnings = new List<string>();
        var isStale = false;

        if (!File.Exists(_watchFile))
            return new FreshnessReport(country, tz.Id, false, warnings);

        CountryRulePack pack;
        try
        {
            pack = _packs.Load(country);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException)
        {
            warnings.Add($"Unable to load rules for '{country}': {ex.Message}");
            return new FreshnessReport(country, tz.Id, false, warnings);
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(_watchFile));
            if (!doc.RootElement.TryGetProperty("sources", out var sources) || sources.ValueKind != JsonValueKind.Object)
            {
                warnings.Add($"Watch file '{_watchFile}' is missing a 'sources' object.");
                return new FreshnessReport(country, tz.Id, false, warnings);
            }

            foreach (var rule in pack.Rules)
            {
                if (!sources.TryGetProperty(rule.Id, out var watchEntry)) continue;
                if (!watchEntry.TryGetProperty("last_changed_on", out var changedEl)) continue;
                var changedStr = changedEl.GetString();
                if (!DateOnly.TryParse(rule.CheckedOn, out var ruleDate) || !DateOnly.TryParse(changedStr, out var changedDate))
                    continue;
                if (changedDate > ruleDate)
                {
                    isStale = true;
                    warnings.Add(
                        $"Rule '{rule.Id}' ({country}, tz {tz.Id}) checked on {ruleDate:yyyy-MM-dd} is older than source change on {changedDate:yyyy-MM-dd} ({rule.SourceUrl}).");
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            warnings.Add($"Could not parse watch file '{_watchFile}': {ex.Message}");
        }

        return new FreshnessReport(country, tz.Id, isStale, warnings);
    }

    private static TimeZoneInfo ResolveTimeZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return TimeZoneInfo.Local;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id.Trim()); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.Local; }
        catch (InvalidTimeZoneException) { return TimeZoneInfo.Local; }
    }

    private static string ResolveDefaultWatchFile()
    {
        foreach (var seed in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(seed);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, "watch", "latest.json");
                if (File.Exists(candidate)) return candidate;
                if (File.Exists(Path.Combine(dir.FullName, "sources.lock.json"))) return candidate;
                dir = dir.Parent;
            }
        }
        return Path.Combine(Directory.GetCurrentDirectory(), "watch", "latest.json");
    }
}
