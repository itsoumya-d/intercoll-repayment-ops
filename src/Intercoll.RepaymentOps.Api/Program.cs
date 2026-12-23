using System.Text.Json.Serialization;
using Intercoll.RepaymentOps.Api;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});
builder.Services.AddSingleton<CountryRulePackLoader>();
builder.Services.AddSingleton<SourceFreshnessWatcher>();
builder.Services.AddSingleton<RepaymentService>();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
var app = builder.Build();
var startupFreshness = app.Services.GetRequiredService<SourceFreshnessWatcher>().Check();
foreach (var warning in startupFreshness.Warnings)
{
    app.Logger.LogWarning("{FreshnessWarning}", warning);
}
app.UseDefaultFiles();
app.UseStaticFiles();

var accounts = new Dictionary<string, DebtAccount>
{
    ["DM-1042"] = new("DM-1042", "A. Taylor", 4820m, 320m, 980m, 720m, HardshipStatus.None),
    ["DM-2087"] = new("DM-2087", "M. Singh", 12750m, 850m, 1150m, 1040m, HardshipStatus.FinancialHardship),
    ["DM-3311"] = new("DM-3311", "J. Walker", 2380m, 0m, 1500m, 1100m, HardshipStatus.BreathingSpace)
};
var plans = new Dictionary<string, RepaymentPlan>();
var visits = new List<FieldVisit>();
var audit = new List<AuditEvent>();

app.MapGet("/api/accounts", (string? country, RepaymentService svc) =>
{
    var selected = country ?? CountryRulePackLoader.DefaultCountry;
    try
    {
        return Results.Ok(accounts.Values.Select(a =>
            svc.Summarise(a, plans.ContainsKey(a.Id), a.Id == "DM-1042" ? 12 : 4, selected)));
    }
    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or InvalidDataException)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapGet("/api/accounts/{id}", (string id) =>
    accounts.TryGetValue(id, out var account) ? Results.Ok(account) : Results.NotFound());

app.MapPost("/api/accounts/{id}/plan", (string id, string? country, PlanRequest request, RepaymentService svc) =>
{
    if (!accounts.TryGetValue(id, out var account)) return Results.NotFound();
    try
    {
        var plan = svc.BuildPlan(account, request, country ?? CountryRulePackLoader.DefaultCountry);
        plans[id] = plan;
        audit.Add(new(id, "plan.created", $"{plan.ScheduledPayment:0.00} {plan.Frequency}", DateTimeOffset.UtcNow));
        return Results.Ok(plan);
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or InvalidDataException)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/accounts/{id}/breathing-space", (string id, int? days, string? country, RepaymentService svc) =>
{
    if (!accounts.TryGetValue(id, out var account)) return Results.NotFound();
    try
    {
        var plan = svc.ApplyBreathingSpace(account, DateOnly.FromDateTime(DateTime.UtcNow), days ?? 30, country ?? CountryRulePackLoader.DefaultCountry);
        accounts[id] = account with { Hardship = HardshipStatus.BreathingSpace };
        audit.Add(new(id, "breathing-space.started", plan.Rationale, DateTimeOffset.UtcNow));
        return Results.Ok(plan);
    }
    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or InvalidDataException)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/visits", (FieldVisit visit, RepaymentService svc) =>
{
    try
    {
        var saved = svc.RecordVisit(visit);
        visits.Add(saved);
        audit.Add(new(saved.AccountId, "visit.recorded", saved.Outcome.ToString(), DateTimeOffset.UtcNow));
        return Results.Created($"/api/visits/{visits.Count}", saved);
    }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
});

app.MapGet("/api/visits", () => visits);
app.MapGet("/api/audit", () => audit);
app.MapGet("/api/freshness", (string? country, string? tz, SourceFreshnessWatcher watcher) =>
    Results.Ok(watcher.Check(country, tz)));
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.Run();
