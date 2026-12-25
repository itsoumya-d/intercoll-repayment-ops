namespace Intercoll.RepaymentOps.Api;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

public sealed record BillingEvent(
    string EventId, string IdempotencyKey, string AccountId, string Kind,
    long AmountMinor, string Currency, DateTimeOffset OccurredAt);

public sealed record LedgerEntry(
    string EntryId, string AccountId, string Direction, long AmountMinor,
    string Currency, string EventId, string PrevHash, string EntryHash);

public sealed record ReconciliationException(string Code, string EventId, string AccountId, string Message);

public sealed record ReconciliationReport(
    int EventsIn, int EventsApplied, int DuplicatesSkipped, int ExceptionsCount,
    long TotalDebitsMinor, long TotalCreditsMinor, bool LedgerBalanced, string FinalAuditHash,
    IReadOnlyList<LedgerEntry> Entries, IReadOnlyList<ReconciliationException> Exceptions);

public sealed class BillingReconciliationService
{
    public const string GenesisHash = "0000000000000000000000000000000000000000000000000000000000000000";
    private static readonly HashSet<string> ValidKinds = new(StringComparer.OrdinalIgnoreCase)
        { "charge", "credit", "refund", "dispute_hold", "dispute_release" };
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public ReconciliationReport Reconcile(
        IReadOnlyList<BillingEvent> events,
        IReadOnlyList<BillingEvent>? settledPayouts = null,
        IReadOnlySet<string>? existingKeys = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        var seenKeys = existingKeys is null ? new HashSet<string>(StringComparer.Ordinal) : new HashSet<string>(existingKeys, StringComparer.Ordinal);
        var entries = new List<LedgerEntry>();
        var exceptions = new List<ReconciliationException>();
        var appliedByKey = new Dictionary<string, BillingEvent>(StringComparer.Ordinal);
        var (prevHash, totalDebits, totalCredits, appliedCount, duplicatesSkipped) = (GenesisHash, 0L, 0L, 0, 0);

        foreach (var ev in events)
        {
            var err = ValidateEvent(ev);
            if (err is not null)
            {
                exceptions.Add(new("REC-SCHEMA-001", ev?.EventId ?? "", ev?.AccountId ?? "", err));
                continue;
            }
            if (!seenKeys.Add(ev.IdempotencyKey)) { duplicatesSkipped++; continue; }

            var kind = ev.Kind.Trim().ToLowerInvariant();
            var cur = ev.Currency.Trim().ToUpperInvariant();
            var (debitAcct, creditAcct) = ResolveLegs(ev.AccountId, kind);

            var debit = CreateEntry($"LE-{entries.Count + 1:D6}", debitAcct, "debit", ev.AmountMinor, cur, ev.EventId, prevHash);
            entries.Add(debit);
            prevHash = debit.EntryHash;
            totalDebits = checked(totalDebits + ev.AmountMinor);

            var credit = CreateEntry($"LE-{entries.Count + 1:D6}", creditAcct, "credit", ev.AmountMinor, cur, ev.EventId, prevHash);
            entries.Add(credit);
            prevHash = credit.EntryHash;
            totalCredits = checked(totalCredits + ev.AmountMinor);

            appliedByKey[ev.IdempotencyKey] = ev with { Kind = kind, Currency = cur };
            appliedCount++;
        }

        ReconcilePayouts(appliedByKey, settledPayouts, exceptions);
        return new(events.Count, appliedCount, duplicatesSkipped, exceptions.Count,
            totalDebits, totalCredits, totalDebits == totalCredits, prevHash, entries, exceptions);
    }

