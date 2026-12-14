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
        private readonly Dictionary<string, SavedReport> _tasks = new Dictionary<string, SavedReport>(StringComparer.Ordinal);
        private readonly HashSet<string> _loggedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, CachedReport> _cache = new Dictionary<string, CachedReport>(StringComparer.OrdinalIgnoreCase);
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
                var temp = saved.Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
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
                            if (File.Exists(saved.Path)) File.Replace(temp, saved.Path, null);
                            else File.Move(temp, saved.Path);
                            break;
                        }
                        catch (IOException) when (attempt < 5)
                        {
                            Thread.Sleep(attempt * 10);
                        }
                        catch (UnauthorizedAccessException) when (attempt < 5)
                        {
                            Thread.Sleep(attempt * 10);
                        }
                    }
                    _cache.Remove(saved.Path);
                    _tasks[key] = saved;
                }
                finally
                {
                    if (File.Exists(temp)) File.Delete(temp);
                }
                return new ReportSaveResult { ReportId = saved.Id, Replaced = replaced };
            }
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
                var directory = new DirectoryInfo(_directory);
                if (!directory.Exists) { lock (_gate) _cache.Clear(); return reports; }
                files = directory.GetFiles("*.json")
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
                var path = file.FullName;
                seen.Add(path);
                try
                {
                    file.Refresh();
                    if (!file.Exists) continue;
                    var stamp = new FileStamp(file.LastWriteTimeUtc, file.Length);
                    CachedReport cached;
                    lock (_gate) _cache.TryGetValue(path, out cached);
                    if (cached != null && cached.Stamp.Equals(stamp))
                    {
                        if (cached.Report != null) reports.Add(cached.Report);
                        continue;
                    }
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
                    // A file that failed to parse is remembered too, so it is not read again until it changes.
                    lock (_gate) _cache[path] = new CachedReport { Stamp = stamp, Report = report };
                    if (report != null) reports.Add(report);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
                {
                    lock (_gate) _cache.Remove(path);
                    LogOnce(path, "Cannot load report: " + path + ": " + ex.Message);
                }
            }
            lock (_gate)
            {
                foreach (var stale in _cache.Keys.Where(k => !seen.Contains(k)).ToList()) _cache.Remove(stale);
            }
            return reports;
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
            if (!Guid.TryParseExact(reportId, "N", out var ignored)) return;
            lock (_gate)
            {
                if (!Directory.Exists(_directory)) return;
                foreach (var path in Directory.GetFiles(_directory, "*-" + reportId + ".json")) File.Delete(path);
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
