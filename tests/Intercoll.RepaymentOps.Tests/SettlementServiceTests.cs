namespace Intercoll.RepaymentOps.Tests;

using Intercoll.RepaymentOps.Api;
using Xunit;

public class SettlementServiceTests
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);
    private readonly SettlementService _svc = new();

    private static DebtAccount MakeAccount(
        decimal balance = 5000m,
        HardshipStatus hardship = HardshipStatus.None,
        bool disputed = false) =>
        new("ACC-901", "Test Customer", balance, 500m, 1200m, 800m, hardship, disputed);

    [Fact]
    public void BuildSettlement_ApprovesStandardDiscount_WithinAcceptableThreshold()
    {
        // 5000 balance, offer 4000 -> 1000 forgiven (20% discount <= 30% max)
        var account = MakeAccount(5000m);
        var request = new SettlementOfferRequest("ACC-901", 4000m, Today, "Personal Savings", false);

        var result = _svc.EvaluateOffer(account, request);

        Assert.True(result.Approved);
        Assert.Equal(4000m, result.SettlementAmount);
        Assert.Equal(1000m, result.ForgivenAmount);
        Assert.Equal(20.0m, result.DiscountPercentage);
        Assert.Contains("approved", result.DecisionReason, StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrWhiteSpace(result.SettlementToken));
    }

    [Fact]
    public void BuildSettlement_ApprovesDeepHardshipConcession_ForVulnerableAccount()
    {
        // 5000 balance, offer 2500 -> 2500 forgiven (50% discount <= 60% hardship limit)
        var account = MakeAccount(5000m, hardship: HardshipStatus.FinancialHardship);
        var request = new SettlementOfferRequest("ACC-901", 2500m, Today, "Community Advocate Relief", true);

        var result = _svc.EvaluateOffer(account, request);

        Assert.True(result.Approved);
        Assert.Equal(2500m, result.SettlementAmount);
        Assert.Equal(50.0m, result.DiscountPercentage);
        Assert.Contains("hardship", result.DecisionReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildSettlement_ThrowsArgumentException_WhenOfferIsZeroOrNegative()
    {
        var account = MakeAccount(5000m);
        var zeroRequest = new SettlementOfferRequest("ACC-901", 0m, Today, "None", false);
        var negRequest = new SettlementOfferRequest("ACC-901", -100m, Today, "None", false);

        Assert.Throws<ArgumentException>(() => _svc.EvaluateOffer(account, zeroRequest));
        Assert.Throws<ArgumentException>(() => _svc.EvaluateOffer(account, negRequest));
    }

    [Fact]
    public void BuildSettlement_EvaluatesBoundaryDiscount_AtExactThresholdLimit()
    {
        // Exactly 30% discount on 10,000 is 7,000 offer -> approved
        var account = MakeAccount(10000m);
        var boundaryRequest = new SettlementOfferRequest("ACC-901", 7000m, Today, "Bank Transfer", false);
        var resBoundary = _svc.EvaluateOffer(account, boundaryRequest);

        Assert.True(resBoundary.Approved);
        Assert.Equal(30.0m, resBoundary.DiscountPercentage);

        // 30.01% discount (6999 offer) -> rejected
        var overBoundaryRequest = new SettlementOfferRequest("ACC-901", 6999m, Today, "Bank Transfer", false);
        var resOver = _svc.EvaluateOffer(account, overBoundaryRequest);

        Assert.False(resOver.Approved);
        Assert.True(resOver.DiscountPercentage > 30.0m);
        Assert.Contains("rejected", resOver.DecisionReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildSettlement_RejectsOffer_WhenAccountIsDisputed()
    {
        var account = MakeAccount(5000m, disputed: true);
        var request = new SettlementOfferRequest("ACC-901", 4500m, Today, "Savings", false);

        var ex = Assert.Throws<InvalidOperationException>(() => _svc.EvaluateOffer(account, request));
        Assert.Contains("dispute", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildSettlement_ThrowsArgumentException_WhenOfferExceedsBalance()
    {
        var account = MakeAccount(2000m);
        var overflowRequest = new SettlementOfferRequest("ACC-901", 2500m, Today, "Excessive Transfer", false);

        var ex = Assert.Throws<ArgumentException>(() => _svc.EvaluateOffer(account, overflowRequest));
        Assert.Contains("exceed", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildSettlement_GuaranteesDeterministicSettlementToken_ForIdenticalInputs()
    {
        var account = MakeAccount(5000m);
        var request = new SettlementOfferRequest("ACC-901", 4000m, Today, "Savings", false);

        var run1 = _svc.EvaluateOffer(account, request);
        var run2 = _svc.EvaluateOffer(account, request);

        Assert.Equal(run1.SettlementToken, run2.SettlementToken);
        Assert.Equal(run1.DiscountPercentage, run2.DiscountPercentage);
        Assert.Equal(64, run1.SettlementToken.Length);
    }
}
