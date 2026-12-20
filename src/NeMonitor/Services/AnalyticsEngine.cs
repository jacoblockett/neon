using System;
using System.Collections.Generic;
using System.Linq;
using NeMonitor.Models;

namespace NeMonitor.Services
{
    public static class AnalyticsEngine
    {
        public static UsageReport Compute(
            IReadOnlyList<TokenEvent> events,
            IReadOnlyList<SessionSummary> sessions,
            IReadOnlyList<QuotaSnapshot> snapshots,
            IReadOnlyDictionary<string, SessionLedgerEntry> lifetimeLedger,
            AppSettings settings,
            DateTimeOffset nowUtc)
        {
            nowUtc = nowUtc.ToUniversalTime();
            var report = new UsageReport
            {
                ComputedAtUtc = nowUtc,
                TotalRequestsScanned = events.Count,
                TotalSessionsScanned = sessions.Count
            };

            var sortedEvents = new List<TokenEvent>(events);
            sortedEvents.Sort((a, b) => a.TimestampUtc.CompareTo(b.TimestampUtc));

            var eventTimestamps = new long[sortedEvents.Count];
            var prefixInput = new long[sortedEvents.Count + 1];
            var prefixCache = new long[sortedEvents.Count + 1];
            var prefixOutput = new long[sortedEvents.Count + 1];
            var prefixEffective = new long[sortedEvents.Count + 1];

            for (int i = 0; i < sortedEvents.Count; i++)
            {
                var ev = sortedEvents[i];
                eventTimestamps[i] = ev.TimestampUtc.UtcTicks;
                prefixInput[i + 1] = prefixInput[i] + ev.InputTokens;
                prefixCache[i + 1] = prefixCache[i] + ev.CacheReadTokens;
                prefixOutput[i + 1] = prefixOutput[i] + ev.OutputTokens;
                prefixEffective[i + 1] = prefixEffective[i] + ev.EffectiveTokens;
            }

            var todayStartLocal = nowUtc.ToLocalTime().Date;
            var todayStartUtc = new DateTimeOffset(todayStartLocal, TimeZoneInfo.Local.GetUtcOffset(todayStartLocal)).ToUniversalTime();
            report.TodayTokens = SumWindow(eventTimestamps, prefixInput, prefixCache, prefixOutput, todayStartUtc, nowUtc, "Today");
            report.SevenDayTokens = SumWindow(eventTimestamps, prefixInput, prefixCache, prefixOutput, nowUtc.AddDays(-7), nowUtc, "Past 7 days");
            report.ThirtyDayTokens = SumWindow(eventTimestamps, prefixInput, prefixCache, prefixOutput, nowUtc.AddDays(-30), nowUtc, "Past 30 days");
            report.LifetimeTokens = ComputeLifetimeTotals(sortedEvents, lifetimeLedger);
            report.Models = ComputeModelBreakdown(sortedEvents, nowUtc.AddDays(-30));
            report.Sessions = sessions.OrderByDescending(s => s.LastActivityUtc).ToList();

            ComputeWeightedDailyAverage(sortedEvents, nowUtc,
                out double weightedDaily, out double simpleDaily,
                out double weightedIn, out double weightedCache, out double weightedOut);
            report.WeightedDailyTokens = weightedDaily;
            report.WeightedDailyInputTokens = weightedIn;
            report.WeightedDailyCacheTokens = weightedCache;
            report.WeightedDailyOutputTokens = weightedOut;
            report.SimpleAvgDailyTokens = simpleDaily;

            var sortedSnapshots = snapshots.OrderBy(s => s.CapturedAtUtc).ToList();
            if (sortedSnapshots.Count > 0)
            {
                report.HasQuotaSnapshots = true;
                var latest = sortedSnapshots[sortedSnapshots.Count - 1];
                report.LastSnapshotUtc = latest.CapturedAtUtc;
                report.LastSnapshotSource = latest.Source;

                var groupMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var snap in sortedSnapshots)
                {
                    foreach (var grp in snap.Groups)
                    {
                        if (!groupMap.ContainsKey(grp.Id))
                        {
                            groupMap[grp.Id] = string.IsNullOrWhiteSpace(grp.Description) ? grp.Id : grp.Description;
                        }
                    }
                }

                report.AvailableGroupIds = groupMap.Keys.ToList();
                report.AvailableGroupLabels = groupMap;

                int activeGroupsInLatest = 0;
                foreach (var grp in latest.Groups)
                {
                    if (grp.Buckets.Any(b => b.RemainingFraction < 0.995))
                    {
                        activeGroupsInLatest++;
                    }
                }
                report.HasMultipleActiveGroups = activeGroupsInLatest >= 2;

                string chosen = settings.SelectedGroupId;
                if (!report.HasMultipleActiveGroups)
                {
                    // Never surface unused groups; prefer Gemini when present or the single active group
                    var activeGrp = latest.Groups.FirstOrDefault(g => g.Buckets.Any(b => b.RemainingFraction < 0.995));
                    if (groupMap.ContainsKey("gemini-models") && (activeGrp == null || string.Equals(activeGrp.Id, "gemini-models", StringComparison.OrdinalIgnoreCase)))
                    {
                        chosen = "gemini-models";
                    }
                    else if (activeGrp != null)
                    {
                        chosen = activeGrp.Id;
                    }
                }
                if (!groupMap.ContainsKey(chosen))
                {
                    chosen = report.AvailableGroupIds.FirstOrDefault() ?? "gemini-models";
                }
                report.SelectedGroupId = chosen;
                report.SelectedGroupLabel = groupMap.TryGetValue(chosen, out string? lbl) ? lbl : chosen;
            }
            else
            {
                report.SelectedGroupId = settings.SelectedGroupId;
                report.SelectedGroupLabel = "Gemini Models";
            }

            var weeklyPaired = BuildCleanPairedIntervals(sortedSnapshots, report.SelectedGroupId, "weekly", eventTimestamps, prefixInput, prefixCache, prefixOutput, prefixEffective);
            var fiveHourPaired = BuildCleanPairedIntervals(sortedSnapshots, report.SelectedGroupId, "5-hour", eventTimestamps, prefixInput, prefixCache, prefixOutput, prefixEffective);
            double[] activeHourWeights = ComputeHourlyActivityWeights(sortedEvents, nowUtc);
            double[] uniformHourWeights = CreateUniformHourWeights();

            report.Weekly = ComputeRunoutProjection(
                bucketId: "weekly",
                label: "Weekly",
                cycleLength: TimeSpan.FromDays(7),
                minAnchorHours: 0.5,
                minWindowHours: 8.0,
                targetLookbackHours: 24.0,
                maxLookbackHours: 72.0,
                priorHours: 16.0,
                maxRecentWeight: 0.65,
                useActiveRhythm: true,
                hourWeights: activeHourWeights,
                eventTimestamps: eventTimestamps,
                prefixEffective: prefixEffective,
                sortedSnapshots: sortedSnapshots,
                groupId: report.SelectedGroupId,
                nowUtc: nowUtc);

            report.FiveHour = ComputeRunoutProjection(
                bucketId: "5-hour",
                label: "5-Hour",
                cycleLength: TimeSpan.FromHours(5),
                minAnchorHours: 0.25,
                minWindowHours: 0.5,
                targetLookbackHours: 2.0,
                maxLookbackHours: 4.5,
                priorHours: 0.75,
                maxRecentWeight: 0.70,
                useActiveRhythm: false,
                hourWeights: uniformHourWeights,
                eventTimestamps: eventTimestamps,
                prefixEffective: prefixEffective,
                sortedSnapshots: sortedSnapshots,
                groupId: report.SelectedGroupId,
                nowUtc: nowUtc);

            report.TokenSplit = ComputeTokenVsRegistered(
                report.Weekly,
                weeklyPaired,
                eventTimestamps,
                prefixInput,
                prefixCache,
                prefixOutput,
                prefixEffective,
                nowUtc);