    public ReconciliationReport ReconcileFromFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Events file path must be non-empty.", nameof(path));
        if (!File.Exists(path)) throw new FileNotFoundException($"Billing events file not found: {path}", path);
        List<BillingEvent>? events;
        try { events = JsonSerializer.Deserialize<List<BillingEvent>>(File.ReadAllText(path), JsonOptions); }
        catch (JsonException ex) { throw new InvalidDataException($"Invalid billing events JSON in '{path}': {ex.Message}", ex); }
        return events is null ? throw new InvalidDataException($"Billing events file '{path}' must contain a JSON array.") : Reconcile(events);
    }

    public static bool VerifyAuditChain(IReadOnlyList<LedgerEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var prev = GenesisHash;
        foreach (var e in entries)
        {
            if (e.PrevHash != prev || !string.Equals(e.EntryHash, ComputeHash(e.EntryId, e.AccountId, e.Direction, e.AmountMinor, e.Currency, e.EventId, e.PrevHash), StringComparison.Ordinal))
                return false;
            prev = e.EntryHash;
        }
        return true;
    }

    private static void ReconcilePayouts(Dictionary<string, BillingEvent> appliedByKey, IReadOnlyList<BillingEvent>? settledPayouts, List<ReconciliationException> exceptions)
    {
        if (settledPayouts is null) return;
        var payoutsByKey = new Dictionary<string, BillingEvent>(StringComparer.Ordinal);
        foreach (var p in settledPayouts)
            if (p is not null && !string.IsNullOrWhiteSpace(p.IdempotencyKey)) payoutsByKey[p.IdempotencyKey] = p;

        foreach (var (key, ev) in appliedByKey)
        {
            if (ev.Kind is not ("charge" or "refund")) continue;
            if (!payoutsByKey.TryGetValue(key, out var payout))
            {
                exceptions.Add(new("REC-UNSETTLED-001", ev.EventId, ev.AccountId, $"No settled payout record found for idempotency key '{key}'."));
                continue;
            }
            var payoutCur = (payout.Currency ?? "").Trim().ToUpperInvariant();
            if (payout.AmountMinor != ev.AmountMinor || payoutCur != ev.Currency)
                exceptions.Add(new("REC-MISMATCH-001", ev.EventId, ev.AccountId, $"Expected {ev.AmountMinor} {ev.Currency}, settled {payout.AmountMinor} {payoutCur}."));
        }
    }

    private static string? ValidateEvent(BillingEvent? ev) => ev switch
    {
        null => "Event record is null.",
        _ when string.IsNullOrWhiteSpace(ev.EventId) => "EventId must be non-empty.",
        _ when string.IsNullOrWhiteSpace(ev.IdempotencyKey) => "IdempotencyKey must be non-empty.",
        _ when string.IsNullOrWhiteSpace(ev.AccountId) => "AccountId must be non-empty.",
        _ when string.IsNullOrWhiteSpace(ev.Kind) || !ValidKinds.Contains(ev.Kind.Trim()) => $"Unsupported billing event kind '{ev.Kind}'.",
        _ when ev.AmountMinor <= 0 => "AmountMinor must be strictly positive in minor units.",
        _ when string.IsNullOrWhiteSpace(ev.Currency) || ev.Currency.Trim().Length != 3 => "Currency must be a 3-letter ISO code.",
        _ => null
    };

    private static (string, string) ResolveLegs(string accountId, string kind) => kind switch
    {
        "charge" => ($"ar:{accountId}", "revenue:subscriptions"),
        "credit" => ("contra:credits", $"ar:{accountId}"),
        "refund" => ("contra:refunds", "clearing:payouts"),
        "dispute_hold" => ("escrow:disputes", $"ar:{accountId}"),
        "dispute_release" => ($"ar:{accountId}", "escrow:disputes"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported event kind.")
    };

    private static LedgerEntry CreateEntry(string id, string acct, string dir, long minor, string cur, string evId, string prev) =>
        new(id, acct, dir, minor, cur, evId, prev, ComputeHash(id, acct, dir, minor, cur, evId, prev));

    private static string ComputeHash(string id, string acct, string dir, long minor, string cur, string evId, string prev) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{id}|{acct}|{dir}|{minor}|{cur}|{evId}|{prev}")));
}
