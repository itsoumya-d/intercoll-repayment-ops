namespace Intercoll.RepaymentOps.Tests;

using System.Text.Json;
using Intercoll.RepaymentOps.Api;
using Xunit;

public class RuleDistillationServiceTests
{
    private static readonly CountryRulePack NzPack = new("nz", "NZD", [
        new("nz-affordability-cap", "Maximum weekly affordable share of positive income surplus",
            JsonDocument.Parse("""{"mode":"surplus_share","standardSurplusShare":0.5,"hardshipSurplusShare":0.25}""").RootElement.Clone(),
            "internal-policy://nz/repayment-affordability", "2026-12-02"),
        new("nz-breathing-space-window", "Breathing space moratorium day bounds",
            JsonDocument.Parse("""{"minDays":7,"maxDays":90,"defaultDays":30}""").RootElement.Clone(),
            "internal-policy://nz/breathing-space", "2026-12-02"),
        new("nz-dispute-collection-hold", "Freeze payment plans while an account dispute is active",
            JsonDocument.Parse("""{"pauseCollectionOnDispute":true,"blockPlanOnDispute":true}""").RootElement.Clone(),
            "internal-policy://nz/dispute-hold", "2026-12-02")
    ]);

    private readonly RuleDistillationService _svc = new();

    [Fact]
    public void DistillOverrides_InfersTighterRules_AndMatchesObservedOutcomes()
    {
        ObservedDecision[] obs = [
            new("OBS-1", HardshipStatus.None, false, 400m, 140m, null, DecisionOutcome.Approved),
            new("OBS-2", HardshipStatus.None, false, 400m, 180m, null, DecisionOutcome.Rejected),
            new("OBS-3", HardshipStatus.FinancialHardship, false, 400m, 60m, null, DecisionOutcome.Approved),
            new("OBS-4", HardshipStatus.FinancialHardship, false, 400m, 96m, null, DecisionOutcome.Rejected),
            new("OBS-5", HardshipStatus.BreathingSpace, false, 0m, 0m, 45, DecisionOutcome.Approved),
            new("OBS-6", HardshipStatus.BreathingSpace, false, 0m, 0m, 75, DecisionOutcome.Rejected),
        ];

        var report = _svc.DistillOverrides(NzPack, obs);
        Assert.Equal(6, report.ObservationsEvaluated);
        Assert.Equal(3, report.MatchedBefore);
        Assert.Equal(6, report.MatchedAfter);
        Assert.Equal(3, report.Overrides.Count);
        Assert.Equal(0.35m, report.Overrides.Single(o => o.Field == "standardSurplusShare").ProposedValue.GetDecimal());
        Assert.Equal(0.15m, report.Overrides.Single(o => o.Field == "hardshipSurplusShare").ProposedValue.GetDecimal());
        Assert.Equal(45, report.Overrides.Single(o => o.Field == "maxDays").ProposedValue.GetInt32());
        Assert.Empty(report.Escalations);

        var patched = _svc.ApplyPatch(NzPack, report);
        Assert.Equal(0.35m, patched.RequireRule("nz-affordability-cap", "test").Values.GetProperty("standardSurplusShare").GetDecimal());
        Assert.Equal(0.5m, NzPack.RequireRule("nz-affordability-cap", "test").Values.GetProperty("standardSurplusShare").GetDecimal());
    }

    [Fact]
    public void DistillOverrides_ReturnsEmptyPatch_WhenObservationsAreEmpty()
    {
        var report = _svc.DistillOverrides(NzPack, []);
        Assert.Equal(0, report.ObservationsEvaluated);
        Assert.Empty(report.Overrides);
        Assert.Empty(report.Escalations);
        Assert.Equal(64, report.PatchDigest.Length);
    }

