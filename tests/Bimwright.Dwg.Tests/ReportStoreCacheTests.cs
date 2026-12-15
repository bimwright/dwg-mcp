using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Bimwright.Dwg.Plugin.Reports.Model;
using Bimwright.Dwg.Plugin.Reports.Storage;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    /// <summary>BW-REPORT-001 RC-PRF-01: a reload reads only report files that are new or changed.</summary>
    public sealed class ReportStoreCacheTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "dwg-report-cache-tests-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
        }

        private string WriteReportFile(int index, string summary = "synthetic")
        {
            Directory.CreateDirectory(_dir);
            var id = Guid.NewGuid().ToString("N");
            var report = new AgentReport { ReportId = id, TaskId = "task-" + index, Outcome = "completed", Summary = summary,
                CreatedUtc = "2026-12-15T00:00:00.0000000Z", UpdatedUtc = "2026-12-15T00:00:00.0000000Z" };
            var path = Path.Combine(_dir, new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc).AddSeconds(index)
                .ToString("yyyyMMdd'T'HHmmssfff'Z'") + "-" + id + ".json");
            File.WriteAllText(path, ReportJson.Serialize(report));
            return path;
        }

        // RC-PRF-01: with 500 cached files, adding one file opens and parses exactly that one file.
        [Fact]
        public void Reload_parses_only_new_or_changed_files()
        {
            var store = new ReportStore(_dir);
            for (var i = 0; i < 500; i++) WriteReportFile(i);
            Assert.Equal(500, store.LoadNewest().Count);
            Assert.Equal(500, store.ParsedFileCount);

            Assert.Equal(500, store.LoadNewest().Count);
            Assert.Equal(500, store.ParsedFileCount);

            WriteReportFile(500);
            Assert.Equal(500, store.LoadNewest().Count);
            Assert.Equal(501, store.ParsedFileCount);
        }

        // RC-PRF-01: a changed file (new length and write time) is read again; a deleted file leaves the list.
        [Fact]
        public void Reload_rereads_a_changed_file_and_drops_a_deleted_one()
        {
            var store = new ReportStore(_dir);
            var paths = Enumerable.Range(0, 3).Select(i => WriteReportFile(i)).ToList();
            Assert.Equal(3, store.LoadNewest().Count);

            File.WriteAllText(paths[2], ReportJson.Serialize(new AgentReport { ReportId = Guid.NewGuid().ToString("N"), TaskId = "t", Outcome = "completed",
                Summary = "changed and longer", CreatedUtc = "2026-12-15T00:00:00.0000000Z", UpdatedUtc = "2026-12-15T00:01:00.0000000Z" }));
            File.SetLastWriteTimeUtc(paths[2], DateTime.UtcNow.AddMinutes(1));
            File.Delete(paths[1]);
            var reports = store.LoadNewest();

            Assert.Equal(4, store.ParsedFileCount);
            Assert.Equal(2, reports.Count);
            Assert.Contains(reports, r => r.Summary == "changed and longer");
        }

        // RC-PRF-01: a file over the 8 MiB read cap is skipped without being read.
        [Fact]
        public void Files_over_the_read_cap_are_skipped_unread()
        {
            var logs = new List<string>();
            var store = new ReportStore(_dir, logs.Add);
            WriteReportFile(0);
            var large = Path.Combine(_dir, "29991231T000000000Z-" + Guid.NewGuid().ToString("N") + ".json");
            using (var stream = new FileStream(large, FileMode.CreateNew)) stream.SetLength(ReportStore.MaxReadBytes + 1);

            var reports = store.LoadNewest();
            store.LoadNewest();

            Assert.Single(reports);
            Assert.Equal(1, store.ParsedFileCount);
            Assert.Single(logs, l => l.Contains("larger than 8 MiB"));
        }

        // RC-SEC-02: ReportJson rejects JSON nested deeper than MaxDepth (32).
        [Fact]
        public void ReportJson_refuses_json_nested_deeper_than_32()
        {
            Newtonsoft.Json.Linq.JToken deep = new Newtonsoft.Json.Linq.JObject();
            for (var i = 0; i < 40; i++) deep = new Newtonsoft.Json.Linq.JObject { ["n"] = deep };
            var json = new Newtonsoft.Json.Linq.JObject { ["schema_version"] = 1, ["extra"] = deep }.ToString();
            Assert.False(ReportJson.TryDeserialize(json, out _, out var status));
            Assert.Equal(ReportJsonReadStatus.Corrupt, status);
        }

        // RC-PRF-01: overwriting the same report path with an equal-length payload invalidates the store cache.
        [Fact]
        public void Same_length_save_overwrite_invalidates_report_store_cache()
        {
            var store = new ReportStore(_dir);
            store.Save(new AgentReport { TaskId = "same", Outcome = "completed", Summary = "Alpha" });
            Assert.Equal("Alpha", Assert.Single(store.LoadNewest()).Summary);

            store.Save(new AgentReport { TaskId = "same", Outcome = "completed", Summary = "Bravo" });
            Assert.Equal("Bravo", Assert.Single(store.LoadNewest()).Summary);
        }

        [Fact]
        public void Delete_evicts_task_map_so_resaving_same_task_creates_fresh_report()
        {
            var store = new ReportStore(_dir);
            var session = Guid.NewGuid().ToString("N");
            var first = store.Save(new AgentReport
            {
                TaskId = "repeat-task",
                Outcome = "completed",
                Summary = "first",
                Source = new ReportSource { ClientSession = session }
            });
            Assert.Single(store.LoadNewest());

            store.Delete(first.ReportId);
            Assert.Empty(store.LoadNewest());

            var second = store.Save(new AgentReport
            {
                TaskId = "repeat-task",
                Outcome = "completed",
                Summary = "second",
                Source = new ReportSource { ClientSession = session }
            });
            Assert.False(second.Replaced);
            Assert.NotEqual(first.ReportId, second.ReportId);
            Assert.Equal("second", Assert.Single(store.LoadNewest()).Summary);
        }
    }
}
