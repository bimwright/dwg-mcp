using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Bimwright.Dwg.Plugin.Reports.Model;

namespace Bimwright.Dwg.Plugin.Reports.Storage
{
    public sealed class ReportSaveResult
    {
        public string ReportId { get; set; }
        public bool Replaced { get; set; }
    }

    public sealed class ReportStore
    {
        private readonly string _directory;
        private readonly Action<string> _log;
        private readonly object _gate = new object();
        private readonly object _importGate = new object();
        private readonly Dictionary<string, SavedReport> _tasks = new Dictionary<string, SavedReport>(StringComparer.Ordinal);
        private readonly HashSet<string> _loggedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, CachedReport> _cache = new Dictionary<string, CachedReport>(StringComparer.OrdinalIgnoreCase);
        private long _cacheVersion;
        private int _parsedFiles;

        public static string DefaultDirectory => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Bimwright", "dwg-mcp", "reports");

        public ReportStore(string directory = null, Action<string> log = null)
        {
            _directory = Path.GetFullPath(directory ?? DefaultDirectory);
            _log = log;
        }

        public ReportSaveResult Save(AgentReport report)
        {
            if (report == null) throw new ArgumentNullException(nameof(report));
            if (string.IsNullOrEmpty(report.TaskId)) throw new ArgumentException("Task ID is required.", nameof(report));
            lock (_gate)
            {
                Directory.CreateDirectory(_directory);
                var now = DateTime.UtcNow;
                var key = ReportSource.TaskKey(report.TaskId, report.Source?.ClientSession);
                var replaced = _tasks.TryGetValue(key, out var saved);
                if (replaced && report.Changes == null && File.Exists(saved.Path))
                    report.Changes = LoadForTask(report.TaskId, report.Source?.ClientSession)?.Changes;
                if (!replaced)
                {
                    var id = Guid.NewGuid().ToString("N");
                    saved = new SavedReport { Id = id, CreatedUtc = ReportJson.FormatUtc(now),
                        Path = Path.Combine(_directory, now.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture) + "-" + id + ".json") };
                }
                report.ReportId = saved.Id;
                report.CreatedUtc = saved.CreatedUtc;
                report.UpdatedUtc = ReportJson.FormatUtc(now);
                Write(saved.Path, report);
                _cache.Remove(saved.Path);
                _cacheVersion++;
                _tasks[key] = saved;
                return new ReportSaveResult { ReportId = saved.Id, Replaced = replaced };
            }
        }

        /// <summary>Imported reports keep at most this many files; an import past it deletes the oldest (RC-SHR-04).</summary>
        public const int MaxImported = 200;

        /// <summary>Where imported reports are kept. The agent's report tools never read it (RC-SEC-05).</summary>
        public string ImportedDirectory => Path.Combine(_directory, "imported");

        /// <summary>
        /// Stores a report read from a .bwreport file (BW-REPORT-001 RC-SHR-04). The file is named by the import time;
        /// the report keeps its own creation time. A report imported again (same source report) replaces the earlier
        /// copy and keeps its ID.
        /// </summary>
        public ReportSaveResult SaveImported(AgentReport report)
        {
            if (report?.Share?.SourceReportId == null) throw new ArgumentException("An imported report needs its source.", nameof(report));
            var directory = ImportedDirectory;
            Directory.CreateDirectory(directory);
            // Separate from _gate so importing/pruning off the UI thread never blocks local Save() on AutoCAD's main thread (RC-PRF-03).
            lock (_importGate)
            {
                var matches = Files(directory).Select(f => (File: f, Report: ReadCached(f)))
                    .Where(r => r.Report?.Share != null
                        && string.Equals(r.Report.Share.SourceReportId, report.Share.SourceReportId, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(r.Report.Share.SourceProduct, report.Share.SourceProduct, StringComparison.Ordinal))
                    .ToList();
                var replaced = matches.Count > 0;
                var existingId = matches.Select(m => m.Report.ReportId)
                    .FirstOrDefault(id => id?.Length == 32 && Guid.TryParseExact(id, "N", out _));
                report.ReportId = existingId ?? Guid.NewGuid().ToString("N");
                // Always name by the current import time so a re-imported report stays in the newest 500 and newest 200 (RC-SHR-04).
                var path = Path.Combine(directory, DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture)
                    + "-" + report.ReportId + ".json");
                Write(path, report);
                InvalidateCache(path);
                foreach (var previous in matches)
                {
                    if (string.Equals(previous.File.FullName, path, StringComparison.OrdinalIgnoreCase)) continue;
                    TryDeleteWithRetry(previous.File.FullName, "previous imported report");
                    InvalidateCache(previous.File.FullName);
                }
                PruneImported(directory, path);
                return new ReportSaveResult { ReportId = report.ReportId, Replaced = replaced };
            }
        }

