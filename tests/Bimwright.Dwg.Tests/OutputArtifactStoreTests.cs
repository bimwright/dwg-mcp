using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System.Diagnostics;
using Bimwright.Dwg.Plugin;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    [CollectionDefinition("Output artifact storage", DisableParallelization = true)]
    public sealed class OutputArtifactStorageCollection { }

    // The background-maintenance timing checks need the real ThreadPool and file mutex.
    [Collection("Output artifact storage")]
    public class OutputArtifactStoreTests : OutputArtifactTestScope
    {
        private static readonly DateTime Now = new DateTime(2026, 10, 25, 0, 0, 0, DateTimeKind.Utc);
        private JObject Write(string json, long file = 2048, long group = 8192, int count = 8)
            => OutputArtifactStore.Write(json, "test_result", ArtifactRoot, Now, file, group, count);
        private string Seed(DateTime time, string text, bool temporary = false)
        {
            Directory.CreateDirectory(ArtifactRoot);
            var path = Path.Combine(ArtifactRoot, "output-" + time.ToString("yyyyMMdd-HHmmssfffffff", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N") + ".json" + (temporary ? ".tmp" : ""));
            File.WriteAllText(path, text, new UTF8Encoding(false)); return path;
        }
        private static void Complete(JObject receipt, string expected)
        {
            Assert.Equal("available", receipt.Value<string>("status")); Assert.True(receipt.Value<bool>("complete"));
            var bytes = File.ReadAllBytes(receipt.Value<string>("path"));
            Assert.Equal(Encoding.UTF8.GetBytes(expected), bytes);
            Assert.Equal(bytes.Length, receipt.Value<long>("bytes"));
            Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), receipt.Value<string>("sha256"));
        }

        [Fact]
        public void Full_utf8_output_is_atomically_written_hashed_and_read_back_with_a_bounded_preview()
        {
            var json = new JObject { ["text"] = "Nguyễn-秘密🔐\n" + new string('x', 1000), ["ok"] = false }.ToString(Formatting.None);
            var receipt = Write(json); Complete(receipt, json);
            Assert.Equal("test_result", receipt.Value<string>("scope"));
            Assert.True(receipt.Value<string>("preview").Length <= 512); Assert.False(receipt.Value<bool>("preview_complete"));
            Assert.Equal(7, receipt["retention"].Value<int>("max_age_days"));
            Assert.Empty(Directory.GetFiles(ArtifactRoot, "*.tmp"));
        }

        [Fact]
        public void Too_large_output_does_not_create_partial_artifacts_or_invent_identity()
        {
            var receipt = Write(new string('中', 100), file: 200);
            Assert.False(receipt.Value<bool>("complete")); Assert.Equal("artifact_size_limit", receipt.Value<string>("reason"));
            Assert.Equal(JTokenType.Null, receipt["path"].Type); Assert.Equal(JTokenType.Null, receipt["sha256"].Type);
            Assert.False(Directory.Exists(ArtifactRoot));
        }

        [Fact]
        public void Age_count_and_byte_retention_only_remove_exact_owned_files()
        {
            var expired = Seed(Now.AddDays(-8), new string('a', 40));
            // The caps evict only files older than 36 hours (FC-RSP-03).
            var oldest = Seed(Now.AddHours(-38), new string('b', 40));
            var newest = Seed(Now.AddHours(-37), new string('c', 40));
            var partial = Seed(Now, "orphaned partial", true);
            var personal = Path.Combine(ArtifactRoot, "personal.json"); File.WriteAllText(personal, "keep personal");
            var subdir = Path.Combine(ArtifactRoot, "captures"); Directory.CreateDirectory(subdir); File.WriteAllText(Path.Combine(subdir, "user.dwg"), "keep drawing");
            var result = Write(new string('d', 40), file: 64, group: 85, count: 2); Complete(result, new string('d', 40));
            Assert.False(File.Exists(expired)); Assert.False(File.Exists(oldest)); Assert.False(File.Exists(partial));
            Assert.True(File.Exists(newest)); Assert.Equal("keep personal", File.ReadAllText(personal));
            Assert.Equal("keep drawing", File.ReadAllText(Path.Combine(subdir, "user.dwg")));
            Assert.Equal(2, Directory.GetFiles(ArtifactRoot, "output-*.json").Length);
        }

        [Fact]
        public void Locked_expired_file_does_not_block_the_save_and_is_removed_after_unlock_without_retrying_the_tool()
        {
            // Owner decision #17: the held expired file is skipped, not a reason to lose the new output.
            var retained = Seed(Now.AddDays(-8), "old output");
            using (var held = new FileStream(retained, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Complete(Write("new output"), "new output");
                Assert.True(File.Exists(retained)); Assert.Equal(2, Directory.GetFiles(ArtifactRoot).Length);
            }
            Complete(Write("later output"), "later output"); Assert.False(File.Exists(retained));
        }

        // Owner decision #17 and audit R2-04: a file Prune may delete but cannot, because another process holds it
        // (sharing violation), it is read-only or its delete is denied (access denied), is skipped and left for a later
        // prune. Disposing the hold releases it.
        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private sealed class FileHold : IDisposable
        {
            private readonly Action release;
            private FileHold(Action release) => this.release = release;
            public void Dispose() => release();

            internal static FileHold Take(string path, string kind)
            {
                switch (kind)
                {
                    case "shared_read": return new FileHold(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read).Dispose);
                    case "exclusive": return new FileHold(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None).Dispose);
                    case "read_only":
                        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
                        return new FileHold(() => File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly));
                    case "delete_denied":
                        // Deny delete on the file and delete-child on its folder (not inherited), so nothing may delete it.
                        var user = WindowsIdentity.GetCurrent().User;
                        var file = new FileInfo(path); var folder = file.Directory;
                        var fileRule = new FileSystemAccessRule(user, FileSystemRights.Delete, AccessControlType.Deny);
                        var folderRule = new FileSystemAccessRule(user, FileSystemRights.DeleteSubdirectoriesAndFiles, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny);
                        var fileSecurity = file.GetAccessControl(); fileSecurity.AddAccessRule(fileRule); file.SetAccessControl(fileSecurity);
                        var folderSecurity = folder.GetAccessControl(); folderSecurity.AddAccessRule(folderRule); folder.SetAccessControl(folderSecurity);
                        return new FileHold(() =>
                        {
                            folderSecurity = folder.GetAccessControl(); folderSecurity.RemoveAccessRule(folderRule); folder.SetAccessControl(folderSecurity);
                            fileSecurity = file.GetAccessControl(); fileSecurity.RemoveAccessRule(fileRule); file.SetAccessControl(fileSecurity);
                        });
                    default: throw new ArgumentOutOfRangeException(nameof(kind));
                }
            }
        }

        // A lock violation (33) cannot be caused on purpose by a delete, so the rule is checked directly. Errors that do not
        // mean a held file, such as a full disk or a missing folder, still fail the save as storage_unavailable.
        [Fact]
        public void Only_sharing_or_lock_violations_and_access_denied_count_as_a_held_file()
        {
            Assert.True(OutputArtifactStore.IsHeld(new IOException("sharing violation", unchecked((int)0x80070020))));
            Assert.True(OutputArtifactStore.IsHeld(new IOException("lock violation", unchecked((int)0x80070021))));
            Assert.True(OutputArtifactStore.IsHeld(new UnauthorizedAccessException("access denied")));
            Assert.False(OutputArtifactStore.IsHeld(new IOException("disk full", unchecked((int)0x80070070))));
            Assert.False(OutputArtifactStore.IsHeld(new DirectoryNotFoundException("missing folder")));
            Assert.False(OutputArtifactStore.IsHeld(new IOException("other I/O error")));
        }

        [Theory]
        [InlineData("exclusive")]
        [InlineData("read_only")]
        [InlineData("delete_denied")]
        public void Held_expired_file_is_skipped_the_save_completes_and_a_later_prune_removes_it(string kind)
        {
            if (!OperatingSystem.IsWindows()) return;
            var held = Seed(Now.AddDays(-9), "held expired output");
            var next = Seed(Now.AddDays(-8), "expired output");
            JObject saved;
            using (FileHold.Take(held, kind))
            {
                saved = Write("new output"); Complete(saved, "new output");
                // Retention went on past the held file.
                Assert.True(File.Exists(held)); Assert.False(File.Exists(next));
            }
            // Nothing is retried: the next save prunes the released file.
            var later = Write("later output"); Complete(later, "later output");
            Assert.False(File.Exists(held));
            Assert.Equal(new[] { saved.Value<string>("path"), later.Value<string>("path") }.OrderBy(p => p, StringComparer.Ordinal),
                Stored().OrderBy(p => p, StringComparer.Ordinal));
        }

        [Fact]
        public void Held_file_over_the_cap_is_skipped_and_the_next_file_older_than_36_hours_is_evicted()
        {
            if (!OperatingSystem.IsWindows()) return;
            var held = Seed(Now.AddHours(-48), "held old output");
            var old = Seed(Now.AddHours(-40), "old output");
            var recent = Seed(Now.AddHours(-1), "recent output");
            using (FileHold.Take(held, "exclusive"))
            {
                // A cap of two with the new file: the held file cannot go, the next file older than 36 hours goes instead.
                Complete(Write("new output", count: 2), "new output");
                Assert.True(File.Exists(held)); Assert.False(File.Exists(old)); Assert.True(File.Exists(recent));
            }
            Complete(Write("later output", count: 2), "later output");
            Assert.False(File.Exists(held)); Assert.True(File.Exists(recent));
        }

        [Theory]
        [InlineData("exclusive")]
        [InlineData("read_only")]
        [InlineData("delete_denied")]
        public void Held_temporary_file_is_skipped_the_save_completes_and_a_later_prune_removes_it(string kind)
        {
            if (!OperatingSystem.IsWindows()) return;
            var held = Seed(Now.AddMinutes(-5), "held partial", temporary: true);
            var abandoned = Seed(Now.AddMinutes(-4), "abandoned partial", temporary: true);
            using (FileHold.Take(held, kind))
            {
                Complete(Write("new output"), "new output");
                Assert.True(File.Exists(held)); Assert.False(File.Exists(abandoned));
            }
            OutputArtifactStore.Maintain(ArtifactRoot, Now);
            Assert.Empty(Directory.GetFiles(ArtifactRoot, "*.tmp"));
        }

        [Fact]
        public void Storage_error_is_an_unavailable_receipt_with_no_partial_payload()
        {
            File.WriteAllText(ArtifactRoot, "not a directory");
            try
            {
                var result = Write("full payload"); Assert.False(result.Value<bool>("complete"));
                Assert.Equal("storage_unavailable", result.Value<string>("reason"));
                Assert.Equal("not a directory", File.ReadAllText(ArtifactRoot));
            }
            finally { File.Delete(ArtifactRoot); }
        }

        // FC-RSP-02 / FC-RSP-03: the count and byte caps never evict a file younger than 36 hours. The tests seed file
        // names with the time the store reads, and pass the clock to the store: nothing waits for real time.
        private JObject WriteWithStoreCaps(string json)
            => OutputArtifactStore.Write(json, "test_result", ArtifactRoot, Now, OutputArtifactStore.MaxFileBytes, OutputArtifactStore.MaxGroupBytes, OutputArtifactStore.MaxFiles);
        private string[] Stored() => Directory.GetFiles(ArtifactRoot, "output-*.json");

        [Fact]
        public void File_cap_at_64_and_65_files_evicts_no_file_younger_than_36_hours()
        {
            // 63 stored files, the oldest exactly 36 hours old: not older than 36 hours, so no cap may evict it.
            var young = Enumerable.Range(0, 63).Select(i => Seed(Now.AddHours(-36).AddMinutes(i), "young " + i)).ToArray();
            Complete(WriteWithStoreCaps("output 64"), "output 64");
            Assert.Equal(64, Stored().Length);
            Complete(WriteWithStoreCaps("output 65"), "output 65");
            Assert.All(young, path => Assert.True(File.Exists(path), path));
            Assert.Equal(65, Stored().Length);
        }

        [Fact]
        public void Byte_cap_boundary_evicts_no_file_younger_than_36_hours()
        {
            var young = Enumerable.Range(0, 9).Select(i => Seed(Now.AddHours(-36).AddMinutes(i), new string('a', 100))).ToArray();
            Complete(Write(new string('b', 100), group: 1000, count: 16), new string('b', 100));
            Assert.Equal(1000, Stored().Sum(path => new FileInfo(path).Length));
            // One byte over the cap and every stored file is younger than 36 hours: keep them all and store the output.
            Complete(Write("c", group: 1000, count: 16), "c");
            Assert.All(young, path => Assert.True(File.Exists(path), path));
            Assert.Equal(1001, Stored().Sum(path => new FileInfo(path).Length));
        }

        [Fact]
        public void Over_the_file_cap_only_files_older_than_36_hours_are_evicted_oldest_first()
        {
            var expired = Seed(Now.AddDays(-7).AddTicks(-1), "expired");
            var oldest = Seed(Now.AddHours(-50), "oldest");
            var older = Seed(Now.AddHours(-40), "older");
            var old = Seed(Now.AddHours(-36).AddTicks(-1), "old");
            var edge = Seed(Now.AddHours(-36), "edge");
            var recent = Seed(Now.AddHours(-1), "recent");
            // Age removes the expired file. Two evictions bring five stored files under a cap of four with the new one.
            Complete(Write("first", count: 4), "first");
            Assert.False(File.Exists(expired)); Assert.False(File.Exists(oldest)); Assert.False(File.Exists(older));
            Assert.True(File.Exists(old)); Assert.True(File.Exists(edge)); Assert.True(File.Exists(recent));
            // A cap of two: only the file older than 36 hours may go. The cap stays exceeded and the output is stored.
            Complete(Write("second", count: 2), "second");
            Assert.False(File.Exists(old));
            Assert.True(File.Exists(edge)); Assert.True(File.Exists(recent));
            Assert.Equal(4, Stored().Length);
        }

        [Fact]
        public void Over_the_byte_cap_only_files_older_than_36_hours_are_evicted_oldest_first()
        {
            var oldest = Seed(Now.AddHours(-48), new string('a', 300));
            var old = Seed(Now.AddHours(-37), new string('b', 300));
            var recent = Seed(Now.AddHours(-35), new string('c', 300));
            Complete(Write(new string('d', 200), group: 1000), new string('d', 200));
            Assert.False(File.Exists(oldest)); Assert.True(File.Exists(old)); Assert.True(File.Exists(recent));
            Complete(Write(new string('e', 600), group: 1000), new string('e', 600));
            Assert.False(File.Exists(old)); Assert.True(File.Exists(recent));
            Assert.Equal(1100, Stored().Sum(path => new FileInfo(path).Length));
        }

        [Fact]
        public void Startup_maintenance_over_the_file_cap_evicts_only_files_older_than_36_hours()
        {
            var expired = Seed(Now.AddDays(-8), "expired");
            var old = Enumerable.Range(0, 2).Select(i => Seed(Now.AddHours(-48).AddMinutes(i), "old " + i)).ToArray();
            var young = Enumerable.Range(0, 66).Select(i => Seed(Now.AddHours(-36).AddMinutes(i), "young " + i)).ToArray();
            OutputArtifactStore.Maintain(ArtifactRoot, Now);
            Assert.False(File.Exists(expired));
            Assert.All(old, path => Assert.False(File.Exists(path), path));
            Assert.All(young, path => Assert.True(File.Exists(path), path));
        }

        [Fact]
        public void Receipt_states_that_the_caps_never_evict_a_file_younger_than_36_hours()
        {
            var receipt = Write("payload");
            var retention = (JObject)receipt["retention"];
            Assert.Equal(7, retention.Value<int>("max_age_days"));
            Assert.Equal(36, retention.Value<int>("min_retention_hours"));
            Assert.Equal(8192, retention.Value<long>("group_max_bytes"));
            Assert.Equal(8, retention.Value<int>("max_files"));
            Assert.Equal("deleted after max_age_days; caps evict only files older than min_retention_hours, oldest first, and may be exceeded",
                retention.Value<string>("eviction"));
            // A compacted receipt keeps the whole policy.
            Assert.True(JToken.DeepEquals(retention, OutputReceiptFacts.Receipt(receipt)["retention"]));
        }

        [Fact]
        public void A_save_that_cannot_write_its_file_returns_a_coded_failure_and_evicts_nothing()
        {
            if (!OperatingSystem.IsWindows()) return;
            // Stored files over both caps, older and younger than 36 hours. A failed save must not make room.
            var stored = new[] { Seed(Now.AddHours(-48), new string('a', 3000)), Seed(Now.AddHours(-1), new string('b', 3000)), Seed(Now, new string('c', 3000)) };
            var directory = new DirectoryInfo(ArtifactRoot);
            var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User, FileSystemRights.CreateFiles, AccessControlType.Deny);
            var security = directory.GetAccessControl();
            security.AddAccessRule(deny); directory.SetAccessControl(security);
            JObject receipt;
            try { receipt = Write(new string('d', 2000), count: 2); }
            finally { security.RemoveAccessRule(deny); directory.SetAccessControl(security); }
            Assert.Equal("unavailable", receipt.Value<string>("status")); Assert.False(receipt.Value<bool>("complete"));
            Assert.Equal("storage_unavailable", receipt.Value<string>("reason")); Assert.Equal(JTokenType.Null, receipt["path"].Type);
            Assert.Equal(stored.OrderBy(path => path, StringComparer.Ordinal), Directory.GetFiles(ArtifactRoot).OrderBy(path => path, StringComparer.Ordinal));
        }

        [Fact]
        public void Concurrent_writers_have_unique_complete_files_and_enforce_the_count_cap()
        {
            var results = new JObject[12];
            Parallel.For(0, results.Length, i => results[i] = Write("{\"value\":" + i + "}", count: 16));
            for (var i = 0; i < results.Length; i++) Complete(results[i], "{\"value\":" + i + "}");
            Assert.Equal(12, results.Select(x => x.Value<string>("path")).Distinct().Count());
            // The count cap evicts only files older than 36 hours (FC-RSP-03): the last write comes 37 hours later.
            var last = OutputArtifactStore.Write("last", "test_result", ArtifactRoot, Now.AddHours(37), 2048, 8192, 2); Complete(last, "last");
            Assert.Equal(2, Directory.GetFiles(ArtifactRoot).Length);
        }

        private static void CompleteAll(JObject[] receipts, Func<int, string> payload, string round)
        {
            var missing = receipts.Select((receipt, index) => (receipt, index)).Where(x => x.receipt?.Value<string>("status") != "available")
                .Select(x => x.index + ":" + (x.receipt?.Value<string>("reason") ?? "no receipt")).ToArray();
            Assert.True(missing.Length == 0, round + ": writers without a complete receipt (index:reason): " + string.Join(", ", missing));
            for (var i = 0; i < receipts.Length; i++) Complete(receipts[i], payload(i));
            Assert.Equal(receipts.Length, receipts.Select(x => x.Value<string>("path")).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }

        [Fact]
        public void Twelve_writer_threads_for_twenty_rounds_each_get_a_complete_verified_file_and_leave_no_temporary_file()
        {
            for (var round = 0; round < OutputArtifactWriters.Rounds; round++)
            {
                var r = round;
                var receipts = OutputArtifactWriters.RunThreads(OutputArtifactWriters.Writers, i => OutputArtifactWriters.Write(ArtifactRoot, "thread", r, i));
                CompleteAll(receipts, i => OutputArtifactWriters.Payload("thread", r, i), "round " + r);
                Assert.Empty(Directory.GetFiles(ArtifactRoot, "*.tmp"));
            }
        }

        [Fact]
        public async Task Two_writer_processes_of_six_threads_for_twenty_rounds_each_get_a_complete_verified_file_and_leave_no_temporary_file()
        {
            // The store is shared by every AutoCAD plug-in and gateway process of the user.
            Directory.CreateDirectory(ArtifactRoot);
            var processes = new[] { OutputArtifactWriterProcess.Start(ArtifactRoot, "process-a"), OutputArtifactWriterProcess.Start(ArtifactRoot, "process-b") };
            try
            {
                foreach (var process in processes) Assert.Equal("ready", await process.ReadyAsync());
                for (var round = 0; round < OutputArtifactWriters.Rounds; round++)
                {
                    var r = round;
                    var receipts = (await Task.WhenAll(processes.Select(process => process.RoundAsync(r)))).SelectMany(x => x).ToArray();
                    var per = OutputArtifactWriters.WritersPerProcess;
                    CompleteAll(receipts, i => OutputArtifactWriters.Payload(processes[i / per].Writer, r, i % per), "round " + r);
                    Assert.Empty(Directory.GetFiles(ArtifactRoot, "*.tmp"));
                }
            }
            finally { foreach (var process in processes) await process.DisposeAsync(); }
        }

        [Fact]
        public void Retention_running_during_concurrent_writes_removes_expired_and_abandoned_files_but_never_a_write_in_progress()
        {
            Directory.CreateDirectory(ArtifactRoot);
            // A writer elsewhere that is still writing keeps its temporary file open without sharing.
            var inProgress = Path.Combine(ArtifactRoot, "output-" + OutputArtifactWriters.RoundTime(0).ToString("yyyyMMdd-HHmmssfffffff", CultureInfo.InvariantCulture)
                + "-" + Guid.NewGuid().ToString("N") + ".json.tmp");
            var maintenanceErrors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
            using (new FileStream(inProgress, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                for (var round = 0; round < OutputArtifactWriters.Rounds; round++)
                {
                    var r = round; var utc = OutputArtifactWriters.RoundTime(r);
                    var expired = Enumerable.Range(0, 3).Select(i => Seed(utc.AddDays(-8), "expired " + i)).ToArray();
                    var abandoned = Enumerable.Range(0, 2).Select(i => Seed(utc, "abandoned " + i, true)).ToArray();
                    var writing = 1;
                    // Startup maintenance of other processes prunes as often as the lock allows while this round writes.
                    var maintenance = new Thread(() =>
                    {
                        for (var pass = 0; Volatile.Read(ref writing) == 1 && pass < 10000; pass++)
                        {
                            try { OutputArtifactStore.Maintain(ArtifactRoot, utc); }
                            catch (TimeoutException) { } // Maintenance is best effort and gives up while writers hold the lock.
                            catch (Exception ex) { maintenanceErrors.Enqueue(ex); return; }
                            Thread.Sleep(1);
                        }
                    }) { IsBackground = true };
                    maintenance.Start();
                    JObject[] receipts;
                    try { receipts = OutputArtifactWriters.RunThreads(OutputArtifactWriters.Writers, i => OutputArtifactWriters.Write(ArtifactRoot, "pruned", r, i)); }
                    finally
                    {
                        Volatile.Write(ref writing, 0);
                        Assert.True(maintenance.Join(TimeSpan.FromMinutes(2)), "Maintenance did not stop within two minutes.");
                    }
                    CompleteAll(receipts, i => OutputArtifactWriters.Payload("pruned", r, i), "round " + r);
                    OutputArtifactStore.Maintain(ArtifactRoot, utc);
                    Assert.All(expired.Concat(abandoned), path => Assert.False(File.Exists(path), path));
                    Assert.Equal(new[] { inProgress }, Directory.GetFiles(ArtifactRoot, "*.tmp"));
                }
                Assert.Empty(maintenanceErrors);
            }
            // Once its writer is gone, the same temporary file is abandoned and the next pass removes it.
            OutputArtifactStore.Maintain(ArtifactRoot, OutputArtifactWriters.RoundTime(OutputArtifactWriters.Rounds));
            Assert.Empty(Directory.GetFiles(ArtifactRoot, "*.tmp"));
        }

        [Fact]
        public void Background_maintenance_returns_without_waiting_for_storage_and_prunes_on_a_later_start()
        {
            var expired = Seed(DateTime.UtcNow.AddDays(-8), "expired");
            BoundedLogFile.WithLock(Path.Combine(ArtifactRoot, "outputs.lock"), () =>
            {
                var watch = Stopwatch.StartNew(); OutputArtifactStore.MaintainInBackground();
                Assert.True(watch.ElapsedMilliseconds < 500);
                Thread.Sleep(350); Assert.True(File.Exists(expired)); return true;
            });
            OutputArtifactStore.MaintainInBackground();
            Assert.True(SpinWait.SpinUntil(() => !File.Exists(expired), TimeSpan.FromSeconds(3)));
        }

        [Fact]
        public void Linked_artifact_roots_are_refused_without_writing_or_pruning_the_target()
        {
            Directory.CreateDirectory(ArtifactRoot);
            var target = Path.Combine(ArtifactRoot, "target"); Directory.CreateDirectory(target);
            var personal = Path.Combine(target, "personal.json"); File.WriteAllText(personal, "keep");
            var link = Path.Combine(ArtifactRoot, "linked");
            // Match the log tests' lightweight junction fixture without starting PowerShell.
            var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "/d", "/c", "mklink", "/J", link, target }) start.ArgumentList.Add(arg);
            using (var process = Process.Start(start)) { Assert.True(process.WaitForExit(5000), "Junction fixture did not complete within five seconds."); Assert.Equal(0, process.ExitCode); }
            try
            {
                var receipt = OutputArtifactStore.Write("payload", "test", link, Now, 2048, 4096, 4);
                Assert.False(receipt.Value<bool>("complete")); Assert.Equal("keep", File.ReadAllText(personal));
                Assert.Single(Directory.GetFiles(target));
            }
            finally { Directory.Delete(link); }
        }
    }

    public class FileOutputReceiptTests : OutputArtifactTestScope
    {
        [Fact]
        public void Readback_distinguishes_new_changed_and_unchanged_content()
        {
            Directory.CreateDirectory(ArtifactRoot); var path = Path.Combine(ArtifactRoot, "drawing.dxf");
            var before = FileOutputReceipt.Observe(path); File.WriteAllText(path, "first");
            var created = FileOutputReceipt.Verify(path, before); Assert.True(created.Value<bool>("verified")); Assert.Equal("verified_new", created.Value<string>("status"));
            before = FileOutputReceipt.Observe(path); File.WriteAllText(path, "first");
            var unchanged = FileOutputReceipt.Verify(path, before); Assert.False(unchanged.Value<bool>("verified")); Assert.False(unchanged.Value<bool>("new_or_changed"));
            File.WriteAllText(path, "changed");
            var changed = FileOutputReceipt.Verify(path, before); Assert.True(changed.Value<bool>("verified")); Assert.Equal("verified_changed", changed.Value<string>("status"));
        }

        [Fact]
        public void Missing_or_unreadable_measurements_remain_null_and_do_not_claim_fresh_output()
        {
            Directory.CreateDirectory(ArtifactRoot); var path = Path.Combine(ArtifactRoot, "drawing.dxf");
            var missing = FileOutputReceipt.Verify(path, FileOutputReceipt.Observe(path));
            Assert.False(missing.Value<bool>("verified")); Assert.Equal(JTokenType.Null, missing["bytes"].Type); Assert.Equal(JTokenType.Null, missing["sha256"].Type);
            File.WriteAllText(path, "exists"); JObject unavailable;
            using (var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)) unavailable = FileOutputReceipt.Observe(path);
            Assert.Equal(JTokenType.Null, unavailable["exists"].Type); Assert.Equal(JTokenType.Null, unavailable["sha256"].Type);
            var after = FileOutputReceipt.Verify(path, unavailable);
            Assert.False(after.Value<bool>("verified")); Assert.Equal(JTokenType.Null, after["new_or_changed"].Type);
        }
    }
}
