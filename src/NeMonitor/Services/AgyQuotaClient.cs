using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NeMonitor.Models;

namespace NeMonitor.Services
{
    public sealed class AgyFetchResult
    {
        public bool Success { get; set; }
        public bool RateLimited { get; set; }
        public string? AgyPath { get; set; }
        public QuotaSnapshot? Snapshot { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    public sealed class AgyQuotaClient
    {
        private static readonly TimeSpan MinCooldown = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan OutputDrainGrace = TimeSpan.FromSeconds(2);
        private static readonly string[] ExecutableCandidates = { "agy.exe", "agy.cmd", "agy" };

        private DateTimeOffset _lastAttemptUtc = DateTimeOffset.MinValue;
        private readonly object _sync = new object();

        public string? FindAgyExecutable(string? pathOverride = null)
        {
            if (!string.IsNullOrWhiteSpace(pathOverride) && File.Exists(pathOverride))
            {
                return pathOverride;
            }

            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (string dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = dir.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(trimmed)) continue;
                string? hit = FindCandidateInDir(trimmed);
                if (hit != null) return hit;
            }

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string[] knownDirs =
            {
                Path.Combine(localAppData, "agy", "bin"),
                Path.Combine(localAppData, "antigravity", "bin"),
                Path.Combine(profile, ".local", "bin"),
                Path.Combine(profile, ".antigravity", "bin"),
                Path.Combine(profile, ".gemini", "antigravity", "bin")
            };

            foreach (string dir in knownDirs)
            {
                string? hit = FindCandidateInDir(dir);
                if (hit != null) return hit;
            }

            return null;
        }

        private static string? FindCandidateInDir(string dir)
        {
            foreach (string name in ExecutableCandidates)
            {
                try
                {
                    string full = Path.Combine(dir, name);
                    if (File.Exists(full)) return full;
                }
                catch
                {
                }
            }
            return null;
        }

        public async Task<AgyFetchResult> FetchUsageAsync(string? pathOverride = null, bool bypassCooldown = false, CancellationToken ct = default)
        {
            string? exe = FindAgyExecutable(pathOverride);
            if (string.IsNullOrWhiteSpace(exe))
            {
                return new AgyFetchResult
                {
                    Success = false,
                    Message = "Official agy CLI not found on this machine."
                };
            }

            lock (_sync)
            {
                var elapsed = DateTimeOffset.UtcNow - _lastAttemptUtc;
                if (!bypassCooldown && elapsed < MinCooldown)
                {
                    int waitSec = Math.Max(1, (int)Math.Ceiling((MinCooldown - elapsed).TotalSeconds));
                    return new AgyFetchResult
                    {
                        Success = false,
                        RateLimited = true,
                        AgyPath = exe,
                        Message = $"Cooldown active. Try again in {waitSec}s."
                    };
                }
                _lastAttemptUtc = DateTimeOffset.UtcNow;
            }

            try
            {
                var run = await RunAgyUsageAsync(exe, CommandTimeout, ct).ConfigureAwait(false);
                if (run.Cancelled)
                {
                    return new AgyFetchResult
                    {
                        Success = false,
                        AgyPath = exe,
                        Message = "agy usage --json cancelled."
                    };
                }

                if (run.TimedOut)
                {
                    return new AgyFetchResult
                    {
                        Success = false,
                        AgyPath = exe,
                        Message = "agy usage --json timed out after 15s."
                    };
                }

                if (run.ExitCode != 0)
                {
                    string detail = string.IsNullOrWhiteSpace(run.StdErr) ? $"Exit code {run.ExitCode}." : run.StdErr.Trim();
                    if (detail.Length > 180) detail = detail.Substring(0, 177) + "...";
                    return new AgyFetchResult { Success = false, AgyPath = exe, Message = detail };
                }

                var snapshot = ParseAgyUsageJson(run.StdOut.Trim(), DateTimeOffset.UtcNow);
                if (snapshot == null || snapshot.Groups.Count == 0)
                {
                    return new AgyFetchResult
                    {
                        Success = false,
                        AgyPath = exe,
                        Message = "agy returned unexpected JSON format."
                    };
                }

                return new AgyFetchResult
                {
                    Success = true,
                    AgyPath = exe,
                    Snapshot = snapshot,
                    Message = $"Synced {snapshot.Groups.Count} quota group(s) from agy CLI."
                };
            }
            catch (Exception ex)
            {
                return new AgyFetchResult
                {
                    Success = false,
                    AgyPath = exe,
                    Message = $"CLI error: {ex.Message}"
                };
            }
        }

        private static async Task<(int ExitCode, string StdOut, string StdErr, bool TimedOut, bool Cancelled)> RunAgyUsageAsync(
            string exePath, TimeSpan timeout, CancellationToken ct)
        {
            var psi = new ProcessStartInfo
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty
            };

            if (exePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || exePath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
            {
                psi.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                psi.Arguments = $"/c \"\"{exePath}\" usage --json\"";
            }
            else
            {
                psi.FileName = exePath;
                psi.ArgumentList.Add("usage");
                psi.ArgumentList.Add("--json");
            }

            // Official agy CLI flag prevents spawning the detached --bg-updater process, which
            // otherwise invokes agy.exe --version without a console and flashes Windows Terminal.
            psi.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";

            using (var process = new Process { StartInfo = psi })
            {
                if (!process.Start())
                {
                    throw new InvalidOperationException("Failed to start agy CLI process.");
                }

                try { process.StandardInput.Close(); } catch { }

                Task<string> stdOutTask = process.StandardOutput.ReadToEndAsync();
                Task<string> stdErrTask = process.StandardError.ReadToEndAsync();

                using (var timeoutCts = new CancellationTokenSource(timeout))
                using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token))
                {
                    try
                    {
                        await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        try { process.Kill(entireProcessTree: true); } catch { }
                        ObserveAndIgnore(stdOutTask);
                        ObserveAndIgnore(stdErrTask);
                        bool cancelled = ct.IsCancellationRequested;
                        return (-1, string.Empty, string.Empty, TimedOut: !cancelled, Cancelled: cancelled);
                    }
                }

                string stdOut = string.Empty;
                string stdErr = string.Empty;
                try
                {
                    await Task.WhenAll(stdOutTask, stdErrTask).WaitAsync(OutputDrainGrace).ConfigureAwait(false);
                }
                catch
                {
                }

                if (stdOutTask.IsCompletedSuccessfully) stdOut = stdOutTask.Result;
                else ObserveAndIgnore(stdOutTask);
                if (stdErrTask.IsCompletedSuccessfully) stdErr = stdErrTask.Result;
                else ObserveAndIgnore(stdErrTask);

                return (process.ExitCode, stdOut, stdErr, TimedOut: false, Cancelled: false);
            }
        }

