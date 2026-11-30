namespace Intercoll.RepaymentOps.Api;

using System.Security.Cryptography;
using System.Text;

public sealed record SettlementOfferRequest(
    string AccountId,
    decimal ProposedLumpSum,
    DateOnly SettlementDate,
    string SourceOfFunds,
    bool HardshipReliefRequested = false);

public sealed record SettlementEvaluationResult(
    string AccountId,
    bool Approved,
    decimal SettlementAmount,
    decimal ForgivenAmount,
    decimal DiscountPercentage,
    string DecisionReason,
    string SettlementToken,
    DateTimeOffset EvaluatedAt);

public sealed class SettlementService
{
    public const decimal MaxStandardDiscountPercent = 30.0m;
    public const decimal MaxHardshipDiscountPercent = 60.0m;

    public SettlementEvaluationResult EvaluateOffer(DebtAccount account, SettlementOfferRequest request)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(request);

        if (account.Balance <= 0)
            throw new ArgumentException("Account balance must be positive to evaluate settlement.", nameof(account));

        if (account.Disputed)
            throw new InvalidOperationException("Cannot settle an account while a debt dispute is active.");

        if (request.ProposedLumpSum <= 0)
            throw new ArgumentException("Settlement offer amount must be strictly positive.", nameof(request));

        if (request.ProposedLumpSum > account.Balance)
            throw new ArgumentException("Settlement offer cannot exceed total account balance.", nameof(request));

        if (string.IsNullOrWhiteSpace(request.SourceOfFunds))
            throw new ArgumentException("Source of funds must be specified for audit verification.", nameof(request));

        var forgiven = account.Balance - request.ProposedLumpSum;
        var discountPct = Math.Round((forgiven / account.Balance) * 100m, 2);

        var isHardship = request.HardshipReliefRequested ||
                         account.Hardship is HardshipStatus.FinancialHardship or HardshipStatus.Vulnerability;

        var allowedDiscount = isHardship ? MaxHardshipDiscountPercent : MaxStandardDiscountPercent;
        var approved = discountPct <= allowedDiscount;

        var reason = approved
            ? $"Settlement approved at {discountPct:0.00}% discount (within {(isHardship ? "hardship" : "standard")} threshold of {allowedDiscount:0.00}%)."
            : $"Settlement rejected: requested discount {discountPct:0.00}% exceeds {(isHardship ? "hardship" : "standard")} limit of {allowedDiscount:0.00}%.";

        var token = ComputeSettlementToken(account.Id, request.ProposedLumpSum, forgiven, discountPct, approved);

        return new SettlementEvaluationResult(
            account.Id,
            approved,
            request.ProposedLumpSum,
            forgiven,
            discountPct,
            reason,
            token,
            DateTimeOffset.UtcNow);
    }

    private static string ComputeSettlementToken(string accountId, decimal amount, decimal forgiven, decimal discountPct, bool approved)
    {
        var raw = $"{accountId}|{amount:0.00}|{forgiven:0.00}|{discountPct:0.00}|{approved}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexStringLower(hash);
    }
}
