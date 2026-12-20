using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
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
        public const string WindowsInstallCommand = "irm https://antigravity.google/cli/install.ps1 | iex";
        private static readonly TimeSpan MinCooldown = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);
        private DateTimeOffset _lastAttemptUtc = DateTimeOffset.MinValue;
        private readonly object _sync = new object();

        // Windowless Win32 Pseudo-Console (ConPTY) routes agy.exe and any child/grandchild
        // console requests into an in-memory kernel pipe so no terminal window can ever allocate.
        private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
        private const uint CREATE_NO_WINDOW = 0x08000000;
        private const uint STARTF_USESHOWWINDOW = 0x00000001;
        private const uint STARTF_USESTDHANDLES = 0x00000100;
        private const short SW_HIDE = 0;
        private const uint HANDLE_FLAG_INHERIT = 0x00000001;
        private const uint WAIT_OBJECT_0 = 0;
        private static readonly IntPtr PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = new IntPtr(0x00020016);

        [StructLayout(LayoutKind.Sequential)]
        private struct COORD
        {
            public short X;
            public short Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SECURITY_ATTRIBUTES
        {
            public int nLength;
            public IntPtr lpSecurityDescriptor;
            [MarshalAs(UnmanagedType.Bool)]
            public bool bInheritHandle;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public int cb;
            public string? lpReserved;
            public string? lpDesktop;
            public string? lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public uint dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFOEX
        {
            public STARTUPINFO StartupInfo;
            public IntPtr lpAttributeList;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public uint dwProcessId;
            public uint dwThreadId;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern int CreatePseudoConsole(COORD size, SafeFileHandle hInput, SafeFileHandle hOutput, uint dwFlags, out IntPtr phPC);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern void ClosePseudoConsole(IntPtr hPC);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr Attribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, ref SECURITY_ATTRIBUTES lpPipeAttributes, uint nSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetHandleInformation(SafeFileHandle hObject, uint dwMask, uint dwFlags);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateProcessW(
            string? lpApplicationName,
            StringBuilder lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string? lpCurrentDirectory,
            ref STARTUPINFO lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateProcessW(
            string? lpApplicationName,
            StringBuilder lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string? lpCurrentDirectory,
            ref STARTUPINFOEX lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        public string? FindAgyExecutable(string? pathOverride = null)
        {
            if (!string.IsNullOrWhiteSpace(pathOverride) && File.Exists(pathOverride))
            {
                return pathOverride;
            }

            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            string[] candidates = new[] { "agy.exe", "agy.cmd", "agy" };
            foreach (string dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = dir.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(trimmed)) continue;
                foreach (string name in candidates)
                {
                    try
                    {
                        string full = Path.Combine(trimmed, name);
                        if (File.Exists(full)) return full;
                    }
                    catch { }
                }
            }

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string[] knownDirs = new[]
            {
                Path.Combine(localAppData, "agy", "bin"),
                Path.Combine(localAppData, "antigravity", "bin"),
                Path.Combine(profile, ".local", "bin"),
                Path.Combine(profile, ".antigravity", "bin"),
                Path.Combine(profile, ".gemini", "antigravity", "bin")
            };

            foreach (string dir in knownDirs)
            {
                foreach (string name in candidates)
                {
                    try
                    {
                        string full = Path.Combine(dir, name);
                        if (File.Exists(full)) return full;
                    }
                    catch { }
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
                (int ExitCode, string StdOut, string StdErr, bool TimedOut) run;
                if (exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
                {
                    string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                    run = await Task.Run(() => RunHiddenConPty(cmdExe, $"cmd.exe /c \"\"{exe}\" usage --json\"", CommandTimeout, ct), ct).ConfigureAwait(false);
                }
                else
                {
                    run = await Task.Run(() => RunHiddenConPty(exe, $"\"{exe}\" usage --json", CommandTimeout, ct), ct).ConfigureAwait(false);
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

        private static (int ExitCode, string StdOut, string StdErr, bool TimedOut) RunHiddenConPty(
            string exePath, string commandLine, TimeSpan timeout, CancellationToken ct)
        {
            SafeFileHandle? ptyInRead = null, ptyInWrite = null, ptyOutRead = null, ptyOutWrite = null;
            SafeFileHandle? stdinRead = null, stdinWrite = null;
            SafeFileHandle? stdoutRead = null, stdoutWrite = null;
            SafeFileHandle? stderrRead = null, stderrWrite = null;
            IntPtr hPC = IntPtr.Zero;
            IntPtr attrList = IntPtr.Zero;
            bool attrInitialized = false;
            PROCESS_INFORMATION pi = default;
            Task? ptyDrain = null;

            try
            {
                var saNoInherit = new SECURITY_ATTRIBUTES
                {
                    nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                    bInheritHandle = false
                };

                if (!CreatePipe(out ptyInRead, out ptyInWrite, ref saNoInherit, 0) ||
                    !CreatePipe(out ptyOutRead, out ptyOutWrite, ref saNoInherit, 0))
                {
                    return RunHiddenFallback(exePath, commandLine, timeout, ct);
                }

                int hr = CreatePseudoConsole(new COORD { X = 120, Y = 30 }, ptyInRead, ptyOutWrite, 0, out hPC);
                if (hr != 0 || hPC == IntPtr.Zero)
                {
                    AppLogger.Warn("AgySync", $"CreatePseudoConsole unavailable (HR=0x{hr:X}); using fallback runner.");
                    return RunHiddenFallback(exePath, commandLine, timeout, ct);
                }

                // Close handles duplicated inside CreatePseudoConsole
                ptyInRead.Dispose(); ptyInRead = null;
                ptyOutWrite.Dispose(); ptyOutWrite = null;

                // Continuously drain ConPTY output so grandchildren writing to CONOUT$ never block
                var drainHandle = ptyOutRead;
                ptyOutRead = null;
                ptyDrain = Task.Run(() => DrainPipeDiscard(drainHandle));

                var saInherit = new SECURITY_ATTRIBUTES
                {
                    nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                    bInheritHandle = true
                };

                if (!CreatePipe(out stdinRead, out stdinWrite, ref saInherit, 0) ||
                    !CreatePipe(out stdoutRead, out stdoutWrite, ref saInherit, 0) ||
                    !CreatePipe(out stderrRead, out stderrWrite, ref saInherit, 0))
                {
                    throw new InvalidOperationException("Failed to create anonymous pipes for agy CLI.");
                }

                // Parent ends must not be inherited so EOF arrives promptly when child exits
                SetHandleInformation(stdinWrite, HANDLE_FLAG_INHERIT, 0);
                SetHandleInformation(stdoutRead, HANDLE_FLAG_INHERIT, 0);
                SetHandleInformation(stderrRead, HANDLE_FLAG_INHERIT, 0);

                IntPtr listSize = IntPtr.Zero;
                InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref listSize);
                attrList = Marshal.AllocHGlobal(listSize);
                if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref listSize))
                {
                    throw new InvalidOperationException($"InitializeProcThreadAttributeList failed with Win32 error {Marshal.GetLastWin32Error()}.");
                }
                attrInitialized = true;

                if (!UpdateProcThreadAttribute(attrList, 0, PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, hPC, new IntPtr(IntPtr.Size), IntPtr.Zero, IntPtr.Zero))
                {
                    throw new InvalidOperationException($"UpdateProcThreadAttribute failed with Win32 error {Marshal.GetLastWin32Error()}.");
                }

                var siEx = new STARTUPINFOEX
                {
                    StartupInfo = new STARTUPINFO
                    {
                        cb = Marshal.SizeOf<STARTUPINFOEX>(),
                        dwFlags = STARTF_USESHOWWINDOW | STARTF_USESTDHANDLES,
                        wShowWindow = SW_HIDE,
                        hStdInput = stdinRead.DangerousGetHandle(),
                        hStdOutput = stdoutWrite.DangerousGetHandle(),
                        hStdError = stderrWrite.DangerousGetHandle()
                    },
                    lpAttributeList = attrList
                };

                var cmdBuf = new StringBuilder(commandLine);
                string? workDir = Path.GetDirectoryName(exePath);
                bool started = CreateProcessW(
                    lpApplicationName: exePath,
                    lpCommandLine: cmdBuf,
                    lpProcessAttributes: IntPtr.Zero,
                    lpThreadAttributes: IntPtr.Zero,
                    bInheritHandles: true,
                    dwCreationFlags: EXTENDED_STARTUPINFO_PRESENT,
                    lpEnvironment: IntPtr.Zero,
                    lpCurrentDirectory: workDir,
                    lpStartupInfo: ref siEx,
                    lpProcessInformation: out pi);

                if (!started)
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new InvalidOperationException($"CreateProcessW failed with Win32 error {err}.");
                }

                // Close child ends in parent immediately
                stdinRead.Dispose(); stdinRead = null;
                stdinWrite.Dispose(); stdinWrite = null;
                stdoutWrite.Dispose(); stdoutWrite = null;
                stderrWrite.Dispose(); stderrWrite = null;

                var stdoutSb = new StringBuilder();
                var stderrSb = new StringBuilder();

                var readOut = Task.Run(() => ReadPipeToString(stdoutRead!, stdoutSb));
                var readErr = Task.Run(() => ReadPipeToString(stderrRead!, stderrSb));

                var sw = Stopwatch.StartNew();
                bool exited = false;
                while (sw.Elapsed < timeout)
                {
                    if (ct.IsCancellationRequested) break;
                    uint wait = WaitForSingleObject(pi.hProcess, 100);
                    if (wait == WAIT_OBJECT_0)
                    {
                        exited = true;
                        break;
                    }
                }

                if (!exited)
                {
                    try { TerminateProcess(pi.hProcess, 1); } catch { }
                    Task.WaitAll(new[] { readOut, readErr }, 1000);
                    return (-1, stdoutSb.ToString(), stderrSb.ToString(), true);
                }

                Task.WaitAll(new[] { readOut, readErr }, 2000);
                GetExitCodeProcess(pi.hProcess, out uint exitCode);

                ClosePseudoConsole(hPC);
                hPC = IntPtr.Zero;
                ptyInWrite?.Dispose();
                ptyInWrite = null;
                ptyDrain.Wait(1500);

                return ((int)exitCode, stdoutSb.ToString(), stderrSb.ToString(), false);
            }
            finally
            {
                if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
                if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
                if (attrInitialized) DeleteProcThreadAttributeList(attrList);
                if (attrList != IntPtr.Zero) Marshal.FreeHGlobal(attrList);
                if (hPC != IntPtr.Zero) ClosePseudoConsole(hPC);
                ptyInRead?.Dispose();
                ptyInWrite?.Dispose();
                ptyOutRead?.Dispose();
                ptyOutWrite?.Dispose();
                stdinRead?.Dispose();
                stdinWrite?.Dispose();
                stdoutRead?.Dispose();
                stdoutWrite?.Dispose();
                stderrRead?.Dispose();
                stderrWrite?.Dispose();
                if (ptyDrain != null && !ptyDrain.IsCompleted)
                {
                    try { ptyDrain.Wait(500); } catch { }
                }
            }
        }

        private static (int ExitCode, string StdOut, string StdErr, bool TimedOut) RunHiddenFallback(
            string exePath, string commandLine, TimeSpan timeout, CancellationToken ct)
        {
            var sa = new SECURITY_ATTRIBUTES
            {
                nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                bInheritHandle = true
            };

            SafeFileHandle? stdinRead = null, stdinWrite = null;
            SafeFileHandle? stdoutRead = null, stdoutWrite = null;
            SafeFileHandle? stderrRead = null, stderrWrite = null;
            PROCESS_INFORMATION pi = default;

            try
            {
                if (!CreatePipe(out stdinRead, out stdinWrite, ref sa, 0) ||
                    !CreatePipe(out stdoutRead, out stdoutWrite, ref sa, 0) ||
                    !CreatePipe(out stderrRead, out stderrWrite, ref sa, 0))
                {
                    throw new InvalidOperationException("Failed to create anonymous pipes for agy CLI.");
                }

                SetHandleInformation(stdinWrite, HANDLE_FLAG_INHERIT, 0);
                SetHandleInformation(stdoutRead, HANDLE_FLAG_INHERIT, 0);
                SetHandleInformation(stderrRead, HANDLE_FLAG_INHERIT, 0);

                var si = new STARTUPINFO
                {
                    cb = Marshal.SizeOf<STARTUPINFO>(),
                    dwFlags = STARTF_USESHOWWINDOW | STARTF_USESTDHANDLES,
                    wShowWindow = SW_HIDE,
                    hStdInput = stdinRead.DangerousGetHandle(),
                    hStdOutput = stdoutWrite.DangerousGetHandle(),
                    hStdError = stderrWrite.DangerousGetHandle()
                };

                var cmdBuf = new StringBuilder(commandLine);
                string? workDir = Path.GetDirectoryName(exePath);
                bool started = CreateProcessW(
                    lpApplicationName: exePath,
                    lpCommandLine: cmdBuf,
                    lpProcessAttributes: IntPtr.Zero,
                    lpThreadAttributes: IntPtr.Zero,
                    bInheritHandles: true,
                    dwCreationFlags: CREATE_NO_WINDOW,
                    lpEnvironment: IntPtr.Zero,
                    lpCurrentDirectory: workDir,
                    lpStartupInfo: ref si,
                    lpProcessInformation: out pi);

                if (!started)
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new InvalidOperationException($"CreateProcessW failed with Win32 error {err}.");
                }

                stdinRead.Dispose(); stdinRead = null;
                stdinWrite.Dispose(); stdinWrite = null;
                stdoutWrite.Dispose(); stdoutWrite = null;
                stderrWrite.Dispose(); stderrWrite = null;

                var stdoutSb = new StringBuilder();
                var stderrSb = new StringBuilder();

                var readOut = Task.Run(() => ReadPipeToString(stdoutRead!, stdoutSb));
                var readErr = Task.Run(() => ReadPipeToString(stderrRead!, stderrSb));

                var sw = Stopwatch.StartNew();
                bool exited = false;
                while (sw.Elapsed < timeout)
                {
                    if (ct.IsCancellationRequested) break;
                    uint wait = WaitForSingleObject(pi.hProcess, 100);
                    if (wait == WAIT_OBJECT_0)
                    {
                        exited = true;
                        break;
                    }
                }

                if (!exited)
                {
                    try { TerminateProcess(pi.hProcess, 1); } catch { }
                    Task.WaitAll(new[] { readOut, readErr }, 1000);
                    return (-1, stdoutSb.ToString(), stderrSb.ToString(), true);
                }

                Task.WaitAll(new[] { readOut, readErr }, 2000);
                GetExitCodeProcess(pi.hProcess, out uint exitCode);
                return ((int)exitCode, stdoutSb.ToString(), stderrSb.ToString(), false);
            }
            finally
            {
                if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
                if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
                stdinRead?.Dispose();
                stdinWrite?.Dispose();
                stdoutRead?.Dispose();
                stdoutWrite?.Dispose();
                stderrRead?.Dispose();
                stderrWrite?.Dispose();
            }
        }

        private static void DrainPipeDiscard(SafeFileHandle handle)
        {
            try
            {
                byte[] buffer = new byte[4096];
                using (var fs = new FileStream(handle, FileAccess.Read, 4096, isAsync: false))
                {
                    while (fs.Read(buffer, 0, buffer.Length) > 0) { }
                }
            }
            catch { }
        }

        private static void ReadPipeToString(SafeFileHandle handle, StringBuilder target)
        {
            try
            {
                using (var fs = new FileStream(handle, FileAccess.Read, 4096, isAsync: false))
                using (var sr = new StreamReader(fs, Encoding.UTF8))
                {
                    target.Append(sr.ReadToEnd());
                }
            }
            catch { }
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
                                if (!string.IsNullOrWhiteSpace(resetRaw) && DateTimeOffset.TryParse(resetRaw, out var parsedReset))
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
                    if (prop.ValueKind == JsonValueKind.String && double.TryParse(prop.GetString(), out double sd)) return sd;
                }
            }
            return double.NaN;
        }
    }
}
