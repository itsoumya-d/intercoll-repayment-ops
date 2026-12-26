using Xunit;
using Intercoll.RepaymentOps.Api;

namespace Intercoll.RepaymentOps.Tests;

public class CountryPackInTests
{
    private static readonly DateOnly Start = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
    private readonly RepaymentService _svc = new();

    private const string MicrofinanceUrl = "https://www.rbi.org.in/Scripts/BS_ViewMasDirections.aspx?id=12256";
    private const string RecoveryHoursUrl = "https://www.rbi.org.in/Scripts/NotificationUser.aspx?Id=12378&Mode=0";

    private static DebtAccount InAccount(decimal weeklyIncome, decimal essentialSpend = 0m, decimal balance = 20000m,
        decimal arrears = 2000m, HardshipStatus hardship = HardshipStatus.None, bool disputed = false) =>
        new("IN-1", "IN Example", balance, arrears, weeklyIncome, essentialSpend, hardship, disputed);

    // RBI Master Direction cl. 5.1 (max 50% repayment obligations): https://www.rbi.org.in/Scripts/BS_ViewMasDirections.aspx?id=12256
    [Theory]
    [InlineData(6000, 0, 3000)]     // 50% of 6,000 surplus
    [InlineData(6000, 2000, 2000)]  // 50% of 4,000 surplus
    [InlineData(2000, 2500, 0)]     // zero/negative surplus -> 0
    public void InAffordabilityCap_Enforces50PercentRatioFromRbiMasterDirection(
        decimal weeklyIncome, decimal essentialSpend, decimal expected)
    {
        var amount = _svc.AffordableAmount(InAccount(weeklyIncome, essentialSpend), country: "in");
        Assert.Equal(expected, amount);

        var hardshipAmount = _svc.AffordableAmount(
            InAccount(6000m, 0m, hardship: HardshipStatus.FinancialHardship), country: "in");
        Assert.Equal(1500m, hardshipAmount);
    }

    // RBI Master Direction cl. 3.1 & 5.1 (INR 3,00,000 cap, 50% max ratio): https://www.rbi.org.in/Scripts/BS_ViewMasDirections.aspx?id=12256
    [Fact]
    public void InMicrofinanceCap_MatchesOfficialHouseholdIncomeLimit()
    {
        var pack = new CountryRulePackLoader().Load("in");
        Assert.Equal("INR", pack.Currency);
        var rule = pack.RequireRule("in-microfinance-household-cap", "microfinance household cap");
        Assert.Equal(MicrofinanceUrl, rule.SourceUrl);
        Assert.Equal(300000, rule.Values.GetProperty("annualHouseholdIncomeCapInr").GetInt32());
        Assert.Equal(0.5m, rule.Values.GetProperty("maxRepaymentToIncomeRatio").GetDecimal());
    }

    // RBI/2022-23/108 (no calls before 8:00 a.m. or after 7:00 p.m.): https://www.rbi.org.in/Scripts/NotificationUser.aspx?Id=12378&Mode=0
    [Fact]
    public void InRecoveryCallHours_MatchesOfficial8AmTo7PmWindow()
    {
        var pack = new CountryRulePackLoader().Load("in");
        var rule = pack.RequireRule("in-recovery-call-hours", "recovery call hours");
        Assert.Equal(RecoveryHoursUrl, rule.SourceUrl);
        Assert.Equal(8, rule.Values.GetProperty("earliestHourLocal").GetInt32());
        Assert.Equal(19, rule.Values.GetProperty("latestHourLocal").GetInt32());
        Assert.Equal("Asia/Kolkata", rule.Values.GetProperty("timezone").GetString());
        Assert.True(rule.Values.GetProperty("noAnonymousOrThreateningCalls").GetBoolean());
    }

    [Fact]
    public void InBuildPlan_CapsOfferAt50PercentAndLabelsInCountry()
    {
        var plan = _svc.BuildPlan(InAccount(6000m, 2000m, balance: 10000m), new(5000m, PlanFrequency.Weekly, Start), country: "in");
        Assert.Equal(2000m, plan.ScheduledPayment);
        Assert.StartsWith("[IN]", plan.Rationale);
    }

    [Fact]
    public void InUnsupportedRulesAndUnknownCountry_RefusedNotInvented()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        Assert.Throws<NotSupportedException>(() =>
            _svc.IsWriteOffEligible(InAccount(6000m), 6, true, country: "in"));
        Assert.Throws<NotSupportedException>(() =>
            _svc.ApplyBreathingSpace(InAccount(6000m), today, 30, country: "in"));
        Assert.Throws<ArgumentException>(() =>
            _svc.AffordableAmount(InAccount(6000m), country: "xx"));
    }
}