        private static void ObserveAndIgnore(Task task)
        {
            if (task.IsCompleted)
            {
                _ = task.Exception;
                return;
            }
            _ = task.ContinueWith(static t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        }

        public static QuotaSnapshot? ParseAgyUsageJson(string json, DateTimeOffset capturedAtUtc)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;

            int firstBrace = json.IndexOf('{');
            if (firstBrace > 0)
            {
                json = json.Substring(firstBrace);
            }

            try
            {
                using (var doc = JsonDocument.Parse(json))
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) return null;

                    if (TryGetPropertyIgnoreCase(root, "status", out var statusProp) && statusProp.ValueKind == JsonValueKind.String)
                    {
                        string? status = statusProp.GetString();
                        if (!string.IsNullOrWhiteSpace(status) && !string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase))
                        {
                            return null;
                        }
                    }

                    JsonElement groupsEl = default;
                    bool foundGroups = false;

                    if (TryGetPropertyIgnoreCase(root, "command", out var cmdEl) &&
                        cmdEl.ValueKind == JsonValueKind.Object &&
                        TryGetPropertyIgnoreCase(cmdEl, "data", out var dataEl) &&
                        dataEl.ValueKind == JsonValueKind.Object &&
                        TryGetPropertyIgnoreCase(dataEl, "groups", out groupsEl) &&
                        groupsEl.ValueKind == JsonValueKind.Array)
                    {
                        foundGroups = true;
                    }
                    else if (TryGetPropertyIgnoreCase(root, "data", out var directData) &&
                             directData.ValueKind == JsonValueKind.Object &&
                             TryGetPropertyIgnoreCase(directData, "groups", out groupsEl) &&
                             groupsEl.ValueKind == JsonValueKind.Array)
                    {
                        foundGroups = true;
                    }
                    else if (TryGetPropertyIgnoreCase(root, "groups", out groupsEl) && groupsEl.ValueKind == JsonValueKind.Array)
                    {
                        foundGroups = true;
                    }

