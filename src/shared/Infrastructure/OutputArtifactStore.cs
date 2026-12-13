using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace Bimwright.Dwg.Plugin
{
    /// <summary>Complete output, separate from opt-in call logs. Only owned files are pruned.</summary>
    public static class OutputArtifactStore
    {
        public const long MaxFileBytes = 128L * 1024 * 1024;
        public const long MaxGroupBytes = 256L * 1024 * 1024;
        public const int MaxFiles = 64;
        public const int RetentionDays = 7;
        /// <summary>
        /// FC-RSP-02/03: the file and byte caps never evict a file younger than this. Below this age the caps are soft:
        /// the folder grows rather than lose the only full copy of an output. Age retention still removes files after
        /// <see cref="RetentionDays"/>.
        /// </summary>
        public const int MinRetentionHours = 36;
        // The lock covers retention and the rename only. A writer waits as long as a log writer does; startup
        // maintenance gives up sooner, because every writer prunes anyway.
        internal const int WriteLockWaitMilliseconds = 2000, MaintenanceLockWaitMilliseconds = 250;
        private const int SharingViolation = 32, LockViolation = 33; // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
        private static readonly Encoding Utf8 = new UTF8Encoding(false);
        private static readonly Regex Owned = new Regex(@"^output-(?<time>\d{8}-\d{13})-[a-f0-9]{32}\.json(?:\.tmp)?$", RegexOptions.CultureInvariant);
        private static readonly AsyncLocal<string> Override = new AsyncLocal<string>();
        internal static string RootOverride { get => Override.Value; set => Override.Value = value; }
        internal static string Root
        {
            get
            {
                if (RootOverride != null) return RootOverride;
                var local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
                if (string.IsNullOrWhiteSpace(local)) local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                return Path.Combine(local, "Bimwright", "dwg-mcp", "outputs");
            }
        }

        public static JObject Write(string json, string scope)
            => Write(json, scope, Root, DateTime.UtcNow, MaxFileBytes, MaxGroupBytes, MaxFiles);

        internal static JObject Write(string json, string scope, string root, DateTime utc, long fileLimit, long groupLimit, int countLimit)
        {
            var size = Utf8.GetByteCount(json ?? "null");
            if (size > fileLimit) return Unavailable(scope, "artifact_size_limit");
            string temporary = null, final = null;
            FileStream file = null;
            try
            {
                root = Path.GetFullPath(root);
                var lockPath = Path.Combine(root, "outputs.lock");
                BoundedLogFile.RefuseLink(lockPath);
                Directory.CreateDirectory(root);
                BoundedLogFile.RefuseLink(lockPath);
                var name = "output-" + utc.ToString("yyyyMMdd-HHmmssfffffff", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N") + ".json";
                final = Path.Combine(root, name);
                // Write, flush and hash outside the lock, under this call's unique temporary name. The handle stays open
                // without sharing until the rename: that is how Prune tells a write in progress from an abandoned one.
                file = new FileStream(final + ".tmp", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                temporary = final + ".tmp";
                string hash;
                using (var sha = SHA256.Create())
                {
                    using (var crypto = new CryptoStream(file, sha, CryptoStreamMode.Write, true))
                    {
                        using (var writer = new StreamWriter(crypto, Utf8, 8192, true)) { writer.Write(json ?? "null"); writer.Flush(); }
                        crypto.FlushFinalBlock();
                    }
                    hash = Hex(sha.Hash);
                }
                file.Flush(true);
                file.Position = 0;
                using (var sha = SHA256.Create())
                    if (file.Length != size || Hex(sha.ComputeHash(file)) != hash) throw new IOException("Artifact readback failed.");
                // Retention and the rename must not interleave with another writer's in any process: after each rename the
                // folder is within the caps or holds no file older than MinRetentionHours, apart from files that are held.
                BoundedLogFile.WithLock(lockPath, () =>
                {
                    BoundedLogFile.RefuseLink(lockPath);
                    Prune(root, utc, size, groupLimit, countLimit - 1);
                    file.Dispose(); file = null;
                    File.Move(temporary, final); temporary = null;
                    return true;
                }, WriteLockWaitMilliseconds);
                return new JObject
                {
                    ["status"] = "available", ["complete"] = true, ["scope"] = scope,
                    ["path"] = final, ["sha256"] = hash, ["bytes"] = size,
                    ["created_at_utc"] = utc.ToString("o", CultureInfo.InvariantCulture),
                    ["preview"] = Preview(json, 512), ["preview_complete"] = (json ?? "").Length <= 512,
                    ["retention"] = new JObject { ["max_age_days"] = RetentionDays, ["min_retention_hours"] = MinRetentionHours,
                        ["group_max_bytes"] = groupLimit, ["max_files"] = countLimit,
                        ["eviction"] = "deleted after max_age_days; caps evict only files older than min_retention_hours, oldest first, and may be exceeded" }
                };
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is TimeoutException || ex is ArgumentException || ex is NotSupportedException)
            {
                file?.Dispose();
                // Only this call's unique paths may be removed, never a user file.
                foreach (var path in new[] { temporary, final })
                    if (path != null) try { BoundedLogFile.RefuseLink(path); File.Delete(path); } catch { }
                return Unavailable(scope, ex is TimeoutException ? "storage_busy" : "storage_unavailable");
            }
            finally { file?.Dispose(); }
        }

        internal static JObject Unavailable(string scope, string reason) => new JObject
        { ["status"] = "unavailable", ["complete"] = false, ["scope"] = scope, ["path"] = null, ["sha256"] = null, ["bytes"] = null, ["reason"] = reason };

        internal static string Preview(string text, int characters)
        {
            text = text ?? "";
            var length = Math.Min(text.Length, Math.Max(0, characters));
            if (length < text.Length && length > 0 && char.IsHighSurrogate(text[length - 1])) length--;
            return text.Substring(0, length);
        }

        internal static void Prune(string root, DateTime utc, long reserveBytes, long budget, int keepCount)
        {
            BoundedLogFile.RefuseLink(Path.Combine(root, "outputs.lock"));
            if (!Directory.Exists(root)) return;
            var owned = Directory.GetFiles(root).Where(p => Owned.IsMatch(Path.GetFileName(p))).OrderBy(p => p, StringComparer.Ordinal).ToArray();
            foreach (var path in owned) BoundedLogFile.RefuseLink(path);
            // A writer keeps its temporary file open without sharing until it renames it under this lock. One that is held
            // is a write in progress, in this or another process, or an abandoned file that antivirus, the indexer or a
            // read-only attribute still holds: leave it, and keep it out of the totals; its writer or a later prune deletes
            // it. One that can be deleted was abandoned by a failed or stopped writer.
            foreach (var path in owned.Where(p => p.EndsWith(".tmp", StringComparison.Ordinal)))
                TryDelete(path);
            var files = owned.Where(p => !p.EndsWith(".tmp", StringComparison.Ordinal)).ToArray();
            long total = files.Sum(p => new FileInfo(p).Length);
            var count = files.Length;
            // Oldest first. Age always deletes; over a cap only a file older than MinRetentionHours may go. When the caps
            // still do not fit, every remaining file is younger than that: keep them all, the new file is stored anyway.
            foreach (var path in files)
            {
                var match = Owned.Match(Path.GetFileName(path));
                if (!DateTime.TryParseExact(match.Groups["time"].Value, "yyyyMMdd-HHmmssfffffff", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var created)) continue;
                var overCap = total + reserveBytes > budget || count > keepCount;
                if (created >= utc.AddDays(-RetentionDays) && !(overCap && created < utc.AddHours(-MinRetentionHours))) continue;
                var size = new FileInfo(path).Length;
                // A held file stays for a later prune and never fails this save; retention goes on with the next file.
                if (!TryDelete(path)) continue;
                total -= size; count--;
            }
        }

        /// <summary>
        /// Deletes an owned file, or returns false and leaves it when it is held. Any other error, such as a missing folder
        /// or a full disk, is thrown: the save then reports storage_unavailable instead of hiding a broken store.
        /// </summary>
        private static bool TryDelete(string path)
        {
            try { File.Delete(path); return true; }
            catch (Exception ex) when (IsHeld(ex)) { return false; }
        }

        /// <summary>
        /// A file another handle holds (sharing or lock violation, as from a writer, antivirus or the indexer), or one that
        /// may not be deleted now (access denied: a read-only attribute, a denying ACL or a pending delete).
        /// </summary>
        internal static bool IsHeld(Exception ex)
            => ex is UnauthorizedAccessException
                || ex is IOException && ((ex.HResult & 0xFFFF) == SharingViolation || (ex.HResult & 0xFFFF) == LockViolation);

        public static void MaintainInBackground()
        {
            var root = Root;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { Maintain(root, DateTime.UtcNow); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is TimeoutException || ex is ArgumentException || ex is NotSupportedException) { }
            });
        }

        /// <summary>Startup retention. Under the lock it only runs Prune: directory metadata and deletes, never file contents.</summary>
        internal static void Maintain(string root, DateTime utc)
        {
            if (!Directory.Exists(root)) return;
            var lockPath = Path.Combine(root, "outputs.lock");
            BoundedLogFile.RefuseLink(lockPath);
            BoundedLogFile.WithLock(lockPath, () => { Prune(root, utc, 0, MaxGroupBytes, MaxFiles); return true; }, MaintenanceLockWaitMilliseconds);
        }

        internal static string Hex(byte[] hash) => BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
    }
}