        /// <summary>The file of an imported report, for the agent prompt; null for a local or unknown report.</summary>
        public string ImportedPath(string reportId)
        {
            if (reportId?.Length != 32 || !Guid.TryParseExact(reportId, "N", out _)) return null;
            var directory = ImportedDirectory;
            try
            {
                if (!Directory.Exists(directory)) return null;
                var paths = Directory.GetFiles(directory, "*-" + reportId + ".json");
                if (paths.Length == 0) return null;
                return paths.OrderByDescending(Path.GetFileName, StringComparer.Ordinal).First();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
            {
                return null;
            }
        }

        /// <summary>True when a local report file has this 32-character report ID. Imported reports do not count (RC-SEC-05).</summary>
        public bool Exists(string reportId)
        {
            if (reportId?.Length != 32 || !Guid.TryParseExact(reportId, "N", out _)) return false;
            lock (_gate)
            {
                return Directory.Exists(_directory) && Directory.GetFiles(_directory, "*-" + reportId + ".json").Length > 0;
            }
        }

        private void PruneImported(string directory, string keep)
        {
            if (LogRetentionPolicy.KeepAll) return; // BIMWRIGHT_KEEP_ALL_LOGS keeps every report.
            foreach (var old in Files(directory)
                .Where(f => !string.Equals(f.FullName, keep, StringComparison.OrdinalIgnoreCase))
                .Skip(MaxImported - 1))
            {
                TryDeleteWithRetry(old.FullName, "old imported report");
                InvalidateCache(old.FullName);
            }
        }

        private void InvalidateCache(string path)
        {
            lock (_gate)
            {
                _cache.Remove(path);
                _cacheVersion++;
            }
        }

        private void TryDeleteWithRetry(string path, string label)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    if (File.Exists(path)) File.Delete(path);
                    return;
                }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < 5)
                {
                    Thread.Sleep(attempt * 10);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    _log?.Invoke("Cannot remove " + label + " " + path + ": " + ex.Message);
                    return;
                }
            }
        }

        private static void Write(string path, AgentReport report)
        {
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var bytes = new UTF8Encoding(false).GetBytes(ReportJson.Serialize(report));
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        if (File.Exists(path)) File.Replace(temp, path, null);
                        else File.Move(temp, path);
                        break;
                    }
                    catch (IOException) when (attempt < 5) { Thread.Sleep(attempt * 10); }
                    catch (UnauthorizedAccessException) when (attempt < 5) { Thread.Sleep(attempt * 10); }
                }
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }

        // Newest first: file names start with the UTC time they were written.
        private static IEnumerable<FileInfo> Files(string directory)
        {
            var info = new DirectoryInfo(directory);
            return info.Exists ? info.GetFiles("*.json").OrderByDescending(f => f.Name, StringComparer.Ordinal).ToArray() : new FileInfo[0];
        }

        public AgentReport LoadForTask(string taskId, string session = null)
        {
            lock (_gate)
            {
                // Only this store's process-lifetime map owns replacement; never match another process by task_id.
                if (!_tasks.TryGetValue(ReportSource.TaskKey(taskId, session), out var saved)) return null;
                string json;
                using (var stream = new FileStream(saved.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (!TryReadBoundedUtf8(stream, MaxReadBytes, out json))
                        throw new IOException("Prior report exceeds 8 MiB read cap: " + saved.Path);
                }
                if (!ReportJson.TryDeserialize(json, out var report, out var status)
                    || report.ReportId != saved.Id || report.TaskId != taskId || report.Source?.ClientSession != session)
                    throw new IOException("Cannot update prior report (" + status + "): " + saved.Path);
                return report;
            }
        }

        /// <summary>Report files larger than this are skipped without being read (same cap as <see cref="ReadById"/>).</summary>
        internal const long MaxReadBytes = 8L * 1024 * 1024;

        /// <summary>Files opened and parsed by <see cref="LoadNewest"/> since this store was created (RC-PRF-01 test counter).</summary>
        internal int ParsedFileCount => Volatile.Read(ref _parsedFiles);

        /// <summary>
        /// The newest reports, newest file first. A file whose write time and length are unchanged since the last
        /// call is not read again: its parsed report is reused (RC-PRF-01). File reads hold no lock (RC-PRF-03).
        /// </summary>
        public List<AgentReport> LoadNewest(int max = 500)
        {
            var reports = new List<AgentReport>();
            if (max <= 0) return reports;
            FileInfo[] files;
            try
            {
                if (!Directory.Exists(_directory)) { lock (_gate) { _cache.Clear(); _cacheVersion++; } return reports; }
                // Local and imported reports form one list; both kinds of file name start with a UTC time (RC-SHR-04).
                files = Files(_directory).Concat(Files(ImportedDirectory))
                    .OrderByDescending(f => f.Name, StringComparer.Ordinal)
                    .Take(Math.Min(max, 500)).ToArray();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
            {
                _log?.Invoke("Cannot list reports: " + _directory + ": " + ex.Message);
                return reports;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                seen.Add(file.FullName);
                var report = ReadCached(file);
                if (report != null) reports.Add(report);
            }
            lock (_gate)
            {
                foreach (var stale in _cache.Keys.Where(k => !seen.Contains(k)).ToList()) _cache.Remove(stale);
            }
            return reports;
        }

        // A file whose write time and length are unchanged is not read again (RC-PRF-01); no lock is held while reading.
        private AgentReport ReadCached(FileInfo file)
        {
            var path = file.FullName;
            try
            {
                file.Refresh();
                if (!file.Exists) return null;
                var stamp = new FileStamp(file.LastWriteTimeUtc, file.Length);
                CachedReport cached;
                long version;
                lock (_gate)
                {
                    _cache.TryGetValue(path, out cached);
                    version = _cacheVersion;
                }
                if (cached != null && cached.Stamp.Equals(stamp)) return cached.Report;
                AgentReport report = null;
                if (stamp.Length > MaxReadBytes) LogOnce(path, "Cannot load report (larger than 8 MiB): " + path);
                else
                {
                    string json = null;
                    var tooLarge = false;
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        if (stream.CanSeek && stream.Length > MaxReadBytes) tooLarge = true;
                        else
                        {
                            Interlocked.Increment(ref _parsedFiles);
                            if (!TryReadBoundedUtf8(stream, MaxReadBytes, out json)) tooLarge = true;
                        }
                    }
                    if (tooLarge) LogOnce(path, "Cannot load report (larger than 8 MiB): " + path);
                    else if (!ReportJson.TryDeserialize(json, out report, out var status))
                    {
                        report = null;
                        LogOnce(path, "Cannot load report (" + status + "): " + path);
                    }
                }
                // Only cache when no concurrent writer invalidated the cache or changed the file mid-read.
                file.Refresh();
                var stable = file.Exists && new FileStamp(file.LastWriteTimeUtc, file.Length).Equals(stamp);
                if (stable)
                {
                    lock (_gate)
                    {
                        if (_cacheVersion == version)
                            _cache[path] = new CachedReport { Stamp = stamp, Report = report };
                    }
                }
                return report;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
            {
                InvalidateCache(path);
                LogOnce(path, "Cannot load report: " + path + ": " + ex.Message);
                return null;
            }
        }

        public AgentReport ReadById(string reportId, out string revision)
        {
            revision = null;
            if (!Guid.TryParseExact(reportId, "N", out var id)) throw new ArgumentException("report_id must be a 32-character hexadecimal ID.");
            try
            {
                var matches = Directory.GetFiles(_directory, "*-" + id.ToString("N") + ".json");
                if (matches.Length == 0) return null;
                if (matches.Length != 1) throw new IOException("Ambiguous report ID.");
                using (var stream = new FileStream(matches[0], FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                {
                    if (stream.Length > 8 * 1024 * 1024) throw new IOException("Report exceeds the local read limit.");
                    using (var hash = SHA256.Create())
                        revision = Convert.ToBase64String(hash.ComputeHash(stream));
                    stream.Position = 0;
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        if (!ReportJson.TryDeserialize(reader.ReadToEnd(), out var report, out _) || report.ReportId != id.ToString("N"))
                            throw new IOException("Report JSON or identity is invalid.");
                        return report;
                    }
                }
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        public void Delete(string reportId)
        {
            if (reportId?.Length != 32 || !Guid.TryParseExact(reportId, "N", out var parsed)) return;
            var normalized = parsed.ToString("N");
            lock (_gate)
            {
                if (Directory.Exists(_directory))
                    foreach (var path in Directory.GetFiles(_directory, "*-" + normalized + ".json"))
                    {
                        File.Delete(path);
                        _cache.Remove(path);
                        _cacheVersion++;
                    }
                foreach (var key in _tasks.Where(kv => string.Equals(kv.Value.Id, normalized, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key).ToList())
                    _tasks.Remove(key);
            }
            lock (_importGate)
            {
                if (Directory.Exists(ImportedDirectory))
                    foreach (var path in Directory.GetFiles(ImportedDirectory, "*-" + normalized + ".json"))
                    {
                        File.Delete(path);
                        InvalidateCache(path);
                    }
            }
        }

        private static bool TryReadBoundedUtf8(FileStream stream, long maxBytes, out string text)
        {
            if (stream.CanSeek && stream.Length > maxBytes) { text = null; return false; }
            using (var buffer = new MemoryStream())
            {
                var chunk = new byte[16384];
                long total = 0;
                int read;
                while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
                {
                    total += read;
                    if (total > maxBytes) { text = null; return false; }
                    buffer.Write(chunk, 0, read);
                }
                buffer.Position = 0;
                using (var reader = new StreamReader(buffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                    text = reader.ReadToEnd();
                return true;
            }
        }

        private void LogOnce(string path, string message)
        {
            lock (_gate)
            {
                if (_loggedFiles.Add(path)) _log?.Invoke(message);
            }
        }

        private struct FileStamp : IEquatable<FileStamp>
        {
            public FileStamp(DateTime writeUtc, long length) { WriteUtc = writeUtc; Length = length; }
            public readonly DateTime WriteUtc;
            public readonly long Length;
            public bool Equals(FileStamp other) => WriteUtc == other.WriteUtc && Length == other.Length;
        }

        private sealed class CachedReport
        {
            public FileStamp Stamp;
            public AgentReport Report;
        }

        private sealed class SavedReport
        {
            public string Id;
            public string CreatedUtc;
            public string Path;
        }
    }
}
