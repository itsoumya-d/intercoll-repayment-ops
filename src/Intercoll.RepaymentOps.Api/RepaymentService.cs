using System.Text.Json;

namespace Intercoll.RepaymentOps.Api;

public sealed class RepaymentService
{
    private readonly CountryRulePackLoader _loader;

    private static readonly Dictionary<PlanFrequency, int> DaysPerInstalment = new()
    {
        [PlanFrequency.Weekly] = 7,
        [PlanFrequency.Fortnightly] = 14,
        [PlanFrequency.Monthly] = 30
    };

    public RepaymentService(CountryRulePackLoader? loader = null)
    {
        _loader = loader ?? new CountryRulePackLoader();
    }

    public RepaymentPlan BuildPlan(DebtAccount account, PlanRequest request, string country = CountryRulePackLoader.DefaultCountry)
    {
        var pack = _loader.Load(country);
        if (account.Balance <= 0) throw new ArgumentException("Balance must be positive.", nameof(account));
        var disputeRule = pack.FindRule($"{pack.Country}-dispute-collection-hold") ?? pack.FindRule("us-regf-dispute-cease-collection");
        var blockOnDispute = disputeRule?.Values.GetProperty("blockPlanOnDispute").GetBoolean() ?? true;
        if (account.Disputed && blockOnDispute) throw new InvalidOperationException("Cannot plan while the debt is disputed.");
        if (request.Offer <= 0) throw new ArgumentException("Offer must be positive.", nameof(request));
        if (request.StartDate < DateOnly.FromDateTime(DateTime.UtcNow)) throw new ArgumentException("Start date cannot be in the past.", nameof(request));

        var affordable = AffordableAmount(account, country);
        var payment = Math.Min(request.Offer, affordable);
        if (payment <= 0) throw new InvalidOperationException("No affordable repayment available.");

        if (account.Hardship == HardshipStatus.BreathingSpace)
            throw new InvalidOperationException("Breathing space is active; no payment is due.");

        var instalments = (int)Math.Ceiling(account.Balance / payment);
        if (request.MaxInstalments is > 0 && instalments > request.MaxInstalments)
            throw new InvalidOperationException("The plan exceeds the maximum term.");

        var final = request.StartDate.AddDays(DaysPerInstalment[request.Frequency] * (instalments - 1));
        var rationale = $"[{pack.Country.ToUpperInvariant()}] Affordability cap {affordable:0.00}; offer {request.Offer:0.00}; no fees or interest added.";
        return new RepaymentPlan(account.Id, payment, request.Frequency, instalments, payment * instalments,
            request.StartDate, final, rationale);
    }

    public decimal AffordableAmount(DebtAccount account, string country = CountryRulePackLoader.DefaultCountry)
    {
        var pack = _loader.Load(country);
        var rule = pack.FindRule($"{pack.Country}-affordability-cap")
            ?? pack.FindRule("us-ccpa-weekly-garnishment-cap")
            ?? throw new NotSupportedException($"Country pack '{pack.Country}' does not define an affordability rule.");

        var mode = rule.Values.GetProperty("mode").GetString();
        var surplus = Math.Max(0, account.WeeklyIncome - account.EssentialSpend);

        return mode switch
        {
            "surplus_share" => ComputeSurplusShare(account.Hardship, surplus, rule),
            "ccpa_weekly" => ComputeCcpaWeeklyCap(surplus, rule),
            "gb_dea_standard_weekly" => ComputeGbDeaWeekly(Math.Max(0, account.WeeklyIncome), rule),
            _ => throw new InvalidDataException($"Unsupported affordability mode '{mode}' in pack '{pack.Country}'.")
        };
    }

    public UnsecuredDebtCapResult EvaluateUnsecuredDebtCap(DebtAccount account, string country = CountryRulePackLoader.DefaultCountry)
    {
        var pack = _loader.Load(country);
        var rule = pack.RequireRule($"{pack.Country}-unsecured-debt-cap", "unsecured debt cap evaluation");
        var triggerMultiple = rule.Values.GetProperty("triggerMultipleOfMonthlyIncome").GetDecimal();
        var capMultiple = rule.Values.GetProperty("absoluteCapMultipleOfMonthlyIncome").GetDecimal();

        var monthlyIncome = Math.Round(account.WeeklyIncome * 52m / 12m, 2);
        if (monthlyIncome <= 0)
            throw new ArgumentException("Weekly income must be positive to evaluate the unsecured debt cap. Next: correct the account income and retry.", nameof(account));

        var multiple = Math.Round(account.Balance / monthlyIncome, 4);
        var triggerExceeded = account.Balance > triggerMultiple * monthlyIncome;
        var headroom = Math.Max(0m, capMultiple * monthlyIncome - account.Balance);
        return new UnsecuredDebtCapResult(
            account.Id, monthlyIncome, account.Balance, multiple, triggerExceeded, capMultiple, headroom);
    }

