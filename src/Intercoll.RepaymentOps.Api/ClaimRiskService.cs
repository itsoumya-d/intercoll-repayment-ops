using System.Security.Cryptography;
using System.Text;

namespace Intercoll.RepaymentOps.Api;

public enum ClaimRoutingDecision { AutoApprove, HumanReview, BlockAmlFraud }

public sealed record ClaimSubmission(
    string ClaimId,
    string AccountId,
    long AmountMinor,
    string Currency,
    int Velocity24hCount,
    bool SharedPayoutTarget,
    bool DocumentMismatch,
    string FreeTextNotes);

public sealed record ClaimRiskDecision(
    string ClaimId,
    int RiskScore,
    ClaimRoutingDecision Decision,
    IReadOnlyList<string> TriggeredSignals,
    string AuditToken);

public sealed record ClaimEvalBenchmarkResult(
    int TotalCases,
    int BaselineCorrect,
    int ModelCorrect,
    double BaselineAccuracy,
    double ModelAccuracy);

public sealed class ClaimRiskEvaluator
{
    private static readonly string[] SuspiciousTerms = ["urgent cash", "split payout", "bypass", "altered invoice", "duplicate receipt"];

    public ClaimRiskDecision Evaluate(
        ClaimSubmission claim,
        Func<string, bool>? watchlistLookup = null,
        int timeoutMs = 1500)
    {
        ArgumentNullException.ThrowIfNull(claim);
        if (string.IsNullOrWhiteSpace(claim.ClaimId) || string.IsNullOrWhiteSpace(claim.AccountId))
            throw new ArgumentException("ClaimId and AccountId are required.");
        if (claim.AmountMinor <= 0)
            throw new ArgumentException("AmountMinor must be a positive integer in minor units.");
        if (claim.Velocity24hCount < 0)
            throw new ArgumentException("Velocity24hCount cannot be negative.");
        if (string.IsNullOrWhiteSpace(claim.Currency) || claim.Currency.Trim().Length != 3)
            throw new ArgumentException("Currency must be a 3-letter ISO code.");
        if (timeoutMs <= 0)
            throw new ArgumentException("timeoutMs must be positive.");

        var signals = new List<string>();
        int score = 0;

        if (claim.AmountMinor >= 1_000_000)
        {
            score += 30;
            signals.Add("HIGH_VALUE_THRESHOLD");
        }
        else if (claim.AmountMinor >= 450_000 && claim.AmountMinor <= 499_999)
        {
            score += 25;
            signals.Add("STRUCTURED_SMURFING_BAND");
        }

        if (claim.Velocity24hCount >= 4)
        {
            score += 25;
            signals.Add("VELOCITY_BURST");
        }
        if (claim.SharedPayoutTarget)
        {
            score += 30;
            signals.Add("SHARED_PAYOUT_GRAPH_LINK");
        }
        if (claim.DocumentMismatch)
        {
            score += 25;
            signals.Add("DOCUMENT_METADATA_MISMATCH");
        }

        var notesLower = (claim.FreeTextNotes ?? string.Empty).ToLowerInvariant();
        if (SuspiciousTerms.Any(term => notesLower.Contains(term, StringComparison.Ordinal)))
        {
            score += 20;
            signals.Add("FREE_TEXT_ANOMALY");
        }

        if (watchlistLookup is not null)
        {
            bool onWatchlist;
            try
            {
                var task = Task.Run(() => watchlistLookup(claim.AccountId));
                if (!task.Wait(timeoutMs))
                    throw new TimeoutException($"Watchlist lookup for '{claim.AccountId}' timed out after {timeoutMs}ms.");
                onWatchlist = task.GetAwaiter().GetResult();
            }
            catch (TimeoutException) { throw; }
            catch (AggregateException ag) when (ag.InnerException is not null)
            {
                throw new InvalidOperationException($"Watchlist lookup failed for '{claim.AccountId}': {ag.InnerException.Message}", ag.InnerException);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Watchlist lookup failed for '{claim.AccountId}': {ex.Message}", ex);
            }
            if (onWatchlist)
            {
                score += 40;
                signals.Add("WATCHLIST_MATCH");
            }
        }

        int bounded = Math.Clamp(score, 0, 100);
        var decision = bounded >= 75
            ? ClaimRoutingDecision.BlockAmlFraud
            : bounded >= 40
                ? ClaimRoutingDecision.HumanReview
                : ClaimRoutingDecision.AutoApprove;

        var raw = $"{claim.ClaimId}|{claim.AccountId}|{claim.AmountMinor}|{bounded}|{decision}";
        var token = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
        return new ClaimRiskDecision(claim.ClaimId, bounded, decision, signals, token);
    }

    public ClaimEvalBenchmarkResult RunFixedEvalBenchmark()
    {
        var dataset = new (ClaimSubmission Claim, ClaimRoutingDecision Expected)[]
        {
            (new("C-01", "A-1", 25_000, "SGD", 1, false, false, "routine outpatient receipt"), ClaimRoutingDecision.AutoApprove),
            (new("C-02", "A-2", 80_000, "SGD", 1, false, false, "dental cleaning claim"), ClaimRoutingDecision.AutoApprove),
            (new("C-03", "A-3", 120_000, "SGD", 1, false, false, "verified repair invoice"), ClaimRoutingDecision.AutoApprove),
            (new("C-04", "A-4", 150_000, "SGD", 2, false, false, "physio follow-up"), ClaimRoutingDecision.AutoApprove),
            (new("C-05", "A-5", 495_000, "SGD", 5, true, false, "split payout below cap"), ClaimRoutingDecision.BlockAmlFraud),
            (new("C-06", "A-6", 1_200_000, "SGD", 4, true, false, "urgent cash settlement"), ClaimRoutingDecision.BlockAmlFraud),
            (new("C-07", "A-7", 300_000, "SGD", 4, true, true, "duplicate receipt flagged"), ClaimRoutingDecision.BlockAmlFraud),
            (new("C-08", "A-8", 480_000, "SGD", 4, false, true, "altered invoice attached"), ClaimRoutingDecision.BlockAmlFraud),
            (new("C-09", "A-9", 200_000, "SGD", 4, false, false, "urgent cash request"), ClaimRoutingDecision.HumanReview),
            (new("C-10", "A-10", 250_000, "SGD", 1, true, true, "shared beneficiary check"), ClaimRoutingDecision.HumanReview),
            (new("C-11", "A-11", 1_100_000, "SGD", 1, false, true, "high value surgical claim"), ClaimRoutingDecision.HumanReview),
            (new("C-12", "A-12", 460_000, "SGD", 1, false, false, "bypass standard review"), ClaimRoutingDecision.HumanReview),
        };

        int baselineCorrect = 0;
        int modelCorrect = 0;
        foreach (var (claim, expected) in dataset)
        {
            // Baseline checks raw amount >= 1_000_000 -> Block, else AutoApprove (misses velocity, graph links, free text, HITL band)
            var naive = claim.AmountMinor >= 1_000_000 ? ClaimRoutingDecision.BlockAmlFraud : ClaimRoutingDecision.AutoApprove;
            if (naive == expected) baselineCorrect++;
            if (Evaluate(claim).Decision == expected) modelCorrect++;
        }

        return new ClaimEvalBenchmarkResult(
            dataset.Length,
            baselineCorrect,
            modelCorrect,
            Math.Round((double)baselineCorrect / dataset.Length, 4),
            Math.Round((double)modelCorrect / dataset.Length, 4));
    }
}
