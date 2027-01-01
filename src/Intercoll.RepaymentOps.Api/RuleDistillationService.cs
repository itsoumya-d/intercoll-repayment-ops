using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Intercoll.RepaymentOps.Api;

public enum DecisionOutcome { Approved, Rejected }

public sealed record ObservedDecision(
    string CaseId, HardshipStatus Hardship, bool Disputed,
    decimal WeeklySurplus, decimal WeeklyPayment, int? BreathingSpaceDays,
    DecisionOutcome Outcome);

public sealed record RuleOverride(
    string RuleId, string Field, JsonElement PreviousValue,
    JsonElement ProposedValue, string Reason, int EvidenceCount);

public sealed record RuleDistillationReport(
    string Country, int ObservationsEvaluated, int MatchedBefore, int MatchedAfter,
    IReadOnlyList<RuleOverride> Overrides, IReadOnlyList<string> Escalations, string PatchDigest);

public sealed class RuleDistillationService
{
    private static readonly HashSet<string> ProtectedHoldFields =
        new(StringComparer.OrdinalIgnoreCase) { "blockPlanOnDispute", "pauseCollectionOnDispute" };

    public RuleDistillationReport DistillFromDirectory(
        string packsDirectory, string country, IReadOnlyList<ObservedDecision> observations) =>
        DistillOverrides(new CountryRulePackLoader(packsDirectory).Load(country), observations);

    public RuleDistillationReport DistillOverrides(
        CountryRulePack basePack, IReadOnlyList<ObservedDecision> observations)
    {
        ArgumentNullException.ThrowIfNull(basePack);
        ArgumentNullException.ThrowIfNull(observations);
        foreach (var obs in observations)
        {
            if (string.IsNullOrWhiteSpace(obs.CaseId)) throw new ArgumentException("Observation CaseId cannot be blank.");
            if (obs.WeeklySurplus < 0m) throw new ArgumentException($"Observation '{obs.CaseId}' has negative WeeklySurplus.");
            if (obs.WeeklyPayment < 0m) throw new ArgumentException($"Observation '{obs.CaseId}' has negative WeeklyPayment.");
            if (obs.BreathingSpaceDays is <= 0) throw new ArgumentException($"Observation '{obs.CaseId}' has non-positive BreathingSpaceDays.");
        }

        var overrides = new List<RuleOverride>();
        var escalations = new List<string>();
        if (observations.Count == 0)
            return new(basePack.Country, 0, 0, 0, overrides, escalations, ComputeDigest(basePack.Country, overrides, escalations));

        var matchedBefore = observations.Count(o => PredictApproved(basePack, o) == (o.Outcome == DecisionOutcome.Approved));
        DistillDisputeEscalations(basePack, observations, escalations);
        DistillAffordability(basePack, observations, overrides, escalations);
        DistillBreathingSpace(basePack, observations, overrides);

        var draft = new RuleDistillationReport(
            basePack.Country, observations.Count, matchedBefore, matchedBefore,
            overrides, escalations, ComputeDigest(basePack.Country, overrides, escalations));
        var patched = ApplyPatch(basePack, draft);
        var matchedAfter = observations.Count(o => PredictApproved(patched, o) == (o.Outcome == DecisionOutcome.Approved));
        return draft with { MatchedAfter = matchedAfter };
    }

