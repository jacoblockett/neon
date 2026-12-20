using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using NeMonitor.Controls;
using NeMonitor.Models;
using NeMonitor.Services;

namespace NeMonitor.Tests
{
    internal static class Program
    {
        private static int _passed;
        private static int _failed;

        private static int Main(string[] args)
        {
            if (args.Length >= 2 && args[0] == "--generate-fixture")
            {
                string outDir = args[1];
                string scenario = args.Length >= 3 ? args[2] : "critical";
                GenerateFixture(outDir, scenario);
                Console.WriteLine($"Generated '{scenario}' fixture at: {outDir}");
                return 0;
            }

            Run("TranscriptScanner parses valid JSONL, skips malformed lines, strips tags, caches unchanged files", TestTranscriptScanner);
            Run("AgyQuotaClient parses nested JSON, ignores epoch resets, handles preamble", TestAgyJsonParser);
            Run("RunoutProjection GoodToGo when burn clears reset with margin", TestRunoutGoodToGo);
            Run("RunoutProjection MildTight when tight margin or <6h early", TestRunoutMildTight);
            Run("RunoutProjection Watch when running out 14h before weekly reset", TestRunoutWatch);
            Run("RunoutProjection HighRisk when running out 30h before weekly reset", TestRunoutHighRisk);
            Run("RunoutProjection Critical when running out 3d before weekly reset", TestRunoutCritical);
            Run("Regression: real 5-min jitter polls never flip weekly runout forecast", TestRealWorldJitterReplay);
            Run("Regression: 5-min idle poll after 6h sustained burn stays rock solid", TestIdlePollAfterSustainedBurn);
            Run("Regression: 5-min upward bounce after 6h sustained burn stays rock solid", TestUpwardJitterAfterSustainedBurn);
            Run("Gradual cooldown eases projected burn smoothly without snapping to zero", TestGradualCooldown);
            Run("Cycle reset isolates new cycle from prior cycle snapshots", TestCycleResetBoundary);
            Run("Active hours filter excludes stray 4 AM sleeping activity", TestSleepingHoursExcluded);
            Run("Honest single-snapshot token split avoids faking log alignment", TestHonestUncalibratedTokenSplit);
            Run("TokenVsRegistered detects independent alignment when paired spans exist", TestTokenVsRegisteredCalibrated);
            Run("SafeDailyBudgetPercent and DailyBurnPercent compute accurately", TestSafeDailyBudget);
            Run("HasMultipleActiveGroups hides unused groups at 100%", TestMultipleActiveGroupsFlag);
            Run("TodayTokens counts only events since local midnight", TestTodayTokensBoundary);
            Run("Runway geometry and human action labels match forecast state", TestRunwayGeometryAndActions);
            Run("ShortDayClock preserves exact minutes and drops :00 cleanly", TestShortDayClock);
            Run("Weighted daily average breaks down In, Cached, and Out tokens", TestWeightedDailyBreakdown);
            Run("Active-rhythm safe daily budget is invariant between polls and stable at budget pace", TestSafeDailyBudgetInvarianceAndStability);
            Run("WeeklyRunwayGraph hover targeting snaps cleanly within 10px radius of Now and projected end", TestRunwayHoverTargetingAndSnap);
            Run("Active-hour rhythm forecast bends across sleeping hours and lands runout in active hours", TestActiveHourRhythmForecast);
            Run("Pre-snapshot local transcripts reconstruct non-linear RunwayHistory with flat sleeping segments", TestPreSnapshotNonLinearHistory);
            Run("Regression: live +/-1% backend spike stays within 15 min on projected runout", TestLiveBackendSpikeStability);
            Run("Regression: missing selected group in a snapshot does not fall back to another group", TestNoCrossGroupFallback);
            Run("Scale test: 600 sessions, 6,000 requests, 120 snapshots under 500ms", TestScalePerformance);

            Console.WriteLine();
            Console.WriteLine($"RESULT: {_passed} passed, {_failed} failed");
            return _failed == 0 ? 0 : 1;
        }

        private static void Run(string name, Action body)
        {
            try
            {
                body();
                _passed++;
                Console.WriteLine($"  PASS  {name}");
            }
            catch (Exception ex)
            {
                _failed++;
                Console.WriteLine($"  FAIL  {name}: {ex.Message}");
            }
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        private static void TestTranscriptScanner()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "ne_test_" + Guid.NewGuid().ToString("N"));
            try
            {
                string sessDir = Path.Combine(tempRoot, "conv-001", ".system_generated", "logs");
                Directory.CreateDirectory(sessDir);
                string logPath = Path.Combine(sessDir, "transcript.jsonl");

                var lines = new[]
                {
                    @"{""step_index"":0,""type"":""USER_INPUT"",""created_at"":""2026-12-19T12:00:00Z"",""content"":""<USER_REQUEST>\nFix tray popover layout alignment\n</USER_REQUEST>\n<ADDITIONAL_METADATA>\nignore me\n</ADDITIONAL_METADATA>""}",
                    @"{""step_index"":1,""type"":""PLANNER_RESPONSE"",""created_at"":""2026-12-19T12:01:00Z"",""model"":""gemini-4-neon-high"",""input_tokens"":15000,""cache_read_tokens"":8000,""output_tokens"":900}",
                    @"{""truncated json line without closing brace",
                    @"not json at all",
                    @"{""step_index"":2,""type"":""PLANNER_RESPONSE"",""created_at"":""2026-12-19T12:02:00Z"",""model"":""gemini-4-neon-high"",""input_tokens"":6000,""cache_read_tokens"":20000,""output_tokens"":1200}"
                };
                File.WriteAllText(logPath, string.Join("\n", lines), Encoding.UTF8);

                using (var scanner = new TranscriptScanner())
                {
                    var r1 = scanner.Scan(tempRoot);
                    Assert(r1.RootExists, "RootExists should be true");
                    Assert(r1.FilesScanned == 1, $"Expected 1 file scanned, got {r1.FilesScanned}");
                    Assert(r1.Events.Count == 2, $"Expected 2 valid token events, got {r1.Events.Count}");
                    Assert(r1.Sessions.Count == 1, "Expected 1 session");
                    Assert(r1.Sessions[0].Title == "Fix tray popover layout alignment", $"Unexpected title: {r1.Sessions[0].Title}");
                    Assert(r1.Sessions[0].InputTokens == 21000, "Input tokens mismatch");
                    Assert(r1.Sessions[0].CacheReadTokens == 28000, "Cache tokens mismatch");
                    Assert(r1.Sessions[0].OutputTokens == 2100, "Output tokens mismatch");

                    var r2 = scanner.Scan(tempRoot);
                    Assert(r2.FilesScanned == 0 && r2.FilesReusedFromCache == 1, "Expected incremental cache hit on unchanged file");
                }
            }
            finally
            {
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
            }
        }

        private static void TestAgyJsonParser()
        {
            string sample = @"Checking status...
{
  ""command_id"": ""usage"",
  ""status"": ""SUCCESS"",
  ""command"": {
    ""data"": {
      ""groups"": [
        {
          ""name"": ""Gemini Models"",
          ""buckets"": [
            { ""window"": ""5h"", ""remaining_fraction"": 0.85, ""reset_time"": ""2026-12-20T05:00:00Z"" },
            { ""window"": ""weekly"", ""remaining_fraction"": 0.725, ""reset_time"": ""2026-12-25T00:00:00Z"" }
          ]
        },
        {
          ""name"": ""Claude and GPT models"",
          ""buckets"": [
            { ""window"": ""weekly"", ""remaining_fraction"": 1.0, ""reset_time"": ""1970-01-01T00:00:00Z"" }
          ]
        }
      ]
    }
  }
}";
            var snap = AgyQuotaClient.ParseAgyUsageJson(sample, new DateTimeOffset(2026, 12, 20, 1, 0, 0, TimeSpan.Zero));
            Assert(snap != null, "Snapshot should parse");
            Assert(snap!.Groups.Count == 2, "Expected 2 groups");
            Assert(snap.Groups[0].Id == "gemini-models", $"Unexpected group id: {snap.Groups[0].Id}");
            Assert(Math.Abs(snap.Groups[0].Buckets[0].RemainingPercent - 85.0) < 0.01, "5h remaining mismatch");
            Assert(Math.Abs(snap.Groups[0].Buckets[1].RemainingPercent - 72.5) < 0.01, "weekly remaining mismatch");
            Assert(snap.Groups[1].Buckets[0].ResetTimeUtc == null, "Epoch 1970 timestamp should be ignored");
        }