            var drainIntervals = weeklyPaired.Count >= 6 ? weeklyPaired : fiveHourPaired;
            ComputeActiveHoursAnalysis(report, sortedEvents, drainIntervals);
            BuildWarnings(report, nowUtc);

            return report;
        }

        private static WindowTotals SumWindow(
            long[] timestamps, long[] pIn, long[] pCache, long[] pOut,
            DateTimeOffset startUtc, DateTimeOffset endUtc, string label)
        {
            int lo = LowerBound(timestamps, startUtc.UtcTicks);
            int hi = UpperBound(timestamps, endUtc.UtcTicks);
            if (hi < lo) hi = lo;
            return new WindowTotals
            {
                Label = label,
                InputTokens = pIn[hi] - pIn[lo],
                CacheReadTokens = pCache[hi] - pCache[lo],
                OutputTokens = pOut[hi] - pOut[lo],
                RequestCount = hi - lo
            };
        }

        private static WindowTotals ComputeLifetimeTotals(
            IReadOnlyList<TokenEvent> events,
            IReadOnlyDictionary<string, SessionLedgerEntry> ledger)
        {
            long inSum = 0, cacheSum = 0, outSum = 0;
            int reqSum = 0;
            foreach (var entry in ledger.Values)
            {
                inSum += entry.InputTokens;
                cacheSum += entry.CacheReadTokens;
                outSum += entry.OutputTokens;
                reqSum += entry.RequestCount;
            }

            long rawIn = 0, rawCache = 0, rawOut = 0;
            for (int i = 0; i < events.Count; i++)
            {
                rawIn += events[i].InputTokens;
                rawCache += events[i].CacheReadTokens;
                rawOut += events[i].OutputTokens;
            }

            return new WindowTotals
            {
                Label = "All time",
                InputTokens = Math.Max(inSum, rawIn),
                CacheReadTokens = Math.Max(cacheSum, rawCache),
                OutputTokens = Math.Max(outSum, rawOut),
                RequestCount = Math.Max(reqSum, events.Count)
            };
        }

        private static List<ModelUsageRow> ComputeModelBreakdown(IReadOnlyList<TokenEvent> events, DateTimeOffset sinceUtc)
        {
            var dict = new Dictionary<string, ModelUsageRow>(StringComparer.OrdinalIgnoreCase);
            long grandTotal = 0;

            void Accumulate(TokenEvent ev)
            {
                string key = string.IsNullOrWhiteSpace(ev.Model) ? "unknown" : ev.Model;
                if (!dict.TryGetValue(key, out var row))
                {
                    row = new ModelUsageRow { Model = key };
                    dict[key] = row;
                }
                row.InputTokens += ev.InputTokens;
                row.CacheReadTokens += ev.CacheReadTokens;
                row.OutputTokens += ev.OutputTokens;
                row.RequestCount++;
                grandTotal += ev.TotalTokens;
            }

            for (int i = 0; i < events.Count; i++)
            {
                if (events[i].TimestampUtc >= sinceUtc) Accumulate(events[i]);
            }

            if (dict.Count == 0)
            {
                for (int i = 0; i < events.Count; i++) Accumulate(events[i]);
            }

            var list = dict.Values.OrderByDescending(r => r.TotalTokens).ToList();
            if (grandTotal > 0)
            {
                foreach (var row in list)
                {
                    row.ShareRatio = (double)row.TotalTokens / grandTotal;
                }
            }
            return list;
        }

        private static void ComputeWeightedDailyAverage(
            IReadOnlyList<TokenEvent> events,
            DateTimeOffset nowUtc,
            out double weightedDaily,
            out double simpleAvgDaily,
            out double weightedIn,
            out double weightedCache,
            out double weightedOut)
        {
            var todayLocal = nowUtc.ToLocalTime().Date;
            var dayTotals = new double[14];
            var dayIn = new double[14];
            var dayCache = new double[14];
            var dayOut = new double[14];
            var indexByDate = new Dictionary<DateTime, int>(14);

            for (int i = 13; i >= 0; i--)
            {
                indexByDate[todayLocal.AddDays(-i)] = 13 - i;
            }

            for (int i = 0; i < events.Count; i++)
            {
                var ev = events[i];
                var d = ev.TimestampUtc.ToLocalTime().Date;
                if (indexByDate.TryGetValue(d, out int idx))
                {
                    dayTotals[idx] += ev.TotalTokens;
                    dayIn[idx] += ev.InputTokens;
                    dayCache[idx] += ev.CacheReadTokens;
                    dayOut[idx] += ev.OutputTokens;
                }
            }

            // 14-day exponentially weighted moving average (alpha = 0.30 weights recent days higher)
            const double alpha = 0.30;
            double runTot = 0.0, runIn = 0.0, runCache = 0.0, runOut = 0.0;
            bool started = false;
            for (int i = 0; i < dayTotals.Length; i++)
            {
                if (!started)
                {
                    if (dayTotals[i] > 0 || i == dayTotals.Length - 1)
                    {
                        runTot = dayTotals[i];
                        runIn = dayIn[i];
                        runCache = dayCache[i];
                        runOut = dayOut[i];
                        started = true;
                    }
                }
                else
                {
                    runTot = alpha * dayTotals[i] + (1.0 - alpha) * runTot;
                    runIn = alpha * dayIn[i] + (1.0 - alpha) * runIn;
                    runCache = alpha * dayCache[i] + (1.0 - alpha) * runCache;
                    runOut = alpha * dayOut[i] + (1.0 - alpha) * runOut;
                }
            }

            double last7Sum = 0.0;
            for (int i = 7; i < 14; i++) last7Sum += dayTotals[i];

            weightedDaily = runTot;
            weightedIn = runIn;
            weightedCache = runCache;
            weightedOut = runOut;
            simpleAvgDaily = last7Sum / 7.0;
        }

        private static List<PairedInterval> BuildCleanPairedIntervals(
            IReadOnlyList<QuotaSnapshot> sortedSnapshots,
            string groupId,
            string bucketId,
            long[] timestamps,
            long[] pIn,
            long[] pCache,
            long[] pOut,
            long[] pEff)
        {
            var result = new List<PairedInterval>();
            QuotaBucket? prevBucket = null;
            DateTimeOffset prevTime = default;

            foreach (var snap in sortedSnapshots)
            {
                var bucket = FindBucket(snap, groupId, bucketId);
                if (bucket == null) continue;

                if (prevBucket != null)
                {
                    double dtHours = (snap.CapturedAtUtc - prevTime).TotalHours;
                    bool sameCycle = IsSameCycle(prevBucket, bucket);
                    double consumedPct = (prevBucket.RemainingFraction - bucket.RemainingFraction) * 100.0;

                    // Require >= 30m span to eliminate backend +/-0.15% poll jitter amplification.
                    if (sameCycle && dtHours >= 0.5 && dtHours <= 24.0 && consumedPct >= 0.25)
                    {
                        int lo = LowerBound(timestamps, prevTime.UtcTicks);
                        int hi = UpperBound(timestamps, snap.CapturedAtUtc.UtcTicks);
                        if (hi < lo) hi = lo;

                        result.Add(new PairedInterval
                        {
                            GroupId = groupId,
                            BucketId = bucketId,
                            StartUtc = prevTime,
                            EndUtc = snap.CapturedAtUtc,
                            ConsumedPercent = consumedPct,
                            InputTokens = pIn[hi] - pIn[lo],
                            CacheReadTokens = pCache[hi] - pCache[lo],
                            OutputTokens = pOut[hi] - pOut[lo],
                            EffectiveTokens = pEff[hi] - pEff[lo]
                        });
                    }
                    else if (sameCycle && dtHours < 0.5)
                    {
                        // Keep earlier anchor until at least 30m has elapsed so short polls telescope cleanly.
                        continue;
                    }
                }

                prevBucket = bucket;
                prevTime = snap.CapturedAtUtc;
            }

            return result;
        }

