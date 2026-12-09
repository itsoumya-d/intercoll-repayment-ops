namespace Intercoll.RepaymentOps.Tests;

using Intercoll.RepaymentOps.Api;
using Xunit;

public class ClaimRiskServiceTests
{
    private readonly ClaimRiskEvaluator _evaluator = new();

    [Fact]
    public void NormalCase_RoutesCleanSmurfingAndEscalatesBenchmarkFromBaseline()
    {
        var clean = new ClaimSubmission("C-100", "A-1", 40_000, "SGD", 1, false, false, "verified receipt");
        var cleanRes = _evaluator.Evaluate(clean);
        Assert.Equal(ClaimRoutingDecision.AutoApprove, cleanRes.Decision);
        Assert.Equal(0, cleanRes.RiskScore);

        var fraud = new ClaimSubmission("C-101", "A-2", 495_000, "SGD", 5, true, true, "split payout urgent cash");
        var fraudRes = _evaluator.Evaluate(fraud);
        Assert.Equal(ClaimRoutingDecision.BlockAmlFraud, fraudRes.Decision);
        Assert.Contains("SHARED_PAYOUT_GRAPH_LINK", fraudRes.TriggeredSignals);

        var bench = _evaluator.RunFixedEvalBenchmark();
        Assert.Equal(12, bench.TotalCases);
        Assert.True(bench.BaselineCorrect < bench.ModelCorrect);
        Assert.Equal(5, bench.BaselineCorrect);
        Assert.Equal(12, bench.ModelCorrect);
    }

    [Fact]
    public void EmptyInput_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() =>
            _evaluator.Evaluate(new ClaimSubmission("", "A-1", 10_000, "SGD", 0, false, false, "")));
        Assert.Throws<ArgumentException>(() =>
            _evaluator.Evaluate(new ClaimSubmission("C-1", "  ", 10_000, "SGD", 0, false, false, "")));
    }

    [Fact]
    public void MalformedInput_RejectsInvalidAmountsCountsAndCurrency()
    {
        Assert.Throws<ArgumentException>(() =>
            _evaluator.Evaluate(new ClaimSubmission("C-1", "A-1", 0, "SGD", 0, false, false, "")));
        Assert.Throws<ArgumentException>(() =>
            _evaluator.Evaluate(new ClaimSubmission("C-1", "A-1", 5_000, "SGD", -1, false, false, "")));
        Assert.Throws<ArgumentException>(() =>
            _evaluator.Evaluate(new ClaimSubmission("C-1", "A-1", 5_000, "SG", 0, false, false, "")));
    }

    [Fact]
    public void BoundaryValues_ExactThresholdsTriggerReviewAndBlock()
    {
        // Score 45 (structured smurfing 25 + free text 20) >= 40 -> HumanReview
        var review = new ClaimSubmission("C-B1", "A-1", 450_000, "SGD", 1, false, false, "urgent cash");
        var reviewRes = _evaluator.Evaluate(review);
        Assert.Equal(45, reviewRes.RiskScore);
        Assert.Equal(ClaimRoutingDecision.HumanReview, reviewRes.Decision);

        // Score 75 (smurfing 25 + velocity 25 + mismatch 25) == 75 -> BlockAmlFraud
        var block = new ClaimSubmission("C-B2", "A-1", 450_000, "SGD", 4, false, true, "clean");
        var blockRes = _evaluator.Evaluate(block);
        Assert.Equal(75, blockRes.RiskScore);
        Assert.Equal(ClaimRoutingDecision.BlockAmlFraud, blockRes.Decision);

        // Score 30 (high value only) < 40 -> AutoApprove
        var low = new ClaimSubmission("C-B3", "A-1", 1_000_000, "SGD", 1, false, false, "clean");
        Assert.Equal(ClaimRoutingDecision.AutoApprove, _evaluator.Evaluate(low).Decision);
    }

    [Fact]
    public void DependencyFailure_WatchlistErrorAndTimeoutThrowExplicitExceptions()
    {
        var claim = new ClaimSubmission("C-DEP", "A-9", 50_000, "SGD", 1, false, false, "routine");
        Assert.Throws<InvalidOperationException>(() =>
            _evaluator.Evaluate(claim, watchlistLookup: _ => throw new IOException("watchlist store 503")));

        Assert.Throws<TimeoutException>(() =>
            _evaluator.Evaluate(claim, watchlistLookup: _ => { Thread.Sleep(80); return false; }, timeoutMs: 10));
    }

    [Fact]
    public void PropertyInvariant_ScoreBoundedAndEvaluationDeterministic()
    {
        var extreme = new ClaimSubmission("C-INV", "A-X", 9_999_999, "USD", 20, true, true, "urgent cash split payout");
        var first = _evaluator.Evaluate(extreme, watchlistLookup: _ => true);
        var second = _evaluator.Evaluate(extreme, watchlistLookup: _ => true);

        Assert.InRange(first.RiskScore, 0, 100);
        Assert.Equal(100, first.RiskScore);
        Assert.Equal(first.Decision, second.Decision);
        Assert.Equal(first.RiskScore, second.RiskScore);
        Assert.Equal(first.AuditToken, second.AuditToken);
    }
}
