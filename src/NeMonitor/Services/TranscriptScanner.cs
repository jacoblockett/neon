using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using NeMonitor.Models;

namespace NeMonitor.Services
{
    public sealed class ScanResult
    {
        public List<TokenEvent> Events { get; set; } = new List<TokenEvent>();
        public List<SessionSummary> Sessions { get; set; } = new List<SessionSummary>();
        public int FilesScanned { get; set; }
        public int FilesReusedFromCache { get; set; }
        public bool RootExists { get; set; }
        public string? ErrorMessage { get; set; }
    }

    public sealed class TranscriptScanner : IDisposable
    {
        private sealed class CachedTranscript
        {
            public long Length { get; set; }
            public DateTime LastWriteUtc { get; set; }
            public List<TokenEvent> Events { get; set; } = new List<TokenEvent>();
            public SessionSummary? Summary { get; set; }
        }

        private static readonly Regex StripTagBlocksRegex = new Regex(
            @"<(ADDITIONAL_METADATA|USER_SETTINGS_CHANGE|SYSTEM_MESSAGE)>[\s\S]*?</\1>",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex ExtractUserRequestRegex = new Regex(
            @"<USER_REQUEST>([\s\S]*?)</USER_REQUEST>",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex CollapseWhitespaceRegex = new Regex(
            @"\s+",
            RegexOptions.Compiled);

        private readonly Dictionary<string, CachedTranscript> _cache = new Dictionary<string, CachedTranscript>(StringComparer.OrdinalIgnoreCase);
        private readonly object _sync = new object();
        private FileSystemWatcher? _watcher;
        private Timer? _debounceTimer;
        private Action? _onChanged;
        private bool _disposed;

        public ScanResult Scan(string brainRoot)
        {
            var result = new ScanResult();
            if (string.IsNullOrWhiteSpace(brainRoot) || !Directory.Exists(brainRoot))
            {
                result.RootExists = false;
                return result;
            }

            result.RootExists = true;
            var livePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            IEnumerable<string> sessionDirs;
            try
            {
                sessionDirs = Directory.EnumerateDirectories(brainRoot);
            }
            catch (Exception ex)
            {
                result.ErrorMessage = ex.Message;
                return result;
            }

            foreach (string sessionDir in sessionDirs)
            {
                string logPath = Path.Combine(sessionDir, ".system_generated", "logs", "transcript.jsonl");
                if (!File.Exists(logPath))
                {
                    continue;
                }

                livePaths.Add(logPath);
                string sessionId = Path.GetFileName(sessionDir);

                FileInfo fi;
                try
                {
                    fi = new FileInfo(logPath);
                }
                catch
                {
                    continue;
                }

                CachedTranscript? cached;
                lock (_sync)
                {
                    if (_cache.TryGetValue(logPath, out cached) &&
                        cached.Length == fi.Length &&
                        cached.LastWriteUtc == fi.LastWriteTimeUtc)
                    {
                        result.FilesReusedFromCache++;
                    }
                    else
                    {
                        cached = null;
                    }
                }

                if (cached == null)
                {
                    cached = ParseTranscriptFile(logPath, sessionId, fi.Length, fi.LastWriteTimeUtc);
                    result.FilesScanned++;
                    lock (_sync)
                    {
                        _cache[logPath] = cached;
                    }
                }

                result.Events.AddRange(cached.Events);
                if (cached.Summary != null)
                {
                    result.Sessions.Add(cached.Summary);
                }
            }

            lock (_sync)
            {
                var stale = _cache.Keys.Where(k => !livePaths.Contains(k)).ToList();
                foreach (string key in stale)
                {
                    _cache.Remove(key);
                }
            }

            result.Sessions.Sort((a, b) => b.LastActivityUtc.CompareTo(a.LastActivityUtc));
            return result;
        }

        public void StartWatching(string brainRoot, Action onChanged)
        {
            StopWatching();
            _onChanged = onChanged;
            if (string.IsNullOrWhiteSpace(brainRoot) || !Directory.Exists(brainRoot))
            {
                return;
            }

            try
            {
                _watcher = new FileSystemWatcher(brainRoot, "transcript.jsonl")
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime
                };
                _watcher.Changed += HandleWatcherEvent;
                _watcher.Created += HandleWatcherEvent;
                _watcher.Deleted += HandleWatcherEvent;
                _watcher.Renamed += HandleWatcherEvent;
                _watcher.EnableRaisingEvents = true;
            }
            catch
            {
                StopWatching();
            }
        }

        public void StopWatching()
        {
            lock (_sync)
            {
                if (_watcher != null)
                {
                    try
                    {
                        _watcher.EnableRaisingEvents = false;
                        _watcher.Changed -= HandleWatcherEvent;
                        _watcher.Created -= HandleWatcherEvent;
                        _watcher.Deleted -= HandleWatcherEvent;
                        _watcher.Renamed -= HandleWatcherEvent;
                        _watcher.Dispose();
                    }
                    catch { }
                    _watcher = null;
                }
                if (_debounceTimer != null)
                {
                    try { _debounceTimer.Dispose(); } catch { }
                    _debounceTimer = null;
                }
            }
        }

        private void HandleWatcherEvent(object sender, FileSystemEventArgs e)
        {
            if (_disposed) return;
            lock (_sync)
            {
                if (_disposed) return;
                if (_debounceTimer == null)
                {
                    _debounceTimer = new Timer(_ =>
                    {
                        Action? callback;
                        lock (_sync)
                        {
                            if (_disposed) return;
                            callback = _onChanged;
                        }
                        try
                        {
                            callback?.Invoke();
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Warn("TranscriptScanner", "Watcher callback failed", ex);
                        }
                    }, null, 800, Timeout.Infinite);
                }
                else
                {
                    _debounceTimer.Change(800, Timeout.Infinite);
                }
            }
        }

        private static CachedTranscript ParseTranscriptFile(string path, string sessionId, long length, DateTime lastWriteUtc)
        {
            var cached = new CachedTranscript
            {
                Length = length,
                LastWriteUtc = lastWriteUtc
            };

            string title = "Untitled session";
            bool gotTitle = false;
            DateTimeOffset firstTs = default;
            DateTimeOffset lastTs = default;
            long inputSum = 0;
            long cacheSum = 0;
            long outputSum = 0;
            var modelCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                {
                    string? line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        string trimmed = line.TrimStart();
                        if (trimmed.Length == 0 || trimmed[0] != '{') continue;

                        try
                        {
                            using (var doc = JsonDocument.Parse(trimmed))
                            {
                                var root = doc.RootElement;
                                if (root.ValueKind != JsonValueKind.Object) continue;

                                DateTimeOffset ts = default;
                                if (root.TryGetProperty("created_at", out var tsProp) && tsProp.ValueKind == JsonValueKind.String)
                                {
                                    if (DateTimeOffset.TryParse(tsProp.GetString(), out var parsedTs))
                                    {
                                        ts = parsedTs.ToUniversalTime();
                                        if (firstTs == default || ts < firstTs) firstTs = ts;
                                        if (ts > lastTs) lastTs = ts;
                                    }
                                }

                                string? type = root.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String
                                    ? typeProp.GetString()
                                    : null;

                                if (!gotTitle && string.Equals(type, "USER_INPUT", StringComparison.OrdinalIgnoreCase))
                                {
                                    if (root.TryGetProperty("content", out var contentProp) && contentProp.ValueKind == JsonValueKind.String)
                                    {
                                        string extracted = ExtractSessionTitle(contentProp.GetString() ?? string.Empty);
                                        if (!string.IsNullOrWhiteSpace(extracted))
                                        {
                                            title = extracted;
                                            gotTitle = true;
                                        }
                                    }
                                }

                                long inTok = ReadLong(root, "input_tokens", "inputTokens", "prompt_token_count");
                                long cacheTok = ReadLong(root, "cache_read_tokens", "cacheReadTokens", "cached_content_token_count");
                                long outTok = ReadLong(root, "output_tokens", "outputTokens", "candidates_token_count");

                                if (inTok > 0 || cacheTok > 0 || outTok > 0)
                                {
                                    string model = "unknown";
                                    if (root.TryGetProperty("model", out var modelProp) && modelProp.ValueKind == JsonValueKind.String)
                                    {
                                        string? m = modelProp.GetString();
                                        if (!string.IsNullOrWhiteSpace(m)) model = m!;
                                    }

                                    int stepIdx = (int)ReadLong(root, "step_index", "stepIndex");
                                    if (ts == default) ts = new DateTimeOffset(lastWriteUtc, TimeSpan.Zero);

                                    cached.Events.Add(new TokenEvent
                                    {
                                        SessionId = sessionId,
                                        StepIndex = stepIdx,
                                        TimestampUtc = ts,
                                        Model = model,
                                        InputTokens = Math.Max(0, inTok),
                                        CacheReadTokens = Math.Max(0, cacheTok),
                                        OutputTokens = Math.Max(0, outTok)
                                    });

                                    inputSum += Math.Max(0, inTok);
                                    cacheSum += Math.Max(0, cacheTok);
                                    outputSum += Math.Max(0, outTok);
                                    modelCounts[model] = modelCounts.TryGetValue(model, out int c) ? c + 1 : 1;
                                }
                            }
                        }
                        catch
                        {
                            // Skip truncated or malformed JSON lines safely
                        }
                    }
                }
            }
            catch
            {
                // File may be temporarily inaccessible; skip safely
            }