        private static bool IsSameCycle(QuotaBucket prev, QuotaBucket next)
        {
            if (prev.ResetTimeUtc.HasValue && next.ResetTimeUtc.HasValue)
            {
                return Math.Abs((prev.ResetTimeUtc.Value - next.ResetTimeUtc.Value).TotalMinutes) <= 20.0;
            }
            return next.RemainingFraction <= prev.RemainingFraction + 0.02;
        }

        private static RunoutProjection ComputeRunoutProjection(
            string bucketId,
            string label,
            TimeSpan cycleLength,
            double minAnchorHours,
            double minWindowHours,
            double targetLookbackHours,
            double maxLookbackHours,
            double priorHours,
            double maxRecentWeight,
            bool useActiveRhythm,
            double[] hourWeights,
            long[] eventTimestamps,
            long[] prefixEffective,
            IReadOnlyList<QuotaSnapshot> sortedSnapshots,
            string groupId,
            DateTimeOffset nowUtc)
        {
            var proj = new RunoutProjection
            {
                BucketId = bucketId,
                Label = label
            };

            // Locate latest snapshot with this bucket
            int latestIdx = -1;
            QuotaBucket? latestBucket = null;
            DateTimeOffset latestTime = default;
            for (int i = sortedSnapshots.Count - 1; i >= 0; i--)
            {
                var b = FindBucket(sortedSnapshots[i], groupId, bucketId);
                if (b != null)
                {
                    latestIdx = i;
                    latestBucket = b;
                    latestTime = sortedSnapshots[i].CapturedAtUtc;
                    break;
                }
            }

            if (latestBucket == null || latestIdx < 0)
            {
                proj.HasData = false;
                proj.Severity = RunoutSeverity.Unknown;
                proj.StatusWord = "Syncing";
                proj.VerdictHeadline = "Waiting for live quota";
                proj.VerdictDetail = "Connect or sign in to agy CLI to view remaining quota and pace.";
                proj.TriggerReason = "No quota snapshot recorded yet.";
                return proj;
            }

            proj.HasData = true;
            proj.RemainingPercent = latestBucket.RemainingPercent;
            proj.ResetTimeUtc = latestBucket.ResetTimeUtc;
            if (proj.ResetTimeUtc.HasValue)
            {
                proj.TimeToReset = proj.ResetTimeUtc.Value - nowUtc;
                if (proj.TimeToReset < TimeSpan.Zero) proj.TimeToReset = TimeSpan.Zero;
            }

            DateTimeOffset? cycleStartUtc = proj.ResetTimeUtc.HasValue
                ? proj.ResetTimeUtc.Value - cycleLength
                : null;

            // Collect snapshots belonging to the same active cycle only
            var cyclePoints = new List<(DateTimeOffset Time, QuotaBucket Bucket)>();
            for (int i = 0; i <= latestIdx; i++)
            {
                var b = FindBucket(sortedSnapshots[i], groupId, bucketId);
                if (b == null) continue;
                var t = sortedSnapshots[i].CapturedAtUtc;
                if (!IsSameCycle(b, latestBucket)) continue;
                if (cycleStartUtc.HasValue && t < cycleStartUtc.Value.AddMinutes(-15)) continue;
                cyclePoints.Add((t, b));
            }
            proj.SampleCount = cyclePoints.Count;

            // 5-point median filter on weekly snapshots neutralizes +/-1% backend poll spikes
            double smoothedRemainingPct = (useActiveRhythm && cyclePoints.Count >= 2)
                ? ComputeClusterMedianRemaining(cyclePoints, cyclePoints.Count - 1, isLatest: true)
                : latestBucket.RemainingPercent;
            double smoothedUsedPct = Math.Max(0.0, 100.0 - smoothedRemainingPct);

            DateTimeOffset anchorUtc = latestTime <= nowUtc ? latestTime : nowUtc;
            double remFromAnchorHours = proj.ResetTimeUtc.HasValue
                ? (proj.ResetTimeUtc.Value - anchorUtc).TotalHours
                : 0.0;
            if (proj.ResetTimeUtc.HasValue && remFromAnchorHours >= 1.0)
            {
                if (useActiveRhythm)
                {
                    double remEffDays = IntegrateEffectiveDays(anchorUtc, proj.ResetTimeUtc.Value, hourWeights);
                    proj.SafeDailyBudgetPercent = Math.Min(100.0, smoothedRemainingPct / Math.Max(0.05, remEffDays));
                }
                else
                {
                    double daysToReset = remFromAnchorHours / 24.0;
                    proj.SafeDailyBudgetPercent = Math.Min(100.0, proj.RemainingPercent / daysToReset);
                }
            }

            // 1. Cycle-to-date anchor rate (immune to short idle polls, jitter, and sleeping-hour skew)
            double? anchorRate = null;
            double elapsedCycleHours = 0.0;
            double cycleTotalHours = Math.Max(0.25, cycleLength.TotalHours);
            if (cycleStartUtc.HasValue)
            {
                elapsedCycleHours = Math.Max(0.0, (anchorUtc - cycleStartUtc.Value).TotalHours);
                if (useActiveRhythm)
                {
                    double elapsedEffDays = IntegrateEffectiveDays(cycleStartUtc.Value, anchorUtc, hourWeights);
                    if (elapsedCycleHours >= minAnchorHours && elapsedEffDays >= 0.02 && smoothedUsedPct > 0.05)
                    {
                        anchorRate = (smoothedUsedPct / elapsedEffDays) / 24.0;
                    }
                }
                else if (elapsedCycleHours >= minAnchorHours && latestBucket.UsedPercent > 0.05)
                {
                    anchorRate = latestBucket.UsedPercent / elapsedCycleHours;
                }
            }
            proj.ElapsedCycleHours = elapsedCycleHours;
            proj.ElapsedCycleFraction = Math.Max(0.0, Math.Min(1.0, elapsedCycleHours / cycleTotalHours));
            proj.AnchorRatePerHour = anchorRate;

            // Build clean normalized cycle trajectory anchored at (0, 100%) up to Now
            proj.RunwayHistory = BuildRunwayHistory(
                cycleStartUtc, cycleTotalHours, cyclePoints, proj.ElapsedCycleFraction, proj.RemainingPercent,
                useActiveRhythm ? eventTimestamps : Array.Empty<long>(),
                useActiveRhythm ? prefixEffective : Array.Empty<long>());

            // 2. Net telescoping multi-hour window rate (cancels +/-0.15% to +/-1% backend poll noise)
            double? recentRate = null;
            double measuredSpanHours = 0.0;
            double measuredWeightHours = 0.0;
            if (cyclePoints.Count >= 2)
            {
                double maxAllowedSpan = Math.Min(maxLookbackHours, cycleStartUtc.HasValue ? Math.Max(minWindowHours, elapsedCycleHours) : maxLookbackHours);
                int bestAnchorIdx = -1;

                // Prefer snapshot closest to targetLookbackHours back, falling back to longest span >= minWindowHours
                double bestScore = double.MaxValue;
                for (int i = 0; i < cyclePoints.Count - 1; i++)
                {
                    var cand = cyclePoints[i];
                    double span = (latestTime - cand.Time).TotalHours;
                    if (span < minWindowHours || span > maxAllowedSpan + 0.05) continue;

                    double score = Math.Abs(span - targetLookbackHours);
                    if (span < targetLookbackHours)
                    {
                        score += (targetLookbackHours - span) * 1.5;
                    }
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestAnchorIdx = i;
                    }
                }

                if (bestAnchorIdx >= 0)
                {
                    var bestAnchor = cyclePoints[bestAnchorIdx];
                    measuredSpanHours = (latestTime - bestAnchor.Time).TotalHours;
                    measuredWeightHours = measuredSpanHours;
                    double anchorRem = useActiveRhythm
                        ? ComputeClusterMedianRemaining(cyclePoints, bestAnchorIdx, isLatest: false)
                        : bestAnchor.Bucket.RemainingPercent;
                    double netConsumedPct = anchorRem - smoothedRemainingPct;
                    if (useActiveRhythm)
                    {
                        double spanEffDays = IntegrateEffectiveDays(bestAnchor.Time, latestTime, hourWeights);
                        measuredWeightHours = spanEffDays * 24.0;
                        recentRate = Math.Max(0.0, netConsumedPct / Math.Max(0.05, spanEffDays)) / 24.0;
                    }
                    else
                    {
                        recentRate = Math.Max(0.0, netConsumedPct / measuredSpanHours);
                    }
                }
            }
            proj.RecentRatePerHour = recentRate;

