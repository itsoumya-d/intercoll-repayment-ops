# intercoll-repayment-ops

[![ci](https://github.com/itsoumya-d/intercoll-repayment-ops/actions/workflows/ci.yml/badge.svg)](https://github.com/itsoumya-d/intercoll-repayment-ops/actions/workflows/ci.yml)
[![Daily Source Watch](https://github.com/itsoumya-d/intercoll-repayment-ops/actions/workflows/watch.yml/badge.svg)](https://github.com/itsoumya-d/intercoll-repayment-ops/actions/workflows/watch.yml)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)

Multi-jurisdiction consumer-debt repayment operations service (.NET 10 minimal API, C#, xUnit): models fair repayment plans, affordability caps, breathing space, field visits, disputes, hardship referrals, write-off checks, settlement compromise tokens, and SHA-256 audit events backed by declarative country rule packs and a daily official-source watcher.

## Measured Impact

- **Verify-and-repair loop (`VerifyRepairService` + `rubric.json`):** lifts broken `RepaymentPlan` payloads from **`30.0 / 100` (`passed: false`) to `100.0 / 100` (`passed: true`)** in <= 3 deterministic rounds with a JSONL repair ledger, while escalating `Disputed`, `BreathingSpace`, and blank `AccountId` cases to human review.
- **Compliance & suite verification:** **`95 / 95` xUnit tests passing in `219 ms`** on `.NET 10.0.403` (latest `main` `ci` run `52881696002` and `Daily Source Watch` run `52977558211` both green).
- **Jurisdiction coverage:** **`5` declarative country packs** (`gb`, `in`, `nz`, `sg`, `us`) verified against **`13` locked official source URLs** in [`sources.lock.json`](sources.lock.json).

## Quick Start

```bash
dotnet restore && dotnet test --no-restore          # 95 passed, 0 failed (~219 ms)
dotnet run --project src/Intercoll.RepaymentOps.Api # starts API + wwwroot dashboard
```

## Stack

- .NET 10 minimal API
- C# domain service with xUnit tests
- Static operations dashboard in `wwwroot`
- GitHub Actions CI (`ci.yml`) & scheduled official-source watcher (`watch.yml`)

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

Rules are stored as versioned JSON packs under `packs/<country>/rules.json` and pinned in `sources.lock.json` (`rules as of 2026-12-26`). New Zealand (`nz`) remains the default when `country` is omitted; passing an unknown or unsupported country code fails with an explicit error instead of falling back silently. Not legal or tax advice - check the official source.

| Country | Code | Currency | Rules covered |
|---|---|---|---|
| New Zealand | `nz` | NZD | Surplus affordability shares, breathing-space bounds, committee write-off caps, dispute pause |
| United States | `us` | USD | Federal CCPA Title III weekly disposable-earnings cap (`25%` / `30 x $7.25`), CFPB Regulation F 7-day call cooldown, 30-day validation period, dispute collection pause |
| Singapore | `sg` | SGD | MAS Credit Limit Management Measure (6x trigger / 12x cap of monthly income), MAS industry borrowing limit (12x annual income), surplus affordability shares (repo policy, same structure as the NZ pack) |
| United Kingdom | `gb` | GBP | DWP Direct Earnings Attachment Table A standard weekly deduction bands + 60% protected earnings floor, Debt Respite Scheme (60-day standard Breathing Space), FCA CONC 7.14.1R dispute pause, DRO eligibility thresholds (`< £50,000`, `< £75/month`, `12 months`) |
| India | `in` | INR | RBI microfinance household income cap (`INR 3,00,000`), `50%` maximum repayment-to-income obligation cap, `8:00 a.m.–7:00 p.m.` IST recovery-agent calling window |

### Runnable Example (`us`)

```csharp
var svc = new RepaymentService();
var usAccount = new DebtAccount("US-1", "Example", 2400m, 200m, 368m, 0m, HardshipStatus.None);
var weeklyCap = svc.AffordableAmount(usAccount, country: "us"); // 92.00
var summary = svc.Summarise(usAccount, activePlan: false, daysSinceContact: 4, country: "us");
```

### Runnable Example (`sg`)

```csharp
var svc = new RepaymentService();
var sgAccount = new DebtAccount("SG-1", "Example", 19500m, 0m, 750m, 0m, HardshipStatus.None);
var cap = svc.EvaluateUnsecuredDebtCap(sgAccount, country: "sg"); // MultipleOfMonthlyIncome 6, TriggerExceeded false, HeadroomToAbsoluteCap 19500
var affordable = svc.AffordableAmount(sgAccount, country: "sg"); // 375.00 (50% repo-policy share of the 750 weekly surplus)
```

### Runnable Example (`gb`)

```csharp
var svc = new RepaymentService();
var gbAccount = new DebtAccount("GB-1", "Example", 2400m, 200m, 520m, 300m, HardshipStatus.None);
var weeklyDeaCap = svc.AffordableAmount(gbAccount, country: "gb"); // 78.00 (15% of GBP 520 weekly net earnings)
var breathing = svc.ApplyBreathingSpace(gbAccount, DateOnly.FromDateTime(DateTime.UtcNow), 60, country: "gb");
```

### Runnable Example (`in`)

```csharp
var svc = new RepaymentService();
var inAccount = new DebtAccount("IN-1", "Example", 10000m, 2000m, 6000m, 2000m, HardshipStatus.None);
var weeklyInCap = svc.AffordableAmount(inAccount, country: "in"); // 2000.00 (50% of 4000 surplus)
```

### Not covered yet

- India: RBI's `BS_ViewMasDirections.aspx?id=12256` page displays a withdrawal banner (`Withdrawn04122025.jpg`) as of `2026-12-26`; verify the successor consolidated RBI direction before production use. Statutory breathing-space windows, write-off thresholds, court garnishment limits, and state-level moneylending statutes are omitted (`ApplyBreathingSpace` and `IsWriteOffEligible` throw `NotSupportedException` for `country: "in"`).

- UK committee write-off thresholds are omitted (`packs/gb/rules.json` defines DRO statutory eligibility under `gb-dro-eligibility` rather than an invented internal write-off limit; calling `IsWriteOffEligible` with `country: "gb"` throws `NotSupportedException`).
- UK DEA Higher Rate (Table B), daily/monthly frequency tables, and multiple concurrent attachment-of-earnings priority rules (only Table A standard weekly net-earnings bands are implemented here; `account.WeeklyIncome` is treated as weekly net earnings in GBP, and `EssentialSpend` is not deducted under DEA).
- Scotland (Statutory Moratorium / Debt Arrangement Scheme / Minimal Asset Process) and Northern Ireland debt-respite equivalents (the Breathing Space and DRO rules cited apply to England and Wales).

- Singapore Debt Repayment Scheme (DRS) eligibility, statutory breathing-space moratoria and committee write-off thresholds are not modeled (`packs/sg/rules.json` defines no breathing-space or write-off rules; calling `ApplyBreathingSpace` or `IsWriteOffEligible` with `country: "sg"` throws `NotSupportedException`). The Insolvency Office site did not resolve at verification time, so no DRS figures are pinned.
- The SG affordability shares (0.5 standard / 0.25 hardship) are this repo's repayment policy values, in the same surplus-share structure as the NZ pack; only the 6x/12x multiples are MAS's stated numbers. `EvaluateUnsecuredDebtCap` reports outstanding debt against those multiples — actual credit-limit headroom needs facility-limit data the account does not carry.
- U.S. state-level wage garnishment exemptions stricter than federal CCPA limits (e.g., Texas, Pennsylvania, New York, California).
- Federal statutory "breathing space" moratoria or standardized hardship committee write-off dollar thresholds (omitted from `packs/us/rules.json`; calling `ApplyBreathingSpace` or `IsWriteOffEligible` with `country: "us"` throws `NotSupportedException`).

Not legal or tax advice - check the official source.

## Claim Fraud & AML Risk Evaluation Gate

After this, risk engineers can score claim and AML submissions across structured minor-unit amounts, 24-hour velocity, payout-graph linkage, document mismatch, free-text cues, and optional watchlist enrichment with human-review escalation using `ClaimRiskEvaluator`.

Measured on the 12-case labeled evaluation fixture via `dotnet test --filter ClaimRiskServiceTests`:
- **Fixed-dataset routing accuracy (`RunFixedEvalBenchmark()`):** `5/12` (`0.4167`) before (amount-only threshold) -> **`12/12` (`1.0000`) after** (`BaselineCorrect: 5`, `ModelCorrect: 12`).

```csharp
using Intercoll.RepaymentOps.Api;

var evaluator = new ClaimRiskEvaluator();
var decision = evaluator.Evaluate(
    new ClaimSubmission("C-500", "A-12", 495_000, "SGD", 5, true, true, "split payout urgent cash"));
Console.WriteLine($"{decision.Decision} score={decision.RiskScore} signals={string.Join(",", decision.TriggeredSignals)}");
```

### Limits

- Uses deterministic multi-signal scoring over structured fields, linkage flags, and keyword matching with an optional synchronous watchlist callback; live ML inference endpoints and OCR image parsing belong to upstream extraction services.

## How it stays current

- **What is watched**: Every official `source_url` pinned in `sources.lock.json` (`us`, `sg`, `gb` regulator pages).
- **When it runs**: `.github/workflows/watch.yml` runs `python3 scripts/watch.py` once daily at `06:00 UTC` (and on `workflow_dispatch`).
- **What it writes**: On any normalized text SHA-256 hash change, it writes `watch/<country>/<YYYY-MM-DD>.json` (`url`, `old_hash`, `new_hash`, `changed_lines`), updates `watch/latest.json`, commits only `watch/` changes, and opens a GitHub issue titled `Source changed: <what>`. Unreachable pages are logged to the job summary and retried the next morning so the workflow always exits `0`.
- **Human approval**: The watcher never edits `packs/*/rules.json` automatically; a human reviews every opened issue before changing any rule.
- **Runtime warning**: `SourceFreshnessWatcher` reads `RepaymentOps:Country` (default `nz`) and `RepaymentOps:TimeZone` (default `TimeZoneInfo.Local`), loads `watch/latest.json`, logs a startup warning if any rule is older than its newest source change, and exposes `GET /api/freshness`.

```bash
python3 -m unittest tests/test_watch.py
dotnet test --filter SourceFreshnessWatcherTests
```

Measured on the 4-case offline HTML fixture suite (`python3 -m unittest tests/test_watch.py`): `0 / 4` before (`scripts/watch.py` absent) -> `4 / 4` after (`Ran 4 tests` OK). xUnit `SourceFreshnessWatcherTests`: `4 / 4` passed.

## Combined with `HEROS-RL`

`HEROS-RL`'s `integrations/intercoll-repayment-ops/adapter.py` reads this service's public `/health`, `/api/accounts`, and `/api/freshness` endpoints (or exported JSON snapshots) to gate PostgreSQL migration plans against protected account status and rule-pack freshness without copying code between repos.
Run end to end from `HEROS-RL` (`rows_in = rows_out + rows_rejected` -> `6 = 2 + 4`): `python3 integrations/intercoll-repayment-ops/adapter.py --fixtures integrations/intercoll-repayment-ops/fixtures/batch.json --snapshot integrations/intercoll-repayment-ops/fixtures/repayment_snapshot.json` (or `--base-url http://127.0.0.1:5000`).
Integration tests live in `HEROS-RL/tests/test_intercoll_repayment_ops_integration.py` (`8 / 8` passing against both snapshot fixtures and a loopback HTTP server).

## Billing Ledger & Payout Reconciliation

`BillingReconciliationService` (`src/Intercoll.RepaymentOps.Api/BillingReconciliationService.cs`) turns integer minor-unit billing events (`charge`, `credit`, `refund`, `dispute_hold`, `dispute_release`) into idempotent, balanced double-entry ledger postings with a SHA-256 hash-chained audit trail and payout exception reporting (`REC-SCHEMA-001`, `REC-UNSETTLED-001`, `REC-MISMATCH-001`).

### Runnable Example & Measured Invariant

```bash
dotnet test --filter BillingReconciliationServiceTests
```

Measured across 100 seeded billing events (including duplicate idempotency-key replays): **`TotalDebitsMinor == TotalCreditsMinor` (`LedgerBalanced: true`), `0` duplicate postings, tamper check detects 1-cent mutation, `8 / 8` tests passing**.

### Limits
- In-memory and JSON-file reconciliation engine; does not call external payment gateways or persist postings to PostgreSQL directly.

## Verify-and-Repair Loop (`VerifyRepairService`)

After this, repayment operations engineers can score `RepaymentPlan` outputs against a data-driven rubric (`rubric.json`), mechanically repair deterministic defects in at most 3 rounds with a JSONL ledger (`RepairLedgerEntry`), and escalate non-mechanical faults (`Disputed`, `BreathingSpace`, blank `AccountId`) for human review with one command:

```bash
dotnet test --no-restore --filter VerifyRepairServiceTests
```

### Rubric (`rubric.json`, pass >= 85, max 3 rounds)

| Check ID | Weight | Threshold | Kind | Repair rule |
| --- | ---: | ---: | --- | --- |
| `required_fields` | 20 | 1.0 | `mechanical` | Trim `AccountId`/`Rationale`, fill default rationale; blank `AccountId` escalates to human |
| `instalment_math` | 25 | 1.0 | `mechanical` | Recompute `TotalRepayable = ScheduledPayment * Instalments` when drifted |
| `date_order` | 15 | 1.0 | `mechanical` | Recompute `FinalPayment` from `FirstPayment` + `Frequency` + `Instalments` |
| `affordability_bounds` | 20 | 1.0 | `mechanical` | Clamp `Instalments >= 1` and `ScheduledPayment` within `(0, Balance]` |
| `compliance_hold` | 20 | 1.0 | `human` | `Disputed` or `BreathingSpace` accounts are reported and never silently modified |

### Before / After Example (`BrokenPlan_RepairsToPassAndWritesJsonlLedger`)

- Before: score **`30.0 / 100`** (`passed: false` — untrimmed `AccountId`, blank `Rationale`, `Instalments=0`, `ScheduledPayment=1500` > `Balance=1200`, `TotalRepayable=999`, `FinalPayment < FirstPayment`).
- After: score **`100.0 / 100`** (`passed: true`, JSONL ledger written with `scoreBefore -> scoreAfter`, `7 / 7` tests passing in `169 ms`).
- Limits: evaluates in-memory `RepaymentPlan` records against `rubric.json`; does not execute live payment reversals or auto-clear disputed accounts.

## Integration with `surface-karya`

Together, [`surface-karya`](https://github.com/itsoumya-d/surface-karya) and `intercoll-repayment-ops` gate repayment-plan approval UI cards against this repo's public country rule packs (`packs/<country>/rules.json`) for affordability caps, contact-hour windows, and dispute/breathing-space holds (`4/10` baseline -> `10/10` matched, `100/100` card score).
Run from `surface-karya`: `python3 integrations/intercoll-repayment-ops/run_example.py --ops-dir ../intercoll-repayment-ops`.

## Rule Distillation from Observed Decisions (`RuleDistillationService`)

Infers tighter country-pack rule overrides from observed historical plan decisions (`Approved` / `Rejected`), emits a SHA-256 `PatchDigest` and structured `Escalations`, and applies overrides onto an immutable `CountryRulePack` clone without mutating the source pack or weakening statutory dispute holds (`blockPlanOnDispute`, `pauseCollectionOnDispute`).

```bash
dotnet test --no-restore --filter RuleDistillationServiceTests
```

```csharp
var svc = new RuleDistillationService();
var report = svc.DistillFromDirectory("packs", "nz", observations);
var patched = svc.ApplyPatch(basePack, report); // immutable clone, idempotent
```

Measured on the 6-case mixed affordability + breathing-space fixture (`DistillOverrides_InfersTighterRules_AndMatchesObservedOutcomes`): **`3 / 6` matched before -> `6 / 6` matched after** (`7 / 7` xUnit tests passing).

### Limits
- Infers `standardSurplusShare`, `hardshipSurplusShare`, and breathing-space `maxDays` strictly downward from the base pack; relaxations and dispute-hold overrides are escalated for human review instead of applied automatically.
- Banded tax/DEA tables (such as `gb_dea_standard_weekly`) are not inferred yet; only scalar surplus-share packs are adjusted automatically.
