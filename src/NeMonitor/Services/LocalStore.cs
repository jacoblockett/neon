using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using NeMonitor.Models;

namespace NeMonitor.Services
{
    public sealed class LocalStore
    {
        public const int MaxStoredSnapshots = 2000;
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "NeUsageMonitor";

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        private readonly object _writeSync = new object();

        public string DataDirectory { get; }
        public bool IsFixtureMode { get; }
        public string SettingsPath => Path.Combine(DataDirectory, "settings.json");
        public string SnapshotsPath => Path.Combine(DataDirectory, "snapshots.json");
        public string LifetimeLedgerPath => Path.Combine(DataDirectory, "lifetime_ledger.json");

        public LocalStore(string? overrideDataDir = null)
        {
            if (!string.IsNullOrWhiteSpace(overrideDataDir))
            {
                DataDirectory = overrideDataDir;
                IsFixtureMode = true;
            }
            else
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                DataDirectory = Path.Combine(localAppData, "NeMonitor");
                IsFixtureMode = false;
            }
            Directory.CreateDirectory(DataDirectory);
        }

        public static string GetDefaultTranscriptsRoot()
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(profile, ".gemini", "antigravity", "brain");
        }

        public AppSettings LoadSettings()
        {
            var settings = ReadJsonFile<AppSettings>(SettingsPath) ?? new AppSettings();
            if (string.IsNullOrWhiteSpace(settings.TranscriptsRoot))
            {
                settings.TranscriptsRoot = GetDefaultTranscriptsRoot();
            }
            if (settings.PollIntervalMinutes < 3) settings.PollIntervalMinutes = 3;
            if (settings.PollIntervalMinutes > 60) settings.PollIntervalMinutes = 60;
            if (settings.TrayPrimaryMetric != "5-hour" && settings.TrayPrimaryMetric != "weekly")
            {
                settings.TrayPrimaryMetric = "weekly";
            }
            if (string.IsNullOrWhiteSpace(settings.SelectedGroupId))
            {
                settings.SelectedGroupId = "gemini-models";
            }
            if (!IsFixtureMode)
            {
                settings.LaunchAtStartup = GetLaunchAtStartup();
            }
            return settings;
        }

        public void SaveSettings(AppSettings settings)
        {
            WriteJsonAtomic(SettingsPath, settings);
        }

        public List<QuotaSnapshot> LoadSnapshots()
        {
            return ReadJsonFile<List<QuotaSnapshot>>(SnapshotsPath) ?? new List<QuotaSnapshot>();
        }

        public void SaveSnapshots(List<QuotaSnapshot> snapshots)
        {
            List<QuotaSnapshot> toWrite;
            if (snapshots.Count > MaxStoredSnapshots)
            {
                var copy = new List<QuotaSnapshot>(snapshots);
                copy.Sort((a, b) => a.CapturedAtUtc.CompareTo(b.CapturedAtUtc));
                toWrite = copy.GetRange(copy.Count - MaxStoredSnapshots, MaxStoredSnapshots);
            }
            else
            {
                toWrite = new List<QuotaSnapshot>(snapshots);
            }
            WriteJsonAtomic(SnapshotsPath, toWrite);
        }

        public Dictionary<string, SessionLedgerEntry> LoadLifetimeLedger()
        {
            var raw = ReadJsonFile<Dictionary<string, SessionLedgerEntry>>(LifetimeLedgerPath);
            if (raw == null)
            {
                return new Dictionary<string, SessionLedgerEntry>(StringComparer.OrdinalIgnoreCase);
            }
            return new Dictionary<string, SessionLedgerEntry>(raw, StringComparer.OrdinalIgnoreCase);
        }

        public void SaveLifetimeLedger(Dictionary<string, SessionLedgerEntry> ledger)
        {
            WriteJsonAtomic(LifetimeLedgerPath, ledger);
        }

        public bool MergeSessionsIntoLedger(Dictionary<string, SessionLedgerEntry> ledger, IReadOnlyList<SessionSummary> sessions)
        {
            bool changed = false;
            foreach (var s in sessions)
            {
                if (!ledger.TryGetValue(s.SessionId, out var existing))
                {
                    ledger[s.SessionId] = new SessionLedgerEntry
                    {
                        SessionId = s.SessionId,
                        Title = s.Title,
                        FirstActivityUtc = s.FirstActivityUtc,
                        LastActivityUtc = s.LastActivityUtc,
                        RequestCount = s.RequestCount,
                        InputTokens = s.InputTokens,
                        CacheReadTokens = s.CacheReadTokens,
                        OutputTokens = s.OutputTokens,
                        PrimaryModel = s.PrimaryModel
                    };
                    changed = true;
                    continue;
                }

                if (s.InputTokens > existing.InputTokens) { existing.InputTokens = s.InputTokens; changed = true; }
                if (s.CacheReadTokens > existing.CacheReadTokens) { existing.CacheReadTokens = s.CacheReadTokens; changed = true; }
                if (s.OutputTokens > existing.OutputTokens) { existing.OutputTokens = s.OutputTokens; changed = true; }
                if (s.RequestCount > existing.RequestCount) { existing.RequestCount = s.RequestCount; changed = true; }
                if (s.FirstActivityUtc != default && (existing.FirstActivityUtc == default || s.FirstActivityUtc < existing.FirstActivityUtc))
                {
                    existing.FirstActivityUtc = s.FirstActivityUtc;
                    changed = true;
                }
                if (s.LastActivityUtc > existing.LastActivityUtc)
                {
                    existing.LastActivityUtc = s.LastActivityUtc;
                    existing.PrimaryModel = s.PrimaryModel;
                    changed = true;
                }
                if (!string.IsNullOrWhiteSpace(s.Title) && s.Title != "Untitled session" && existing.Title != s.Title)
                {
                    existing.Title = s.Title;
                    changed = true;
                }
            }
            return changed;
        }

        public static bool SetLaunchAtStartup(bool enabled, string? executablePath = null)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true))
                {
                    if (key == null) return false;
                    if (enabled)
                    {
                        string exe = executablePath ?? Environment.ProcessPath ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(exe)) return false;
                        key.SetValue(RunValueName, "\"" + exe + "\" --minimized");
                    }
                    else
                    {
                        key.DeleteValue(RunValueName, throwOnMissingValue: false);
                    }
                    return true;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("LocalStore", "Failed to update Windows startup key", ex);
                return false;
            }
        }

        public static bool GetLaunchAtStartup()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false))
                {
                    return key?.GetValue(RunValueName) is string s && !string.IsNullOrWhiteSpace(s);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("LocalStore", "Failed to read Windows startup key", ex);
                return false;
            }
        }

        private static T? ReadJsonFile<T>(string path) where T : class
        {
            try
            {
                if (!File.Exists(path)) return null;
                string json = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(json)) return null;
                return JsonSerializer.Deserialize<T>(json, JsonOptions);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("LocalStore", $"Failed to read JSON file {Path.GetFileName(path)}", ex);
                return null;
            }
        }

        private void WriteJsonAtomic<T>(string path, T value)
        {
            lock (_writeSync)
            {
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                string tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
                try
                {
                    string json = JsonSerializer.Serialize(value, JsonOptions);
                    File.WriteAllText(tempPath, json);
                    File.Move(tempPath, path, overwrite: true);
                }
                catch (Exception ex)
                {
                    AppLogger.Error("LocalStore", $"Atomic write failed for {Path.GetFileName(path)}", ex);
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                    throw;
                }
            }
        }
    }
}
