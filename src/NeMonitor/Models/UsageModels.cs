using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace NeMonitor.Models
{
    public enum RunoutSeverity
    {
        Unknown = 0,
        GoodToGo = 1,
        MildTight = 2,
        Watch = 3,
        HighRisk = 4,
        Critical = 5
    }

    public enum WarningKind
    {
        Runout = 0,
        DrainAnomaly = 1,
        SyncLag = 2
    }

    public sealed class TokenEvent
    {
        public string SessionId { get; set; } = string.Empty;
        public int StepIndex { get; set; }
        public DateTimeOffset TimestampUtc { get; set; }
        public string Model { get; set; } = "unknown";
        public long InputTokens { get; set; }
        public long CacheReadTokens { get; set; }
        public long OutputTokens { get; set; }
        public long TotalTokens => InputTokens + CacheReadTokens + OutputTokens;
        public long EffectiveTokens => InputTokens + OutputTokens + (CacheReadTokens / 10);
    }

    public sealed class SessionSummary
    {
        public string SessionId { get; set; } = string.Empty;
        public string Title { get; set; } = "Untitled session";
        public DateTimeOffset FirstActivityUtc { get; set; }
        public DateTimeOffset LastActivityUtc { get; set; }
        public int RequestCount { get; set; }
        public long InputTokens { get; set; }
        public long CacheReadTokens { get; set; }
        public long OutputTokens { get; set; }
        public string PrimaryModel { get; set; } = "unknown";

        [JsonIgnore]
        public long TotalTokens => InputTokens + CacheReadTokens + OutputTokens;

        [JsonIgnore]
        public double CacheHitRatio => (InputTokens + CacheReadTokens) > 0
            ? (double)CacheReadTokens / (InputTokens + CacheReadTokens)
            : 0.0;
    }

    public sealed class SessionLedgerEntry
    {
        public string SessionId { get; set; } = string.Empty;
        public string Title { get; set; } = "Untitled session";
        public DateTimeOffset FirstActivityUtc { get; set; }
        public DateTimeOffset LastActivityUtc { get; set; }
        public int RequestCount { get; set; }
        public long InputTokens { get; set; }
        public long CacheReadTokens { get; set; }
        public long OutputTokens { get; set; }
        public string PrimaryModel { get; set; } = "unknown";
    }

    public sealed class QuotaBucket
    {
        public string Id { get; set; } = string.Empty;
        public double RemainingFraction { get; set; } = 1.0;
        public DateTimeOffset? ResetTimeUtc { get; set; }

        [JsonIgnore]
        public double RemainingPercent => Math.Max(0.0, Math.Min(100.0, RemainingFraction * 100.0));

        [JsonIgnore]
        public double UsedPercent => 100.0 - RemainingPercent;
    }

    public sealed class QuotaGroup
    {
        public string Id { get; set; } = "gemini-models";
        public string Description { get; set; } = "Gemini Models";
        public List<QuotaBucket> Buckets { get; set; } = new List<QuotaBucket>();
    }

    public sealed class QuotaSnapshot
    {
        public DateTimeOffset CapturedAtUtc { get; set; }
        public string Source { get; set; } = "agy-cli";
        public List<QuotaGroup> Groups { get; set; } = new List<QuotaGroup>();
    }

    public sealed class PairedInterval
    {
        public string GroupId { get; set; } = string.Empty;
        public string BucketId { get; set; } = string.Empty;
        public DateTimeOffset StartUtc { get; set; }
        public DateTimeOffset EndUtc { get; set; }
        public double ConsumedPercent { get; set; }
        public long InputTokens { get; set; }
        public long CacheReadTokens { get; set; }
        public long OutputTokens { get; set; }
        public long EffectiveTokens { get; set; }
        public double DurationHours => Math.Max(0.001, (EndUtc - StartUtc).TotalHours);
    }

    public sealed class RunwayPoint
    {
        public double CycleFraction { get; set; }
        public double RemainingPercent { get; set; }
    }

    public sealed class RunoutProjection
    {
        public string BucketId { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public bool HasData { get; set; }
        public double RemainingPercent { get; set; }
        public DateTimeOffset? ResetTimeUtc { get; set; }
        public TimeSpan? TimeToReset { get; set; }
        public double BurnPercentPerHour { get; set; }
        public double DailyBurnPercent => BurnPercentPerHour * 24.0;
        public double? SafeDailyBudgetPercent { get; set; }
        public double ElapsedCycleHours { get; set; }
        public double ElapsedCycleFraction { get; set; }
        public double? ProjectedRunoutCycleFraction { get; set; }
        public List<RunwayPoint> RunwayHistory { get; set; } = new List<RunwayPoint>();
        public List<RunwayPoint> RunwayForecast { get; set; } = new List<RunwayPoint>();
        public string ShortStatusHeadline { get; set; } = "Syncing";
        public string PaceLeftLabel { get; set; } = "At this pace";
        public string PaceLeftValue { get; set; } = "--";
        public string ActionLabel { get; set; } = "To reach reset";
        public string ActionValue { get; set; } = "--";
        public double? AnchorRatePerHour { get; set; }
        public double? RecentRatePerHour { get; set; }
        public double BurnWindowHours { get; set; }
        public string BurnBasisLabel { get; set; } = "Awaiting data";
        public string BasisSentence { get; set; } = "Waiting for live quota data.";
        public string ConfidenceLabel { get; set; } = "Calibrating";
        public DateTimeOffset? ProjectedRunoutUtc { get; set; }
        public TimeSpan? RunoutBeforeReset { get; set; }
        public double ProjectedRemainingAtResetPercent { get; set; }
        public RunoutSeverity Severity { get; set; } = RunoutSeverity.Unknown;
        public string StatusWord { get; set; } = "Syncing";
        public string VerdictHeadline { get; set; } = "Waiting for live quota";
        public string VerdictDetail { get; set; } = "Reading local transcripts while checking agy quota.";
        public string TriggerReason { get; set; } = string.Empty;
        public int SampleCount { get; set; }
    }

    public sealed class WindowTotals
    {
        public string Label { get; set; } = string.Empty;
        public long InputTokens { get; set; }
        public long CacheReadTokens { get; set; }
        public long OutputTokens { get; set; }
        public int RequestCount { get; set; }
        public long TotalTokens => InputTokens + CacheReadTokens + OutputTokens;
        public long EffectiveTokens => InputTokens + OutputTokens + (CacheReadTokens / 10);
        public double CacheHitRatio => (InputTokens + CacheReadTokens) > 0
            ? (double)CacheReadTokens / (InputTokens + CacheReadTokens)
            : 0.0;
    }

    public sealed class TokenVsRegisteredSummary
    {
        public bool HasQuota { get; set; }
        public bool IsIndependentEstimate { get; set; }
        public string CycleLabel { get; set; } = "Current weekly cycle";
        public long LocalInputTokens { get; set; }
        public long LocalCacheReadTokens { get; set; }
        public long LocalOutputTokens { get; set; }
        public long LocalTotalTokens => LocalInputTokens + LocalCacheReadTokens + LocalOutputTokens;
        public long LocalEffectiveTokens => LocalInputTokens + LocalOutputTokens + (LocalCacheReadTokens / 10);
        public double CacheHitRatio => (LocalInputTokens + LocalCacheReadTokens) > 0
            ? (double)LocalCacheReadTokens / (LocalInputTokens + LocalCacheReadTokens)
            : 0.0;
        public double? RegisteredUsedPercent { get; set; }
        public double? ExpectedUsedPercent { get; set; }
        public double? DriftPercent { get; set; }
        public double? EffectiveTokensPerPercent { get; set; }
        public string StatusLabel { get; set; } = "Calibrating";
        public string StatusDetail { get; set; } = "Waiting for live quota sync.";
        public int PairedIntervals { get; set; }
    }

    public sealed class ModelUsageRow
    {
        public string Model { get; set; } = string.Empty;
        public long InputTokens { get; set; }
        public long CacheReadTokens { get; set; }
        public long OutputTokens { get; set; }
        public int RequestCount { get; set; }
        public double ShareRatio { get; set; }
        public long TotalTokens => InputTokens + CacheReadTokens + OutputTokens;
    }

    public sealed class HourlyProfilePoint
    {
        public int LocalHour { get; set; }
        public long TotalTokens { get; set; }
        public long EffectiveTokens { get; set; }
        public int RequestCount { get; set; }
        public int ActiveDayCount { get; set; }
        public double CacheHitRatio { get; set; }
        public bool IsActiveHour { get; set; }
        public double? DrainMultiplier { get; set; }
        public int DrainSampleCount { get; set; }
    }

    public sealed class DrainWarning
    {
        public WarningKind Kind { get; set; }
        public RunoutSeverity Severity { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Detail { get; set; } = string.Empty;
    }

    public sealed class UsageReport
    {
        public DateTimeOffset ComputedAtUtc { get; set; }
        public string SelectedGroupId { get; set; } = "gemini-models";
        public string SelectedGroupLabel { get; set; } = "Gemini Models";
        public List<string> AvailableGroupIds { get; set; } = new List<string>();
        public Dictionary<string, string> AvailableGroupLabels { get; set; } = new Dictionary<string, string>();
        public bool HasQuotaSnapshots { get; set; }
        public bool HasMultipleActiveGroups { get; set; }
        public DateTimeOffset? LastSnapshotUtc { get; set; }
        public string LastSnapshotSource { get; set; } = "none";
        public RunoutProjection Weekly { get; set; } = new RunoutProjection { BucketId = "weekly", Label = "Weekly" };
        public RunoutProjection FiveHour { get; set; } = new RunoutProjection { BucketId = "5-hour", Label = "5-Hour" };
        public WindowTotals TodayTokens { get; set; } = new WindowTotals { Label = "Today" };
        public WindowTotals SevenDayTokens { get; set; } = new WindowTotals { Label = "Past 7 days" };
        public WindowTotals ThirtyDayTokens { get; set; } = new WindowTotals { Label = "Past 30 days" };
        public WindowTotals LifetimeTokens { get; set; } = new WindowTotals { Label = "All time" };
        public double WeightedDailyTokens { get; set; }
        public double WeightedDailyInputTokens { get; set; }
        public double WeightedDailyCacheTokens { get; set; }
        public double WeightedDailyOutputTokens { get; set; }
        public double SimpleAvgDailyTokens { get; set; }
        public int ActiveDrainSampleCount { get; set; }
        public TokenVsRegisteredSummary TokenSplit { get; set; } = new TokenVsRegisteredSummary();
        public List<ModelUsageRow> Models { get; set; } = new List<ModelUsageRow>();
        public List<SessionSummary> Sessions { get; set; } = new List<SessionSummary>();
        public List<HourlyProfilePoint> HourlyProfile { get; set; } = new List<HourlyProfilePoint>();
        public bool CanCompareDrainByHour { get; set; }
        public int ActiveDaysObserved { get; set; }
        public int? ActiveStartHour { get; set; }
        public int? ActiveEndHour { get; set; }
        public int? BusiestActiveHour { get; set; }
        public int? LowestCostActiveHour { get; set; }
        public double? LowestCostMultiplier { get; set; }
        public int? HighestCostActiveHour { get; set; }
        public double? HighestCostMultiplier { get; set; }
        public string ActiveWindowSummary { get; set; } = "Gathering activity";
        public string HourlyInsightNote { get; set; } = "Token volume by local hour.";
        public List<DrainWarning> Warnings { get; set; } = new List<DrainWarning>();
        public int TotalRequestsScanned { get; set; }
        public int TotalSessionsScanned { get; set; }
    }

    public sealed class AppSettings
    {
        public string TranscriptsRoot { get; set; } = string.Empty;
        public string AgyPathOverride { get; set; } = string.Empty;
        public int PollIntervalMinutes { get; set; } = 5;
        public string SelectedGroupId { get; set; } = "gemini-models";
        public string TrayPrimaryMetric { get; set; } = "weekly";
        public bool LaunchAtStartup { get; set; } = false;
        public bool IsPinned { get; set; } = false;
    }
}
