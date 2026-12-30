using System.Text.Json;
using System.Text.Json.Serialization;

namespace Intercoll.RepaymentOps.Api;

public sealed record RubricCheck(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("weight")] int Weight,
    [property: JsonPropertyName("threshold")] double Threshold,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("description")] string Description);

public sealed record RubricSpec(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("passScore")] double PassScore,
    [property: JsonPropertyName("maxRounds")] int MaxRounds,
    [property: JsonPropertyName("checks")] IReadOnlyList<RubricCheck> Checks);

public sealed record CheckOutcome(
    double Ratio,
    double Points,
    int Weight,
    string Kind,
    bool Passed);

public sealed record VerificationReport(
    double Score,
    double PassScore,
    bool Passed,
    IReadOnlyDictionary<string, CheckOutcome> Checks,
    IReadOnlyList<string> MechanicalIssues,
    IReadOnlyList<string> HumanReport);

public sealed record RepairLedgerEntry(
    [property: JsonPropertyName("round")] int Round,
    [property: JsonPropertyName("scoreBefore")] double ScoreBefore,
    [property: JsonPropertyName("scoreAfter")] double ScoreAfter,
    [property: JsonPropertyName("fixesApplied")] int FixesApplied,
    [property: JsonPropertyName("fixDetails")] IReadOnlyList<string> FixDetails,
    [property: JsonPropertyName("humanReport")] IReadOnlyList<string> HumanReport,
    [property: JsonPropertyName("passed")] bool Passed);

public sealed record RepairResult(
    RepaymentPlan Plan,
    VerificationReport Report,
    IReadOnlyList<RepairLedgerEntry> Ledger);

