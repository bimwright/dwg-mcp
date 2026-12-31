using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Bimwright.Dwg.Plugin
{
    /// <summary>Diagnostics are best effort and never perform disk IO on the AutoCAD/UI caller.</summary>
    public static class DiagnosticLog
    {
        private sealed class Entry { public string Component, Message, Year, Root; public TaskCompletionSource<bool> Flush; public bool Cleanup; }
        private sealed class Repeat { public Entry Entry; public int Count; public long Started; }
        private sealed class Maintenance
        {
            public string Root, Year, FailureReason;
            public List<Action> Pending;
            public int Attempt, Failed;
            public long Due;
        }
        private sealed class MaintenanceStamp
        {
            public DateTime? MaintenanceUtc;
            public bool KeepAll;
            public readonly Dictionary<string, DateTime> RoleNoticesUtc = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        }
        public const int QueueCapacity = 256;
        public const int RepeatCapacity = 64;
        public const int MaxMessageCharacters = 2048;
        private static readonly BlockingCollection<Entry> Queue = new BlockingCollection<Entry>(QueueCapacity);
        private static readonly Thread Worker;
        private static readonly int Pid = Process.GetCurrentProcess().Id;
        private static long _dropped;
        private static int _pendingMaintenance;
        private static string _maintenanceStatus = "state=not_started";
        public const int MaintenanceMaxAttempts = 3;
        public const int MaintenanceRetryDelayMilliseconds = 1000;
        /// <summary>Latest bounded worker progress; not a per-request completion handle.</summary>
        public static string MaintenanceStatus => Volatile.Read(ref _maintenanceStatus);
        /// <summary>Worker-scheduled roots. Flush first to consume already queued startup requests.</summary>
        public static int PendingMaintenance => Volatile.Read(ref _pendingMaintenance);
        internal static string LocalAppDataOverride { get; set; }
        internal static TimeSpan MaintenanceCooldown { get; set; } = TimeSpan.FromHours(6);
        internal static Func<DateTime> MaintenanceUtcNow { get; set; } = () => DateTime.UtcNow;
        private const string MaintenanceStampFileName = ".log-maintenance.stamp";
        private const string MaintenanceLockFileName = ".log-maintenance.lock";
        private const int MaxStoredRoleNotices = 16;
        public static long Dropped => Interlocked.Read(ref _dropped);
        public const long FileBytes = 10L * 1024 * 1024;
        private static readonly Encoding Utf8 = new UTF8Encoding(false);

        static DiagnosticLog()
        {
            Worker = new Thread(Run) { IsBackground = true, Name = "Bimwright.Dwg.Diagnostics" };
            Worker.Start();
        }

        public static void Write(string component, string message, string year = null)
        {
            try
            {
                var root = Path.GetFullPath(Path.Combine(LocalAppDataOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Bimwright", "dwg-mcp"));
                if (!Queue.TryAdd(new Entry { Component = Safe(component, 64), Message = Safe(message, MaxMessageCharacters), Year = Safe(year ?? "unknown", 16), Root = root }))
                    Interlocked.Increment(ref _dropped);
            }
            catch { Interlocked.Increment(ref _dropped); }
        }

        private static string Safe(string text, int limit)
        {
            // Bound caller allocations before regex/escaping; redact the retained prefix too.
            text = text ?? "";
            var truncated = text.Length > limit;
            if (truncated) text = text.Substring(0, limit);
            text = SanitizeText(text);
            if (truncated || text.Length > limit)
                text = text.Substring(0, Math.Min(text.Length, limit - 12)) + " [truncated]";
            return text;
        }

        private static string SanitizeText(string text)
        {
            try
            {
                return ErrorSanitizer.Sanitize(SecretMasker.Mask(text)).Replace("\r", "\\r").Replace("\n", "\\n");
            }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
            {
                return "[REDACTED: diagnostic message timed out during redaction]";
            }
        }

        /// <summary>Drain queued writes; future maintenance retries may still be pending.</summary>
        public static bool Flush(int milliseconds = 1000)
        {
            var signal = new TaskCompletionSource<bool>();
            if (!Queue.TryAdd(new Entry { Flush = signal })) return false;
            return signal.Task.Wait(milliseconds);
        }

        public static void MaintainLegacyLogs(string year = null)
        {
            try
            {
                var root = Path.GetFullPath(Path.Combine(LocalAppDataOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Bimwright", "dwg-mcp"));
                if (!Queue.TryAdd(new Entry { Cleanup = true, Root = root, Year = NormalizeRole(year) })) Interlocked.Increment(ref _dropped);
            }
            catch { Interlocked.Increment(ref _dropped); }
        }

        private static string NormalizeRole(string year)
        {
            if (string.IsNullOrWhiteSpace(year)) return "unknown";
            var trimmed = year.Trim();
            if (trimmed.Length > 32) trimmed = trimmed.Substring(0, 32);
            foreach (var c in trimmed)
                if (!(char.IsLetterOrDigit(c) && c <= 127) && c != '-' && c != '_')
                    return "unknown";
            return trimmed;
        }

        private static void Run()
        {
            var repeats = new Dictionary<string, Repeat>();
            var maintenance = new Dictionary<string, Maintenance>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                RunDueMaintenance(maintenance);
                var wait = 1000;
                foreach (var work in maintenance.Values)
                    wait = Math.Min(wait, (int)Math.Max(0, Math.Ceiling((work.Due - Stopwatch.GetTimestamp()) * 1000d / Stopwatch.Frequency)));
                Entry entry;
                Queue.TryTake(out entry, wait);
                if (entry?.Cleanup == true)
                {
                    // Coalesce repeated startup requests without resetting an active retry budget.
                    if (!maintenance.ContainsKey(entry.Root))
                    {
                        if (maintenance.Count >= RepeatCapacity)
                        { Interlocked.Increment(ref _dropped); Volatile.Write(ref _maintenanceStatus, "state=refused reason=maintenance_queue_full"); }
                        else
                        {
                            var role = string.IsNullOrEmpty(entry.Year) ? "unknown" : entry.Year;
                            maintenance.Add(entry.Root, new Maintenance { Root = entry.Root, Year = role, Pending = CleanupOperations(entry.Root, role), Due = Stopwatch.GetTimestamp() });
                            Interlocked.Increment(ref _pendingMaintenance);
                        }
                    }
                    continue;
                }
                if (entry?.Flush != null)
                {
                    foreach (var repeat in repeats.Values) Summary(repeat);
                    repeats.Clear();
                    entry.Flush.TrySetResult(true);
                    continue;
                }
                var now = Stopwatch.GetTimestamp();
                foreach (var key in new List<string>(repeats.Keys))
                    if ((now - repeats[key].Started) / (double)Stopwatch.Frequency >= 30)
                    { Summary(repeats[key]); repeats.Remove(key); }
                if (entry == null) continue;
                var keyName = entry.Root + "|" + entry.Component + "|" + entry.Year + "|" + entry.Message;
                Repeat existing;
                if (repeats.TryGetValue(keyName, out existing)) { if (existing.Count < int.MaxValue) existing.Count++; continue; }
                if (repeats.Count >= RepeatCapacity) { var first = new List<string>(repeats.Keys)[0]; Summary(repeats[first]); repeats.Remove(first); }
                repeats[keyName] = new Repeat { Entry = entry, Started = now };
                Append(entry, entry.Message);
            }
        }

        private static void Summary(Repeat repeat)
        {
            if (repeat.Count > 0)
                Append(repeat.Entry, Safe(repeat.Entry.Message, MaxMessageCharacters - 32) + " [repeated=" + repeat.Count + "]");
        }

        private static bool Append(Entry entry, string message, bool throwOnError = false)
        {
            try
            {
                // Legacy tails and repeat summaries use this path too.
                message = Safe(message, MaxMessageCharacters);
                var root = entry.Root;
                BoundedLogFile.RefuseLink(Path.Combine(root, "dwg-mcp.log"));
                Directory.CreateDirectory(root);
                var path = Path.Combine(root, "dwg-mcp.log");
                var text = DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture) + " pid=" + Pid + " autocad=" + entry.Year + " [" + entry.Component + "] " + message + "\n";
                var bytes = Utf8.GetBytes(text);
                BoundedLogFile.WithLock(path, () =>
                {
                    BoundedLogFile.RefuseLink(path);
                    var backup = path + ".1";
                    BoundedLogFile.RefuseLink(backup);
                    BoundedLogFile.CompactDiagnostics(path, FileBytes);
                    BoundedLogFile.CompactDiagnostics(backup, FileBytes);
                    if (File.Exists(path) && new FileInfo(path).Length + bytes.Length > FileBytes)
                    {
                        // Keep-all archives with a timestamp instead of replacing the single backup.
                        if (LogRetentionPolicy.KeepAll) BoundedLogFile.Rotate(path, DateTime.UtcNow);
                        else
                        {
                            if (File.Exists(backup)) File.Delete(backup);
                            File.Move(path, backup);
                        }
                    }
                    using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read)) stream.Write(bytes, 0, bytes.Length);
                    return true;
                }, 250);
                return true;
            }
            catch
            {
                if (throwOnError) throw;
                Interlocked.Increment(ref _dropped); // No recursive log/fallback file.
                return false;
            }
        }

        private static void RunDueMaintenance(Dictionary<string, Maintenance> maintenance)
        {
            Maintenance work = null;
            foreach (var candidate in maintenance.Values)
                if (candidate.Due <= Stopwatch.GetTimestamp() && (work == null || candidate.Due < work.Due)) work = candidate;
            if (work == null) return;
            // Single-flight cross-process gate: short-lived server spawns never pile up on log mutexes.
            // Attempt 1 is non-blocking (another process is already maintaining); retries wait briefly.
            var lockPath = Path.Combine(work.Root, MaintenanceLockFileName);
            using (var gate = new Mutex(false, BoundedLogFile.MutexName(lockPath)))
            {
                var acquired = false;
                try
                {
                    try { acquired = gate.WaitOne(work.Attempt == 0 ? 0 : 250); }
                    catch (AbandonedMutexException) { acquired = true; }
                    if (!acquired && work.Attempt == 0)
                    {
                        work.Pending.Clear();
                        SetMaintenanceStatus(work, "skipped", "in_progress");
                        maintenance.Remove(work.Root);
                        Interlocked.Decrement(ref _pendingMaintenance);
                        return;
                    }
                    RunDueMaintenanceLocked(maintenance, work);
                }
                finally { if (acquired) gate.ReleaseMutex(); }
            }
        }

        private static void RunDueMaintenanceLocked(Dictionary<string, Maintenance> maintenance, Maintenance work)
        {
            var nowUtc = MaintenanceUtcNow();
            var keepAll = LogRetentionPolicy.KeepAll;
            var stampPath = Path.Combine(work.Root, MaintenanceStampFileName);
            var logPath = Path.Combine(work.Root, "dwg-mcp.log");
            MaintenanceStamp stamp = null;
            var stampDirty = false;

            if (work.Attempt == 0)
            {
                stamp = ReadMaintenanceStamp(stampPath);
                if (keepAll)
                {
                    var noticeDue = !File.Exists(logPath)
                        || !stamp.RoleNoticesUtc.TryGetValue(work.Year, out var lastNotice)
                        || nowUtc < lastNotice
                        || (nowUtc - lastNotice) >= MaintenanceCooldown;
                    if (noticeDue
                        && Append(new Entry { Component = "LogRetention", Year = work.Year, Root = work.Root },
                            LogRetentionPolicy.EnvironmentVariable + " is on: automatic deletion of logs, journals and reports is skipped."))
                    {
                        stamp.RoleNoticesUtc[work.Year] = nowUtc;
                        stampDirty = true;
                    }
                }
                // Time-bounded cross-process cooldown; turning KeepAll off invalidates it immediately.
                var cooldownActive = stamp.MaintenanceUtc.HasValue
                    && nowUtc >= stamp.MaintenanceUtc.Value
                    && (nowUtc - stamp.MaintenanceUtc.Value) < MaintenanceCooldown
                    && !(stamp.KeepAll && !keepAll);
                if (cooldownActive)
                {
                    if (stampDirty) TryWriteMaintenanceStamp(stampPath, stamp);
                    work.Pending.Clear();
                    SetMaintenanceStatus(work, "skipped", "cooldown");
                    maintenance.Remove(work.Root);
                    Interlocked.Decrement(ref _pendingMaintenance);
                    return;
                }
            }

            work.Attempt++;
            SetMaintenanceStatus(work, "running", "none");
            var retry = new List<Action>();
            var retryReason = "none";
            foreach (var operation in work.Pending)
            {
                try { operation(); }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref _dropped);
                    var reason = MaintenanceFailureReason(ex);
                    if (IsTransientMaintenanceFailure(ex) && work.Attempt < MaintenanceMaxAttempts)
                    { retry.Add(operation); retryReason = reason; }
                    else { work.Failed++; work.FailureReason = work.FailureReason ?? reason; }
                }
            }
            work.Pending = retry;
            if (retry.Count == 0 && work.Failed == 0)
            {
                stamp = stamp ?? ReadMaintenanceStamp(stampPath);
                stamp.MaintenanceUtc = nowUtc;
                stamp.KeepAll = keepAll;
                stampDirty = true;
            }
            if (stampDirty) TryWriteMaintenanceStamp(stampPath, stamp);
            if (retry.Count > 0)
            {
                work.Due = Stopwatch.GetTimestamp() + Stopwatch.Frequency * MaintenanceRetryDelayMilliseconds / 1000;
                SetMaintenanceStatus(work, "retry_pending", retryReason);
            }
            else
            {
                SetMaintenanceStatus(work, work.Failed == 0 ? "completed" : "failed", work.FailureReason ?? "none");
                maintenance.Remove(work.Root);
                Interlocked.Decrement(ref _pendingMaintenance);
            }
        }

        private static MaintenanceStamp ReadMaintenanceStamp(string path)
        {
            var stamp = new MaintenanceStamp();
            try
            {
                BoundedLogFile.RefuseLink(path);
                if (!File.Exists(path)) return stamp;
                foreach (var rawLine in File.ReadAllLines(path, Utf8))
                {
                    var eq = rawLine.IndexOf('=');
                    if (eq <= 0) continue;
                    var key = rawLine.Substring(0, eq).Trim();
                    var val = rawLine.Substring(eq + 1).Trim();
                    if (key == "maintenance_utc" && DateTime.TryParse(val, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.RoundtripKind, out var maintUtc))
                        stamp.MaintenanceUtc = maintUtc.ToUniversalTime();
                    else if (key == "keep_all")
                        stamp.KeepAll = val == "1";
                    else if (key.StartsWith("notice.", StringComparison.Ordinal) && stamp.RoleNoticesUtc.Count < MaxStoredRoleNotices
                        && DateTime.TryParse(val, System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.RoundtripKind, out var noticeUtc))
                    {
                        var role = NormalizeRole(key.Substring(7));
                        stamp.RoleNoticesUtc[role] = noticeUtc.ToUniversalTime();
                    }
                }
            }
            catch { /* A corrupt or unreadable stamp simply triggers a normal maintenance pass. */ }
            return stamp;
        }

        private static void TryWriteMaintenanceStamp(string path, MaintenanceStamp stamp)
        {
            string temporary = null;
            try
            {
                BoundedLogFile.RefuseLink(path);
                var directory = Path.GetDirectoryName(path);
                Directory.CreateDirectory(directory);
                var sb = new StringBuilder();
                if (stamp.MaintenanceUtc.HasValue)
                    sb.Append("maintenance_utc=").Append(stamp.MaintenanceUtc.Value.ToUniversalTime().ToString("o", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
                sb.Append("keep_all=").Append(stamp.KeepAll ? "1" : "0").Append('\n');
                var count = 0;
                foreach (var pair in stamp.RoleNoticesUtc)
                {
                    if (count++ >= MaxStoredRoleNotices) break;
                    sb.Append("notice.").Append(NormalizeRole(pair.Key)).Append('=')
                        .Append(pair.Value.ToUniversalTime().ToString("o", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
                }
                temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
                File.WriteAllText(temporary, sb.ToString(), Utf8);
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            catch { /* Best-effort cooldown metadata must never fail startup or drop logs. */ }
            finally { if (temporary != null && File.Exists(temporary)) { try { File.Delete(temporary); } catch { } } }
        }

        internal static bool IsTransientMaintenanceFailure(Exception error)
            => error is TimeoutException || error is IOException
                && (error.HResult == unchecked((int)0x80070020)
                    || error.HResult == unchecked((int)0x80070021)
                    || error.HResult == unchecked((int)0x80070497)
                    || error.HResult == unchecked((int)0x80070498));

        private static string MaintenanceFailureReason(Exception error)
        {
            if (error is TimeoutException) return "mutex_timeout";
            if (error is IOException && error.HResult == unchecked((int)0x80070020)) return "sharing_violation";
            if (error is IOException && error.HResult == unchecked((int)0x80070021)) return "lock_violation";
            if (error is UnauthorizedAccessException || error is System.Security.SecurityException) return "access_denied";
            if (error is IOException && (error.Message == "Log maintenance refuses linked files." || error.Message == "Log maintenance refuses linked directories.")) return "unsafe_link";
            return error is IOException ? "io_error" : "non_transient_error";
        }

        private static void SetMaintenanceStatus(Maintenance work, string state, string reason)
        {
            var status = "state=" + state + " attempt=" + work.Attempt + "/" + MaintenanceMaxAttempts
                + " pending=" + work.Pending.Count + " failed=" + work.Failed + " reason=" + reason
                + " blocked_reason=" + (work.FailureReason ?? "none");
            Volatile.Write(ref _maintenanceStatus, status);
            if (state == "retry_pending" || state == "failed" || state == "completed" && work.Attempt > 1)
                Append(new Entry { Root = work.Root, Component = "LogMaintenance", Year = work.Year }, status);
        }

        private static List<Action> CleanupOperations(string current, string year)
        {
            var operations = new List<Action>();
            var local = Path.GetDirectoryName(Path.GetDirectoryName(current));
            var roots = new[] { current, Path.Combine(local, "Bimwright", "Dwg") };
            // Also bound the active diagnostics pair when no new messages arrive.
            var diagnostics = Path.Combine(current, "dwg-mcp.log");
            operations.Add(() =>
            {
                BoundedLogFile.WithLock(diagnostics, () =>
                {
                    BoundedLogFile.CompactDiagnosticsIfOversized(diagnostics, FileBytes);
                    BoundedLogFile.CompactDiagnosticsIfOversized(diagnostics + ".1", FileBytes);
                    return true;
                }, 250);
            });
            foreach (var root in roots)
                foreach (var name in new[] { "debug.log" })
                {
                    var old = Path.Combine(root, name);
                    var compacted = false;
                    operations.Add(() =>
                    {
                        if (LogRetentionPolicy.KeepAll) return;
                        if (!File.Exists(old)) return;
                        BoundedLogFile.WithLock(old, () =>
                        {
                            if (!compacted) compacted = BoundedLogFile.CompactDiagnosticsIfOversized(old, 64 * 1024);
                            if (!compacted) return true;
                            var tail = string.Join(" | ", BoundedLogFile.ReadTail(old, 8));
                            var entry = new Entry { Component = "LegacyDiagnostics", Year = year, Root = current };
                            Append(entry, "Retained tail from " + Path.GetFileName(old) + ": " + SecretMasker.Mask(tail), throwOnError: true);
                            // Preserve the bounded original tail as recovery data; do not delete an active legacy writer's file.
                            return true;
                        }, 250);
                    });
                }
            foreach (var root in roots)
            {
                foreach (var group in new[] { "dwg-mcp-calls", "journal" })
                    operations.Add(() => BoundedLogFile.MaintainGroupChanged(root, group));
            }
            return operations;
        }
    }
}
