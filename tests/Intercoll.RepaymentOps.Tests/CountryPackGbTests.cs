using Xunit;
using Intercoll.RepaymentOps.Api;

namespace Intercoll.RepaymentOps.Tests;

public class CountryPackGbTests
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);
    private static readonly DateOnly Start = Today.AddDays(1);
    private readonly RepaymentService _svc = new();

    private const string DeaUrl = "https://www.gov.uk/government/publications/direct-earnings-attachment-an-employers-guide/direct-earnings-attachment-a-guide-for-employers";
    private const string BreathingSpaceUrl = "https://www.gov.uk/options-for-dealing-with-your-debts/breathing-space";
    private const string FcaConcUrl = "https://www.handbook.fca.org.uk/handbook/CONC/7/14.html";
    private const string DroUrl = "https://www.gov.uk/options-for-dealing-with-your-debts/debt-relief-orders";

    private static DebtAccount GbAccount(decimal weeklyNetIncome, decimal essentialSpend = 0m, decimal balance = 2400m,
        decimal arrears = 200m, HardshipStatus hardship = HardshipStatus.None, bool disputed = false) =>
        new("GB-1", "GB Example", balance, arrears, weeklyNetIncome, essentialSpend, hardship, disputed);

    // Table A standard weekly deduction rates: https://www.gov.uk/government/publications/direct-earnings-attachment-an-employers-guide/direct-earnings-attachment-a-guide-for-employers
    [Theory]
    [InlineData(0, 0)]
    [InlineData(100, 0)]
    [InlineData(160, 4.80)]   // 3%
    [InlineData(220, 11.00)]  // 5%
    [InlineData(270, 18.90)]  // 7%
    [InlineData(375, 41.25)]  // 11%
    [InlineData(520, 78.00)]  // 15%
    [InlineData(600, 120.00)] // 20%
    public void GbDeaStandard_MatchesOfficialTableABrackets(decimal weeklyNet, decimal expectedDeduction)
    {
        // EssentialSpend is intentionally non-zero on high earners to confirm DEA uses net earnings, not surplus.
        var result = _svc.AffordableAmount(GbAccount(weeklyNet, essentialSpend: 300m), country: "gb");
        Assert.Equal(expectedDeduction, result);

        var pack = new CountryRulePackLoader().Load("gb");
        Assert.Equal(DeaUrl, pack.RequireRule("gb-affordability-cap", "affordability").SourceUrl);
    }

    // Protected earnings (60% retained -> max 40% deduction): https://www.gov.uk/government/publications/direct-earnings-attachment-an-employers-guide/direct-earnings-attachment-a-guide-for-employers
    [Fact]
    public void GbDeaStandard_Respects60PercentProtectedEarningsCap()
    {
        var pack = new CountryRulePackLoader().Load("gb");
        var rule = pack.RequireRule("gb-affordability-cap", "affordability");
        Assert.Equal(0.6m, rule.Values.GetProperty("protectedEarningsRatio").GetDecimal());
        Assert.Equal(0.4m, rule.Values.GetProperty("maxDeductionRatio").GetDecimal());

        var deduction = _svc.AffordableAmount(GbAccount(1000m), country: "gb");
        Assert.Equal(200.00m, deduction);
        Assert.True(deduction <= 1000m * 0.4m);
    }

    // Standard Breathing Space lasts up to 60 days: https://www.gov.uk/options-for-dealing-with-your-debts/breathing-space
    [Fact]
    public void GbBreathingSpace_AllowsUpTo60DaysAndRefuses61()
    {
        var pack = new CountryRulePackLoader().Load("gb");
        var rule = pack.RequireRule("gb-breathing-space-window", "breathing space");
        Assert.Equal(BreathingSpaceUrl, rule.SourceUrl);
        Assert.Equal(60, rule.Values.GetProperty("maxDays").GetInt32());
        Assert.Equal(30, rule.Values.GetProperty("mentalHealthCrisisPostTreatmentDays").GetInt32());

        var ok = _svc.ApplyBreathingSpace(GbAccount(520m), Today, 60, country: "gb");
        Assert.Equal(0m, ok.ScheduledPayment);
        Assert.Equal(Today.AddDays(60), ok.FirstPayment);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            _svc.ApplyBreathingSpace(GbAccount(520m), Today, 61, country: "gb"));
    }

    // FCA CONC 7.14.1R suspend recovery on valid dispute: https://www.handbook.fca.org.uk/handbook/CONC/7/14.html
    [Fact]
    public void GbDispute_SuspendsPlanAndPausesCollectionUnderConc714()
    {
        var pack = new CountryRulePackLoader().Load("gb");
        var rule = pack.RequireRule("gb-dispute-collection-hold", "dispute hold");
        Assert.Equal(FcaConcUrl, rule.SourceUrl);
        Assert.True(rule.Values.GetProperty("blockPlanOnDispute").GetBoolean());

        var disputed = GbAccount(520m, disputed: true);
        Assert.Throws<InvalidOperationException>(() =>
            _svc.BuildPlan(disputed, new(50m, PlanFrequency.Weekly, Start), country: "gb"));

        var summary = _svc.Summarise(disputed, activePlan: false, daysSinceContact: 10, country: "gb");
        Assert.Contains("Pause collection", summary.NextAction);
    }

    // Debt Relief Order thresholds: https://www.gov.uk/options-for-dealing-with-your-debts/debt-relief-orders
    [Fact]
    public void GbDroEligibility_ValuesMatchOfficialGovUkPage()
    {
        var pack = new CountryRulePackLoader().Load("gb");
        var rule = pack.RequireRule("gb-dro-eligibility", "DRO eligibility");
        Assert.Equal(DroUrl, rule.SourceUrl);
        Assert.Equal(50000, rule.Values.GetProperty("maxDebtGbp").GetInt32());
        Assert.Equal(75, rule.Values.GetProperty("maxSpareMonthlyIncomeGbp").GetInt32());
        Assert.Equal(12, rule.Values.GetProperty("moratoriumMonths").GetInt32());
        Assert.True(rule.Values.GetProperty("requiresNoHomeOwnership").GetBoolean());
    }

    [Fact]
    public void GbWriteOff_NotSupportedNotInvented_AndUnknownCountryRefused()
    {
        Assert.Throws<NotSupportedException>(() =>
            _svc.IsWriteOffEligible(GbAccount(520m), 6, true, country: "gb"));
        Assert.Throws<ArgumentException>(() =>
            _svc.AffordableAmount(GbAccount(520m), country: "de"));
        Assert.Throws<ArgumentException>(() =>
            _svc.ApplyBreathingSpace(GbAccount(520m), Today, 30, country: "xx"));
    }
}