    public RepaymentPlan ApplyBreathingSpace(DebtAccount account, DateOnly today, int days = 30, string country = CountryRulePackLoader.DefaultCountry)
    {
        var pack = _loader.Load(country);
        var rule = pack.RequireRule($"{pack.Country}-breathing-space-window", "breathing space");
        var minDays = rule.Values.GetProperty("minDays").GetInt32();
        var maxDays = rule.Values.GetProperty("maxDays").GetInt32();
        if (days < minDays || days > maxDays) throw new ArgumentOutOfRangeException(nameof(days));
        var updated = account with { Hardship = HardshipStatus.BreathingSpace };
        var restart = today.AddDays(days);
        return new RepaymentPlan(updated.Id, 0, PlanFrequency.Weekly, 0, account.Balance,
            restart, restart, $"Breathing space for {days} days; no payments due.");
    }

    public FieldVisit RecordVisit(FieldVisit visit)
    {
        if (string.IsNullOrWhiteSpace(visit.Notes)) throw new ArgumentException("Visit notes are required.");
        if (visit.PaymentAgreed is < 0) throw new ArgumentException("Payment cannot be negative.");
        if (visit.Outcome == VisitOutcome.AgreedPlan && visit.PaymentAgreed is null or 0)
            throw new ArgumentException("An agreed plan needs a payment amount.");
        return visit with { Notes = visit.Notes.Trim() };
    }

    public AccountSummary Summarise(DebtAccount account, bool activePlan, int daysSinceContact, string country = CountryRulePackLoader.DefaultCountry)
    {
        var pack = _loader.Load(country);
        var cooldownRule = pack.FindRule("us-regf-call-frequency-cap");
        var cooldownDays = cooldownRule?.Values.GetProperty("conversationCooldownDays").GetInt32() ?? 0;

        var next = account.Disputed ? "Pause collection; investigate dispute"
            : account.Hardship == HardshipStatus.BreathingSpace ? "No contact until breathing space ends"
            : account.Hardship is HardshipStatus.FinancialHardship or HardshipStatus.Vulnerability ? "Refer to wellbeing team and financial mentor"
            : cooldownDays > 0 && daysSinceContact < cooldownDays ? $"Hold telephone contact ({cooldownDays}-day post-conversation window)"
            : account.Arrears > 0 ? "Contact customer and review affordability"
            : activePlan ? "Monitor plan"
            : "No plan; invite a repayment conversation";
        return new AccountSummary(account.Id, account.Balance, account.Arrears, account.Hardship, activePlan, daysSinceContact, next);
    }

    public bool IsWriteOffEligible(DebtAccount account, int monthsInHardship, bool committeeApproved, string country = CountryRulePackLoader.DefaultCountry)
    {
        var pack = _loader.Load(country);
        var rule = pack.RequireRule($"{pack.Country}-write-off-threshold", "write-off eligibility");
        var minMonths = rule.Values.GetProperty("minHardshipMonths").GetInt32();
        var maxBalance = rule.Values.GetProperty("maxBalance").GetDecimal();
        return committeeApproved && monthsInHardship >= minMonths && account.Balance <= maxBalance && account.Arrears > 0;
    }

    private static decimal ComputeSurplusShare(HardshipStatus hardship, decimal surplus, RuleEntry rule)
    {
        var share = hardship is HardshipStatus.FinancialHardship or HardshipStatus.Vulnerability
            ? rule.Values.GetProperty("hardshipSurplusShare").GetDecimal()
            : rule.Values.GetProperty("standardSurplusShare").GetDecimal();
        return Math.Max(0, Math.Round(surplus * share, 2));
    }

    private static decimal ComputeCcpaWeeklyCap(decimal disposableWeekly, RuleEntry rule)
    {
        var floor = rule.Values.GetProperty("protectedWeeklyAmount").GetDecimal();
        var maxShare = rule.Values.GetProperty("maxDisposableShare").GetDecimal();
        if (disposableWeekly <= floor) return 0m;
        var capByShare = Math.Round(disposableWeekly * maxShare, 2);
        var capByFloor = Math.Round(disposableWeekly - floor, 2);
        return Math.Min(capByShare, capByFloor);
    }

    private static decimal ComputeGbDeaWeekly(decimal netWeeklyEarnings, RuleEntry rule)
    {
        if (netWeeklyEarnings <= 0m) return 0m;

        var protectedRatio = rule.Values.GetProperty("protectedEarningsRatio").GetDecimal();
        var maxAllowed = Math.Round(netWeeklyEarnings * (1m - protectedRatio), 2);

        decimal rate = 0m;
        foreach (var band in rule.Values.GetProperty("weeklyBands").EnumerateArray())
        {
            var min = band.GetProperty("minInclusive").GetDecimal();
            var maxProp = band.GetProperty("maxInclusive");
            var withinUpper = maxProp.ValueKind == JsonValueKind.Null || netWeeklyEarnings <= maxProp.GetDecimal();
            if (netWeeklyEarnings >= min && withinUpper)
            {
                rate = band.GetProperty("rate").GetDecimal();
                break;
            }
        }

        var raw = Math.Round(netWeeklyEarnings * rate, 2);
        return Math.Min(raw, maxAllowed);
    }
}