    [Fact]
    public void DistillOverrides_ThrowsArgumentException_OnMalformedObservations()
    {
        Assert.Throws<ArgumentException>(() => _svc.DistillOverrides(NzPack, [new("", HardshipStatus.None, false, 200m, 50m, null, DecisionOutcome.Approved)]));
        Assert.Throws<ArgumentException>(() => _svc.DistillOverrides(NzPack, [new("O1", HardshipStatus.None, false, 200m, -10m, null, DecisionOutcome.Approved)]));
        Assert.Throws<ArgumentException>(() => _svc.DistillOverrides(NzPack, [new("O2", HardshipStatus.None, false, -100m, 10m, null, DecisionOutcome.Approved)]));
        Assert.Throws<ArgumentException>(() => _svc.DistillOverrides(NzPack, [new("O3", HardshipStatus.BreathingSpace, false, 0m, 0m, 0, DecisionOutcome.Approved)]));
    }

    [Fact]
    public void DistillOverrides_HandlesExactBoundaryThresholds_WithoutZeroDivision()
    {
        ObservedDecision[] obs = [
            new("OBS-ZERO", HardshipStatus.None, false, 0m, 0m, null, DecisionOutcome.Rejected),
            new("OBS-EXACT", HardshipStatus.None, false, 500m, 250m, null, DecisionOutcome.Approved),
            new("OBS-DAY1", HardshipStatus.BreathingSpace, false, 0m, 0m, 7, DecisionOutcome.Approved),
        ];
        var report = _svc.DistillOverrides(NzPack, obs);
        Assert.Equal(3, report.MatchedBefore);
        Assert.Equal(3, report.MatchedAfter);
        Assert.Empty(report.Overrides);
    }

    [Fact]
    public void DistillFromDirectory_ThrowsClearError_WhenBasePackMissingOrCorrupt()
    {
        Assert.Throws<ArgumentException>(() => _svc.DistillFromDirectory(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}"), "nz", []));
        var tempDir = Path.Combine(Path.GetTempPath(), $"corrupt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempDir, "nz"));
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "nz", "rules.json"), "{bad-json");
            var ex = Assert.Throws<InvalidDataException>(() => _svc.DistillFromDirectory(tempDir, "nz", []));
            Assert.Contains("Malformed JSON", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally { Directory.Delete(tempDir, recursive: true); }
    }

    [Fact]
    public void ApplyPatch_IsIdempotent_AndNeverWeakensStatutoryDisputeHold()
    {
        ObservedDecision[] obs = [
            new("OBS-DISP", HardshipStatus.None, true, 400m, 50m, null, DecisionOutcome.Approved),
            new("OBS-TIGHT", HardshipStatus.None, false, 400m, 120m, null, DecisionOutcome.Approved),
            new("OBS-OVER", HardshipStatus.None, false, 400m, 160m, null, DecisionOutcome.Rejected),
        ];
        var report = _svc.DistillOverrides(NzPack, obs);
        Assert.Contains(report.Escalations, e => e.Contains("dispute", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(report.Overrides, o => o.Field == "blockPlanOnDispute");

        var once = _svc.ApplyPatch(NzPack, report);
        var twice = _svc.ApplyPatch(once, report);
        Assert.True(twice.RequireRule("nz-dispute-collection-hold", "test").Values.GetProperty("blockPlanOnDispute").GetBoolean());
        Assert.Equal(
            once.RequireRule("nz-affordability-cap", "test").Values.GetRawText(),
            twice.RequireRule("nz-affordability-cap", "test").Values.GetRawText());
        Assert.True(report.MatchedAfter > report.MatchedBefore);
    }

    [Fact]
    public void DistillOverrides_ComputesStableSha256PatchDigest_AcrossIdenticalRuns()
    {
        ObservedDecision[] obs = [
            new("OBS-A", HardshipStatus.None, false, 500m, 150m, null, DecisionOutcome.Approved),
            new("OBS-B", HardshipStatus.None, false, 500m, 200m, null, DecisionOutcome.Rejected),
        ];
        var r1 = _svc.DistillOverrides(NzPack, obs);
        var r2 = _svc.DistillOverrides(NzPack, obs);
        Assert.Equal(r1.PatchDigest, r2.PatchDigest);
        Assert.Equal(64, r1.PatchDigest.Length);
        Assert.Equal(1, r1.MatchedBefore);
        Assert.Equal(2, r1.MatchedAfter);
    }
}