            // 3. Bayesian shrinkage blend: never collapses or flips on short idle polls
            double burnPerHour = 0.0;
            if (anchorRate.HasValue && recentRate.HasValue)
            {
                double wRecent = maxRecentWeight * (measuredWeightHours / (measuredWeightHours + priorHours));
                burnPerHour = (1.0 - wRecent) * anchorRate.Value + wRecent * recentRate.Value;
                proj.BurnWindowHours = Math.Max(elapsedCycleHours, measuredSpanHours);
                proj.BurnBasisLabel = $"Last {Formatters.HoursSpan(measuredSpanHours)} + cycle avg";
                proj.BasisSentence = $"Based on your last {Formatters.HoursSpan(measuredSpanHours)} and this cycle's average.";
                proj.ConfidenceLabel = measuredSpanHours >= targetLookbackHours * 0.6 ? "Stable" : "Refining";
                proj.TriggerReason = $"Pace: {burnPerHour:0.00}%/hr, blending {recentRate.Value:0.00}%/hr (last {Formatters.HoursSpan(measuredSpanHours)}, {wRecent * 100.0:0}% wt) with {anchorRate.Value:0.00}%/hr ({Formatters.HoursSpan(elapsedCycleHours)} cycle avg).";
            }
            else if (anchorRate.HasValue)
            {
                burnPerHour = anchorRate.Value;
                proj.BurnWindowHours = elapsedCycleHours;
                proj.BurnBasisLabel = $"{Formatters.HoursSpan(elapsedCycleHours)} cycle avg";
                proj.BasisSentence = $"Based on {latestBucket.UsedPercent:0}% used across {Formatters.HoursSpan(elapsedCycleHours)} of this cycle.";
                proj.ConfidenceLabel = cyclePoints.Count >= 4 ? "Cycle anchor" : "Early estimate";
                double pollSpan = cyclePoints.Count >= 2 ? (latestTime - cyclePoints[0].Time).TotalHours : 0.0;
                proj.TriggerReason = pollSpan > 0.01
                    ? $"Pace: {burnPerHour:0.00}%/hr averaged over {Formatters.HoursSpan(elapsedCycleHours)} of this cycle. Recent trend joins after {Formatters.HoursSpan(minWindowHours)} of polls ({Formatters.HoursSpan(pollSpan)} logged)."
                    : $"Pace: {burnPerHour:0.00}%/hr averaged over {Formatters.HoursSpan(elapsedCycleHours)} of this cycle. Recent trend joins after {Formatters.HoursSpan(minWindowHours)} of polls.";
            }
            else if (recentRate.HasValue)
            {
                burnPerHour = recentRate.Value;
                proj.BurnWindowHours = measuredSpanHours;
                proj.BurnBasisLabel = $"{Formatters.HoursSpan(measuredSpanHours)} net window";
                proj.BasisSentence = $"Based on the last {Formatters.HoursSpan(measuredSpanHours)} of polls.";
                proj.ConfidenceLabel = "Refining";
                proj.TriggerReason = $"Pace: {burnPerHour:0.00}%/hr measured from net drop over {Formatters.HoursSpan(measuredSpanHours)} of polls.";
            }
            else
            {
                proj.BurnWindowHours = elapsedCycleHours;
                proj.BurnBasisLabel = "Fresh cycle";
                proj.BasisSentence = latestBucket.UsedPercent <= 0.1
                    ? "Little or no quota used in this cycle yet."
                    : $"Only {Formatters.HoursSpan(elapsedCycleHours)} into this cycle so far.";
                proj.ConfidenceLabel = "Calibrating";
                proj.TriggerReason = latestBucket.UsedPercent <= 0.1
                    ? "Little or no quota used in this cycle yet."
                    : $"Only {Formatters.HoursSpan(elapsedCycleHours)} into this cycle. Waiting for more data before forecasting.";
            }

            proj.BurnPercentPerHour = Math.Max(0.0, burnPerHour);

            if (proj.RemainingPercent <= 0.05)
            {
                proj.Severity = RunoutSeverity.Critical;
                proj.StatusWord = "Empty";
                proj.ShortStatusHeadline = "Limit reached";
                proj.ProjectedRunoutUtc = nowUtc;
                proj.ProjectedRunoutCycleFraction = proj.ElapsedCycleFraction;
                proj.RunoutBeforeReset = proj.TimeToReset;
                proj.ProjectedRemainingAtResetPercent = 0.0;
                proj.PaceLeftLabel = "Status";
                proj.PaceLeftValue = "Limit reached";
                proj.ActionLabel = "Resets in";
                proj.ActionValue = proj.TimeToReset.HasValue ? Formatters.DurationShort(proj.TimeToReset) : "Soon";
                proj.VerdictHeadline = bucketId == "5-hour" ? "5-hour window empty" : "Weekly quota empty";
                proj.VerdictDetail = proj.ResetTimeUtc.HasValue
                    ? $"Refills {Formatters.LocalTimestampCompact(proj.ResetTimeUtc.Value)}."
                    : "Waiting for next reset window.";
                return proj;
            }

            if (proj.BurnPercentPerHour <= 0.0001 || !proj.ResetTimeUtc.HasValue)
            {
                proj.Severity = RunoutSeverity.GoodToGo;
                proj.StatusWord = "On track";
                proj.ShortStatusHeadline = "On track";
                proj.ProjectedRunoutCycleFraction = null;
                proj.ProjectedRemainingAtResetPercent = proj.RemainingPercent;
                proj.PaceLeftLabel = "Outlook";
                proj.PaceLeftValue = "Lasts all week";
                proj.ActionLabel = "Expected leftover";
                proj.ActionValue = $"~{Formatters.Percent(proj.RemainingPercent, 0)}";
                proj.VerdictHeadline = "On track for reset";
                proj.VerdictDetail = proj.ResetTimeUtc.HasValue
                    ? $"About {Formatters.Percent(proj.RemainingPercent, 0)} expected left over at your current pace."
                    : "No meaningful usage detected yet.";
                return proj;
            }

            double hoursToReset = Math.Max(0.0, (proj.ResetTimeUtc.Value - anchorUtc).TotalHours);
            DateTimeOffset? simRunoutUtc = null;
            double simRemAtReset = proj.RemainingPercent;
            List<RunwayPoint> forecastPoints;

            if (useActiveRhythm)
            {
                forecastPoints = SimulateRunwayForecast(
                    anchorUtc,
                    proj.ResetTimeUtc.Value,
                    cycleStartUtc,
                    cycleTotalHours,
                    proj.ElapsedCycleFraction,
                    proj.RemainingPercent,
                    smoothedRemainingPct,
                    proj.BurnPercentPerHour * 24.0,
                    hourWeights,
                    out simRunoutUtc,
                    out simRemAtReset);
            }
            else
            {
                double hEmptyLinear = proj.RemainingPercent / proj.BurnPercentPerHour;
                if (hEmptyLinear < hoursToReset)
                {
                    simRunoutUtc = anchorUtc.AddHours(hEmptyLinear);
                    simRemAtReset = 0.0;
                    double rFrac = cycleStartUtc.HasValue
                        ? (simRunoutUtc.Value - cycleStartUtc.Value).TotalHours / cycleTotalHours
                        : proj.ElapsedCycleFraction + (hEmptyLinear / cycleTotalHours);
                    rFrac = Math.Max(proj.ElapsedCycleFraction, Math.Min(0.999, rFrac));
                    forecastPoints = new List<RunwayPoint>
                    {
                        new RunwayPoint { CycleFraction = proj.ElapsedCycleFraction, RemainingPercent = proj.RemainingPercent },
                        new RunwayPoint { CycleFraction = rFrac, RemainingPercent = 0.0 }
                    };
                }
                else
                {
                    simRemAtReset = Math.Max(0.0, proj.RemainingPercent - proj.BurnPercentPerHour * hoursToReset);
                    forecastPoints = new List<RunwayPoint>
                    {
                        new RunwayPoint { CycleFraction = proj.ElapsedCycleFraction, RemainingPercent = proj.RemainingPercent },
                        new RunwayPoint { CycleFraction = 1.0, RemainingPercent = simRemAtReset }
                    };
                }
            }

