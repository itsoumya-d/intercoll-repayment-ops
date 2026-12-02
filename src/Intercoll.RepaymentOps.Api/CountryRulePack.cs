using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Intercoll.RepaymentOps.Api;

public sealed record RuleEntry(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("decides")] string Decides,
    [property: JsonPropertyName("values")] JsonElement Values,
    [property: JsonPropertyName("source_url")] string? SourceUrl,
    [property: JsonPropertyName("checked_on")] string CheckedOn);

public sealed record CountryRulePack(
    [property: JsonPropertyName("country")] string Country,
    [property: JsonPropertyName("currency")] string Currency,
    [property: JsonPropertyName("rules")] IReadOnlyList<RuleEntry> Rules)
{
    public RuleEntry? FindRule(string id) =>
        Rules.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));

    public RuleEntry RequireRule(string id, string operationName) =>
        FindRule(id) ?? throw new NotSupportedException(
            $"Country pack '{Country}' does not define rule '{id}' required for {operationName}.");
}

public sealed class CountryRulePackLoader
{
    public const string DefaultCountry = "nz";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly string _packsRoot;
    private readonly ConcurrentDictionary<string, CountryRulePack> _cache = new(StringComparer.OrdinalIgnoreCase);

    public CountryRulePackLoader(string? packsDirectory = null)
    {
        _packsRoot = string.IsNullOrWhiteSpace(packsDirectory)
            ? ResolveDefaultPacksDirectory()
            : packsDirectory;
    }

    public CountryRulePack Load(string country)
    {
        if (string.IsNullOrWhiteSpace(country))
            throw new ArgumentException("Country code cannot be empty.", nameof(country));

        var normalized = country.Trim().ToLowerInvariant();
        if (normalized.Any(c => !char.IsAsciiLetter(c)) || normalized.Length is < 2 or > 8)
            throw new ArgumentException($"Unsupported country code '{country}'.", nameof(country));

        return _cache.GetOrAdd(normalized, ReadPackFromDisk);
    }

    private CountryRulePack ReadPackFromDisk(string normalizedCountry)
    {
        var filePath = Path.Combine(_packsRoot, normalizedCountry, "rules.json");
        if (!File.Exists(filePath))
            throw new ArgumentException($"Unknown country pack '{normalizedCountry}'. Expected '{filePath}'.", nameof(normalizedCountry));

        try
        {
            var raw = File.ReadAllText(filePath);
            var pack = JsonSerializer.Deserialize<CountryRulePack>(raw, JsonOptions)
                ?? throw new InvalidDataException($"Country pack '{normalizedCountry}' deserialized to null.");

            if (string.IsNullOrWhiteSpace(pack.Country) || pack.Rules is null || pack.Rules.Count == 0)
                throw new InvalidDataException($"Country pack '{normalizedCountry}' must declare country and non-empty rules.");

            foreach (var rule in pack.Rules)
            {
                if (string.IsNullOrWhiteSpace(rule.Id) || rule.Values.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException($"Malformed rule entry in pack '{normalizedCountry}'.");
            }

            return pack;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Malformed JSON in country pack '{normalizedCountry}': {ex.Message}", ex);
        }
    }

    private static string ResolveDefaultPacksDirectory()
    {
        foreach (var seed in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(seed);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, "packs");
                if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, DefaultCountry, "rules.json")))
                    return candidate;
                dir = dir.Parent;
            }
        }

        throw new DirectoryNotFoundException("Could not locate 'packs' directory containing baseline country rules.");
    }
}
