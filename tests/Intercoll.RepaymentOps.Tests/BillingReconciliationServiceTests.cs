namespace Intercoll.RepaymentOps.Tests;

using System.Text.Json;
using Intercoll.RepaymentOps.Api;
using Xunit;

public sealed class BillingReconciliationServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Reconcile_NormalBatchWithMatchingPayouts_BalancesWithZeroExceptions()
    {
        var svc = new BillingReconciliationService();
        var events = new[]
        {
            new BillingEvent("EV-1", "idem-1", "ACC-100", "charge", 4900, "SGD", Now),
            new BillingEvent("EV-2", "idem-2", "ACC-100", "credit", 900, "SGD", Now),
            new BillingEvent("EV-3", "idem-3", "ACC-200", "refund", 1200, "SGD", Now)
        };
        var payouts = new[]
        {
            new BillingEvent("PO-1", "idem-1", "ACC-100", "charge", 4900, "SGD", Now),
            new BillingEvent("PO-3", "idem-3", "ACC-200", "refund", 1200, "SGD", Now)
        };

        var report = svc.Reconcile(events, payouts);

        Assert.Equal(3, report.EventsIn);
        Assert.Equal(3, report.EventsApplied);
        Assert.Equal(0, report.DuplicatesSkipped);
        Assert.Equal(0, report.ExceptionsCount);
        Assert.Equal(7000, report.TotalDebitsMinor);
        Assert.Equal(7000, report.TotalCreditsMinor);
        Assert.True(report.LedgerBalanced);
        Assert.Equal(6, report.Entries.Count);
        Assert.True(BillingReconciliationService.VerifyAuditChain(report.Entries));
    }

    [Fact]
    public void Reconcile_DuplicateIdempotencyKey_AppliesOnceOnly()
    {
        var svc = new BillingReconciliationService();
        var events = new[]
        {
            new BillingEvent("EV-1", "idem-dup", "ACC-1", "charge", 2500, "USD", Now),
            new BillingEvent("EV-1-RETRY", "idem-dup", "ACC-1", "charge", 2500, "USD", Now.AddSeconds(5))
        };

        var report = svc.Reconcile(events);

        Assert.Equal(2, report.EventsIn);
        Assert.Equal(1, report.EventsApplied);
        Assert.Equal(1, report.DuplicatesSkipped);
        Assert.Equal(2500, report.TotalDebitsMinor);
        Assert.Equal(2500, report.TotalCreditsMinor);
        Assert.True(report.LedgerBalanced);
    }

    [Fact]
    public void Reconcile_EmptyBatch_ReturnsZeroBalancedReport()
    {
        var svc = new BillingReconciliationService();
        var report = svc.Reconcile([]);

        Assert.Equal(0, report.EventsIn);
        Assert.Equal(0, report.EventsApplied);
        Assert.Equal(0, report.DuplicatesSkipped);
        Assert.Equal(0, report.ExceptionsCount);
        Assert.Equal(0, report.TotalDebitsMinor);
        Assert.Equal(0, report.TotalCreditsMinor);
        Assert.True(report.LedgerBalanced);
        Assert.Equal(BillingReconciliationService.GenesisHash, report.FinalAuditHash);
        Assert.True(BillingReconciliationService.VerifyAuditChain(report.Entries));
    }

    [Fact]
    public void Reconcile_MalformedEvents_RecordsSchemaExceptionsWithoutCrashing()
    {
        var svc = new BillingReconciliationService();
        var events = new[]
        {
            new BillingEvent("", "idem-a", "ACC-1", "charge", 1000, "SGD", Now),
            new BillingEvent("EV-NEG", "idem-b", "ACC-1", "charge", 0, "SGD", Now),
            new BillingEvent("EV-BAD-KIND", "idem-c", "ACC-1", "wire", 1000, "SGD", Now),
            new BillingEvent("EV-BAD-CUR", "idem-d", "ACC-1", "charge", 1000, "SG", Now),
            new BillingEvent("EV-OK", "idem-ok", "ACC-1", "dispute_hold", 500, "SGD", Now)
        };

        var report = svc.Reconcile(events);

        Assert.Equal(5, report.EventsIn);
        Assert.Equal(1, report.EventsApplied);
        Assert.Equal(4, report.ExceptionsCount);
        Assert.All(report.Exceptions, ex => Assert.Equal("REC-SCHEMA-001", ex.Code));
        Assert.Equal(500, report.TotalDebitsMinor);
        Assert.Equal(500, report.TotalCreditsMinor);
        Assert.True(report.LedgerBalanced);
    }

    [Fact]
    public void Reconcile_BoundarySingleMinorUnit_PostsExactCent()
    {
        var svc = new BillingReconciliationService();
        var events = new[]
        {
            new BillingEvent("EV-1C", "idem-1c", "ACC-1", "charge", 1, "SGD", Now),
            new BillingEvent("EV-REL", "idem-rel", "ACC-1", "dispute_release", 1, "SGD", Now)
        };

        var report = svc.Reconcile(events);

        Assert.Equal(2, report.EventsApplied);
        Assert.Equal(2, report.TotalDebitsMinor);
        Assert.Equal(2, report.TotalCreditsMinor);
        Assert.True(report.LedgerBalanced);
    }

    [Fact]
    public void Reconcile_PayoutMismatchAndUnsettled_ReportsExplicitExceptions()
    {
        var svc = new BillingReconciliationService();
        var events = new[]
        {
            new BillingEvent("EV-A", "idem-a", "ACC-1", "charge", 1000, "SGD", Now),
            new BillingEvent("EV-B", "idem-b", "ACC-2", "charge", 2000, "SGD", Now)
        };
        var payouts = new[]
        {
            new BillingEvent("PO-A", "idem-a", "ACC-1", "charge", 950, "SGD", Now)
        };

        var report = svc.Reconcile(events, payouts);

        Assert.Equal(2, report.ExceptionsCount);
        Assert.Contains(report.Exceptions, e => e.Code == "REC-MISMATCH-001" && e.EventId == "EV-A");
        Assert.Contains(report.Exceptions, e => e.Code == "REC-UNSETTLED-001" && e.EventId == "EV-B");
    }

    [Fact]
    public void ReconcileFromFile_MissingOrInvalidJson_ThrowsClearError()
    {
        var svc = new BillingReconciliationService();
        var missingPath = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.json");
        Assert.Throws<FileNotFoundException>(() => svc.ReconcileFromFile(missingPath));

        var corruptPath = Path.Combine(Path.GetTempPath(), $"corrupt-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(corruptPath, "{not-an-array");
            Assert.Throws<InvalidDataException>(() => svc.ReconcileFromFile(corruptPath));
        }
        finally
        {
            File.Delete(corruptPath);
        }
    }

    [Fact]
    public void Property_DoubleEntryAlwaysBalancedAndAuditChainDetectsTampering()
    {
        var svc = new BillingReconciliationService();
        var rng = new Random(42);
        var kinds = new[] { "charge", "credit", "refund", "dispute_hold", "dispute_release" };
        var events = Enumerable.Range(0, 100)
            .Select(i => new BillingEvent(
                $"EV-{i}",
                i % 5 == 0 ? $"idem-{i / 2}" : $"idem-{i}",
                $"ACC-{rng.Next(1, 10)}",
                kinds[rng.Next(kinds.Length)],
                rng.NextInt64(1, 50_000),
                "SGD",
                Now.AddMinutes(i)))
            .ToList();

        var report = svc.Reconcile(events);

        Assert.Equal(report.TotalDebitsMinor, report.TotalCreditsMinor);
        Assert.True(report.LedgerBalanced);
        Assert.True(BillingReconciliationService.VerifyAuditChain(report.Entries));

        var tampered = report.Entries.ToList();
        tampered[0] = tampered[0] with { AmountMinor = tampered[0].AmountMinor + 1 };
        Assert.False(BillingReconciliationService.VerifyAuditChain(tampered));
    }
}