            proj.RunwayForecast = forecastPoints;

            double tightMarginPct = bucketId == "5-hour" ? 8.0 : 5.0;
            if (!simRunoutUtc.HasValue)
            {
                double remAtReset = Math.Max(0.0, simRemAtReset);
                proj.ProjectedRunoutUtc = null;
                proj.ProjectedRemainingAtResetPercent = remAtReset;
                proj.ProjectedRunoutCycleFraction = null;
                proj.ActionLabel = "Expected leftover";
                if (remAtReset < tightMarginPct)
                {
                    proj.Severity = RunoutSeverity.MildTight;
                    proj.StatusWord = "Tight";
                    proj.ShortStatusHeadline = "Tight pace";
                    proj.PaceLeftLabel = "Outlook";
                    proj.PaceLeftValue = "Tight finish";
                    proj.ActionValue = remAtReset < 1.0 ? "<1%" : $"~{Formatters.Percent(remAtReset, 0)}";
                    proj.VerdictHeadline = "Tight margin to reset";
                    proj.VerdictDetail = $"About {Formatters.Percent(remAtReset, 0)} expected left at your current pace.";
                }
                else
                {
                    proj.Severity = RunoutSeverity.GoodToGo;
                    proj.StatusWord = "On track";
                    proj.ShortStatusHeadline = "On track";
                    proj.PaceLeftLabel = "Outlook";
                    proj.PaceLeftValue = "Lasts all week";
                    proj.ActionValue = $"~{Formatters.Percent(remAtReset, 0)}";
                    proj.VerdictHeadline = "On track for reset";
                    proj.VerdictDetail = $"About {Formatters.Percent(remAtReset, 0)} expected left over at your current pace.";
                }
                return proj;
            }

            var runoutUtc = simRunoutUtc.Value;
            double hoursUntilEmpty = Math.Max(0.0, (runoutUtc - nowUtc).TotalHours);
            proj.ProjectedRunoutUtc = runoutUtc;
            var earlyBy = proj.ResetTimeUtc.Value - runoutUtc;
            proj.RunoutBeforeReset = earlyBy;
            proj.ProjectedRemainingAtResetPercent = 0.0;
            double runoutCycleFrac = cycleStartUtc.HasValue
                ? (runoutUtc - cycleStartUtc.Value).TotalHours / cycleTotalHours
                : proj.ElapsedCycleFraction + (hoursUntilEmpty / cycleTotalHours);
            proj.ProjectedRunoutCycleFraction = Math.Max(proj.ElapsedCycleFraction, Math.Min(0.999, runoutCycleFrac));

            double earlyHours = earlyBy.TotalHours;
            if (bucketId == "5-hour")
            {
                if (earlyHours < 0.5) { proj.Severity = RunoutSeverity.MildTight; proj.StatusWord = "Tight"; }
                else if (earlyHours < 1.5) { proj.Severity = RunoutSeverity.Watch; proj.StatusWord = "Watch"; }
                else if (earlyHours < 2.5) { proj.Severity = RunoutSeverity.HighRisk; proj.StatusWord = "High risk"; }
                else { proj.Severity = RunoutSeverity.Critical; proj.StatusWord = "Critical"; }
            }
            else
            {
                if (earlyHours < 6.0) { proj.Severity = RunoutSeverity.MildTight; proj.StatusWord = "Tight"; }
                else if (earlyHours < 24.0) { proj.Severity = RunoutSeverity.Watch; proj.StatusWord = "Watch"; }
                else if (earlyHours < 48.0) { proj.Severity = RunoutSeverity.HighRisk; proj.StatusWord = "High risk"; }
                else { proj.Severity = RunoutSeverity.Critical; proj.StatusWord = "Critical"; }
            }

