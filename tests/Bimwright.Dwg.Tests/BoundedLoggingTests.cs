using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Server.Logging;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    [Collection("Script handlers")]
    public class BoundedLoggingTests
    {
        [Fact]
        public void Call_writer_never_creates_a_file_larger_than_five_MiB()
        {
            var root = Path.Combine(Path.GetTempPath(), "dwg-bounded-log-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(root, "calls.jsonl");
            try
            {
                // Reach the real writer and privacy serializer without touching user logs.
                try { new CallLogWriter(path, () => true).Append(new { payload = new string('x', 6 * 1024 * 1024) }); }
                catch (InvalidDataException) { }
                Assert.True(!File.Exists(path) || new FileInfo(path).Length <= 5L * 1024 * 1024,
                    "A single enabled call must never exceed the 5 MiB file budget.");
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        }

        [Fact]
        public void Utf8_budget_is_checked_before_directory_creation()
        {
            InRoot(root =>
            {
                Assert.Throws<InvalidDataException>(() => BoundedLogFile.Append(Path.Combine(root, "calls.jsonl"),
                    new string('界', 100), fileBytes: 256, groupBytes: 1024));
                Assert.False(Directory.Exists(root));
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Recent_legacy_call_records_survive_startup_or_first_append_within_group_budget(bool maintainFirst)
        {
            InRoot(root =>
            {
                Directory.CreateDirectory(root);
                var path = Path.Combine(root, "calls.jsonl");
                var legacy = "{\"payload\":\"" + new string('x', 6 * 1024 * 1024) + "\"}\n";
                File.WriteAllText(path, legacy);
                if (maintainFirst) BoundedLogFile.MaintainGroup(root, "calls");
                new CallLogWriter(path, () => true).Append(new { marker = "new-record" });
                var archive = Assert.Single(BoundedLogFile.Files(root, "calls").Where(file => file != path));
                Assert.Equal(legacy, File.ReadAllText(archive));
                Assert.Contains("new-record", File.ReadAllText(path));
                Assert.True(new FileInfo(path).Length <= BoundedLogFile.RecordFileBytes);
                Assert.True(BoundedLogFile.Files(root, "calls").Sum(file => new FileInfo(file).Length) <= BoundedLogFile.RecordGroupBytes);
            });
        }

        [Fact]
        public void Rotation_accounts_for_incoming_bytes_and_prunes_only_its_exact_group()
        {
            InRoot(root =>
            {
                Directory.CreateDirectory(root);
                var path = Path.Combine(root, "calls.jsonl");
                var unrelated = Path.Combine(root, "calls-personal.jsonl");
                File.WriteAllText(unrelated, "keep");
                for (var i = 0; i < 12; i++)
                    BoundedLogFile.Append(path, new string('x', 99), fileBytes: 200, groupBytes: 500);
                var files = BoundedLogFile.Files(root, "calls");
                Assert.All(files, file => Assert.InRange(new FileInfo(file).Length, 1, 200));
                Assert.InRange(files.Sum(file => new FileInfo(file).Length), 1, 500);
                Assert.Equal("keep", File.ReadAllText(unrelated));
            });
        }

        [Fact]
        public void Recreated_file_with_tunneled_creation_time_does_not_rotate_each_append()
        {
            InRoot(root =>
            {
                Directory.CreateDirectory(root);
                var path = Path.Combine(root, "calls.jsonl");
                File.WriteAllText(path, "existing\n");
                // NTFS may preserve creation time when rotation recreates the same path.
                File.SetCreationTimeUtc(path, DateTime.UtcNow.AddDays(-1));
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                BoundedLogFile.Append(path, "next");
                BoundedLogFile.Append(path, "last");
                Assert.Single(BoundedLogFile.Files(root, "calls"));
                Assert.Equal(new[] { "existing", "next", "last" }, File.ReadAllLines(path));
            });
        }

        [Fact]
        public void Daily_rollover_uses_last_write_day_and_preserves_previous_records()
        {
            InRoot(root =>
            {
                Directory.CreateDirectory(root);
                var path = Path.Combine(root, "calls.jsonl");
                File.WriteAllText(path, "yesterday\n");
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
                BoundedLogFile.Append(path, "today");
                var archive = Assert.Single(BoundedLogFile.Files(root, "calls").Where(file => file != path));
                Assert.Equal("yesterday\n", File.ReadAllText(archive));
                Assert.Equal("today\n", File.ReadAllText(path));
            });
        }

        [Fact]
        public void Concurrent_real_call_writers_preserve_records_and_file_cap()
        {
            InRoot(root =>
            {
                var path = Path.Combine(root, "calls.jsonl");
                Parallel.For(0, 8, worker =>
                {
                    var writer = new CallLogWriter(path, () => true);
                    for (var i = 0; i < 30; i++) writer.Append(new { worker, i, text = new string('x', 30000) });
                });
                var files = BoundedLogFile.Files(root, "calls");
                Assert.All(files, file => Assert.InRange(new FileInfo(file).Length, 1, BoundedLogFile.RecordFileBytes));
                Assert.Equal(240, files.Sum(file => File.ReadLines(file).Count()));
            });
        }

        [Fact]
        public void Locked_rotation_never_falls_back_to_unbounded_append()
        {
            InRoot(root =>
            {
                var path = Path.Combine(root, "calls.jsonl");
                BoundedLogFile.Append(path, new string('x', 99), fileBytes: 100, groupBytes: 500);
                using (var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                    Assert.ThrowsAny<IOException>(() => BoundedLogFile.Append(path, "new", fileBytes: 100, groupBytes: 500));
                Assert.Equal(100, new FileInfo(path).Length);
                Assert.Single(Directory.GetFiles(root));
            });
        }

        [Fact]
        public async Task Canonical_mutex_timeout_never_runs_action_without_lock()
        {
            await InRootAsync(async root =>
            {
                var path = Path.Combine(root, "calls.jsonl");
                using var locked = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                var task = Task.Run(() => BoundedLogFile.WithLock(path, () =>
                {
                    locked.Set(); release.Wait(); return true;
                }));
                Assert.True(locked.Wait(3000));
                var ran = false;
                try
                {
                    Assert.Throws<TimeoutException>(() => BoundedLogFile.WithLock(Path.Combine(root, ".", "calls.jsonl"),
                        () => { ran = true; return true; }, 50));
                    Assert.False(ran);
                }
                finally { release.Set(); await task; }
                Assert.False(Directory.Exists(root));
            });
        }

        [Fact]
        public void Startup_maintenance_applies_age_file_and_group_caps_without_writing_records()
        {
            InRoot(root =>
            {
                Directory.CreateDirectory(root);
                var active = Path.Combine(root, "calls.jsonl");
                SetSize(active, BoundedLogFile.RecordFileBytes + 1);
                var old = Path.Combine(root, "calls-20200101-000000.jsonl");
                File.WriteAllText(old, "old");
                File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-31));
                for (var i = 0; i < 21; i++)
                    SetSize(Path.Combine(root, "calls-20261015-" + i.ToString("000000") + ".jsonl"), BoundedLogFile.RecordFileBytes);
                var unrelated = Path.Combine(root, "personal.jsonl");
                File.WriteAllText(unrelated, "preserve");
                BoundedLogFile.MaintainGroup(root, "calls");
                var files = BoundedLogFile.Files(root, "calls");
                Assert.False(File.Exists(old));
                Assert.All(files, file => Assert.InRange(new FileInfo(file).Length, 1, BoundedLogFile.RecordFileBytes));
                Assert.True(files.Sum(file => new FileInfo(file).Length) <= BoundedLogFile.RecordGroupBytes);
                Assert.Equal("preserve", File.ReadAllText(unrelated));
            });
        }

        [Fact]
        public void Reparse_directories_are_refused_without_modifying_the_target()
        {
            InRoot(root =>
            {
                Directory.CreateDirectory(root);
                var target = Path.Combine(root, "target");
                var link = Path.Combine(root, "link");
                Directory.CreateDirectory(target);
                // A junction works on Windows without symbolic-link privilege.
                var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true };
                start.ArgumentList.Add("/c"); start.ArgumentList.Add("mklink"); start.ArgumentList.Add("/J");
                start.ArgumentList.Add(link); start.ArgumentList.Add(target);
                using (var process = Process.Start(start)) { process.WaitForExit(); Assert.Equal(0, process.ExitCode); }
                try
                {
                    Assert.Throws<IOException>(() => BoundedLogFile.RefuseLink(link));
                    Assert.Throws<IOException>(() => BoundedLogFile.RefuseLink(link + Path.DirectorySeparatorChar));
                    Assert.Throws<IOException>(() => BoundedLogFile.Append(Path.Combine(link, "calls.jsonl"), "blocked"));
                    Assert.Throws<IOException>(() => BoundedLogFile.MaintainGroup(link, "calls"));
                    Assert.Empty(Directory.GetFiles(target));
                }
                finally { Directory.Delete(link); }
            });
        }

        [Fact]
        public void Diagnostic_repeats_are_summarized_and_secrets_and_multiline_are_bounded()
        {
            InDiagnostics(root =>
            {
                for (var i = 0; i < 10; i++) DiagnosticLog.Write("Test", "password=hidden\r\nrepeat", "2027");
                DiagnosticLog.Write("Long", new string('x', 5000));
                Assert.True(DiagnosticLog.Flush(5000));
                var lines = File.ReadAllLines(Path.Combine(root, "Bimwright", "dwg-mcp", "dwg-mcp.log"));
                Assert.Equal(3, lines.Length);
                Assert.DoesNotContain("hidden", string.Join("", lines));
                Assert.Contains(lines, line => line.Contains("[repeated=9]"));
                Assert.Contains(lines, line => line.Contains("autocad=2027"));
                Assert.Contains(lines, line => line.Contains("[truncated]"));
                Assert.All(lines, line => Assert.InRange(line.Length, 1, DiagnosticLog.MaxMessageCharacters + 150));
            });
        }

        [Fact]
        public void Diagnostics_sanitizes_absolute_paths_and_masks_pem_and_password_secrets()
        {
            InDiagnostics(root =>
            {
                DiagnosticLog.Write(
                    "Host",
                    @"Failed opening C:\Users\alice\Documents\Tower East.dwg and \\fileserver\Client\secret.dwg with password=topsecret and /Users/alice/id_rsa:" +
                    "\n-----BEGIN PRIVATE KEY-----\nMIIEvQIBADANBgkqhkiG9w0BAQEFsynthetic\n-----END PRIVATE KEY-----",
                    "2026");
                Assert.True(DiagnosticLog.Flush(5000));
                var log = File.ReadAllText(Path.Combine(root, "Bimwright", "dwg-mcp", "dwg-mcp.log"));
                Assert.DoesNotContain(@"C:\Users\alice", log);
                Assert.DoesNotContain(@"\\fileserver\Client", log);
                Assert.DoesNotContain("/Users/alice", log);
                Assert.DoesNotContain("Tower East.dwg", log);
                Assert.DoesNotContain("secret.dwg", log);
                Assert.DoesNotContain("topsecret", log);
                Assert.DoesNotContain("MIIEvQIBADANBgkqhkiG9w0BAQEFsynthetic", log);
                Assert.Contains("<path>", log);
                Assert.Contains("password=<secret>", log);
            });
        }

        [Fact]
        public void Diagnostic_caller_does_not_wait_for_disk_lock_and_storm_drops_safely()
        {
            InDiagnostics(root =>
            {
                var path = Path.Combine(root, "Bimwright", "dwg-mcp", "dwg-mcp.log");
                var before = DiagnosticLog.Dropped;
                BoundedLogFile.WithLock(path, () =>
                {
                    var timer = Stopwatch.StartNew();
                    for (var i = 0; i < 10000; i++) DiagnosticLog.Write("Storm", "message-" + i);
                    Assert.True(timer.Elapsed < TimeSpan.FromSeconds(2), "The caller waited on a locked disk sink.");
                    Assert.True(DiagnosticLog.Dropped > before);
                    Assert.False(File.Exists(path));
                    return true;
                });
                // A flush can itself be dropped while the finite queue is full.
                Assert.True(SpinWait.SpinUntil(() => DiagnosticLog.Flush(5000), 10000));
                Assert.InRange(new FileInfo(path).Length, 1, DiagnosticLog.FileBytes);
            });
        }

        [Fact]
        public void Startup_maintenance_preserves_diagnostic_tails_and_only_known_files_in_both_roots()
        {
            InDiagnostics(root =>
            {
                foreach (var relative in new[] { "dwg-mcp", "Dwg" })
                {
                    var product = Path.Combine(root, "Bimwright", relative);
                    Directory.CreateDirectory(product);
                    File.WriteAllText(Path.Combine(product, "debug.log"), new string('x', 100000) + "\nrecent-tail\n");
                    SetSize(Path.Combine(product, "dwg-mcp-calls.jsonl"), BoundedLogFile.RecordGroupBytes + 1);
                    File.WriteAllText(Path.Combine(product, "drawing.jsonl"), "preserve");
                    File.WriteAllText(Path.Combine(product, "dwgmcp.config.json"), "config");
                    Directory.CreateDirectory(Path.Combine(product, "baked"));
                    File.WriteAllText(Path.Combine(product, "baked", "bake.db"), "db");
                }
                var current = Path.Combine(root, "Bimwright", "dwg-mcp");
                var diagnostics = Path.Combine(current, "dwg-mcp.log");
                File.WriteAllText(diagnostics, new string('x', (int)DiagnosticLog.FileBytes + 100) + "\ncurrent-tail\n");
                File.WriteAllText(diagnostics + ".1", new string('x', (int)DiagnosticLog.FileBytes + 100) + "\nbackup-tail\n");
                DiagnosticLog.MaintainLegacyLogs();
                Assert.True(DiagnosticLog.Flush(10000));
                foreach (var relative in new[] { "dwg-mcp", "Dwg" })
                {
                    var product = Path.Combine(root, "Bimwright", relative);
                    Assert.InRange(new FileInfo(Path.Combine(product, "debug.log")).Length, 1, 64 * 1024);
                    Assert.Contains("recent-tail", File.ReadAllText(Path.Combine(product, "debug.log")));
                    Assert.Empty(BoundedLogFile.Files(product, "dwg-mcp-calls"));
                    Assert.Equal("preserve", File.ReadAllText(Path.Combine(product, "drawing.jsonl")));
                    Assert.Equal("config", File.ReadAllText(Path.Combine(product, "dwgmcp.config.json")));
                    Assert.Equal("db", File.ReadAllText(Path.Combine(product, "baked", "bake.db")));
                }
                Assert.InRange(new FileInfo(diagnostics).Length, 1, DiagnosticLog.FileBytes);
                Assert.InRange(new FileInfo(diagnostics + ".1").Length, 1, DiagnosticLog.FileBytes);
                Assert.Contains("current-tail", File.ReadAllText(diagnostics));
                Assert.Contains("backup-tail", File.ReadAllText(diagnostics + ".1"));
            });
        }

        [Fact]
        public void Diagnostic_rotation_keeps_one_backup_and_never_exceeds_ten_MiB()
        {
            InDiagnostics(root =>
            {
                var product = Path.Combine(root, "Bimwright", "dwg-mcp");
                Directory.CreateDirectory(product);
                var path = Path.Combine(product, "dwg-mcp.log");
                SetSize(path, DiagnosticLog.FileBytes);
                File.WriteAllText(path + ".1", "old-backup");
                DiagnosticLog.Write("Rotate", "new-record");
                Assert.True(DiagnosticLog.Flush(5000));
                Assert.Equal(DiagnosticLog.FileBytes, new FileInfo(path + ".1").Length);
                Assert.Contains("new-record", File.ReadAllText(path));
                Assert.Equal(2, Directory.GetFiles(product).Length);
            });
        }

        [Fact]
        public void Queued_diagnostics_and_repeat_summaries_keep_the_captured_root()
        {
            InDiagnostics(root =>
            {
                var path = Path.Combine(root, "Bimwright", "dwg-mcp", "dwg-mcp.log");
                var secondProfile = Path.Combine(root, "second-profile");
                BoundedLogFile.WithLock(path, () =>
                {
                    DiagnosticLog.Write("CapturedRoot", "same-message");
                    DiagnosticLog.Write("CapturedRoot", "same-message");
                    DiagnosticLog.MaintainLegacyLogs();
                    DiagnosticLog.LocalAppDataOverride = secondProfile;
                    return true;
                });
                Assert.True(DiagnosticLog.Flush(5000));
                Assert.Contains("same-message", File.ReadAllText(path));
                Assert.Contains("[repeated=1]", File.ReadAllText(path));
                Assert.False(Directory.Exists(secondProfile));
            });
        }

        [Fact]
        public void CompactDiagnostics_retries_when_log_is_briefly_held_open()
        {
            if (!OperatingSystem.IsWindows()) return;

            InRoot(root =>
            {
                Directory.CreateDirectory(root);
                var path = Path.Combine(root, "debug.log");
                const long budget = 64 * 1024;
                var lastLine = WriteNumberedLog(path, 100 * 1024);
                Assert.True(new FileInfo(path).Length > budget);

                using var held = new ManualResetEventSlim(false);
                Exception holderError = null;
                var holder = new Thread(() =>
                {
                    try
                    {
                        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                        {
                            held.Set();
                            Thread.Sleep(30);
                        }
                    }
                    catch (Exception ex)
                    {
                        holderError = ex;
                        held.Set();
                    }
                })
                { IsBackground = true };

                holder.Start();
                try
                {
                    Assert.True(held.Wait(TimeSpan.FromSeconds(5)));
                    Assert.Null(holderError);
                    BoundedLogFile.CompactDiagnostics(path, budget);
                }
                finally
                {
                    Assert.True(holder.Join(TimeSpan.FromSeconds(5)));
                }

                Assert.Null(holderError);
                Assert.InRange(new FileInfo(path).Length, 1, budget);
                Assert.EndsWith(lastLine + "\n", File.ReadAllText(path));
                Assert.Empty(Directory.GetFiles(root, "*.compact-*"));
            });
        }

        [Fact]
        public void CompactDiagnostics_moves_tail_into_place_when_log_vanishes_during_retry()
        {
            if (!OperatingSystem.IsWindows()) return;

            InRoot(root =>
            {
                Directory.CreateDirectory(root);
                var path = Path.Combine(root, "debug.log");
                const long budget = 64 * 1024;
                var lastLine = WriteNumberedLog(path, 100 * 1024);
                Assert.True(new FileInfo(path).Length > budget);

                using var held = new ManualResetEventSlim(false);
                using var compactionFinished = new ManualResetEventSlim(false);
                Exception holderError = null;
                var holder = new Thread(() =>
                {
                    FileStream logHold = null;
                    FileStream tempHold = null;
                    try
                    {
                        // Hold the log with FileShare.Read so CompactDiagnostics can read it and write
                        // its .compact-* tail, while File.Replace fails on attempt 1.
                        logHold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                        held.Set();

                        // Once CompactDiagnostics finishes writing and closes its .compact-* file, hold
                        // that temp file too so neither File.Replace nor File.Move can succeed while we
                        // remove the log — leaving zero window where the log exists unlocked.
                        var deadline = Stopwatch.StartNew();
                        var spin = new SpinWait();
                        while (tempHold == null && !compactionFinished.IsSet && deadline.Elapsed < TimeSpan.FromSeconds(5))
                        {
                            foreach (var candidate in Directory.GetFiles(root, "*.compact-*"))
                            {
                                try
                                {
                                    tempHold = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.Read);
                                    break;
                                }
                                catch (IOException) { }
                            }
                            if (tempHold == null) spin.SpinOnce();
                        }

                        if (tempHold == null)
                            throw new TimeoutException("Timed out waiting to hold the .compact-* temp file.");

                        // Hold briefly so attempt 1 fails against the open handles (~20-30 ms total),
                        // then delete the log before releasing tempHold.
                        Thread.Sleep(20);

                        logHold.Dispose();
                        logHold = null;

                        var deleteDeadline = Stopwatch.StartNew();
                        while (File.Exists(path) && deleteDeadline.Elapsed < TimeSpan.FromSeconds(2))
                        {
                            try { File.Delete(path); }
                            catch (IOException) { spin.SpinOnce(); }
                        }
                        if (File.Exists(path))
                            throw new IOException("Expected log file to be deleted before releasing the temp file.");
                    }
                    catch (Exception ex)
                    {
                        holderError = ex;
                        held.Set();
                    }
                    finally
                    {
                        logHold?.Dispose();
                        tempHold?.Dispose();
                    }
                })
                { IsBackground = true };

                holder.Start();
                try
                {
                    Assert.True(held.Wait(TimeSpan.FromSeconds(5)));
                    Assert.Null(holderError);
                    BoundedLogFile.CompactDiagnostics(path, budget);
                }
                finally
                {
                    compactionFinished.Set();
                    Assert.True(holder.Join(TimeSpan.FromSeconds(5)));
                }

                Assert.Null(holderError);
                Assert.True(File.Exists(path));
                Assert.InRange(new FileInfo(path).Length, 1, budget);
                Assert.EndsWith(lastLine + "\n", File.ReadAllText(path));
                Assert.Empty(Directory.GetFiles(root, "*.compact-*"));
            });
        }

        [Fact]
        public void CompactDiagnostics_throws_and_keeps_log_when_log_stays_held_open()
        {
            if (!OperatingSystem.IsWindows()) return;

            InRoot(root =>
            {
                Directory.CreateDirectory(root);
                var path = Path.Combine(root, "debug.log");
                const long budget = 64 * 1024;
                WriteNumberedLog(path, 100 * 1024);
                var originalBytes = File.ReadAllBytes(path);
                Assert.True(originalBytes.Length > budget);

                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    Assert.Throws<IOException>(() => BoundedLogFile.CompactDiagnostics(path, budget));
                }

                Assert.Equal(originalBytes, File.ReadAllBytes(path));
                Assert.Empty(Directory.GetFiles(root, "*.compact-*"));
            });
        }

        [Fact]
        public void CompactDiagnosticsIfOversized_returns_true_only_when_oversized_and_keep_all_is_off()
        {
            var previousKeepAll = LogRetentionPolicy.KeepAllOverride;
            try
            {
                InRoot(root =>
                {
                    Directory.CreateDirectory(root);
                    var path = Path.Combine(root, "debug.log");
                    const long budget = 64 * 1024;

                    LogRetentionPolicy.KeepAllOverride = false;
                    Assert.False(BoundedLogFile.CompactDiagnosticsIfOversized(path, budget));

                    File.WriteAllText(path, "small line\n");
                    Assert.False(BoundedLogFile.CompactDiagnosticsIfOversized(path, budget));

                    WriteNumberedLog(path, 100 * 1024);
                    var oversizedLength = new FileInfo(path).Length;
                    Assert.True(oversizedLength > budget);

                    LogRetentionPolicy.KeepAllOverride = true;
                    Assert.False(BoundedLogFile.CompactDiagnosticsIfOversized(path, budget));
                    Assert.Equal(oversizedLength, new FileInfo(path).Length);

                    LogRetentionPolicy.KeepAllOverride = false;
                    Assert.True(BoundedLogFile.CompactDiagnosticsIfOversized(path, budget));
                    Assert.InRange(new FileInfo(path).Length, 1, budget);
                    Assert.False(BoundedLogFile.CompactDiagnosticsIfOversized(path, budget));
                });
            }
            finally { LogRetentionPolicy.KeepAllOverride = previousKeepAll; }
        }

        [Fact]
        public void MaintainGroupChanged_reports_true_only_on_rotation_or_prune()
        {
            InRoot(root =>
            {
                Assert.False(BoundedLogFile.MaintainGroupChanged(root, "journal"));

                Directory.CreateDirectory(root);
                var active = Path.Combine(root, "journal.jsonl");
                File.WriteAllText(active, "recent\n");
                Assert.False(BoundedLogFile.MaintainGroupChanged(root, "journal"));

                SetSize(active, BoundedLogFile.RecordFileBytes + 1);
                Assert.True(BoundedLogFile.MaintainGroupChanged(root, "journal"));
                Assert.False(BoundedLogFile.MaintainGroupChanged(root, "journal"));

                var expired = Path.Combine(root, "journal-20200101-000000.jsonl");
                File.WriteAllText(expired, "expired\n");
                File.SetLastWriteTimeUtc(expired, DateTime.UtcNow.AddDays(-40));
                Assert.True(BoundedLogFile.MaintainGroupChanged(root, "journal"));
                Assert.False(File.Exists(expired));
                Assert.False(BoundedLogFile.MaintainGroupChanged(root, "journal"));
            });
        }

        [Fact]
        public void Already_compacted_debug_log_produces_no_repeated_retained_tail_and_tags_role()
        {
            InMaintenanceClock((root, setNow) =>
            {
                var now = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
                setNow(now);
                var current = Path.Combine(root, "Bimwright", "dwg-mcp");
                var logPath = Path.Combine(current, "dwg-mcp.log");
                var legacyDir = Path.Combine(root, "Bimwright", "Dwg");
                Directory.CreateDirectory(legacyDir);
                var boundedLegacy = Path.Combine(legacyDir, "debug.log");
                File.WriteAllText(boundedLegacy, "already small line\n");

                // 1. Clean no-op startup with already-bounded legacy file stays quiet and stamps cooldown.
                DiagnosticLog.MaintainLegacyLogs("server");
                WaitMaintenanceIdle();
                Assert.False(File.Exists(logPath));
                Assert.True(File.Exists(Path.Combine(current, ".log-maintenance.stamp")));

                // 2. Oversized legacy file after cooldown expires compacts ONCE and emits Retained tail ONCE with role.
                now = now.AddHours(7);
                setNow(now);
                WriteNumberedLog(boundedLegacy, 100 * 1024);
                File.AppendAllText(boundedLegacy, "final-marker\n");
                DiagnosticLog.MaintainLegacyLogs("server");
                WaitMaintenanceIdle();
                Assert.InRange(new FileInfo(boundedLegacy).Length, 1, 64 * 1024);
                var firstLines = File.ReadAllLines(logPath);
                var retained = Assert.Single(firstLines, l => l.Contains("Retained tail from debug.log"));
                Assert.Contains("autocad=server [LegacyDiagnostics]", retained);
                Assert.Contains("final-marker", retained);

                // 3. Repeated startups after another 7 hours against <=64 KiB debug.log emit ZERO new lines.
                now = now.AddHours(7);
                setNow(now);
                DiagnosticLog.MaintainLegacyLogs("server");
                WaitMaintenanceIdle();
                Assert.Equal(firstLines.Length, File.ReadAllLines(logPath).Length);
            });
        }

        [Fact]
        public void Maintenance_stamp_enforces_cooldown_and_invalidates_immediately_when_keep_all_turns_off()
        {
            InMaintenanceClock((root, setNow) =>
            {
                var now = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
                setNow(now);
                var current = Path.Combine(root, "Bimwright", "dwg-mcp");
                Directory.CreateDirectory(current);

                // 1. Startup with KeepAll=true stamps cooldown with keep_all=1.
                LogRetentionPolicy.KeepAllOverride = true;
                DiagnosticLog.MaintainLegacyLogs("server");
                WaitMaintenanceIdle();

                // 2. Turning KeepAll OFF invalidates cooldown immediately and prunes without waiting 6h.
                var firstExpired = Path.Combine(current, "journal-20200101-000000.jsonl");
                File.WriteAllText(firstExpired, "expired-1\n");
                File.SetLastWriteTimeUtc(firstExpired, DateTime.UtcNow.AddDays(-40));
                LogRetentionPolicy.KeepAllOverride = false;
                now = now.AddMinutes(5);
                setNow(now);
                DiagnosticLog.MaintainLegacyLogs("server");
                WaitMaintenanceIdle();
                Assert.False(File.Exists(firstExpired));
                Assert.Contains("state=completed", DiagnosticLog.MaintenanceStatus);

                // 3. Another startup within 6h while KeepAll stays off skips re-scan via cooldown.
                var secondExpired = Path.Combine(current, "journal-20200102-000000.jsonl");
                File.WriteAllText(secondExpired, "expired-2\n");
                File.SetLastWriteTimeUtc(secondExpired, DateTime.UtcNow.AddDays(-40));
                now = now.AddMinutes(10);
                setNow(now);
                DiagnosticLog.MaintainLegacyLogs("server");
                WaitMaintenanceIdle();
                Assert.True(File.Exists(secondExpired));
                Assert.Contains("state=skipped", DiagnosticLog.MaintenanceStatus);
                Assert.Contains("reason=cooldown", DiagnosticLog.MaintenanceStatus);

                // 4. After 6 hours pass, maintenance runs again and prunes the archive.
                now = now.AddHours(6);
                setNow(now);
                DiagnosticLog.MaintainLegacyLogs("server");
                WaitMaintenanceIdle();
                Assert.False(File.Exists(secondExpired));
                Assert.Contains("state=completed", DiagnosticLog.MaintenanceStatus);
            });
        }

        [Fact]
        public void Failed_maintenance_never_stamps_cooldown_and_tags_role_on_log_maintenance()
        {
            if (!OperatingSystem.IsWindows()) return;

            InMaintenanceClock((root, setNow) =>
            {
                var now = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
                setNow(now);
                var current = Path.Combine(root, "Bimwright", "dwg-mcp");
                var logPath = Path.Combine(current, "dwg-mcp.log");
                var stampPath = Path.Combine(current, ".log-maintenance.stamp");
                Directory.CreateDirectory(current);
                var debug = Path.Combine(current, "debug.log");
                WriteNumberedLog(debug, 100 * 1024);
                File.SetAttributes(debug, FileAttributes.ReadOnly);
                try
                {
                    DiagnosticLog.MaintainLegacyLogs("2026");
                    WaitMaintenanceIdle();
                    Assert.Contains("state=failed attempt=1/3", DiagnosticLog.MaintenanceStatus);
                    Assert.Contains("reason=access_denied", DiagnosticLog.MaintenanceStatus);
                    Assert.False(File.Exists(stampPath));
                    var failLine = Assert.Single(File.ReadAllLines(logPath), l => l.Contains("[LogMaintenance]"));
                    Assert.Contains("autocad=2026 [LogMaintenance]", failLine);
                }
                finally { File.SetAttributes(debug, FileAttributes.Normal); }

                // Re-running immediately at the exact same timestamp executes without waiting for cooldown.
                DiagnosticLog.MaintainLegacyLogs("2026");
                WaitMaintenanceIdle();
                Assert.Contains("state=completed attempt=1/3", DiagnosticLog.MaintenanceStatus);
                Assert.InRange(new FileInfo(debug).Length, 1, 64 * 1024);
                Assert.True(File.Exists(stampPath));
            });
        }

        [Fact]
        public void Held_maintenance_lock_skips_attempt_one_without_blocking_or_leaking_pending_count()
        {
            InMaintenanceClock((root, setNow) =>
            {
                var now = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
                setNow(now);
                LogRetentionPolicy.KeepAllOverride = true;
                var current = Path.Combine(root, "Bimwright", "dwg-mcp");
                var logPath = Path.Combine(current, "dwg-mcp.log");
                var stampPath = Path.Combine(current, ".log-maintenance.stamp");
                Directory.CreateDirectory(current);

                var lockPath = Path.Combine(current, ".log-maintenance.lock");
                using (var held = new Mutex(false, BoundedLogFile.MutexName(lockPath)))
                {
                    Assert.True(held.WaitOne(TimeSpan.FromSeconds(2)));
                    try
                    {
                        var sw = Stopwatch.StartNew();
                        DiagnosticLog.MaintainLegacyLogs("server");
                        WaitMaintenanceIdle();
                        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2));
                        Assert.Equal(0, DiagnosticLog.PendingMaintenance);
                        Assert.Contains("state=skipped", DiagnosticLog.MaintenanceStatus);
                        Assert.Contains("reason=in_progress", DiagnosticLog.MaintenanceStatus);
                        Assert.False(File.Exists(logPath));
                        Assert.False(File.Exists(stampPath));
                    }
                    finally { held.ReleaseMutex(); }
                }

                // Once released, the next startup runs normally and emits the notice.
                DiagnosticLog.MaintainLegacyLogs("server");
                WaitMaintenanceIdle();
                Assert.Equal(0, DiagnosticLog.PendingMaintenance);
                Assert.True(File.Exists(stampPath));
                var lines = File.ReadAllLines(logPath);
                Assert.Single(lines);
                Assert.Contains("autocad=server [LogRetention]", lines[0]);
            });
        }

        [Fact]
        public void Keep_all_notice_deduplicates_per_role_over_cooldown_and_reemits_when_log_is_absent()
        {
            InMaintenanceClock((root, setNow) =>
            {
                var now = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
                setNow(now);
                LogRetentionPolicy.KeepAllOverride = true;
                var current = Path.Combine(root, "Bimwright", "dwg-mcp");
                var logPath = Path.Combine(current, "dwg-mcp.log");
                Directory.CreateDirectory(current);

                // 1. First server startup logs [LogRetention] once with role=server.
                DiagnosticLog.MaintainLegacyLogs("server");
                WaitMaintenanceIdle();
                var lines1 = File.ReadAllLines(logPath);
                Assert.Single(lines1);
                Assert.Contains("autocad=server [LogRetention]", lines1[0]);

                // 2. Second server startup within 6h cooldown emits ZERO lines.
                now = now.AddMinutes(10);
                setNow(now);
                DiagnosticLog.MaintainLegacyLogs("server");
                WaitMaintenanceIdle();
                Assert.Single(File.ReadAllLines(logPath));

                // 3. Different role ("2026") within 6h gets its own single [LogRetention] notice.
                now = now.AddMinutes(5);
                setNow(now);
                DiagnosticLog.MaintainLegacyLogs("2026");
                WaitMaintenanceIdle();
                var lines3 = File.ReadAllLines(logPath);
                Assert.Equal(2, lines3.Length);
                Assert.Contains("autocad=2026 [LogRetention]", lines3[1]);

                // 4. Repeat for "2026" within 6h emits ZERO lines.
                now = now.AddMinutes(5);
                setNow(now);
                DiagnosticLog.MaintainLegacyLogs("2026");
                WaitMaintenanceIdle();
                Assert.Equal(2, File.ReadAllLines(logPath).Length);

                // 5. If dwg-mcp.log is absent (fresh folder or just rotated) during cooldown, notice emits immediately.
                File.Delete(logPath);
                now = now.AddMinutes(5);
                setNow(now);
                DiagnosticLog.MaintainLegacyLogs("server");
                WaitMaintenanceIdle();
                var lines5 = File.ReadAllLines(logPath);
                Assert.Single(lines5);
                Assert.Contains("autocad=server [LogRetention]", lines5[0]);

                // 6. Past the 6h cooldown window, "server" emits [LogRetention] again.
                now = now.AddHours(7);
                setNow(now);
                DiagnosticLog.MaintainLegacyLogs("server");
                WaitMaintenanceIdle();
                var lines6 = File.ReadAllLines(logPath);
                Assert.Equal(2, lines6.Length);
                Assert.Contains("autocad=server [LogRetention]", lines6[1]);
            });
        }

        private static void WaitMaintenanceIdle()
        {
            Assert.True(DiagnosticLog.Flush(10000));
            Assert.True(SpinWait.SpinUntil(() => DiagnosticLog.PendingMaintenance == 0, 10000), DiagnosticLog.MaintenanceStatus);
            Assert.True(DiagnosticLog.Flush(10000));
        }

        private static void InMaintenanceClock(Action<string, Action<DateTime>> test)
        {
            var previousRoot = DiagnosticLog.LocalAppDataOverride;
            var previousNow = DiagnosticLog.MaintenanceUtcNow;
            var previousCooldown = DiagnosticLog.MaintenanceCooldown;
            var previousKeepAll = LogRetentionPolicy.KeepAllOverride;
            var currentNow = DateTime.UtcNow;
            InRoot(root =>
            {
                WaitMaintenanceIdle();
                DiagnosticLog.LocalAppDataOverride = root;
                DiagnosticLog.MaintenanceUtcNow = () => currentNow;
                DiagnosticLog.MaintenanceCooldown = TimeSpan.FromHours(6);
                try { test(root, utc => currentNow = utc); }
                finally
                {
                    WaitMaintenanceIdle();
                    LogRetentionPolicy.KeepAllOverride = previousKeepAll;
                    DiagnosticLog.MaintenanceCooldown = previousCooldown;
                    DiagnosticLog.MaintenanceUtcNow = previousNow;
                    DiagnosticLog.LocalAppDataOverride = previousRoot;
                }
            });
        }

        private static string WriteNumberedLog(string path, int minimumBytes)
        {
            var builder = new StringBuilder(minimumBytes + 256);
            var lineNumber = 0;
            var lastLine = string.Empty;
            while (builder.Length < minimumBytes)
            {
                lastLine = "line-" + lineNumber.ToString("000000") + " " + new string('x', 80);
                builder.Append(lastLine).Append('\n');
                lineNumber++;
            }
            File.WriteAllText(path, builder.ToString());
            return lastLine;
        }

        private static void SetSize(string path, long size)
        {
            using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            stream.SetLength(size);
        }

        private static void InRoot(Action<string> test)
        {
            var root = Path.Combine(Path.GetTempPath(), "dwg-bounded-log-" + Guid.NewGuid().ToString("N"));
            try { test(root); }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        }

        private static async Task InRootAsync(Func<string, Task> test)
        {
            var root = Path.Combine(Path.GetTempPath(), "dwg-bounded-log-" + Guid.NewGuid().ToString("N"));
            try { await test(root); }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        }

        private static void InDiagnostics(Action<string> test)
        {
            Assert.True(DiagnosticLog.Flush(10000));
            var previous = DiagnosticLog.LocalAppDataOverride;
            InRoot(root =>
            {
                DiagnosticLog.LocalAppDataOverride = root;
                try { test(root); }
                finally { DiagnosticLog.Flush(10000); DiagnosticLog.LocalAppDataOverride = previous; }
            });
        }
    }
}