                    if (!foundGroups) return null;

                    var snapshot = new QuotaSnapshot
                    {
                        CapturedAtUtc = capturedAtUtc.ToUniversalTime(),
                        Source = "agy-cli"
                    };

                    foreach (var groupEl in groupsEl.EnumerateArray())
                    {
                        if (groupEl.ValueKind != JsonValueKind.Object) continue;
                        string id = ReadString(groupEl, "id", "name") ?? "gemini-models";
                        string desc = ReadString(groupEl, "name", "description", "label") ?? id;
                        string normGroupId = id.Trim().ToLowerInvariant().Replace(" ", "-");

                        var group = new QuotaGroup
                        {
                            Id = normGroupId,
                            Description = desc
                        };

                        if (TryGetPropertyIgnoreCase(groupEl, "buckets", out var bucketsEl) && bucketsEl.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var bEl in bucketsEl.EnumerateArray())
                            {
                                if (bEl.ValueKind != JsonValueKind.Object) continue;
                                string rawBucketId = ReadString(bEl, "window", "id", "name") ?? string.Empty;
                                string bucketId = NormalizeBucketId(rawBucketId);
                                if (string.IsNullOrEmpty(bucketId)) continue;

                                double frac = ReadDouble(bEl, "remaining_fraction", "remainingFraction", "fraction");
                                if (double.IsNaN(frac)) continue;
                                if (frac > 1.0 && frac <= 100.0) frac /= 100.0;
                                frac = Math.Max(0.0, Math.Min(1.0, frac));

                                DateTimeOffset? resetUtc = null;
                                string? resetRaw = ReadString(bEl, "reset_time", "resetTime", "resets_at", "resetsAt");
                                if (!string.IsNullOrWhiteSpace(resetRaw) && DateTimeOffset.TryParse(resetRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedReset))
                                {
                                    if (parsedReset.Year >= 2020)
                                    {
                                        resetUtc = parsedReset.ToUniversalTime();
                                    }
                                }

                                group.Buckets.Add(new QuotaBucket
                                {
                                    Id = bucketId,
                                    RemainingFraction = frac,
                                    ResetTimeUtc = resetUtc
                                });
                            }
                        }

                        if (group.Buckets.Count > 0)
                        {
                            snapshot.Groups.Add(group);
                        }
                    }

                    return snapshot.Groups.Count > 0 ? snapshot : null;
                }
            }
            catch
            {
                return null;
            }
        }

        private static string NormalizeBucketId(string raw)
        {
            string lower = raw.Trim().ToLowerInvariant();
            if (lower.Contains("5-hour") || lower.Contains("5h") || lower.Contains("five") || lower.Contains("5_hour")) return "5-hour";
            if (lower.Contains("week") || lower.Contains("7d") || lower.Contains("7-day")) return "weekly";
            return lower;
        }

        private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
        {
            if (obj.TryGetProperty(name, out value)) return true;
            foreach (var prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
            value = default;
            return false;
        }

        private static string? ReadString(JsonElement obj, params string[] names)
        {
            foreach (string name in names)
            {
                if (TryGetPropertyIgnoreCase(obj, name, out var prop) && prop.ValueKind == JsonValueKind.String)
                {
                    return prop.GetString();
                }
            }
            return null;
        }

        private static double ReadDouble(JsonElement obj, params string[] names)
        {
            foreach (string name in names)
            {
                if (TryGetPropertyIgnoreCase(obj, name, out var prop))
                {
                    if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out double d)) return d;
                    if (prop.ValueKind == JsonValueKind.String && double.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sd)) return sd;
                }
            }
            return double.NaN;
        }
    }
}