public sealed class VerifyRepairService
{
    private const string DefaultRationale = "Repayment plan verified against rubric.";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static string FindDefaultRubricPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "rubric.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }
        return Path.Combine(Directory.GetCurrentDirectory(), "rubric.json");
    }

    public RubricSpec LoadRubric(string? path = null)
    {
        var target = string.IsNullOrWhiteSpace(path) ? FindDefaultRubricPath() : path;
        if (!File.Exists(target))
        {
            throw new FileNotFoundException($"Rubric file not found: {target}", target);
        }

        var spec = JsonSerializer.Deserialize<RubricSpec>(File.ReadAllText(target), JsonOptions)
            ?? throw new InvalidDataException($"Could not parse rubric file: {target}");

        if (spec.Checks is null || spec.Checks.Count == 0)
        {
            throw new InvalidDataException("Rubric must define at least one check.");
        }

        var totalWeight = spec.Checks.Sum(c => c.Weight);
        if (totalWeight != 100)
        {
            throw new InvalidDataException($"Rubric weights must sum to 100, got {totalWeight}.");
        }

        if (spec.PassScore is < 1 or > 100)
        {
            throw new InvalidDataException($"Rubric passScore must be in [1, 100], got {spec.PassScore}.");
        }

        return spec;
    }

    public static DateOnly ExpectedFinalPayment(DateOnly first, PlanFrequency frequency, int instalments)
    {
        var steps = Math.Max(0, instalments - 1);
        return frequency switch
        {
            PlanFrequency.Weekly => first.AddDays(steps * 7),
            PlanFrequency.Fortnightly => first.AddDays(steps * 14),
            PlanFrequency.Monthly => first.AddMonths(steps),
            _ => throw new ArgumentOutOfRangeException(nameof(frequency), frequency, "Unsupported plan frequency.")
        };
    }

    public VerificationReport Verify(
        RepaymentPlan plan,
        DebtAccount? account = null,
        RubricSpec? rubric = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var activeRubric = rubric ?? LoadRubric();
        var mechanical = new List<string>();
        var human = new List<string>();

        var hasAccountId = !string.IsNullOrWhiteSpace(plan.AccountId);
        var idTrimmed = plan.AccountId == plan.AccountId.Trim();
        var hasRationale = !string.IsNullOrWhiteSpace(plan.Rationale);
        var rationaleTrimmed = plan.Rationale == plan.Rationale.Trim();

        double fieldsRatio;
        if (!hasAccountId)
        {
            human.Add("required_fields: missing or blank AccountId (non-mechanical)");
            fieldsRatio = 0.0;
        }
        else if (!idTrimmed || !hasRationale || !rationaleTrimmed)
        {
            mechanical.Add("required_fields: untrimmed field or blank Rationale");
            fieldsRatio = 0.5;
        }
        else
        {
            fieldsRatio = 1.0;
        }

        var expectedTotal = Math.Round(plan.ScheduledPayment * Math.Max(0, plan.Instalments), 2);
        var mathOk = plan.Instalments >= 1 && plan.TotalRepayable == expectedTotal;
        if (!mathOk)
        {
            mechanical.Add($"instalment_math: TotalRepayable={plan.TotalRepayable} != expected {expectedTotal}");
        }

        var expectedFinal = ExpectedFinalPayment(plan.FirstPayment, plan.Frequency, Math.Max(1, plan.Instalments));
        var datesOk = plan.FinalPayment >= plan.FirstPayment && plan.FinalPayment == expectedFinal;
        if (!datesOk)
        {
            mechanical.Add($"date_order: FinalPayment={plan.FinalPayment:yyyy-MM-dd} != expected {expectedFinal:yyyy-MM-dd}");
        }

        var boundsOk = plan.Instalments >= 1
            && plan.ScheduledPayment > 0m
            && (account is null || account.Balance <= 0m || plan.ScheduledPayment <= account.Balance);
        if (!boundsOk)
        {
            mechanical.Add("affordability_bounds: Instalments or ScheduledPayment out of range");
        }

        var holdTriggered = account is not null
            && (account.Disputed || account.Hardship == HardshipStatus.BreathingSpace);
        if (holdTriggered)
        {
            var reason = account!.Disputed ? "active dispute" : "BreathingSpace hardship status";
            human.Add($"compliance_hold: account '{account.Id}' has {reason} (requires human review)");
        }

        var ratios = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["required_fields"] = fieldsRatio,
            ["instalment_math"] = mathOk ? 1.0 : 0.0,
            ["date_order"] = datesOk ? 1.0 : 0.0,
            ["affordability_bounds"] = boundsOk ? 1.0 : 0.0,
            ["compliance_hold"] = holdTriggered ? 0.0 : 1.0
        };

        var outcomes = new Dictionary<string, CheckOutcome>(StringComparer.OrdinalIgnoreCase);
        double score = 0;
        foreach (var check in activeRubric.Checks)
        {
            var ratio = ratios.TryGetValue(check.Id, out var r) ? r : 1.0;
            var points = Math.Round(check.Weight * ratio, 2);
            score += points;
            outcomes[check.Id] = new CheckOutcome(ratio, points, check.Weight, check.Kind, ratio >= check.Threshold);
        }

        score = Math.Round(score, 2);
        var passed = score >= activeRubric.PassScore && human.Count == 0;
        return new VerificationReport(score, activeRubric.PassScore, passed, outcomes, mechanical, human);
    }

    public RepairResult Repair(
        RepaymentPlan plan,
        DebtAccount? account = null,
        string? ledgerPath = null,
        int maxRounds = 3,
        RubricSpec? rubric = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var activeRubric = rubric ?? LoadRubric();
        var cap = Math.Clamp(Math.Min(maxRounds, activeRubric.MaxRounds), 1, 3);
        var current = plan;
        var report = Verify(current, account, activeRubric);
        var ledger = new List<RepairLedgerEntry>();

        for (var round = 1; round <= cap; round++)
        {
            var beforeScore = report.Score;
            var (next, fixes) = ApplyMechanicalFixes(current, account);
            current = next;
            report = Verify(current, account, activeRubric);
            ledger.Add(new RepairLedgerEntry(round, beforeScore, report.Score, fixes.Count, fixes, report.HumanReport, report.Passed));
            if (fixes.Count == 0)
            {
                break;
            }
        }

        if (!string.IsNullOrWhiteSpace(ledgerPath))
        {
            var dir = Path.GetDirectoryName(ledgerPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            var lines = ledger.Select(entry => JsonSerializer.Serialize(entry));
            File.AppendAllLines(ledgerPath, lines);
        }

        return new RepairResult(current, report, ledger);
    }

    private static (RepaymentPlan Plan, List<string> Fixes) ApplyMechanicalFixes(
        RepaymentPlan plan,
        DebtAccount? account)
    {
        var fixes = new List<string>();
        var id = plan.AccountId;
        var rationale = plan.Rationale;
        var scheduled = plan.ScheduledPayment;
        var instalments = plan.Instalments;
        var total = plan.TotalRepayable;
        var finalDate = plan.FinalPayment;

        if (!string.IsNullOrWhiteSpace(id) && id != id.Trim())
        {
            id = id.Trim();
            fixes.Add("trimmed AccountId");
        }

        if (string.IsNullOrWhiteSpace(rationale))
        {
            rationale = DefaultRationale;
            fixes.Add("filled default Rationale");
        }
        else if (rationale != rationale.Trim())
        {
            rationale = rationale.Trim();
            fixes.Add("trimmed Rationale");
        }

        if (instalments < 1)
        {
            instalments = 1;
            fixes.Add("clamped Instalments to >= 1");
        }

        if (scheduled <= 0m)
        {
            scheduled = account is not null && account.Balance > 0m
                ? Math.Round(account.Balance / instalments, 2)
                : 1m;
            fixes.Add($"reset non-positive ScheduledPayment to {scheduled}");
        }
        else if (account is not null && account.Balance > 0m && scheduled > account.Balance)
        {
            scheduled = account.Balance;
            fixes.Add($"clamped ScheduledPayment to Balance {account.Balance}");
        }

        var expectedTotal = Math.Round(scheduled * instalments, 2);
        if (total != expectedTotal)
        {
            total = expectedTotal;
            fixes.Add($"recomputed TotalRepayable to {expectedTotal}");
        }

        var expectedFinal = ExpectedFinalPayment(plan.FirstPayment, plan.Frequency, instalments);
        if (finalDate < plan.FirstPayment || finalDate != expectedFinal)
        {
            finalDate = expectedFinal;
            fixes.Add($"recomputed FinalPayment to {expectedFinal:yyyy-MM-dd}");
        }

        var updated = plan with
        {
            AccountId = id,
            ScheduledPayment = scheduled,
            Instalments = instalments,
            TotalRepayable = total,
            FinalPayment = finalDate,
            Rationale = rationale
        };

        return (updated, fixes);
    }
}