    public CountryRulePack ApplyPatch(CountryRulePack basePack, RuleDistillationReport report)
    {
        ArgumentNullException.ThrowIfNull(basePack);
        ArgumentNullException.ThrowIfNull(report);
        var grouped = report.Overrides.GroupBy(o => o.RuleId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var updated = new List<RuleEntry>(basePack.Rules.Count);
        foreach (var rule in basePack.Rules)
        {
            if (!grouped.TryGetValue(rule.Id, out var items)) { updated.Add(rule); continue; }
            var node = JsonNode.Parse(rule.Values.GetRawText()) as JsonObject
                ?? throw new InvalidDataException($"Rule '{rule.Id}' values must be a JSON object.");
            foreach (var ov in items)
            {
                if (ProtectedHoldFields.Contains(ov.Field) &&
                    rule.Values.TryGetProperty(ov.Field, out var cur) &&
                    cur.ValueKind == JsonValueKind.True &&
                    ov.ProposedValue.ValueKind == JsonValueKind.False)
                    throw new InvalidOperationException($"Refusing to weaken protected statutory hold '{rule.Id}.{ov.Field}'.");
                node[ov.Field] = JsonNode.Parse(ov.ProposedValue.GetRawText());
            }
            using var doc = JsonDocument.Parse(node.ToJsonString());
            updated.Add(rule with { Values = doc.RootElement.Clone() });
        }
        return basePack with { Rules = updated };
    }

    private static void DistillDisputeEscalations(
        CountryRulePack pack, IReadOnlyList<ObservedDecision> observations, List<string> escalations)
    {
        var hold = pack.FindRule($"{pack.Country}-dispute-collection-hold");
        if (hold is null || !hold.Values.TryGetProperty("blockPlanOnDispute", out var p) || p.ValueKind != JsonValueKind.True) return;
        foreach (var obs in observations.Where(o => o.Disputed && o.Outcome == DecisionOutcome.Approved))
            escalations.Add($"Case '{obs.CaseId}' approved while disputed; statutory hold 'blockPlanOnDispute' cannot be weakened automatically.");
    }

    private static void DistillAffordability(
        CountryRulePack pack, IReadOnlyList<ObservedDecision> observations, List<RuleOverride> overrides, List<string> escalations)
    {
        var rule = pack.FindRule($"{pack.Country}-affordability-cap");
        if (rule is null) return;
        InferShare(rule, "standardSurplusShare",
            observations.Where(o => !o.Disputed && o.Hardship == HardshipStatus.None && o.WeeklySurplus > 0m).ToList(), overrides, escalations);
        InferShare(rule, "hardshipSurplusShare",
            observations.Where(o => !o.Disputed && o.Hardship is HardshipStatus.FinancialHardship or HardshipStatus.Vulnerability && o.WeeklySurplus > 0m).ToList(), overrides, escalations);
    }

    private static void InferShare(
        RuleEntry rule, string field, List<ObservedDecision> rows, List<RuleOverride> overrides, List<string> escalations)
    {
        if (rows.Count == 0 || !rule.Values.TryGetProperty(field, out var baseProp) || baseProp.ValueKind != JsonValueKind.Number) return;
        var baseCap = baseProp.GetDecimal();
        foreach (var obs in rows.Where(o => o.Outcome == DecisionOutcome.Approved && o.WeeklyPayment / o.WeeklySurplus > baseCap))
            escalations.Add($"Case '{obs.CaseId}' exceeds base '{field}' ({baseCap:0.####}); relaxation requires manual review.");

        var rejected = rows.Where(o => o.Outcome == DecisionOutcome.Rejected)
            .Select(o => o.WeeklyPayment / o.WeeklySurplus).Where(r => r <= baseCap).ToList();
        if (rejected.Count == 0) return;

        var minRejected = rejected.Min();
        var approved = rows.Where(o => o.Outcome == DecisionOutcome.Approved)
            .Select(o => o.WeeklyPayment / o.WeeklySurplus).Where(r => r < minRejected).ToList();
        var candidate = approved.Count > 0
            ? Math.Round(approved.Max(), 4, MidpointRounding.AwayFromZero)
            : Math.Max(0m, Math.Round(minRejected - 0.01m, 4, MidpointRounding.AwayFromZero));
        if (candidate >= baseCap) return;

        overrides.Add(new(rule.Id, field, baseProp.Clone(), ToJsonElement(candidate),
            $"Tightened from {baseCap:0.####} to {candidate:0.####} to match {rejected.Count} rejected case(s) below base cap.", rows.Count));
    }

    private static void DistillBreathingSpace(
        CountryRulePack pack, IReadOnlyList<ObservedDecision> observations, List<RuleOverride> overrides)
    {
        var rule = pack.FindRule($"{pack.Country}-breathing-space-window");
        if (rule is null || !rule.Values.TryGetProperty("minDays", out var minProp) || !rule.Values.TryGetProperty("maxDays", out var maxProp)) return;
        int minDays = minProp.GetInt32(), baseMax = maxProp.GetInt32();
        var rows = observations.Where(o => o.Hardship == HardshipStatus.BreathingSpace && o.BreathingSpaceDays.HasValue).ToList();
        var rejected = rows.Where(o => o.Outcome == DecisionOutcome.Rejected && o.BreathingSpaceDays!.Value <= baseMax)
            .Select(o => o.BreathingSpaceDays!.Value).ToList();
        if (rejected.Count == 0) return;

        var lowRej = rejected.Min();
        var approved = rows.Where(o => o.Outcome == DecisionOutcome.Approved && o.BreathingSpaceDays!.Value < lowRej)
            .Select(o => o.BreathingSpaceDays!.Value).ToList();
        var proposed = approved.Count > 0 ? Math.Max(minDays, approved.Max()) : Math.Max(minDays, lowRej - 1);
        if (proposed >= baseMax) return;

        overrides.Add(new(rule.Id, "maxDays", maxProp.Clone(), ToJsonElement(proposed),
            $"Tightened from {baseMax} to {proposed} days from observed breathing-space decisions.", rows.Count));
    }

    private static bool PredictApproved(CountryRulePack pack, ObservedDecision obs)
    {
        if (obs.Disputed && pack.FindRule($"{pack.Country}-dispute-collection-hold") is { } hold &&
            hold.Values.TryGetProperty("blockPlanOnDispute", out var bp) && bp.ValueKind == JsonValueKind.True)
            return false;

        if (obs.Hardship == HardshipStatus.BreathingSpace && obs.BreathingSpaceDays.HasValue)
        {
            var bs = pack.FindRule($"{pack.Country}-breathing-space-window");
            return bs is not null &&
                obs.BreathingSpaceDays.Value >= bs.Values.GetProperty("minDays").GetInt32() &&
                obs.BreathingSpaceDays.Value <= bs.Values.GetProperty("maxDays").GetInt32();
        }
        if (obs.WeeklySurplus <= 0m) return false;

        var cap = pack.FindRule($"{pack.Country}-affordability-cap");
        var field = obs.Hardship is HardshipStatus.FinancialHardship or HardshipStatus.Vulnerability
            ? "hardshipSurplusShare" : "standardSurplusShare";
        if (cap is null || !cap.Values.TryGetProperty(field, out var cp) || cp.ValueKind != JsonValueKind.Number) return true;
        return obs.WeeklyPayment / obs.WeeklySurplus <= cp.GetDecimal();
    }

    private static JsonElement ToJsonElement<T>(T value)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(value));
        return doc.RootElement.Clone();
    }

    private static string ComputeDigest(string country, IReadOnlyList<RuleOverride> overrides, IReadOnlyList<string> escalations)
    {
        var sb = new StringBuilder(country.ToLowerInvariant());
        foreach (var ov in overrides.OrderBy(o => o.RuleId, StringComparer.Ordinal).ThenBy(o => o.Field, StringComparer.Ordinal))
            sb.Append('|').Append(ov.RuleId).Append(':').Append(ov.Field).Append(':')
              .Append(ov.PreviousValue.GetRawText()).Append("->").Append(ov.ProposedValue.GetRawText());
        foreach (var esc in escalations.OrderBy(e => e, StringComparer.Ordinal))
            sb.Append("|ESC:").Append(esc);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }
}
