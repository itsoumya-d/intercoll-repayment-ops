using Xunit;
using Intercoll.RepaymentOps.Api;

namespace Intercoll.RepaymentOps.Tests;

public class CountryPackUsTests
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);
    private static readonly DateOnly Start = Today.AddDays(1);
    private readonly RepaymentService _svc = new();

    private static DebtAccount UsAccount(decimal disposableWeekly, decimal balance = 2400m,
        decimal arrears = 200m, HardshipStatus hardship = HardshipStatus.None, bool disputed = false) =>
        new("US-1", "US Example", balance, arrears, disposableWeekly, 0m, hardship, disputed);

    // Worked case at protected floor: https://www.dol.gov/agencies/whd/fact-sheets/30-cppa
    // Weekly disposable earnings <= $217.50 (30 * $7.25) -> $0.00
    [Fact]
    public void UsCcpa_BelowProtectedWeeklyFloor_ReturnsZero()
    {
        Assert.Equal(0m, _svc.AffordableAmount(UsAccount(200m), country: "us"));
        Assert.Equal(0m, _svc.AffordableAmount(UsAccount(217.50m), country: "us"));
    }

    // DOL Fact Sheet #30 worked example: https://www.dol.gov/agencies/whd/fact-sheets/30-cppa
    // Weekly disposable earnings $233.00 -> $15.50 ($233.00 - $217.50)
    [Fact]
    public void UsCcpa_MiddleBracketWorkedExample_ReturnsAmountOverFloor()
    {
        var amount = _svc.AffordableAmount(UsAccount(233m), country: "us");
        Assert.Equal(15.50m, amount);

        var plan = _svc.BuildPlan(UsAccount(233m, balance: 31m), new(50m, PlanFrequency.Weekly, Start), country: "us");
        Assert.Equal(15.50m, plan.ScheduledPayment);
        Assert.Equal(2, plan.Instalments);
    }

    // DOL Fact Sheet #30 worked example: https://www.dol.gov/agencies/whd/fact-sheets/30-cppa
    // Weekly disposable earnings $368.00 -> $92.00 (25% * $368.00)
    [Fact]
    public void UsCcpa_UpperBracketWorkedExample_ReturnsTwentyFivePercent()
    {
        var amount = _svc.AffordableAmount(UsAccount(368m), country: "us");
        Assert.Equal(92.00m, amount);
    }

    // CFPB Regulation F 12 CFR 1006.14(b)(2)(i)(B): https://www.ecfr.gov/current/title-12/chapter-X/part-1006/subpart-B/section-1006.14
    // Wait 7 consecutive days after a telephone conversation about the debt
    [Fact]
    public void UsRegF_TelephoneCooldown_HoldsWithinSevenDays()
    {
        var withinWindow = _svc.Summarise(UsAccount(368m), activePlan: false, daysSinceContact: 4, country: "us");
        Assert.Contains("Hold telephone contact", withinWindow.NextAction);

        var afterWindow = _svc.Summarise(UsAccount(368m), activePlan: false, daysSinceContact: 7, country: "us");
        Assert.Contains("Contact customer", afterWindow.NextAction);
    }

    // CFPB Regulation F 12 CFR 1006.38: https://www.ecfr.gov/current/title-12/chapter-X/part-1006/subpart-B/section-1006.38
    [Fact]
    public void UsRegF_Dispute_BlocksPlanAndPausesCollection()
    {
        var disputed = UsAccount(368m, disputed: true);
        Assert.Throws<InvalidOperationException>(() =>
            _svc.BuildPlan(disputed, new(92m, PlanFrequency.Weekly, Start), country: "us"));
        var summary = _svc.Summarise(disputed, activePlan: false, daysSinceContact: 10, country: "us");
        Assert.Contains("Pause collection", summary.NextAction);
    }

    [Fact]
    public void CountrySelection_UnknownOrEmptyOrMalformed_ThrowsClearError()
    {
        Assert.Throws<ArgumentException>(() => _svc.AffordableAmount(UsAccount(368m), country: "fr"));
        Assert.Throws<ArgumentException>(() => _svc.AffordableAmount(UsAccount(368m), country: ""));
        Assert.Throws<NotSupportedException>(() => _svc.ApplyBreathingSpace(UsAccount(368m), Today, 30, country: "us"));
        Assert.Throws<NotSupportedException>(() => _svc.IsWriteOffEligible(UsAccount(368m), 6, true, country: "us"));

        var tempDir = Path.Combine(Path.GetTempPath(), $"pack-test-{Guid.NewGuid():N}");
        var badDir = Path.Combine(tempDir, "xx");
        Directory.CreateDirectory(badDir);
        File.WriteAllText(Path.Combine(badDir, "rules.json"), "{ invalid json");
        try
        {
            var customSvc = new RepaymentService(new CountryRulePackLoader(tempDir));
            Assert.Throws<InvalidDataException>(() => customSvc.AffordableAmount(UsAccount(368m), country: "xx"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