        private static UsageReport ComputeConsistentCycleWeekly(double usedPct, double elapsedHours)
        {
            var cycleStart = new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);
            var reset = cycleStart.AddDays(7);
            var now = cycleStart.AddHours(elapsedHours);
            double rem = 100.0 - usedPct;
            var snaps = new List<QuotaSnapshot>
            {
                MakeSnap(cycleStart.AddHours(Math.Max(0.5, elapsedHours - 12.0)), Math.Min(1.0, (rem + (usedPct / elapsedHours) * 12.0) / 100.0), reset, 0.90, now.AddHours(3)),
                MakeSnap(now, rem / 100.0, reset, 0.80, now.AddHours(3))
            };
            return AnalyticsEngine.Compute(new List<TokenEvent>(), new List<SessionSummary>(), snaps,
                new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), now);
        }

        private static void TestRunoutGoodToGo()
        {
            // 30% used over 68h -> 0.44%/hr -> 100h left uses 44% -> ~26% left at reset
            var r = ComputeConsistentCycleWeekly(30.0, 68.0);
            Assert(r.Weekly.Severity == RunoutSeverity.GoodToGo, $"Expected GoodToGo, got {r.Weekly.Severity}");
            Assert(r.Weekly.StatusWord == "On track", $"Expected On track, got {r.Weekly.StatusWord}");
            Assert(r.Weekly.ProjectedRemainingAtResetPercent > 20.0, "Should leave ~26% at reset");
        }

        private static void TestRunoutMildTight()
        {
            // 40.5% used over 68h -> 0.596%/hr -> remaining 59.5% runs out in 99.9h (~0.1h early -> MildTight)
            var r = ComputeConsistentCycleWeekly(40.5, 68.0);
            Assert(r.Weekly.Severity == RunoutSeverity.MildTight, $"Expected MildTight, got {r.Weekly.Severity} (early={r.Weekly.RunoutBeforeReset})");
        }

        private static void TestRunoutWatch()
        {
            // 45% used over 68h -> 0.662%/hr -> 55/0.662 = 83.1h -> ~16.9h early -> Watch
            var r = ComputeConsistentCycleWeekly(45.0, 68.0);
            Assert(r.Weekly.Severity == RunoutSeverity.Watch, $"Expected Watch, got {r.Weekly.Severity}");
        }

        private static void TestRunoutHighRisk()
        {
            // 50% used over 68h -> 0.735%/hr -> 50/0.735 = 68h -> ~32h early -> HighRisk
            var r = ComputeConsistentCycleWeekly(50.0, 68.0);
            Assert(r.Weekly.Severity == RunoutSeverity.HighRisk, $"Expected HighRisk, got {r.Weekly.Severity}");
        }

        private static void TestRunoutCritical()
        {
            // 58.6% used over 51h -> 1.15%/hr -> 41.4/1.15 = 36h -> ~81h (3.4d) early -> Critical
            var r = ComputeConsistentCycleWeekly(58.6, 51.0);
            Assert(r.Weekly.Severity == RunoutSeverity.Critical, $"Expected Critical, got {r.Weekly.Severity}");
            Assert(r.Warnings.Any(w => w.Kind == WarningKind.Runout && w.Severity == RunoutSeverity.Critical), "Critical warning missing");
        }

        private static void TestRealWorldJitterReplay()
        {
            // Exact replay of real snapshots from user's NeMonitor\snapshots.json
            var reset = DateTimeOffset.Parse("2026-12-25T00:20:15+00:00");
            var fiveReset = DateTimeOffset.Parse("2026-12-20T04:52:32+00:00");
            var sequence = new[]
            {
                (Time: DateTimeOffset.Parse("2026-12-20T03:05:33+00:00"), W: 0.41487586, F: 0.81297451),
                (Time: DateTimeOffset.Parse("2026-12-20T03:10:33+00:00"), W: 0.41469783, F: 0.81226236),
                (Time: DateTimeOffset.Parse("2026-12-20T03:15:33+00:00"), W: 0.41582787, F: 0.80911458),
                (Time: DateTimeOffset.Parse("2026-12-20T03:20:33+00:00"), W: 0.41430804, F: 0.81070328)
            };

            var snaps = new List<QuotaSnapshot>();
            double? prevRate = null;
            RunoutSeverity? prevSev = null;

            foreach (var pt in sequence)
            {
                snaps.Add(MakeSnap(pt.Time, pt.W, reset, pt.F, fiveReset));
                var r = AnalyticsEngine.Compute(new List<TokenEvent>(), new List<SessionSummary>(), snaps,
                    new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), pt.Time);

                if (prevRate.HasValue)
                {
                    double drift = Math.Abs(r.Weekly.BurnPercentPerHour - prevRate.Value);
                    Assert(drift < 0.05, $"Weekly rate whipped by {drift:0.000}%/hr on 5-min jitter poll!");
                    Assert(r.Weekly.Severity == prevSev, $"Severity flipped from {prevSev} to {r.Weekly.Severity}!");
                }
                prevRate = r.Weekly.BurnPercentPerHour;
                prevSev = r.Weekly.Severity;
                Assert(r.Weekly.BurnPercentPerHour > 1.0 && r.Weekly.BurnPercentPerHour < 1.3,
                    $"Expected ~1.15%/hr cycle anchor, got {r.Weekly.BurnPercentPerHour:0.00}%/hr");
            }
        }

        private static void TestIdlePollAfterSustainedBurn()
        {
            var reset = new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);
            var start = reset.AddDays(-7); // cycle start
            var snaps = new List<QuotaSnapshot>();

            // 30 hours into cycle: steady 1.2%/hr burn for the last 6 hours (from 68% down to 60.8%)
            var tBase = start.AddHours(24);
            double rem = 0.68;
            for (int m = 0; m <= 360; m += 30)
            {
                snaps.Add(MakeSnap(tBase.AddMinutes(m), rem, reset, 0.70, tBase.AddMinutes(m).AddHours(3)));
                rem -= 0.006; // 0.6% per 30m = 1.2%/hr
            }

            var tBefore = tBase.AddHours(6);
            var rBefore = AnalyticsEngine.Compute(new List<TokenEvent>(), new List<SessionSummary>(), snaps,
                new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), tBefore);

            // Immediately append a single 5-minute idle poll with ZERO quota change
            var tIdle = tBefore.AddMinutes(5);
            double lastRem = snaps[snaps.Count - 1].Groups[0].Buckets[1].RemainingFraction;
            snaps.Add(MakeSnap(tIdle, lastRem, reset, 0.70, tIdle.AddHours(3)));
            var rAfter = AnalyticsEngine.Compute(new List<TokenEvent>(), new List<SessionSummary>(), snaps,
                new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), tIdle);

            double relChange = Math.Abs(rAfter.Weekly.BurnPercentPerHour - rBefore.Weekly.BurnPercentPerHour) / rBefore.Weekly.BurnPercentPerHour;
            Assert(relChange < 0.05, $"Single 5m idle poll changed rate by {relChange * 100.0:0.1}% (before={rBefore.Weekly.BurnPercentPerHour:0.00}, after={rAfter.Weekly.BurnPercentPerHour:0.00})");
            Assert(rAfter.Weekly.Severity == rBefore.Weekly.Severity, $"Severity flipped from {rBefore.Weekly.Severity} to {rAfter.Weekly.Severity} after 5m idle poll!");
        }

        private static void TestUpwardJitterAfterSustainedBurn()
        {
            var reset = new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);
            var start = reset.AddDays(-7);
            var snaps = new List<QuotaSnapshot>();
            var tBase = start.AddHours(24);
            double rem = 0.68;
            for (int m = 0; m <= 360; m += 30)
            {
                snaps.Add(MakeSnap(tBase.AddMinutes(m), rem, reset, 0.70, tBase.AddMinutes(m).AddHours(3)));
                rem -= 0.006;
            }
            var tBefore = tBase.AddHours(6);
            var rBefore = AnalyticsEngine.Compute(new List<TokenEvent>(), new List<SessionSummary>(), snaps,
                new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), tBefore);

            // 5-min upward bounce jitter (+0.15%)
            var tBounce = tBefore.AddMinutes(5);
            double bouncedRem = snaps[snaps.Count - 1].Groups[0].Buckets[1].RemainingFraction + 0.0015;
            snaps.Add(MakeSnap(tBounce, bouncedRem, reset, 0.70, tBounce.AddHours(3)));
            var rAfter = AnalyticsEngine.Compute(new List<TokenEvent>(), new List<SessionSummary>(), snaps,
                new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), tBounce);

            double relChange = Math.Abs(rAfter.Weekly.BurnPercentPerHour - rBefore.Weekly.BurnPercentPerHour) / rBefore.Weekly.BurnPercentPerHour;
            Assert(relChange < 0.05, $"Upward jitter changed rate by {relChange * 100.0:0.1}%!");
            Assert(rAfter.Weekly.Severity == rBefore.Weekly.Severity, "Severity flipped on upward jitter bounce!");
        }

        private static void TestGradualCooldown()
        {
            var reset = new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);
            var start = reset.AddDays(-7);
            var snaps = new List<QuotaSnapshot>
            {
                MakeSnap(start.AddHours(1), 0.99, reset, 0.90, start.AddHours(5)),
                MakeSnap(start.AddHours(24), 0.72, reset, 0.80, start.AddHours(28))
            };
            var rHot = AnalyticsEngine.Compute(new List<TokenEvent>(), new List<SessionSummary>(), snaps,
                new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), start.AddHours(24));

            // 10 hours later with zero burn
            snaps.Add(MakeSnap(start.AddHours(34), 0.72, reset, 1.0, start.AddHours(39)));
            var rCool = AnalyticsEngine.Compute(new List<TokenEvent>(), new List<SessionSummary>(), snaps,
                new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), start.AddHours(34));

            Assert(rCool.Weekly.BurnPercentPerHour < rHot.Weekly.BurnPercentPerHour, "Rate should ease down during 10h idle cooldown");
            Assert(rCool.Weekly.BurnPercentPerHour > 0.3, "Rate should not snap to zero while cycle consumption remains");
        }

        private static void TestCycleResetBoundary()
        {
            var oldReset = new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);
            var newReset = oldReset.AddDays(7);
            var now = oldReset.AddHours(10);
            var snaps = new List<QuotaSnapshot>
            {
                MakeSnap(oldReset.AddHours(-12), 0.25, oldReset, 0.40, oldReset.AddHours(-10)),
                MakeSnap(oldReset.AddHours(-1), 0.08, oldReset, 0.20, oldReset.AddHours(1)),
                MakeSnap(now, 0.96, newReset, 0.90, now.AddHours(4))
            };
            var r = AnalyticsEngine.Compute(new List<TokenEvent>(), new List<SessionSummary>(), snaps,
                new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), now);

            Assert(r.Weekly.SampleCount == 1, $"Old cycle snapshots leaked into new cycle! SampleCount={r.Weekly.SampleCount}");
            Assert(r.Weekly.Severity == RunoutSeverity.GoodToGo, "Fresh 96% cycle should be GoodToGo");
        }

        private static void TestSleepingHoursExcluded()
        {
            var tz = TimeZoneInfo.Local;
            var events = new List<TokenEvent>();
            var snaps = new List<QuotaSnapshot>();
            var reset = new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);

            // 5 active days of heavy work from 10 AM to 6 PM local
            double rem = 0.98;
            for (int day = 0; day < 5; day++)
            {
                for (int hr = 10; hr <= 18; hr++)
                {
                    var local = new DateTime(2026, 12, 14 + day, hr, 15, 0);
                    var utc = new DateTimeOffset(local, tz.GetUtcOffset(local)).ToUniversalTime();
                    for (int k = 0; k < 20; k++)
                    {
                        events.Add(new TokenEvent
                        {
                            SessionId = $"day-{day}-{hr}",
                            TimestampUtc = utc.AddMinutes(k * 2),
                            Model = "gemini-4-neon-high",
                            InputTokens = 12_000,
                            CacheReadTokens = 30_000,
                            OutputTokens = 1_500
                        });
                    }
                    if (hr == 11 || hr == 15)
                    {
                        snaps.Add(MakeSnap(utc, rem, reset, 0.85, utc.AddHours(4)));
                        rem -= 0.015;
                        snaps.Add(MakeSnap(utc.AddHours(1), rem, reset, 0.70, utc.AddHours(4)));
                    }
                }
            }

            // One stray 4 AM session with 3 requests, 99% cache hit, ultra-low drain!
            var sleepLocal = new DateTime(2026, 12, 18, 4, 10, 0);
            var sleepUtc = new DateTimeOffset(sleepLocal, tz.GetUtcOffset(sleepLocal)).ToUniversalTime();
            snaps.Add(MakeSnap(sleepUtc.AddMinutes(-5), rem, reset, 0.95, sleepUtc.AddHours(4)));
            for (int k = 0; k < 3; k++)
            {
                events.Add(new TokenEvent
                {
                    SessionId = "stray-4am",
                    TimestampUtc = sleepUtc.AddMinutes(k * 5),
                    Model = "gemini-4-neon-high",
                    InputTokens = 1_000,
                    CacheReadTokens = 120_000,
                    OutputTokens = 200
                });
            }
            rem -= 0.006;
            snaps.Add(MakeSnap(sleepUtc.AddHours(1), rem, reset, 0.90, sleepUtc.AddHours(4)));

            var now = new DateTimeOffset(new DateTime(2026, 12, 19, 20, 0, 0), tz.GetUtcOffset(new DateTime(2026, 12, 19, 20, 0, 0))).ToUniversalTime();
            var report = AnalyticsEngine.Compute(events, new List<SessionSummary>(), snaps, new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), now);

            var hour4 = report.HourlyProfile.First(h => h.LocalHour == 4);
            Assert(!hour4.IsActiveHour, "Stray 4 AM sleeping hour must NOT be marked active!");
            Assert(report.BusiestActiveHour >= 10 && report.BusiestActiveHour <= 18, "Busiest hour should be within real waking hours");
        }

        private static void TestHonestUncalibratedTokenSplit()
        {
            var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
            var reset = now.AddDays(4);
            var events = new List<TokenEvent>
            {
                new TokenEvent { SessionId = "s1", TimestampUtc = now.AddHours(-2), Model = "gemini-4-neon-high", InputTokens = 100_000, CacheReadTokens = 300_000, OutputTokens = 10_000 }
            };
            var snaps = new List<QuotaSnapshot>
            {
                MakeSnap(now, 0.59, reset, 0.80, now.AddHours(3))
            };
            var r = AnalyticsEngine.Compute(events, new List<SessionSummary>(), snaps, new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), now);
            Assert(r.TokenSplit.HasQuota, "Should have server quota");
            Assert(!r.TokenSplit.IsIndependentEstimate, "Single snapshot must NOT claim an independent log estimate");
            Assert(r.TokenSplit.ExpectedUsedPercent == null, "ExpectedUsedPercent must stay null when uncalibrated");
            Assert(r.TokenSplit.StatusLabel == "Calibrating", $"Expected Calibrating, got {r.TokenSplit.StatusLabel}");
        }

        private static void TestTokenVsRegisteredCalibrated()
        {
            var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
            var reset = now.AddDays(4);
            var events = new List<TokenEvent>
            {
                new TokenEvent { SessionId = "s1", TimestampUtc = now.AddHours(-5), Model = "gemini-4-neon-high", InputTokens = 120_000, CacheReadTokens = 200_000, OutputTokens = 20_000 },
                new TokenEvent { SessionId = "s1", TimestampUtc = now.AddHours(-2), Model = "gemini-4-neon-high", InputTokens = 120_000, CacheReadTokens = 200_000, OutputTokens = 20_000 }
            };
            var snaps = new List<QuotaSnapshot>
            {
                MakeSnap(now.AddHours(-6), 0.90, reset, 0.90, now.AddHours(3)),
                MakeSnap(now.AddHours(-3), 0.80, reset, 0.70, now.AddHours(3)),
                MakeSnap(now, 0.70, reset, 0.50, now.AddHours(3))
            };
            var r = AnalyticsEngine.Compute(events, new List<SessionSummary>(), snaps, new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), now);
            Assert(r.TokenSplit.IsIndependentEstimate, "2 clean 3h intervals should unlock independent estimate");
            Assert(r.TokenSplit.ExpectedUsedPercent.HasValue, "ExpectedUsedPercent should be populated");
            Assert(r.TokenSplit.EffectiveTokensPerPercent.HasValue && r.TokenSplit.EffectiveTokensPerPercent.Value > 0, "Tokens per percent should be positive");
        }

        private static void TestSafeDailyBudget()
        {
            // 60% used over 48h -> 40% left, 120h (5.0 days) to reset => safe budget = 8.0%/day, burn = 30.0%/day
            var r = ComputeConsistentCycleWeekly(60.0, 48.0);
            Assert(Math.Abs(r.Weekly.DailyBurnPercent - 30.0) < 0.2, $"Expected ~30%/day burn, got {r.Weekly.DailyBurnPercent:0.00}");
            Assert(r.Weekly.SafeDailyBudgetPercent.HasValue && Math.Abs(r.Weekly.SafeDailyBudgetPercent.Value - 8.0) < 0.2,
                $"Expected ~8%/day safe budget, got {r.Weekly.SafeDailyBudgetPercent}");
            Assert(!r.Weekly.BasisSentence.Contains("wt"), "BasisSentence must be plain English without % wt algebra");
        }

        private static void TestMultipleActiveGroupsFlag()
        {
            var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
            var reset = now.AddDays(4);

            // Unused second group at 100% remaining -> HasMultipleActiveGroups MUST be false
            var snapUnused = MakeSnap(now, 0.50, reset, 0.80, now.AddHours(2));
            snapUnused.Groups.Add(new QuotaGroup
            {
                Id = "claude-and-gpt-models",
                Description = "Claude and GPT models",
                Buckets = new List<QuotaBucket>
                {
                    new QuotaBucket { Id = "weekly", RemainingFraction = 1.0, ResetTimeUtc = null },
                    new QuotaBucket { Id = "5-hour", RemainingFraction = 1.0, ResetTimeUtc = null }
                }
            });
            var r1 = AnalyticsEngine.Compute(new List<TokenEvent>(), new List<SessionSummary>(), new List<QuotaSnapshot> { snapUnused },
                new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), now);
            Assert(!r1.HasMultipleActiveGroups, "Unused second group at 100% must stay hidden");

            // Active second group below 99.5% -> HasMultipleActiveGroups MUST be true
            var snapBoth = MakeSnap(now, 0.50, reset, 0.80, now.AddHours(2));
            snapBoth.Groups.Add(new QuotaGroup
            {
                Id = "claude-and-gpt-models",
                Description = "Claude and GPT models",
                Buckets = new List<QuotaBucket>
                {
                    new QuotaBucket { Id = "weekly", RemainingFraction = 0.90, ResetTimeUtc = reset }
                }
            });
            var r2 = AnalyticsEngine.Compute(new List<TokenEvent>(), new List<SessionSummary>(), new List<QuotaSnapshot> { snapBoth },
                new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), now);
            Assert(r2.HasMultipleActiveGroups, "Two active groups below 99.5% should enable switcher");
        }

        private static void TestTodayTokensBoundary()
        {
            var tz = TimeZoneInfo.Local;
            var nowLocal = new DateTime(2026, 12, 19, 15, 0, 0);
            var yestLocal = new DateTime(2026, 12, 18, 23, 30, 0);
            var todayLocal = new DateTime(2026, 12, 19, 10, 0, 0);
            var nowUtc = new DateTimeOffset(nowLocal, tz.GetUtcOffset(nowLocal)).ToUniversalTime();
            var yestUtc = new DateTimeOffset(yestLocal, tz.GetUtcOffset(yestLocal)).ToUniversalTime();
            var todayUtc = new DateTimeOffset(todayLocal, tz.GetUtcOffset(todayLocal)).ToUniversalTime();

            var events = new List<TokenEvent>
            {
                new TokenEvent { SessionId = "y", TimestampUtc = yestUtc, InputTokens = 50_000, CacheReadTokens = 0, OutputTokens = 0 },
                new TokenEvent { SessionId = "t", TimestampUtc = todayUtc, InputTokens = 12_000, CacheReadTokens = 8_000, OutputTokens = 1_000 }
            };
            var r = AnalyticsEngine.Compute(events, new List<SessionSummary>(), new List<QuotaSnapshot>(),
                new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), nowUtc);
            Assert(r.TodayTokens.TotalTokens == 21_000, $"Expected 21,000 today tokens, got {r.TodayTokens.TotalTokens}");
            Assert(r.SevenDayTokens.TotalTokens == 71_000, $"Expected 71,000 7d tokens, got {r.SevenDayTokens.TotalTokens}");
        }

        private static void TestRunwayHoverTargetingAndSnap()
        {
            const double plotLeft = 2.0;
            const double plotWidth = 328.0;
            const double nowFrac = 0.30;
            const double endFrac = 0.65;
            double nowX = plotLeft + nowFrac * plotWidth;
            double endX = plotLeft + endFrac * plotWidth;

            // Smooth midpoint between Now and ProjectedEnd must NOT snap
            double midX = (nowX + endX) * 0.5;
            var mid = WeeklyRunwayGraph.ComputeHoverTarget(midX, plotLeft, plotWidth, nowFrac, endFrac, 10.0);
            Assert(mid.Snap == HoverSnapKind.None, $"Midpoint should not snap, got {mid.Snap}");
            Assert(Math.Abs(mid.CycleFraction - ((nowFrac + endFrac) * 0.5)) < 0.001, "Midpoint fraction mismatch");

            // Snap to Now within ±10px, release at +11px
            foreach (double offset in new[] { -10.0, -5.0, 0.0, 5.0, 10.0 })
            {
                var t = WeeklyRunwayGraph.ComputeHoverTarget(nowX + offset, plotLeft, plotWidth, nowFrac, endFrac, 10.0);
                Assert(t.Snap == HoverSnapKind.Now && Math.Abs(t.CycleFraction - nowFrac) < 0.0001,
                    $"Expected Now snap at offset {offset}, got {t.Snap} ({t.CycleFraction})");
            }
            var pastNow = WeeklyRunwayGraph.ComputeHoverTarget(nowX + 11.0, plotLeft, plotWidth, nowFrac, endFrac, 10.0);
            Assert(pastNow.Snap == HoverSnapKind.None, $"Expected None at nowX+11, got {pastNow.Snap}");

            // Snap to ProjectedEnd within ±10px, release at -11px
            foreach (double offset in new[] { -10.0, -5.0, 0.0, 5.0, 10.0 })
            {
                var t = WeeklyRunwayGraph.ComputeHoverTarget(endX + offset, plotLeft, plotWidth, nowFrac, endFrac, 10.0);
                Assert(t.Snap == HoverSnapKind.ProjectedEnd && Math.Abs(t.CycleFraction - endFrac) < 0.0001,
                    $"Expected ProjectedEnd snap at offset {offset}, got {t.Snap} ({t.CycleFraction})");
            }
            var beforeEnd = WeeklyRunwayGraph.ComputeHoverTarget(endX - 11.0, plotLeft, plotWidth, nowFrac, endFrac, 10.0);
            Assert(beforeEnd.Snap == HoverSnapKind.None, $"Expected None at endX-11, got {beforeEnd.Snap}");
        }

        private static void TestActiveHourRhythmForecast()
        {
            var tz = TimeZoneInfo.Local;
            var nowLocal = new DateTime(2026, 12, 20, 1, 0, 0);
            var nowUtc = new DateTimeOffset(nowLocal, tz.GetUtcOffset(nowLocal)).ToUniversalTime();
            var resetUtc = nowUtc.AddDays(5);
            var startUtc = resetUtc.AddDays(-7);

            // Realistic profile: active 2 PM - 11 PM, zero 4 AM - 10 AM across 5 days
            var events = new List<TokenEvent>();
            for (int d = 1; d <= 5; d++)
            {
                var day = nowLocal.Date.AddDays(-d);
                for (int h = 14; h <= 22; h++)
                {
                    var local = new DateTime(day.Year, day.Month, day.Day, h, 30, 0);
                    var utc = new DateTimeOffset(local, tz.GetUtcOffset(local)).ToUniversalTime();
                    events.Add(new TokenEvent
                    {
                        SessionId = $"rhythm-{d}-{h}",
                        TimestampUtc = utc,
                        Model = "gemini-4-neon-high",
                        InputTokens = 100_000,
                        CacheReadTokens = 200_000,
                        OutputTokens = 10_000
                    });
                }
            }

            var snaps = new List<QuotaSnapshot>
            {
                MakeSnap(startUtc.AddHours(12), 0.90, resetUtc, 0.80, startUtc.AddHours(16)),
                MakeSnap(nowUtc.AddMinutes(-20), 0.41, resetUtc, 0.70, nowUtc.AddHours(4)),
                MakeSnap(nowUtc.AddMinutes(-10), 0.405, resetUtc, 0.68, nowUtc.AddHours(4)),
                MakeSnap(nowUtc, 0.40, resetUtc, 0.66, nowUtc.AddHours(4))
            };

            var r = AnalyticsEngine.Compute(events, new List<SessionSummary>(), snaps,
                new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), nowUtc);

            Assert(r.Weekly.RunwayForecast.Count >= 10, $"Expected multi-point non-linear forecast curve, got {r.Weekly.RunwayForecast.Count} points");
            Assert(r.Weekly.ProjectedRunoutUtc.HasValue, "Expected runout before reset");

            // Compare slope during sleeping hours (5-9 AM) vs active hours (2-6 PM)
            double SlopeForLocalWindow(int startHour, int endHour)
            {
                var t1 = new DateTimeOffset(new DateTime(2026, 12, 20, startHour, 0, 0), tz.GetUtcOffset(nowLocal)).ToUniversalTime();
                var t2 = new DateTimeOffset(new DateTime(2026, 12, 20, endHour, 0, 0), tz.GetUtcOffset(nowLocal)).ToUniversalTime();
                double f1 = (t1 - startUtc).TotalHours / 168.0;
                double f2 = (t2 - startUtc).TotalHours / 168.0;
                double p1 = InterpolatePoints(r.Weekly.RunwayForecast, f1);
                double p2 = InterpolatePoints(r.Weekly.RunwayForecast, f2);
                return p1 - p2;
            }

            double sleepDrop = SlopeForLocalWindow(5, 9);
            double activeDrop = SlopeForLocalWindow(14, 18);
            Assert(activeDrop > sleepDrop * 3.0, $"Expected active drop ({activeDrop:0.00}%) >> sleep drop ({sleepDrop:0.00}%)");

            int runoutHour = r.Weekly.ProjectedRunoutUtc!.Value.ToLocalTime().Hour;
            Assert(!(runoutHour >= 4 && runoutHour <= 9), $"Runout landed in sleeping hour {runoutHour}:00 instead of active hours!");
        }

        private static double InterpolatePoints(List<RunwayPoint> pts, double frac)
        {
            if (frac <= pts[0].CycleFraction) return pts[0].RemainingPercent;
            for (int i = 0; i < pts.Count - 1; i++)
            {
                if (frac >= pts[i].CycleFraction && frac <= pts[i + 1].CycleFraction)
                {
                    double span = Math.Max(0.0001, pts[i + 1].CycleFraction - pts[i].CycleFraction);
                    double t = (frac - pts[i].CycleFraction) / span;
                    return pts[i].RemainingPercent + (pts[i + 1].RemainingPercent - pts[i].RemainingPercent) * t;
                }
            }
            return pts[pts.Count - 1].RemainingPercent;
        }

        private static void TestPreSnapshotNonLinearHistory()
        {
            var resetUtc = new DateTimeOffset(2026, 12, 25, 0, 20, 0, TimeSpan.Zero);
            var startUtc = resetUtc.AddDays(-7);
            var firstSnapUtc = startUtc.AddHours(30);
            var nowUtc = startUtc.AddHours(36);

            // Burst of activity only between hours 18-24, zero activity hours 0-18 and 24-30
            var events = new List<TokenEvent>();
            for (int m = 0; m < 360; m += 30)
            {
                events.Add(new TokenEvent
                {
                    SessionId = "burst",
                    TimestampUtc = startUtc.AddHours(18).AddMinutes(m),
                    Model = "gemini-4-neon-high",
                    InputTokens = 100_000,
                    CacheReadTokens = 100_000,
                    OutputTokens = 10_000
                });
            }

            var snaps = new List<QuotaSnapshot>
            {
                MakeSnap(firstSnapUtc, 0.60, resetUtc, 0.80, firstSnapUtc.AddHours(3)),
                MakeSnap(nowUtc, 0.58, resetUtc, 0.78, nowUtc.AddHours(3))
            };

            var r = AnalyticsEngine.Compute(events, new List<SessionSummary>(), snaps,
                new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), nowUtc);

            Assert(r.Weekly.RunwayHistory.Count >= 10, $"Expected reconstructed non-linear history points, got {r.Weekly.RunwayHistory.Count}");
            double atHour12 = InterpolatePoints(r.Weekly.RunwayHistory, 12.0 / 168.0);
            Assert(atHour12 >= 99.5, $"Expected flat ~100% before hour 18 activity burst, got {atHour12:0.0}%");
        }

        private static void TestLiveBackendSpikeStability()
        {
            var resetUtc = DateTimeOffset.Parse("2026-12-25T00:20:15+00:00");
            var snaps = new List<QuotaSnapshot>
            {
                MakeSnap(DateTimeOffset.Parse("2026-12-20T05:22:32+00:00"), 0.37982, resetUtc, 0.80, DateTimeOffset.Parse("2026-12-20T09:00:00+00:00")),
                MakeSnap(DateTimeOffset.Parse("2026-12-20T05:27:32+00:00"), 0.37649, resetUtc, 0.80, DateTimeOffset.Parse("2026-12-20T09:00:00+00:00")),
                MakeSnap(DateTimeOffset.Parse("2026-12-20T05:32:31+00:00"), 0.38056, resetUtc, 0.80, DateTimeOffset.Parse("2026-12-20T09:00:00+00:00")),
                MakeSnap(DateTimeOffset.Parse("2026-12-20T05:37:31+00:00"), 0.38056, resetUtc, 0.80, DateTimeOffset.Parse("2026-12-20T09:00:00+00:00")),
                MakeSnap(DateTimeOffset.Parse("2026-12-20T05:42:32+00:00"), 0.37982, resetUtc, 0.80, DateTimeOffset.Parse("2026-12-20T09:00:00+00:00")),
                MakeSnap(DateTimeOffset.Parse("2026-12-20T05:47:31+00:00"), 0.37982, resetUtc, 0.80, DateTimeOffset.Parse("2026-12-20T09:00:00+00:00")),
                MakeSnap(DateTimeOffset.Parse("2026-12-20T05:50:58+00:00"), 0.38044, resetUtc, 0.80, DateTimeOffset.Parse("2026-12-20T09:00:00+00:00")),
                MakeSnap(DateTimeOffset.Parse("2026-12-20T05:56:00+00:00"), 0.37929, resetUtc, 0.80, DateTimeOffset.Parse("2026-12-20T09:00:00+00:00")),
                MakeSnap(DateTimeOffset.Parse("2026-12-20T06:00:58+00:00"), 0.38806, resetUtc, 0.80, DateTimeOffset.Parse("2026-12-20T09:00:00+00:00")),
                MakeSnap(DateTimeOffset.Parse("2026-12-20T06:05:58+00:00"), 0.36921, resetUtc, 0.80, DateTimeOffset.Parse("2026-12-20T09:00:00+00:00"))
            };

            var rBefore = AnalyticsEngine.Compute(new List<TokenEvent>(), new List<SessionSummary>(),
                snaps.Take(8).ToList(), new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), snaps[7].CapturedAtUtc);
            var rSpikeUp = AnalyticsEngine.Compute(new List<TokenEvent>(), new List<SessionSummary>(),
                snaps.Take(9).ToList(), new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), snaps[8].CapturedAtUtc);
            var rSpikeDown = AnalyticsEngine.Compute(new List<TokenEvent>(), new List<SessionSummary>(),
                snaps, new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), snaps[9].CapturedAtUtc);

            // Also compare spiked 36.921% at 06:05:58 against a flat counterfactual 37.982% at the exact same timestamp
            var flatSnaps = snaps.Take(9).ToList();
            flatSnaps.Add(MakeSnap(snaps[9].CapturedAtUtc, 0.37982, resetUtc, 0.80, DateTimeOffset.Parse("2026-12-20T09:00:00+00:00")));
            var rFlat = AnalyticsEngine.Compute(new List<TokenEvent>(), new List<SessionSummary>(),
                flatSnaps, new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), snaps[9].CapturedAtUtc);

            Assert(rBefore.Weekly.ProjectedRunoutUtc.HasValue && rSpikeUp.Weekly.ProjectedRunoutUtc.HasValue && rSpikeDown.Weekly.ProjectedRunoutUtc.HasValue && rFlat.Weekly.ProjectedRunoutUtc.HasValue,
                "Expected runout timestamps across live spike replay");
            double driftUpMin = Math.Abs((rSpikeUp.Weekly.ProjectedRunoutUtc!.Value - rBefore.Weekly.ProjectedRunoutUtc!.Value).TotalMinutes);
            double driftSwingMin = Math.Abs((rSpikeDown.Weekly.ProjectedRunoutUtc!.Value - rSpikeUp.Weekly.ProjectedRunoutUtc!.Value).TotalMinutes);
            double spikeVsFlatMin = Math.Abs((rSpikeDown.Weekly.ProjectedRunoutUtc!.Value - rFlat.Weekly.ProjectedRunoutUtc!.Value).TotalMinutes);
            Assert(driftUpMin < 15.0 && driftSwingMin < 15.0 && spikeVsFlatMin < 5.0,
                $"Runout swung too much across +/-1% live backend spike: up={driftUpMin:0.0}m, swing={driftSwingMin:0.0}m, spikeVsFlat={spikeVsFlatMin:0.0}m");
        }

        private static void TestRunwayGeometryAndActions()
        {
            var rCrit = ComputeConsistentCycleWeekly(58.6, 51.0);
            Assert(rCrit.Weekly.RunwayHistory.Count >= 2, "RunwayHistory must have at least start and now points");
            Assert(Math.Abs(rCrit.Weekly.RunwayHistory[0].CycleFraction) < 0.001 && Math.Abs(rCrit.Weekly.RunwayHistory[0].RemainingPercent - 100.0) < 0.001,
                "RunwayHistory must start at (0, 100%)");
            Assert(rCrit.Weekly.ProjectedRunoutCycleFraction.HasValue && rCrit.Weekly.ProjectedRunoutCycleFraction.Value < 1.0,
                "Critical forecast must set ProjectedRunoutCycleFraction < 1.0");
            Assert(rCrit.Weekly.ActionValue.StartsWith("Use ", StringComparison.Ordinal) && rCrit.Weekly.ActionValue.EndsWith(" less", StringComparison.Ordinal),
                $"Expected 'Use XX% less', got '{rCrit.Weekly.ActionValue}'");

            var rGood = ComputeConsistentCycleWeekly(30.0, 68.0);
            Assert(rGood.Weekly.ProjectedRunoutCycleFraction == null, "Healthy forecast must leave ProjectedRunoutCycleFraction null");
            Assert(rGood.Weekly.PaceLeftValue == "Lasts all week", $"Unexpected PaceLeftValue: {rGood.Weekly.PaceLeftValue}");
            Assert(rGood.Weekly.ActionValue.StartsWith("~", StringComparison.Ordinal) && rGood.Weekly.ActionValue.EndsWith("%", StringComparison.Ordinal),
                $"Expected '~XX%', got '{rGood.Weekly.ActionValue}'");
        }

        private static void TestShortDayClock()
        {
            var tz = TimeZoneInfo.Local;
            var exact = new DateTimeOffset(new DateTime(2026, 12, 24, 18, 0, 0), tz.GetUtcOffset(new DateTime(2026, 12, 24, 18, 0, 0))).ToUniversalTime();
            var half = new DateTimeOffset(new DateTime(2026, 12, 24, 18, 30, 0), tz.GetUtcOffset(new DateTime(2026, 12, 24, 18, 30, 0))).ToUniversalTime();
            Assert(Formatters.ShortDayClock(exact) == "Thu 6 PM", $"Expected 'Thu 6 PM', got '{Formatters.ShortDayClock(exact)}'");
            Assert(Formatters.ShortDayClock(half) == "Thu 6:30 PM", $"Expected 'Thu 6:30 PM', got '{Formatters.ShortDayClock(half)}'");
        }

        private static void TestWeightedDailyBreakdown()
        {
            var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
            var events = new List<TokenEvent>
            {
                new TokenEvent { SessionId = "s1", TimestampUtc = now.AddHours(-2), InputTokens = 100_000, CacheReadTokens = 300_000, OutputTokens = 20_000 }
            };
            var r = AnalyticsEngine.Compute(events, new List<SessionSummary>(), new List<QuotaSnapshot>(),
                new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), now);
            Assert(r.WeightedDailyInputTokens > 0 && r.WeightedDailyCacheTokens > r.WeightedDailyInputTokens && r.WeightedDailyOutputTokens > 0,
                "Weighted daily In/Cached/Out breakdown must be populated proportionally");
            double sum = r.WeightedDailyInputTokens + r.WeightedDailyCacheTokens + r.WeightedDailyOutputTokens;
            Assert(Math.Abs(sum - r.WeightedDailyTokens) < 1.0, "Weighted daily parts must sum to total");
        }

        private static void TestSafeDailyBudgetInvarianceAndStability()
        {
            var tz = TimeZoneInfo.Local;
            DateTimeOffset ToUtc(DateTime local) => new DateTimeOffset(local, tz.GetUtcOffset(local)).ToUniversalTime();

            var anchorLocal = new DateTime(2026, 12, 20, 3, 0, 0);
            var t0Utc = ToUtc(anchorLocal);
            var resetUtc = t0Utc.AddDays(5);
            var cycleStartUtc = resetUtc.AddDays(-7);

            // Realistic 5-day waking rhythm: active 2 PM - 10 PM local, asleep 4 AM - 10 AM local
            var events = new List<TokenEvent>();
            var hourEff = new double[24];
            double totalEff = 0.0;
            for (int d = 1; d <= 5; d++)
            {
                var day = anchorLocal.Date.AddDays(-d);
                for (int h = 14; h <= 22; h++)
                {
                    var utc = ToUtc(new DateTime(day.Year, day.Month, day.Day, h, 30, 0));
                    var ev = new TokenEvent
                    {
                        SessionId = $"sb-{d}-{h}",
                        TimestampUtc = utc,
                        Model = "gemini-4-neon-high",
                        InputTokens = 100_000,
                        CacheReadTokens = 200_000,
                        OutputTokens = 10_000
                    };
                    events.Add(ev);
                    hourEff[h] += ev.EffectiveTokens;
                    totalEff += ev.EffectiveTokens;
                }
            }

            // Mirror active-hour weighting (conf = 0.88 over 5 active days)
            var weights = new double[24];
            double wSum = 0.0;
            for (int h = 0; h < 24; h++)
            {
                weights[h] = 0.88 * (hourEff[h] / totalEff) + 0.12 * (1.0 / 24.0);
                wSum += weights[h];
            }
            for (int h = 0; h < 24; h++) weights[h] /= wSum;

            double EffDays(DateTimeOffset startUtc, DateTimeOffset endUtc)
            {
                double totalHours = (endUtc - startUtc).TotalHours;
                int fullDays = (int)(totalHours / 24.0);
                double eff = fullDays;
                var cur = startUtc.AddDays(fullDays);
                int guard = 0;
                while (cur < endUtc && guard++ < 48)
                {
                    var loc = cur.ToLocalTime();
                    var next = cur.AddMinutes(60 - loc.Minute).AddSeconds(-loc.Second).AddMilliseconds(-loc.Millisecond);
                    if (next <= cur) next = cur.AddHours(1);
                    if (next > endUtc) next = endUtc;
                    eff += (next - cur).TotalHours * weights[loc.Hour];
                    cur = next;
                }
                return eff;
            }

            // Exact budget pace across cycle start -> t0 -> t1 (spans sleep 3 AM - 10 AM and active 2 PM - 5 PM)
            double exactBudget = 100.0 / 7.0;
            double remAtT0 = 100.0 - exactBudget * EffDays(cycleStartUtc, t0Utc);
            var snaps = new List<QuotaSnapshot> { MakeSnap(t0Utc, remAtT0 / 100.0, resetUtc, 0.85, t0Utc.AddHours(3)) };

            var rAtSnap = AnalyticsEngine.Compute(events, new List<SessionSummary>(), snaps,
                new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), t0Utc);
            var rLaterNoNewSnap = AnalyticsEngine.Compute(events, new List<SessionSummary>(), snaps,
                new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), t0Utc.AddMinutes(20));

            Assert(rAtSnap.Weekly.SafeDailyBudgetPercent.HasValue && rLaterNoNewSnap.Weekly.SafeDailyBudgetPercent.HasValue,
                "SafeDailyBudgetPercent must be populated");
            Assert(Math.Abs(rAtSnap.Weekly.SafeDailyBudgetPercent!.Value - rLaterNoNewSnap.Weekly.SafeDailyBudgetPercent!.Value) < 0.0001,
                $"SafeDailyBudgetPercent must be invariant between polls: snap={rAtSnap.Weekly.SafeDailyBudgetPercent}, +20m={rLaterNoNewSnap.Weekly.SafeDailyBudgetPercent}");
            Assert(rAtSnap.Weekly.ProjectedRunoutUtc == rLaterNoNewSnap.Weekly.ProjectedRunoutUtc,
                "ProjectedRunoutUtc must not drift when no new snapshot arrives");
            Assert(Math.Abs(rAtSnap.Weekly.SafeDailyBudgetPercent!.Value - exactBudget) < 0.15,
                $"Expected ~{exactBudget:0.00}%/day at exact budget pace, got {rAtSnap.Weekly.SafeDailyBudgetPercent:0.00}%/day");
            if (rAtSnap.Weekly.ProjectedRunoutUtc.HasValue)
            {
                double earlyMin = Math.Abs((resetUtc - rAtSnap.Weekly.ProjectedRunoutUtc.Value).TotalMinutes);
                Assert(earlyMin <= 30.0, $"At exact budget pace, forecast should finish at reset, not {earlyMin:0.0}m early");
            }

            // Advance 14 hours across sleep + active hours at exact budget pace
            var t1Utc = t0Utc.AddHours(14);
            double remAtT1 = 100.0 - exactBudget * EffDays(cycleStartUtc, t1Utc);
            var snapsExactPace = new List<QuotaSnapshot>(snaps) { MakeSnap(t1Utc, remAtT1 / 100.0, resetUtc, 0.80, t1Utc.AddHours(3)) };
            var rAtPace = AnalyticsEngine.Compute(events, new List<SessionSummary>(), snapsExactPace,
                new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), t1Utc);
            Assert(Math.Abs(rAtPace.Weekly.SafeDailyBudgetPercent!.Value - rAtSnap.Weekly.SafeDailyBudgetPercent!.Value) < 0.15,
                $"Budget should stay constant when burning at budget pace: t0={rAtSnap.Weekly.SafeDailyBudgetPercent:0.00}, t1={rAtPace.Weekly.SafeDailyBudgetPercent:0.00}");

            // Slower burn than budget -> safe budget rises
            var snapsSlow = new List<QuotaSnapshot>(snaps) { MakeSnap(t1Utc, Math.Min(1.0, (remAtT1 + 6.0) / 100.0), resetUtc, 0.90, t1Utc.AddHours(3)) };
            var rSlow = AnalyticsEngine.Compute(events, new List<SessionSummary>(), snapsSlow,
                new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), t1Utc);
            Assert(rSlow.Weekly.SafeDailyBudgetPercent!.Value > rAtPace.Weekly.SafeDailyBudgetPercent!.Value + 0.5,
                "Slower burn than budget must increase remaining safe daily budget");

            // Faster burn than budget -> safe budget drops
            var snapsFast = new List<QuotaSnapshot>(snaps) { MakeSnap(t1Utc, Math.Max(0.05, (remAtT1 - 6.0) / 100.0), resetUtc, 0.50, t1Utc.AddHours(3)) };
            var rFast = AnalyticsEngine.Compute(events, new List<SessionSummary>(), snapsFast,
                new Dictionary<string, SessionLedgerEntry>(), new AppSettings(), t1Utc);
            Assert(rFast.Weekly.SafeDailyBudgetPercent!.Value < rAtPace.Weekly.SafeDailyBudgetPercent!.Value - 0.5,
                "Faster burn than budget must lower remaining safe daily budget");
        }

        private static void TestNoCrossGroupFallback()
        {
            var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
            var reset = now.AddDays(4);
            var latest = MakeSnap(now, 0.78, reset, 0.88, now.AddHours(3));
            latest.Groups.Add(new QuotaGroup
            {
                Id = "claude-and-gpt-models",
                Description = "Claude and GPT models",
                Buckets = new List<QuotaBucket>
                {
                    new QuotaBucket { Id = "weekly", RemainingFraction = 0.25, ResetTimeUtc = reset }
                }
            });
            var snaps = new List<QuotaSnapshot>
            {
                MakeSnap(now.AddHours(-12), 0.80, reset, 0.90, now.AddHours(3)),
                new QuotaSnapshot
                {
                    CapturedAtUtc = now.AddHours(-6),
                    Source = "agy-cli",
                    Groups = new List<QuotaGroup>
                    {
                        new QuotaGroup
                        {
                            Id = "claude-and-gpt-models",
                            Description = "Claude and GPT models",
                            Buckets = new List<QuotaBucket>
                            {
                                new QuotaBucket { Id = "weekly", RemainingFraction = 0.30, ResetTimeUtc = reset }
                            }
                        }
                    }
                },
                latest
            };
            var settings = new AppSettings { SelectedGroupId = "gemini-models" };
            var r = AnalyticsEngine.Compute(new List<TokenEvent>(), new List<SessionSummary>(), snaps,
                new Dictionary<string, SessionLedgerEntry>(), settings, now);
            Assert(r.SelectedGroupId == "gemini-models", $"Expected gemini-models, got {r.SelectedGroupId}");
            Assert(r.Weekly.SampleCount == 2,
                $"Expected only 2 matching gemini-models snapshots (not claude-only snapshot), got {r.Weekly.SampleCount}");
        }

        private static void TestScalePerformance()
        {
            var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
            var rng = new Random(42);
            var events = new List<TokenEvent>(6000);
            var sessions = new List<SessionSummary>(600);
            var ledger = new Dictionary<string, SessionLedgerEntry>(600);
            var snaps = new List<QuotaSnapshot>(120);

            string[] models = { "gemini-4-neon-high", "gemini-4-carbon-high", "gemini-4-hydrogen-medium" };
            for (int s = 0; s < 600; s++)
            {
                string sid = $"sess-{s:000}";
                var baseTs = now.AddMinutes(-rng.Next(0, 60 * 24 * 28));
                long iSum = 0, cSum = 0, oSum = 0;
                for (int r = 0; r < 10; r++)
                {
                    long inT = rng.Next(4000, 28000);
                    long cT = rng.Next(10000, 80000);
                    long oT = rng.Next(400, 4500);
                    events.Add(new TokenEvent
                    {
                        SessionId = sid,
                        StepIndex = r,
                        TimestampUtc = baseTs.AddMinutes(r * 2),
                        Model = models[s % models.Length],
                        InputTokens = inT,
                        CacheReadTokens = cT,
                        OutputTokens = oT
                    });
                    iSum += inT; cSum += cT; oSum += oT;
                }
                sessions.Add(new SessionSummary
                {
                    SessionId = sid,
                    Title = $"Session {s} refactor module",
                    FirstActivityUtc = baseTs,
                    LastActivityUtc = baseTs.AddMinutes(18),
                    RequestCount = 10,
                    InputTokens = iSum,
                    CacheReadTokens = cSum,
                    OutputTokens = oSum,
                    PrimaryModel = models[s % models.Length]
                });
            }

            var reset = now.AddDays(4);
            double rem = 0.96;
            for (int i = 0; i < 120; i++)
            {
                rem = Math.Max(0.18, rem - 0.005);
                snaps.Add(MakeSnap(now.AddHours(-(120 - i)), rem, reset, 0.72, now.AddHours(2.5)));
            }

            var sw = Stopwatch.StartNew();
            var report = AnalyticsEngine.Compute(events, sessions, snaps, ledger, new AppSettings(), now);
            sw.Stop();

            Assert(report.Sessions.Count == 600, "All 600 sessions preserved");
            Assert(report.TotalRequestsScanned == 6000, "All 6,000 requests accounted for");
            Assert(sw.ElapsedMilliseconds < 500, $"Compute took too long: {sw.ElapsedMilliseconds}ms");
            Console.WriteLine($"        (scale compute: {sw.ElapsedMilliseconds}ms)");
        }

        private static QuotaSnapshot MakeSnap(DateTimeOffset atUtc, double weeklyFrac, DateTimeOffset weeklyReset, double fiveFrac, DateTimeOffset fiveReset)
        {
            return new QuotaSnapshot
            {
                CapturedAtUtc = atUtc,
                Source = "agy-cli",
                Groups = new List<QuotaGroup>
                {
                    new QuotaGroup
                    {
                        Id = "gemini-models",
                        Description = "Gemini Models",
                        Buckets = new List<QuotaBucket>
                        {
                            new QuotaBucket { Id = "5-hour", RemainingFraction = fiveFrac, ResetTimeUtc = fiveReset },
                            new QuotaBucket { Id = "weekly", RemainingFraction = weeklyFrac, ResetTimeUtc = weeklyReset }
                        }
                    }
                }
            };
        }

        private static void GenerateFixture(string outDir, string scenario)
        {
            Directory.CreateDirectory(outDir);
            string brainDir = Path.Combine(outDir, "brain");
            Directory.CreateDirectory(brainDir);

            var tz = TimeZoneInfo.Local;
            var nowLocal = new DateTime(2026, 12, 19, 22, 30, 0);
            var nowUtc = new DateTimeOffset(nowLocal, tz.GetUtcOffset(nowLocal)).ToUniversalTime();
            var rng = new Random(1337);

            string[] models = { "gemini-4-neon-high", "gemini-4-carbon-high", "gemini-4-hydrogen-medium" };

            // Realistic waking hours: 1 PM to 1 AM local
            int sessionCount = 48;
            for (int s = 0; s < sessionCount; s++)
            {
                string sid = $"fixture-{s:0000}";
                string logDir = Path.Combine(brainDir, sid, ".system_generated", "logs");
                Directory.CreateDirectory(logDir);

                int daysAgo = s < 8 ? 0 : (s < 32 ? 1 + (s % 6) : 8 + (s % 18));
                int hr = (13 + (s * 3) % 12) % 24; // 1 PM .. midnight
                var startLocal = nowLocal.Date.AddDays(-daysAgo).AddHours(hr).AddMinutes(rng.Next(0, 30));
                if (startLocal > nowLocal.AddMinutes(-20)) startLocal = nowLocal.AddHours(-2);
                var startUtc = new DateTimeOffset(startLocal, tz.GetUtcOffset(startLocal)).ToUniversalTime();

                var sb = new StringBuilder();
                sb.Append("{\"step_index\":0,\"type\":\"USER_INPUT\",\"created_at\":\"").Append(startUtc.ToString("O")).Append("\",\"content\":\"<USER_REQUEST>Work session</USER_REQUEST>\"}\n");
                for (int r = 0; r < 14; r++)
                {
                    var ts = startUtc.AddMinutes(r * 2);
                    sb.Append("{\"step_index\":").Append(r + 1)
                      .Append(",\"type\":\"PLANNER_RESPONSE\",\"created_at\":\"").Append(ts.ToString("O"))
                      .Append("\",\"model\":\"").Append(models[(s + r) % models.Length])
                      .Append("\",\"input_tokens\":").Append(rng.Next(8000, 32000))
                      .Append(",\"cache_read_tokens\":").Append(rng.Next(24000, 120000))
                      .Append(",\"output_tokens\":").Append(rng.Next(600, 4200))
                      .Append("}\n");
                }
                File.WriteAllText(Path.Combine(logDir, "transcript.jsonl"), sb.ToString(), Encoding.UTF8);
            }

            var weeklyReset = nowUtc.AddHours(scenario == "healthy" ? 104 : scenario == "edge_runout" ? 96 : 116);
            var fiveReset = nowUtc.AddHours(2.2);
            var snaps = new List<QuotaSnapshot>();

            if (scenario == "calibrating")
            {
                snaps.Add(MakeSnap(nowUtc, 0.42, weeklyReset, 0.81, fiveReset));
            }
            else if (scenario == "healthy")
            {
                double wRem = 0.96;
                var cursor = nowLocal.AddDays(-2).Date.AddHours(14);
                while (cursor < nowLocal.AddHours(-1))
                {
                    var sUtc = new DateTimeOffset(cursor, tz.GetUtcOffset(cursor)).ToUniversalTime();
                    snaps.Add(MakeSnap(sUtc, wRem, weeklyReset, 0.88, fiveReset));
                    wRem = Math.Max(0.75, wRem - 0.012);
                    snaps.Add(MakeSnap(sUtc.AddHours(1), wRem, weeklyReset, 0.82, fiveReset));
                    cursor = cursor.AddHours(6);
                }
                snaps.Add(MakeSnap(nowUtc, 0.74, weeklyReset, 0.86, fiveReset));
            }
            else if (scenario == "edge_runout")
            {
                // Runs out ~10 hours before reset — stress-tests zero-collision callout next to Reset!
                double wRem = 0.96;
                var cursor = nowLocal.AddDays(-2).Date.AddHours(14);
                while (cursor < nowLocal.AddHours(-1))
                {
                    var sUtc = new DateTimeOffset(cursor, tz.GetUtcOffset(cursor)).ToUniversalTime();
                    snaps.Add(MakeSnap(sUtc, wRem, weeklyReset, 0.65, fiveReset));
                    wRem = Math.Max(0.56, wRem - 0.010);
                    snaps.Add(MakeSnap(sUtc.AddHours(1), wRem, weeklyReset, 0.58, fiveReset));
                    cursor = cursor.AddHours(5);
                }
                snaps.Add(MakeSnap(nowUtc, 0.54, weeklyReset, 0.58, fiveReset));
            }
            else
            {
                // critical + clean calibrated task-size-normalized drain samples (afternoon 3 PM heavier vs late evening 10 PM lighter!)
                double wRem = 0.96;
                for (int d = 2; d >= 0; d--)
                {
                    var baseDay = nowLocal.Date.AddDays(-d);
                    foreach (var (hr, drainPct, tokIn) in new[] { (15, 3.8, 1_000_000L), (19, 1.8, 1_000_000L), (21, 1.1, 1_000_000L) })
                    {
                        var sLocal = baseDay.AddHours(hr);
                        if (sLocal.AddHours(1) >= nowLocal) continue;
                        var sUtc = new DateTimeOffset(sLocal, tz.GetUtcOffset(sLocal)).ToUniversalTime();
                        string calSid = $"cal-{d}-{hr}";
                        string calDir = Path.Combine(brainDir, calSid, ".system_generated", "logs");
                        Directory.CreateDirectory(calDir);
                        var sb = new StringBuilder();
                        sb.Append("{\"step_index\":0,\"type\":\"USER_INPUT\",\"created_at\":\"").Append(sUtc.ToString("O")).Append("\",\"content\":\"<USER_REQUEST>Cal</USER_REQUEST>\"}\n");
                        for (int k = 0; k < 10; k++)
                        {
                            sb.Append("{\"step_index\":").Append(k + 1)
                              .Append(",\"type\":\"PLANNER_RESPONSE\",\"created_at\":\"").Append(sUtc.AddMinutes(4 + k * 5).ToString("O"))
                              .Append("\",\"model\":\"gemini-4-neon-high\",\"input_tokens\":").Append(tokIn / 10)
                              .Append(",\"cache_read_tokens\":200000,\"output_tokens\":10000}\n");
                        }
                        File.WriteAllText(Path.Combine(calDir, "transcript.jsonl"), sb.ToString(), Encoding.UTF8);

                        snaps.Add(MakeSnap(sUtc, wRem, weeklyReset, 0.72, fiveReset));
                        wRem = Math.Max(0.42, wRem - drainPct / 100.0);
                        snaps.Add(MakeSnap(sUtc.AddHours(1), wRem, weeklyReset, 0.48, fiveReset));
                    }
                }
                snaps.Add(MakeSnap(nowUtc, 0.41, weeklyReset, 0.34, fiveReset));
            }

            var last = snaps[snaps.Count - 1];
            last.Groups.Add(new QuotaGroup
            {
                Id = "claude-and-gpt-models",
                Description = "Claude and GPT models",
                Buckets = new List<QuotaBucket>
                {
                    new QuotaBucket { Id = "weekly", RemainingFraction = 1.0, ResetTimeUtc = null },
                    new QuotaBucket { Id = "5-hour", RemainingFraction = 1.0, ResetTimeUtc = null }
                }
            });

            var jsonOpts = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(Path.Combine(outDir, "snapshots.json"), JsonSerializer.Serialize(snaps, jsonOpts));
            File.WriteAllText(Path.Combine(outDir, "settings.json"), JsonSerializer.Serialize(new AppSettings
            {
                TranscriptsRoot = brainDir,
                SelectedGroupId = "gemini-models",
                TrayPrimaryMetric = "weekly",
                PollIntervalMinutes = 5
            }, jsonOpts));
        }
    }
}