            if (cached.Events.Count > 0)
            {
                string primaryModel = modelCounts.OrderByDescending(kv => kv.Value).Select(kv => kv.Key).FirstOrDefault() ?? "unknown";
                cached.Summary = new SessionSummary
                {
                    SessionId = sessionId,
                    Title = title,
                    FirstActivityUtc = firstTs == default ? new DateTimeOffset(lastWriteUtc, TimeSpan.Zero) : firstTs,
                    LastActivityUtc = lastTs == default ? new DateTimeOffset(lastWriteUtc, TimeSpan.Zero) : lastTs,
                    RequestCount = cached.Events.Count,
                    InputTokens = inputSum,
                    CacheReadTokens = cacheSum,
                    OutputTokens = outputSum,
                    PrimaryModel = primaryModel
                };
            }

            return cached;
        }

        private static long ReadLong(JsonElement root, params string[] names)
        {
            foreach (string name in names)
            {
                if (root.TryGetProperty(name, out var prop))
                {
                    if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out long v))
                    {
                        return v;
                    }
                    if (prop.ValueKind == JsonValueKind.String && long.TryParse(prop.GetString(), out long sv))
                    {
                        return sv;
                    }
                }
            }
            return 0;
        }

        public static string ExtractSessionTitle(string rawContent)
        {
            if (string.IsNullOrWhiteSpace(rawContent)) return string.Empty;

            string text = rawContent;
            var match = ExtractUserRequestRegex.Match(text);
            if (match.Success)
            {
                text = match.Groups[1].Value;
            }
            else
            {
                text = StripTagBlocksRegex.Replace(text, " ");
            }

            text = text.Replace("\r", " ").Replace("\n", " ").Trim();
            text = CollapseWhitespaceRegex.Replace(text, " ");
            if (text.Length > 72)
            {
                text = text.Substring(0, 69).TrimEnd() + "...";
            }
            return text;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            StopWatching();
        }
    }
}
