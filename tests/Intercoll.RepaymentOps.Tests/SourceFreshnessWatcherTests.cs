using Intercoll.RepaymentOps.Api;
using Xunit;

namespace Intercoll.RepaymentOps.Tests;

public sealed class SourceFreshnessWatcherTests
{
    private static string WriteTempFile(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"watch-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void Check_WhenSourceChangedAfterRuleDate_ReturnsStaleWarning()
    {
        var watchFile = WriteTempFile("""
            {
              "updated_on": "2026-12-23",
              "sources": {
                "sg-unsecured-debt-cap": {
                  "country": "sg",
                  "last_changed_on": "2026-12-23"
                }
              }
            }
            """);
        try
        {
            var watcher = new SourceFreshnessWatcher(new CountryRulePackLoader(), watchFilePath: watchFile);
            var report = watcher.Check("sg", "UTC");

            Assert.True(report.IsStale);
            Assert.Equal("sg", report.Country);
            Assert.Equal("UTC", report.TimeZoneId);
            Assert.Contains(report.Warnings, w => w.Contains("sg-unsecured-debt-cap") && w.Contains("2026-12-23"));
        }
        finally
        {
            File.Delete(watchFile);
        }
    }

    [Fact]
    public void Check_WhenSourceMatchesOrPredatesRuleDate_IsNotStale()
    {
        var watchFile = WriteTempFile("""
            {
              "updated_on": "2026-12-06",
              "sources": {
                "sg-unsecured-debt-cap": {
                  "country": "sg",
                  "last_changed_on": "2026-12-06"
                }
              }
            }
            """);
        try
        {
            var watcher = new SourceFreshnessWatcher(new CountryRulePackLoader(), watchFilePath: watchFile);
            var report = watcher.Check("sg");

            Assert.False(report.IsStale);
            Assert.Empty(report.Warnings);
            Assert.Equal(TimeZoneInfo.Local.Id, report.TimeZoneId);
        }
        finally
        {
            File.Delete(watchFile);
        }
    }

    [Fact]
    public void Check_WhenWatchFileMissing_ReturnsSafeEmptyReport()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.json");
        var watcher = new SourceFreshnessWatcher(new CountryRulePackLoader(), watchFilePath: missing);

        var report = watcher.Check("nz");

        Assert.False(report.IsStale);
        Assert.Empty(report.Warnings);
    }

    [Fact]
    public void Check_WhenWatchJsonMalformed_ReportsWarningWithoutThrowing()
    {
        var watchFile = WriteTempFile("{not valid json");
        try
        {
            var watcher = new SourceFreshnessWatcher(new CountryRulePackLoader(), watchFilePath: watchFile);
            var report = watcher.Check("us", "Invalid/Zone");

            Assert.False(report.IsStale);
            Assert.Equal(TimeZoneInfo.Local.Id, report.TimeZoneId);
            Assert.Contains(report.Warnings, w => w.Contains("Could not parse watch file"));
        }
        finally
        {
            File.Delete(watchFile);
        }
    }
}
