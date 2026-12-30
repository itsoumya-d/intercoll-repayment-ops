using System.Text.Json;
using Intercoll.RepaymentOps.Api;
using Xunit;

namespace Intercoll.RepaymentOps.Tests;

public sealed class VerifyRepairServiceTests
{
    private readonly VerifyRepairService _service = new();

    private static DebtAccount CleanAccount() =>
        new("ACC-100", "Alex", 1200m, 200m, 900m, 500m, HardshipStatus.None);

    private static RepaymentPlan CleanPlan() =>
        new(
            AccountId: "ACC-100",
            ScheduledPayment: 100m,
            Frequency: PlanFrequency.Monthly,
            Instalments: 12,
            TotalRepayable: 1200m,
            FirstPayment: new DateOnly(2026, 1, 15),
            FinalPayment: new DateOnly(2026, 12, 15),
            Rationale: "Affordability verified.");

    [Fact]
    public void ValidPlan_Scores100AndPasses()
    {
        var report = _service.Verify(CleanPlan(), CleanAccount());

        Assert.Equal(100.0, report.Score);
        Assert.True(report.Passed);
        Assert.Empty(report.MechanicalIssues);
        Assert.Empty(report.HumanReport);
    }

    [Fact]
    public void BrokenPlan_RepairsToPassAndWritesJsonlLedger()
    {
        var account = CleanAccount();
        var broken = new RepaymentPlan(
            AccountId: " ACC-100 ",
            ScheduledPayment: 1500m, // exceeds balance
            Frequency: PlanFrequency.Monthly,
            Instalments: 0, // out of range
            TotalRepayable: 999m, // wrong math
            FirstPayment: new DateOnly(2026, 2, 1),
            FinalPayment: new DateOnly(2026, 1, 1), // before first payment
            Rationale: "   ");

        var before = _service.Verify(broken, account);
        Assert.True(before.Score < 85.0);
        Assert.False(before.Passed);

        var ledgerPath = Path.Combine(Path.GetTempPath(), $"vr-ledger-{Guid.NewGuid():N}.jsonl");
        try
        {
            var result = _service.Repair(broken, account, ledgerPath);

            Assert.Equal(100.0, result.Report.Score);
            Assert.True(result.Report.Passed);
            Assert.Equal("ACC-100", result.Plan.AccountId);
            Assert.Equal(1, result.Plan.Instalments);
            Assert.Equal(1200m, result.Plan.ScheduledPayment);
            Assert.Equal(1200m, result.Plan.TotalRepayable);
            Assert.Equal(new DateOnly(2026, 2, 1), result.Plan.FinalPayment);

            var lines = File.ReadAllLines(ledgerPath);
            Assert.InRange(lines.Length, 1, 3);
            var first = JsonSerializer.Deserialize<RepairLedgerEntry>(lines[0]);
            Assert.NotNull(first);
            Assert.Equal(before.Score, first!.ScoreBefore);
            var last = JsonSerializer.Deserialize<RepairLedgerEntry>(lines[^1]);
            Assert.Equal(100.0, last!.ScoreAfter);
        }
        finally
        {
            if (File.Exists(ledgerPath))
            {
                File.Delete(ledgerPath);
            }
        }
    }

    [Fact]
    public void DisputedAccount_IsReportedAndLeftUntouched()
    {
        var disputed = CleanAccount() with { Disputed = true };
        var plan = CleanPlan();

        var result = _service.Repair(plan, disputed);

        Assert.False(result.Report.Passed);
        Assert.Equal(80.0, result.Report.Score);
        Assert.Equal(plan, result.Plan);
        Assert.Contains(result.Report.HumanReport, msg => msg.Contains("dispute", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BreathingSpaceAccount_IsReportedAndLeftUntouched()
    {
        var breathing = CleanAccount() with { Hardship = HardshipStatus.BreathingSpace };
        var plan = CleanPlan();

        var result = _service.Repair(plan, breathing);

        Assert.False(result.Report.Passed);
        Assert.Equal(80.0, result.Report.Score);
        Assert.Equal(plan, result.Plan);
        Assert.Contains(result.Report.HumanReport, msg => msg.Contains("BreathingSpace", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BlankAccountId_IsReportedAsHumanFault()
    {
        var plan = CleanPlan() with { AccountId = "   " };

        var result = _service.Repair(plan, CleanAccount());

        Assert.False(result.Report.Passed);
        Assert.Equal("   ", result.Plan.AccountId);
        Assert.Contains(result.Report.HumanReport, msg => msg.Contains("AccountId", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MissingRubricFile_ThrowsFileNotFoundException()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"missing-rubric-{Guid.NewGuid():N}.json");
        Assert.Throws<FileNotFoundException>(() => _service.LoadRubric(missing));
    }

    [Fact]
    public void Repair_CapsAtThreeRoundsAndIsIdempotent()
    {
        var broken = CleanPlan() with { TotalRepayable = 1m };
        var first = _service.Repair(broken, CleanAccount(), maxRounds: 10);
        var second = _service.Repair(first.Plan, CleanAccount(), maxRounds: 10);

        Assert.InRange(first.Ledger.Count, 1, 3);
        Assert.Equal(first.Plan, second.Plan);
        Assert.Equal(first.Report.Score, second.Report.Score);
    }
}
