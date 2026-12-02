# intercoll-repayment-ops

Reference data and operations service for a New Zealand consumer-debt purchaser. It models fair repayment plans, affordability caps, breathing space, field visits, disputes, hardship referrals, write-off checks and audit events.

## Stack

- .NET 10 minimal API
- C# domain service with xUnit tests
- Static operations dashboard in `wwwroot`
- GitHub Actions CI

## Run

```bash
dotnet run --project src/Intercoll.RepaymentOps.Api
dotnet test
```

## API

- `GET /api/accounts`
- `GET /api/accounts/{id}`
- `POST /api/accounts/{id}/plan`
- `POST /api/accounts/{id}/breathing-space`
- `POST /api/visits`
- `GET /api/visits`
- `GET /api/audit`
- `GET /health`

## Settlement Evaluation & Compromise Engine

Domain service (`SettlementService.cs`) calculating statutory fairness thresholds and full-and-final settlement terms for consumer debt accounts.

### What it does

- **Discount Threshold Verification**: Automatically validates proposed lump-sum payments against standard policy caps (maximum 30% discount) and approved hardship concessions (up to 60% discount).
- **Dispute & Balance Protection**: Rejects settlement negotiations on active disputed debts or offers exceeding current account balance.
- **Cryptographic Audit Token**: Emits a deterministic SHA-256 settlement release token encoding account ID, settlement amount, forgiven debt, and approval status for permanent compliance record keeping.

### Runnable Example

```csharp
using Intercoll.RepaymentOps.Api;

var service = new SettlementService();
var account = new DebtAccount("ACC-01", "Jane Doe", 5000m, 500m, 1200m, 800m, HardshipStatus.None);
var offer = new SettlementOfferRequest("ACC-01", 4000m, DateOnly.FromDateTime(DateTime.UtcNow), "Personal Savings");

var result = service.EvaluateOffer(account, offer);

Console.WriteLine($"Approved: {result.Approved}, Discount: {result.DiscountPercentage}%, Token: {result.SettlementToken}");
```

### Limits

- In-memory domain calculation engine; does not directly execute banking payment transactions or automated credit bureau updates.
- Hardship concessions greater than 60% require escalated manual board approval.

## Country Rule Packs

Rules are stored as versioned JSON packs under `packs/<country>/rules.json` and pinned in `sources.lock.json` (`rules as of 2026-12-02`). New Zealand (`nz`) remains the default when `country` is omitted; passing an unknown or unsupported country code fails with an explicit error instead of falling back silently.

| Country | Code | Currency | Rules covered |
|---|---|---|---|
| New Zealand | `nz` | NZD | Surplus affordability shares, breathing-space bounds, committee write-off caps, dispute pause |
| United States | `us` | USD | Federal CCPA Title III weekly disposable-earnings cap (`25%` / `30 x $7.25`), CFPB Regulation F 7-day call cooldown, 30-day validation period, dispute collection pause |

### Runnable Example (`us`)

```csharp
var svc = new RepaymentService();
var usAccount = new DebtAccount("US-1", "Example", 2400m, 200m, 368m, 0m, HardshipStatus.None);
var weeklyCap = svc.AffordableAmount(usAccount, country: "us"); // 92.00
var summary = svc.Summarise(usAccount, activePlan: false, daysSinceContact: 4, country: "us");
```

### Not covered yet

- U.S. state-level wage garnishment exemptions stricter than federal CCPA limits (e.g., Texas, Pennsylvania, New York, California).
- Federal statutory "breathing space" moratoria or standardized hardship committee write-off dollar thresholds (omitted from `packs/us/rules.json`; calling `ApplyBreathingSpace` or `IsWriteOffEligible` with `country: "us"` throws `NotSupportedException`).

Not legal or tax advice - check the official source.

