using Xunit;
using Intercoll.RepaymentOps.Api;

namespace Intercoll.RepaymentOps.Tests;

public class CountryPackSgTests
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);
    private static readonly DateOnly Start = Today.AddDays(1);
    private readonly RepaymentService _svc = new();

    private const string MasUrl = "https://www.mas.gov.sg/news/media-releases/2017/new-measure-to-help-individuals-manage-unsecured-debts";

    private static DebtAccount SgAccount(decimal weeklyIncome, decimal essentialSpend, decimal balance = 2400m,
        decimal arrears = 200m, HardshipStatus hardship = HardshipStatus.None, bool disputed = false) =>
        new("SG-1", "SG Example", balance, arrears, weeklyIncome, essentialSpend, hardship, disputed);

    // MAS Credit Limit Management Measure (2017 release, para 2): where outstanding
    // unsecured debts exceed 6x monthly income, FIs must not grant facilities causing
    // total credit limit to exceed 12x monthly income -> https://www.mas.gov.sg/news/media-releases/2017/new-measure-to-help-individuals-manage-unsecured-debts
    [Fact]
    public void SgAffordability_StandardAndHardshipSurplusShares()
    {
        // Surplus = 1000 - 600 = 400/week; repo-policy shares for SG pack: 0.5 standard, 0.25 hardship (same structure as NZ pack).
        Assert.Equal(200.00m, _svc.AffordableAmount(SgAccount(1000m, 600m), country: "sg"));
        Assert.Equal(100.00m, _svc.AffordableAmount(
            SgAccount(1000m, 600m, hardship: HardshipStatus.FinancialHardship), country: "sg"));
        Assert.Equal(0m, _svc.AffordableAmount(SgAccount(600m, 600m), country: "sg"));
    }

    [Fact]
    public void SgUnsecuredCap_AtTriggerBoundaryNotExceeded()
    {
        // Weekly 750 -> monthly 750*52/12 = 3250.00; balance 19500 = exactly 6x monthly.
        // MAS trigger is "exceeds" six times, so exactly 6x does not trigger.
        var result = _svc.EvaluateUnsecuredDebtCap(SgAccount(750m, 0m, balance: 19500m), country: "sg");
        Assert.Equal(3250.00m, result.MonthlyIncome);
        Assert.Equal(6m, result.MultipleOfMonthlyIncome);
        Assert.False(result.TriggerExceeded);
        Assert.Equal(19500m, result.HeadroomToAbsoluteCap);
    }

    [Fact]
    public void SgUnsecuredCap_AboveTriggerAndAboveAbsoluteCap()
    {
        var aboveTrigger = _svc.EvaluateUnsecuredDebtCap(SgAccount(750m, 0m, balance: 26000m), country: "sg");
        Assert.True(aboveTrigger.TriggerExceeded);
        Assert.Equal(13000m, aboveTrigger.HeadroomToAbsoluteCap);

        var aboveCap = _svc.EvaluateUnsecuredDebtCap(SgAccount(750m, 0m, balance: 45500m), country: "sg");
        Assert.True(aboveCap.TriggerExceeded);
        Assert.Equal(0m, aboveCap.HeadroomToAbsoluteCap);
    }

    [Fact]
    public void SgIndustryLimit_RuleValuesFromMasRelease()
    {
        // MAS release para 3: highly indebted borrowers are those with outstanding
        // unsecured debts exceeding their annual income (= 12x monthly income).
        var pack = new CountryRulePackLoader().Load("sg");
        var rule = pack.RequireRule("sg-industry-borrowing-limit", "industry borrowing limit");
        Assert.Equal(12m, rule.Values.GetProperty("annualIncomeMultiple").GetDecimal());
        Assert.Equal(MasUrl, rule.SourceUrl);
    }

    [Fact]
    public void SgDispute_StillBlocksPlanByDefault()
    {
        // No sg dispute rule is pinned (no official SG dispute-pause page was read);
        // the service default blocks plans while disputed, as for nz/us packs without the rule.
        var disputed = SgAccount(1000m, 600m, disputed: true);
        Assert.Throws<InvalidOperationException>(() =>
            _svc.BuildPlan(disputed, new(200m, PlanFrequency.Weekly, Start), country: "sg"));
    }

    [Fact]
    public void SgBreathingSpaceAndWriteOff_NotSupportedNotInvented()
    {
        Assert.Throws<NotSupportedException>(() =>
            _svc.ApplyBreathingSpace(SgAccount(1000m, 600m), Today, 30, country: "sg"));
        Assert.Throws<NotSupportedException>(() =>
            _svc.IsWriteOffEligible(SgAccount(1000m, 600m), 6, true, country: "sg"));
    }

    [Fact]
    public void CountrySelection_SgUnknownStillClearError()
    {
        Assert.Throws<ArgumentException>(() => _svc.AffordableAmount(SgAccount(1000m, 600m), country: "fr"));
        Assert.Throws<ArgumentException>(() => _svc.EvaluateUnsecuredDebtCap(SgAccount(750m, 0m), country: "xx"));
    }
}