            string earlyText = Formatters.DurationShort(earlyBy);
            string runoutShortTime = Formatters.ShortDayClock(runoutUtc);
            proj.ShortStatusHeadline = $"Runs out {runoutShortTime}";
            proj.PaceLeftLabel = "Runs out in";
            proj.PaceLeftValue = Formatters.DurationShort(TimeSpan.FromHours(Math.Max(0.0, hoursUntilEmpty)));
            proj.ActionLabel = "To last all week";
            if (proj.SafeDailyBudgetPercent.HasValue && proj.DailyBurnPercent > 0.01)
            {
                int cutPct = (int)Math.Round((1.0 - proj.SafeDailyBudgetPercent.Value / proj.DailyBurnPercent) * 100.0);
                if (cutPct < 10)
                {
                    proj.ActionValue = "Ease off slightly";
                }
                else
                {
                    cutPct = Math.Max(5, Math.Min(95, cutPct));
                    proj.ActionValue = $"Use {cutPct}% less";
                }
            }
            else
            {
                proj.ActionValue = "Slow down";
            }
            proj.VerdictHeadline = $"Runs out {Formatters.LocalDayTime(runoutUtc)}";
            proj.VerdictDetail = $"{earlyText} before reset at your current pace.";
            return proj;
        }

        private static double[] CreateUniformHourWeights()
        {
            var w = new double[24];
            for (int h = 0; h < 24; h++) w[h] = 1.0 / 24.0;
            return w;
        }

        private static double[] ComputeHourlyActivityWeights(IReadOnlyList<TokenEvent> sortedEvents, DateTimeOffset nowUtc)
        {
            var w = CreateUniformHourWeights();
            if (sortedEvents.Count == 0) return w;

            var cutoffUtc = nowUtc.AddDays(-30);
            var hourEff = new double[24];
            var activeDates = new HashSet<DateTime>();
            double totalEff = 0.0;

            for (int i = 0; i < sortedEvents.Count; i++)
            {
                var ev = sortedEvents[i];
                if (ev.TimestampUtc < cutoffUtc || ev.TimestampUtc > nowUtc) continue;
                double eff = ev.EffectiveTokens;
                if (eff <= 0) continue;
                var local = ev.TimestampUtc.ToLocalTime();
                hourEff[local.Hour] += eff;
                totalEff += eff;
                activeDates.Add(local.Date);
            }

            if (totalEff <= 0.0 || activeDates.Count == 0) return w;

            // Blend empirical distribution with uniform prior based on active-day count (capped at 0.88)
            double conf = Math.Min(0.88, (activeDates.Count / 3.0) * 0.88);
            double sum = 0.0;
            for (int h = 0; h < 24; h++)
            {
                w[h] = conf * (hourEff[h] / totalEff) + (1.0 - conf) * (1.0 / 24.0);
                sum += w[h];
            }
            if (sum > 0.0)
            {
                for (int h = 0; h < 24; h++) w[h] /= sum;
            }
            return w;
        }

        private static double IntegrateEffectiveDays(DateTimeOffset startUtc, DateTimeOffset endUtc, double[] hourWeights)
        {
            if (endUtc <= startUtc) return 0.0;
            double totalHours = (endUtc - startUtc).TotalHours;
            int fullDays = (int)(totalHours / 24.0);
            double eff = fullDays;
            DateTimeOffset cur = startUtc.AddDays(fullDays);

            int safety = 0;
            while (cur < endUtc && safety++ < 48)
            {
                var local = cur.ToLocalTime();
                int remMinutesInHour = 60 - local.Minute;
                var nextBoundary = cur.AddMinutes(remMinutesInHour).AddSeconds(-local.Second).AddMilliseconds(-local.Millisecond);
                if (nextBoundary <= cur) nextBoundary = cur.AddHours(1);
                if (nextBoundary > endUtc) nextBoundary = endUtc;

                double segHours = (nextBoundary - cur).TotalHours;
                eff += segHours * hourWeights[local.Hour];
                cur = nextBoundary;
            }
            return Math.Max(0.0, eff);
        }

        private static double ComputeClusterMedianRemaining(
            List<(DateTimeOffset Time, QuotaBucket Bucket)> cyclePoints,
            int targetIdx,
            bool isLatest)
        {
            var targetTime = cyclePoints[targetIdx].Time;
            var vals = new List<double>(5);

            if (isLatest)
            {
                for (int i = targetIdx; i >= 0 && vals.Count < 5; i--)
                {
                    if ((targetTime - cyclePoints[i].Time).TotalMinutes <= 25.0)
                    {
                        vals.Add(cyclePoints[i].Bucket.RemainingPercent);
                    }
                    else
                    {
                        break;
                    }
                }
            }
            else
            {
                vals.Add(cyclePoints[targetIdx].Bucket.RemainingPercent);
                for (int d = 1; d <= 4 && vals.Count < 5; d++)
                {
                    if (targetIdx - d >= 0 && Math.Abs((targetTime - cyclePoints[targetIdx - d].Time).TotalMinutes) <= 15.0)
                    {
                        vals.Add(cyclePoints[targetIdx - d].Bucket.RemainingPercent);
                    }
                    if (vals.Count < 5 && targetIdx + d < cyclePoints.Count && Math.Abs((cyclePoints[targetIdx + d].Time - targetTime).TotalMinutes) <= 15.0)
                    {
                        vals.Add(cyclePoints[targetIdx + d].Bucket.RemainingPercent);
                    }
                }
            }

            return vals.Count > 0 ? Median(vals) : cyclePoints[targetIdx].Bucket.RemainingPercent;
        }

        private static List<RunwayPoint> SimulateRunwayForecast(
            DateTimeOffset nowUtc,
            DateTimeOffset resetUtc,
            DateTimeOffset? cycleStartUtc,
            double cycleTotalHours,
            double elapsedFrac,
            double visualStartPct,
            double simStartPct,
            double dailyBurnPct,
            double[] hourWeights,
            out DateTimeOffset? runoutUtc,
            out double remAtReset)
        {
            runoutUtc = null;
            var pts = new List<RunwayPoint>
            {
                new RunwayPoint { CycleFraction = elapsedFrac, RemainingPercent = Math.Max(0.0, Math.Min(100.0, visualStartPct)) }
            };

            if (resetUtc <= nowUtc || dailyBurnPct <= 0.0001)
            {
                remAtReset = Math.Max(0.0, simStartPct);
                pts.Add(new RunwayPoint { CycleFraction = 1.0, RemainingPercent = remAtReset });
                return pts;
            }

            double simRem = Math.Max(0.0, simStartPct);
            double visualOffset = visualStartPct - simStartPct;
            var cur = nowUtc;
            int stepIdx = 0;

            while (cur < resetUtc)
            {
                var next = cur.AddMinutes(30);
                if (next > resetUtc) next = resetUtc;

                double segEff = IntegrateEffectiveDays(cur, next, hourWeights);
                double segBurn = dailyBurnPct * segEff;

                if (segBurn >= simRem && segBurn > 0.0)
                {
                    double fracOfStep = Math.Max(0.0, Math.Min(1.0, simRem / segBurn));
                    double stepSeconds = (next - cur).TotalSeconds;
                    var hitUtc = cur.AddSeconds(stepSeconds * fracOfStep);
                    runoutUtc = hitUtc;
                    remAtReset = 0.0;
                    double hitFrac = cycleStartUtc.HasValue
                        ? (hitUtc - cycleStartUtc.Value).TotalHours / cycleTotalHours
                        : elapsedFrac + ((hitUtc - nowUtc).TotalHours / cycleTotalHours);
                    hitFrac = Math.Max(elapsedFrac, Math.Min(0.999, hitFrac));
                    pts.Add(new RunwayPoint { CycleFraction = hitFrac, RemainingPercent = 0.0 });
                    return pts;
                }

                simRem -= segBurn;
                cur = next;
                stepIdx++;

                // Sample hourly or at reset to keep polyline crisp and lightweight
                if (stepIdx % 2 == 0 || cur >= resetUtc)
                {
                    double f = cycleStartUtc.HasValue
                        ? (cur - cycleStartUtc.Value).TotalHours / cycleTotalHours
                        : elapsedFrac + ((cur - nowUtc).TotalHours / cycleTotalHours);
                    f = Math.Max(elapsedFrac, Math.Min(1.0, f));
                    if (f > pts[pts.Count - 1].CycleFraction + 0.003 || cur >= resetUtc)
                    {
                        double decay = Math.Max(0.0, 1.0 - stepIdx / 4.0);
                        double drawPct = cur >= resetUtc ? Math.Max(0.0, simRem) : Math.Max(0.0, Math.Min(100.0, simRem + visualOffset * decay));
                        pts.Add(new RunwayPoint { CycleFraction = f, RemainingPercent = drawPct });
                    }
                }
            }

            remAtReset = Math.Max(0.0, simRem);
            if (pts[pts.Count - 1].CycleFraction < 0.999)
            {
                pts.Add(new RunwayPoint { CycleFraction = 1.0, RemainingPercent = remAtReset });
            }
            return pts;
        }

        private static List<RunwayPoint> BuildRunwayHistory(
            DateTimeOffset? cycleStartUtc,
            double cycleTotalHours,
            List<(DateTimeOffset Time, QuotaBucket Bucket)> cyclePoints,
            double elapsedFrac,
            double currentRemainingPct,
            long[] eventTimestamps,
            long[] prefixEffective)
        {
            var result = new List<RunwayPoint>
            {
                new RunwayPoint { CycleFraction = 0.0, RemainingPercent = 100.0 }
            };

            if (cycleStartUtc.HasValue && cyclePoints.Count > 0)
            {
                // Reconstruct realistic non-linear pre-snapshot burn using local transcript activity
                var firstPt = cyclePoints[0];
                double firstRem = Math.Max(0.0, Math.Min(100.0, firstPt.Bucket.RemainingPercent));
                double gapHours = (firstPt.Time - cycleStartUtc.Value).TotalHours;
                double gapDrop = 100.0 - firstRem;
                if (eventTimestamps.Length > 0 && prefixEffective.Length == eventTimestamps.Length + 1 && gapHours >= 2.0 && gapDrop > 0.2)
                {
                    int lo = LowerBound(eventTimestamps, cycleStartUtc.Value.UtcTicks);
                    int hi = UpperBound(eventTimestamps, firstPt.Time.UtcTicks);
                    if (hi > lo)
                    {
                        double baseEff = prefixEffective[lo];
                        double gapEff = prefixEffective[hi] - baseEff;
                        if (gapEff > 0.0)
                        {
                            const int segments = 24;
                            for (int s = 1; s < segments; s++)
                            {
                                double segFracTime = s / (double)segments;
                                var t = cycleStartUtc.Value.AddHours(gapHours * segFracTime);
                                int pos = UpperBound(eventTimestamps, t.UtcTicks);
                                if (pos < lo) pos = lo;
                                if (pos > hi) pos = hi;
                                double cumShare = Math.Max(0.0, Math.Min(1.0, (prefixEffective[pos] - baseEff) / gapEff));
                                double cycleFrac = Math.Max(0.0, Math.Min(elapsedFrac, (t - cycleStartUtc.Value).TotalHours / cycleTotalHours));
                                if (cycleFrac <= result[result.Count - 1].CycleFraction + 0.008) continue;
                                result.Add(new RunwayPoint
                                {
                                    CycleFraction = cycleFrac,
                                    RemainingPercent = 100.0 - gapDrop * cumShare
                                });
                            }
                        }
                    }
                }

                int step = Math.Max(1, cyclePoints.Count / 36);
                for (int i = 0; i < cyclePoints.Count; i += step)
                {
                    var pt = cyclePoints[i];
                    double f = Math.Max(0.0, Math.Min(elapsedFrac, (pt.Time - cycleStartUtc.Value).TotalHours / cycleTotalHours));
                    if (f <= result[result.Count - 1].CycleFraction + 0.008) continue;
                    result.Add(new RunwayPoint
                    {
                        CycleFraction = f,
                        RemainingPercent = Math.Max(0.0, Math.Min(100.0, pt.Bucket.RemainingPercent))
                    });
                }
            }

            double finalFrac = Math.Max(0.01, Math.Min(1.0, elapsedFrac));
            if (finalFrac > result[result.Count - 1].CycleFraction + 0.002)
            {
                result.Add(new RunwayPoint { CycleFraction = finalFrac, RemainingPercent = currentRemainingPct });
            }
            else
            {
                result[result.Count - 1] = new RunwayPoint { CycleFraction = finalFrac, RemainingPercent = currentRemainingPct };
            }

            return result;
        }

        private static TokenVsRegisteredSummary ComputeTokenVsRegistered(
            RunoutProjection weekly,
            IReadOnlyList<PairedInterval> weeklyPaired,
            long[] timestamps,
            long[] pIn,
            long[] pCache,
            long[] pOut,
            long[] pEff,
            DateTimeOffset nowUtc)
        {
            var summary = new TokenVsRegisteredSummary
            {
                PairedIntervals = weeklyPaired.Count
            };

            DateTimeOffset cycleStartUtc = weekly.ResetTimeUtc.HasValue
                ? weekly.ResetTimeUtc.Value.AddDays(-7)
                : nowUtc.AddDays(-7);

            summary.CycleLabel = weekly.ResetTimeUtc.HasValue ? "Current weekly cycle" : "Trailing 7 days";

            int lo = LowerBound(timestamps, cycleStartUtc.UtcTicks);
            int hi = UpperBound(timestamps, nowUtc.UtcTicks);
            if (hi < lo) hi = lo;

            summary.LocalInputTokens = pIn[hi] - pIn[lo];
            summary.LocalCacheReadTokens = pCache[hi] - pCache[lo];
            summary.LocalOutputTokens = pOut[hi] - pOut[lo];

            if (!weekly.HasData)
            {
                summary.HasQuota = false;
                summary.IsIndependentEstimate = false;
                summary.StatusLabel = "Local only";
                summary.StatusDetail = "Live quota will appear here once agy CLI syncs.";
                return summary;
            }

            double regUsed = 100.0 - weekly.RemainingPercent;
            summary.HasQuota = true;
            summary.RegisteredUsedPercent = regUsed;

            double cycleEff = pEff[hi] - pEff[lo];
            double sumConsumed = 0.0;
            double sumPairedEff = 0.0;
            int validIntervals = 0;

            foreach (var iv in weeklyPaired)
            {
                if (iv.ConsumedPercent >= 0.5 && iv.EffectiveTokens >= 25_000)
                {
                    sumConsumed += iv.ConsumedPercent;
                    sumPairedEff += iv.EffectiveTokens;
                    validIntervals++;
                }
            }

            // Only show an independent "Est. from logs" bar once enough real paired spans exist.
            if (validIntervals >= 2 && sumConsumed >= 1.5 && sumPairedEff >= 50_000)
            {
                double effPerPct = sumPairedEff / sumConsumed;
                summary.IsIndependentEstimate = true;
                summary.EffectiveTokensPerPercent = effPerPct;

                double expectedPct = Math.Min(100.0, cycleEff / effPerPct);
                summary.ExpectedUsedPercent = expectedPct;
                summary.DriftPercent = regUsed - expectedPct;

                double absDrift = Math.Abs(summary.DriftPercent.Value);
                string rateText = $"{Formatters.CompactTokens(effPerPct)} effective tokens per 1% quota.";
                if (absDrift <= 5.0)
                {
                    summary.StatusLabel = "Aligned";
                    summary.StatusDetail = $"Matches local logs within {absDrift:0} pts. {rateText}";
                }
                else if (summary.DriftPercent.Value > 0)
                {
                    summary.StatusLabel = "Server higher";
                    summary.StatusDetail = $"Server used is {summary.DriftPercent.Value:0} pts above log estimate, likely other devices or web chat. {rateText}";
                }
                else
                {
                    summary.StatusLabel = "Logs higher";
                    summary.StatusDetail = $"Log estimate is {absDrift:0} pts above server used; caching or lag may explain it. {rateText}";
                }
            }
            else
            {
                summary.IsIndependentEstimate = false;
                summary.ExpectedUsedPercent = null;
                summary.DriftPercent = null;
                summary.EffectiveTokensPerPercent = null;
                summary.StatusLabel = "Calibrating";
                summary.StatusDetail = validIntervals == 0
                    ? "Independent log estimate unlocks after 2+ active 30m quota intervals."
                    : $"1 of 2 active intervals logged. Keeping single bar so we never fake alignment.";
            }

            return summary;
        }

        private static void ComputeActiveHoursAnalysis(
            UsageReport report,
            IReadOnlyList<TokenEvent> events,
            IReadOnlyList<PairedInterval> intervals)
        {
            var hourIn = new long[24];
            var hourCache = new long[24];
            var hourOut = new long[24];
            var hourEff = new long[24];
            var hourReq = new int[24];
            var hourDays = new HashSet<DateTime>[24];
            for (int h = 0; h < 24; h++) hourDays[h] = new HashSet<DateTime>();
            var allDays = new HashSet<DateTime>();

            long totalTokensAll = 0;
            int totalReqAll = 0;

            for (int i = 0; i < events.Count; i++)
            {
                var ev = events[i];
                var local = ev.TimestampUtc.ToLocalTime();
                int h = local.Hour;
                hourIn[h] += ev.InputTokens;
                hourCache[h] += ev.CacheReadTokens;
                hourOut[h] += ev.OutputTokens;
                hourEff[h] += ev.EffectiveTokens;
                hourReq[h]++;
                hourDays[h].Add(local.Date);
                allDays.Add(local.Date);
                totalTokensAll += ev.TotalTokens;
                totalReqAll++;
            }

            report.ActiveDaysObserved = allDays.Count;

            // Strict active waking-hour filter: never treat dead/sleeping hours or single stray sessions as active.
            double minTokenShare = totalTokensAll * 0.025;
            int minReq = Math.Max(5, (int)Math.Ceiling(totalReqAll * 0.02));
            int minDays = allDays.Count >= 4 ? 2 : 1;

            var isActive = new bool[24];
            for (int h = 0; h < 24; h++)
            {
                long hTotal = hourIn[h] + hourCache[h] + hourOut[h];
                isActive[h] = totalTokensAll > 0 && hTotal >= minTokenShare && hourReq[h] >= minReq && hourDays[h].Count >= minDays;
            }

            // Collect clean paired drain rates strictly inside genuine active hours
            var hourRates = new List<double>[24];
            for (int h = 0; h < 24; h++) hourRates[h] = new List<double>();
            var validActiveRates = new List<double>();

            foreach (var iv in intervals)
            {
                if (iv.DurationHours < 0.5 || iv.DurationHours > 4.0) continue;
                if (iv.ConsumedPercent < 0.5 || iv.EffectiveTokens < 25_000) continue;

                var midLocal = iv.StartUtc.AddTicks((iv.EndUtc - iv.StartUtc).Ticks / 2).ToLocalTime();
                int h = midLocal.Hour;
                if (!isActive[h]) continue; // Never evaluate sleeping/dead hours

                double ratePerMillion = iv.ConsumedPercent / (iv.EffectiveTokens / 1_000_000.0);
                if (double.IsNaN(ratePerMillion) || double.IsInfinity(ratePerMillion) || ratePerMillion <= 0) continue;

                hourRates[h].Add(ratePerMillion);
                validActiveRates.Add(ratePerMillion);
            }

            int hoursWithEnoughSamples = 0;
            for (int h = 0; h < 24; h++)
            {
                if (hourRates[h].Count >= 2) hoursWithEnoughSamples++;
            }

            report.ActiveDrainSampleCount = validActiveRates.Count;
            bool canCompare = validActiveRates.Count >= 6 && hoursWithEnoughSamples >= 2;
            report.CanCompareDrainByHour = canCompare;
            double medianRate = canCompare ? Median(validActiveRates) : 0.0;

            int? busiestActive = null;
            long busiestTok = 0;
            int? lowestCost = null;
            double lowestMult = double.MaxValue;
            int? highestCost = null;
            double highestMult = 0.0;

            for (int h = 0; h < 24; h++)
            {
                long tot = hourIn[h] + hourCache[h] + hourOut[h];
                long denom = hourIn[h] + hourCache[h];
                double? mult = null;

                if (canCompare && isActive[h] && hourRates[h].Count >= 2 && medianRate > 0)
                {
                    mult = Median(hourRates[h]) / medianRate;
                    if (mult.Value < lowestMult) { lowestMult = mult.Value; lowestCost = h; }
                    if (mult.Value > highestMult) { highestMult = mult.Value; highestCost = h; }
                }

                if (isActive[h] && tot > busiestTok)
                {
                    busiestTok = tot;
                    busiestActive = h;
                }

                report.HourlyProfile.Add(new HourlyProfilePoint
                {
                    LocalHour = h,
                    TotalTokens = tot,
                    EffectiveTokens = hourEff[h],
                    RequestCount = hourReq[h],
                    ActiveDayCount = hourDays[h].Count,
                    CacheHitRatio = denom > 0 ? (double)hourCache[h] / denom : 0.0,
                    IsActiveHour = isActive[h],
                    DrainMultiplier = mult,
                    DrainSampleCount = hourRates[h].Count
                });
            }

            // Fallback busiest only for visual summary if no hour cleared multi-day threshold yet
            if (!busiestActive.HasValue && totalTokensAll > 0)
            {
                long best = 0;
                for (int h = 0; h < 24; h++)
                {
                    long tot = hourIn[h] + hourCache[h] + hourOut[h];
                    if (tot > best) { best = tot; busiestActive = h; }
                }
            }
            report.BusiestActiveHour = busiestActive;
            report.LowestCostActiveHour = lowestCost;
            report.LowestCostMultiplier = lowestCost.HasValue ? lowestMult : (double?)null;
            report.HighestCostActiveHour = highestCost;
            report.HighestCostMultiplier = highestCost.HasValue ? highestMult : (double?)null;

            // Compute contiguous active waking window (supports wrap past midnight)
            if (FindLongestCircularRun(isActive, out int startH, out int endH))
            {
                report.ActiveStartHour = startH;
                report.ActiveEndHour = endH;
                report.ActiveWindowSummary = $"Active {Formatters.HourRange(startH, endH)}";
            }
            else if (busiestActive.HasValue)
            {
                report.ActiveWindowSummary = $"Peak around {Formatters.Hour12(busiestActive.Value)}";
            }
            else
            {
                report.ActiveWindowSummary = "No local activity yet";
            }

            if (canCompare && lowestCost.HasValue && highestCost.HasValue && highestMult >= lowestMult + 0.15)
            {
                report.HourlyInsightNote = $"Among active hours: cheapest ~{Formatters.Hour12(lowestCost.Value)} ({lowestMult:0.0}x), heaviest ~{Formatters.Hour12(highestCost.Value)} ({highestMult:0.0}x).";
            }
            else if (canCompare)
            {
                report.HourlyInsightNote = "Cost per token is fairly even across your active hours.";
            }
            else if (busiestActive.HasValue)
            {
                report.HourlyInsightNote = $"Bright bars are your active hours (busiest {Formatters.Hour12(busiestActive.Value)}). Cost comparison needs 6+ active-hour polls.";
            }
            else
            {
                report.HourlyInsightNote = "Activity bars populate automatically as you use Antigravity.";
            }
        }

        private static bool FindLongestCircularRun(bool[] flags, out int bestStart, out int bestEndInclusive)
        {
            bestStart = -1;
            bestEndInclusive = -1;
            int bestLen = 0;

            int activeCount = 0;
            for (int i = 0; i < 24; i++) if (flags[i]) activeCount++;
            if (activeCount == 0) return false;
            if (activeCount == 24) { bestStart = 0; bestEndInclusive = 23; return true; }

            // Start right after a false entry so circular runs aren't split across midnight
            int offset = 0;
            for (int i = 0; i < 24; i++)
            {
                if (!flags[i]) { offset = (i + 1) % 24; break; }
            }

            int runStart = -1;
            int runLen = 0;
            for (int step = 0; step < 24; step++)
            {
                int h = (offset + step) % 24;
                if (flags[h])
                {
                    if (runLen == 0) runStart = h;
                    runLen++;
                    if (runLen > bestLen)
                    {
                        bestLen = runLen;
                        bestStart = runStart;
                        bestEndInclusive = h;
                    }
                }
                else
                {
                    runLen = 0;
                }
            }

            return bestLen > 0;
        }

        private static void BuildWarnings(UsageReport report, DateTimeOffset nowUtc)
        {
            var w = report.Warnings;

            if (report.Weekly.HasData && report.Weekly.Severity >= RunoutSeverity.Watch)
            {
                w.Add(new DrainWarning
                {
                    Kind = WarningKind.Runout,
                    Severity = report.Weekly.Severity,
                    Title = $"Weekly: {report.Weekly.VerdictHeadline}",
                    Detail = report.Weekly.VerdictDetail
                });
            }

            if (report.FiveHour.HasData && report.FiveHour.Severity >= RunoutSeverity.Watch)
            {
                w.Add(new DrainWarning
                {
                    Kind = WarningKind.Runout,
                    Severity = report.FiveHour.Severity,
                    Title = $"5-Hour: {report.FiveHour.VerdictHeadline}",
                    Detail = report.FiveHour.VerdictDetail
                });
            }

            if (report.CanCompareDrainByHour && report.HighestCostActiveHour.HasValue && report.HighestCostMultiplier.HasValue && report.HighestCostMultiplier.Value >= 1.35)
            {
                w.Add(new DrainWarning
                {
                    Kind = WarningKind.DrainAnomaly,
                    Severity = report.HighestCostMultiplier.Value >= 1.65 ? RunoutSeverity.HighRisk : RunoutSeverity.Watch,
                    Title = $"Higher quota cost around {Formatters.Hour12(report.HighestCostActiveHour.Value)} ({report.HighestCostMultiplier.Value:0.0}x)",
                    Detail = "Drains faster per weighted token compared to your active-hour median."
                });
            }

            if (report.LastSnapshotUtc.HasValue && (nowUtc - report.LastSnapshotUtc.Value).TotalHours >= 24.0)
            {
                w.Add(new DrainWarning
                {
                    Kind = WarningKind.SyncLag,
                    Severity = RunoutSeverity.MildTight,
                    Title = "Quota data is older than 24h",
                    Detail = $"Last synced {Formatters.DurationShort(nowUtc - report.LastSnapshotUtc.Value)} ago."
                });
            }

            w.Sort((a, b) => b.Severity.CompareTo(a.Severity));
        }

        private static QuotaBucket? FindBucket(QuotaSnapshot snap, string groupId, string bucketId)
        {
            var group = snap.Groups.FirstOrDefault(g => string.Equals(g.Id, groupId, StringComparison.OrdinalIgnoreCase));
            if (group == null) return null;
            return group.Buckets.FirstOrDefault(b => string.Equals(b.Id, bucketId, StringComparison.OrdinalIgnoreCase));
        }

        private static double Median(List<double> values)
        {
            if (values.Count == 0) return 0.0;
            var copy = new List<double>(values);
            copy.Sort();
            int mid = copy.Count / 2;
            return (copy.Count % 2 == 1) ? copy[mid] : (copy[mid - 1] + copy[mid]) * 0.5;
        }

        private static int LowerBound(long[] arr, long target)
        {
            int lo = 0, hi = arr.Length;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (arr[mid] < target) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        private static int UpperBound(long[] arr, long target)
        {
            int lo = 0, hi = arr.Length;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (arr[mid] <= target) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }
    }
}
