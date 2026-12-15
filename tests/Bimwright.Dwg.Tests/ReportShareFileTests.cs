using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Reports.Model;
using Bimwright.Dwg.Plugin.Reports.Presentation;
using Bimwright.Dwg.Plugin.Reports.Storage;
using Bimwright.Dwg.Server;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    /// <summary>BW-REPORT-001 RC-SHR, RC-MAT-02, RC-SEC: .bwreport share files and imported storage for dwg-mcp.</summary>
    public sealed class ReportShareFileTests : IDisposable
    {
        private static readonly DateTime Now = new DateTime(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "dwg-report-share-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
        }

        private static AgentReport SampleLocalReport() => new AgentReport
        {
            ReportId = "0123456789abcdef0123456789abcdef",
            TaskId = "clash-l3",
            Outcome = "completed",
            Summary = "Found 2 text overlaps on Level 3",
            Body = "## Level 3\nCheck [2 labels](dwg:#0).",
            CreatedUtc = "2026-12-15T09:00:00.0000000Z",
            UpdatedUtc = "2026-12-15T09:05:00.0000000Z",
            Source = new ReportSource
            {
                ClientSession = Guid.NewGuid().ToString("N"),
                TargetId = "autocad-2026-4321",
                Pid = 4321,
                AcadYear = 2026,
                ProcessStartUtc = "2026-12-15T08:00:00.0000000Z"
            },
            Documents =
            {
                new ReportDocument
                {
                    Ref = "d0",
                    Token = "doc-token-1",
                    Title = "Plan_L3.dwg",
                    Path = @"C:\Projects\TowerA\Plan_L3.dwg",
                    MatchName = "Plan_L3"
                }
            },
            Links =
            {
                new ReportLink
                {
                    Label = "2 labels",
                    Doc = "d0",
                    Entities =
                    {
                        new ReportEntity { Handle = "7F5AD", Type = "MText", Layer = "A-ANNO", Space = "*Model_Space" },
                        new ReportEntity { Handle = "2A4F", Type = "DBText", Layer = "A-ANNO", Space = "*Model_Space" }
                    }
                }
            },
            Changes = new ReportChanges
            {
                Calls =
                {
                    new ReportCallReference
                    {
                        CallId = Guid.NewGuid().ToString("N"),
                        ClientSession = Guid.NewGuid().ToString("N"),
                        DrawingKey = new string('a', 64),
                        Tool = "update_texts",
                        CaptureStatus = "stored"
                    }
                }
            }
        };

        private static JObject ParseRaw(string json)
        {
            using var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None };
            return (JObject)JToken.ReadFrom(reader);
        }

        private static JObject Package(string product = "dwg-mcp", int formatVersion = 1, int schemaVersion = 1, string note = "Check L3")
        {
            var exported = ReportShareFile.Export(SampleLocalReport(), "Nguyen Van A", note, Now);
            Assert.Equal(ReportShareError.None, exported.Error);
            var root = ParseRaw(Encoding.UTF8.GetString(exported.Bytes));
            root["product"] = product;
            root["format_version"] = formatVersion;
            root["report"]["schema_version"] = schemaVersion;
            return root;
        }

        private static ReportImportResult Import(JObject root) =>
            ReportShareFile.Parse(new UTF8Encoding(false).GetBytes(root.ToString(Formatting.None)), Now);

        // RC-SHR-01, RC-SHR-03: export strips local tokens/paths/changes/session info and masks secrets safely.
        [Fact]
        public void Export_strips_local_fields_keeps_acad_year_and_masks_secrets()
        {
            var report = SampleLocalReport();
            report.Summary = "Checked token ghp_1234567890abcdef1234567890abcdef1234";
            report.Body = "Key ghp_1234567890abcdef1234567890abcdef1234(not-a-link) and [2 labels](dwg:#0)";

            var result = ReportShareFile.Export(report, "Lead ghp_1234567890abcdef1234567890abcdef1234", "Note", Now);

            Assert.Equal(ReportShareError.None, result.Error);
            Assert.NotNull(result.Bytes);
            Assert.False(result.Bytes.Length >= 3 && result.Bytes[0] == 0xEF && result.Bytes[1] == 0xBB && result.Bytes[2] == 0xBF);
            Assert.DoesNotContain("ghp_1234567890", result.SuggestedFileName, StringComparison.Ordinal);

            var text = Encoding.UTF8.GetString(result.Bytes);
            Assert.DoesNotContain("ghp_1234567890", text, StringComparison.Ordinal);
            Assert.DoesNotContain("doc-token-1", text, StringComparison.Ordinal);
            Assert.DoesNotContain(@"C:\\Projects\\TowerA", text, StringComparison.Ordinal);
            Assert.DoesNotContain("autocad-2026-4321", text, StringComparison.Ordinal);
            Assert.DoesNotContain("update_texts", text, StringComparison.Ordinal);

            var root = ParseRaw(text);
            Assert.Equal("bimwright-report", root.Value<string>("format"));
            Assert.Equal(1, root.Value<int>("format_version"));
            Assert.Equal("dwg-mcp", root.Value<string>("product"));
            Assert.Equal("2026-12-15T09:00:00.0000000Z", root["report"].Value<string>("created_utc"));
            Assert.Equal("2026-12-15T09:05:00.0000000Z", root["report"].Value<string>("updated_utc"));
            Assert.Equal(2026, root["report"]["source"].Value<int>("acad_year"));
            Assert.Null(root["report"]["source"]["client_session"]);
            Assert.Null(root["report"]["source"]["target_id"]);
            Assert.Null(root["report"]["source"]["pid"]);
            Assert.Null(root["report"]["source"]["process_start_utc"]);
            Assert.Null(root["report"]["documents"][0]["token"]);
            Assert.Null(root["report"]["documents"][0]["path"]);
            Assert.Equal("Plan_L3", root["report"]["documents"][0].Value<string>("match_name"));
            Assert.Null(root["report"]["changes"]);
            Assert.Contains("<secret>(not-a-link)", root["report"].Value<string>("body"));
        }

        // RC-SHR-02: exported filenames are masked and safe on Windows (reserved names, invalid chars, trailing dots, max 60).
        [Theory]
        [InlineData("CON", "2026-12-15_agent-report.bwreport")]
        [InlineData("nul.txt", "2026-12-15_agent-report.bwreport")]
        [InlineData("   ...  ", "2026-12-15_agent-report.bwreport")]
        [InlineData("Plan: L3 / A*B?. ", "2026-12-15_Plan L3 A B.bwreport")]
        public void FileName_sanitizes_reserved_and_invalid_names(string summary, string expected)
        {
            Assert.Equal(expected, ReportShareFile.FileName(summary, new DateTime(2026, 12, 15)));
        }

        [Fact]
        public void FileName_truncates_long_summary_and_masks_secrets()
        {
            var longName = ReportShareFile.FileName(new string('a', 100), new DateTime(2026, 12, 15));
            Assert.Equal("2026-12-15_" + new string('a', 60) + ".bwreport", longName);

            var secretName = ReportShareFile.FileName("Token ghp_1234567890abcdef1234567890abcdef1234", new DateTime(2026, 12, 15));
            Assert.DoesNotContain("ghp_1234567890", secretName, StringComparison.Ordinal);
        }

        // RC-SHR-05: product check, newer version check, and host-year tolerance.
        [Theory]
        [InlineData("rvt-mcp", "Revit")]
        [InlineData("nwd-mcp", "Navisworks")]
        [InlineData("ipt-mcp", "Inventor")]
        public void Import_rejects_other_products_with_their_host_name(string product, string host)
        {
            var res = Import(Package(product: product));
            Assert.Equal(ReportShareError.WrongProduct, res.Error);
            Assert.Equal(host, res.SourceHost);
        }

        [Fact]
        public void Import_rejects_newer_versions_and_accepts_other_autocad_years()
        {
            Assert.Equal(ReportShareError.NewerVersion, Import(Package(formatVersion: 2)).Error);
            Assert.Equal(ReportShareError.NewerVersion, Import(Package(schemaVersion: 2)).Error);

            var olderYear = Package();
            olderYear["report"]["source"]["acad_year"] = 2022;
            var res = Import(olderYear);
            Assert.Equal(ReportShareError.None, res.Error);
            Assert.Equal(2022, res.Report.Source.AcadYear);
            Assert.Equal("dwg-mcp", res.Report.Share.SourceProduct);
        }

        // RC-SEC-01..03: size cap before read, MaxDepth = 32, trailing tokens, limits, handles and doc refs.
        [Fact]
        public void Import_enforces_size_depth_syntax_and_limits()
        {
            Directory.CreateDirectory(_dir);
            var bigPath = Path.Combine(_dir, "big.bwreport");
            using (var s = new FileStream(bigPath, FileMode.CreateNew)) s.SetLength(ReportShareFile.MaxBytes + 1);
            Assert.Equal(ReportShareError.TooLarge, ReportShareFile.Read(bigPath, Now).Error);

            JToken deep = new JObject();
            for (var i = 0; i < 40; i++) deep = new JObject { ["n"] = deep };
            var nested = Package();
            nested["extra"] = deep;
            Assert.Equal(ReportShareError.InvalidFormat, Import(nested).Error);

            var trailing = new UTF8Encoding(false).GetBytes(Package().ToString(Formatting.None) + " trailing");
            Assert.Equal(ReportShareError.InvalidFormat, ReportShareFile.Parse(trailing, Now).Error);

            var badRef = Package();
            badRef["report"]["links"][0]["doc"] = "d99";
            Assert.Equal(ReportShareError.Invalid, Import(badRef).Error);

            var badHandle = Package();
            badHandle["report"]["links"][0]["entities"][0]["handle"] = "NOT-HEX";
            Assert.Equal(ReportShareError.Invalid, Import(badHandle).Error);

            var zeroHandle = Package();
            zeroHandle["report"]["links"][0]["entities"][0]["handle"] = "0";
            Assert.Equal(ReportShareError.Invalid, Import(zeroHandle).Error);

            var longHandle = Package();
            longHandle["report"]["links"][0]["entities"][0]["handle"] = new string('A', 17);
            Assert.Equal(ReportShareError.Invalid, Import(longHandle).Error);

            var badFrom = Package();
            badFrom["shared_by"] = "Line1\nLine2";
            Assert.Equal(ReportShareError.Invalid, Import(badFrom).Error);

            var longFrom = Package();
            longFrom["shared_by"] = new string('a', 81);
            Assert.Equal(ReportShareError.Invalid, Import(longFrom).Error);

            Assert.Equal(ReportShareError.Invalid, ReportShareFile.Export(SampleLocalReport(), "Lead", new string('x', 501), Now).Error);
            var badNote = Package();
            badNote["shared_note"] = new string('x', 501);
            Assert.Equal(ReportShareError.Invalid, Import(badNote).Error);

            var tooManyDocs = Package();
            var docs = (JArray)tooManyDocs["report"]["documents"];
            for (var i = 1; i <= 32; i++) docs.Add(new JObject { ["ref"] = "d" + i, ["title"] = "D" + i });
            Assert.Equal(ReportShareError.Invalid, Import(tooManyDocs).Error);

            var dupDocRef = Package();
            ((JArray)dupDocRef["report"]["documents"]).Add(new JObject { ["ref"] = "d0", ["title"] = "Dup" });
            Assert.Equal(ReportShareError.Invalid, Import(dupDocRef).Error);

            var tooManyLinks = Package();
            var links = (JArray)tooManyLinks["report"]["links"];
            for (var i = 1; i <= 300; i++)
                links.Add(new JObject { ["label"] = "L" + i, ["doc"] = "d0", ["entities"] = new JArray { new JObject { ["handle"] = "A1", ["type"] = "Line" } } });
            Assert.Equal(ReportShareError.Invalid, Import(tooManyLinks).Error);

            var tooManyPerLink = Package();
            var ents = (JArray)tooManyPerLink["report"]["links"][0]["entities"];
            for (var i = 1; i <= 500; i++) ents.Add(new JObject { ["handle"] = (i + 1).ToString("X"), ["type"] = "Line" });
            Assert.Equal(ReportShareError.Invalid, Import(tooManyPerLink).Error);

            var tooManyTotal = Package();
            var manyLinks = new JArray();
            for (var i = 0; i < 5; i++)
            {
                var arr = new JArray();
                for (var j = 0; j < 401; j++) arr.Add(new JObject { ["handle"] = (j + 1).ToString("X"), ["type"] = "Line" });
                manyLinks.Add(new JObject { ["label"] = "G" + i, ["doc"] = "d0", ["entities"] = arr });
            }
            tooManyTotal["report"]["links"] = manyLinks;
            Assert.Equal(ReportShareError.Invalid, Import(tooManyTotal).Error);

            var hugeBody = Package();
            hugeBody["report"]["body"] = new string('b', ReportLimits.BodyBytes + 1);
            Assert.Equal(ReportShareError.Invalid, Import(hugeBody).Error);

            // RC-SEC-02: malformed syntax, non-object root, invalid UTF-8, bad versions, unknown product, UTF-8 BOM accepted.
            Assert.Equal(ReportShareError.InvalidFormat, ReportShareFile.Parse(Encoding.UTF8.GetBytes("{not json"), Now).Error);
            Assert.Equal(ReportShareError.InvalidFormat, ReportShareFile.Parse(Encoding.UTF8.GetBytes("[]"), Now).Error);
            Assert.Equal(ReportShareError.InvalidFormat, ReportShareFile.Parse(new byte[] { 0xFF, 0xFE, 0x00 }, Now).Error);
            Assert.Equal(ReportShareError.InvalidFormat, Import(Package(formatVersion: 0)).Error);
            Assert.Equal(ReportShareError.InvalidFormat, Import(Package(product: "unknown-mcp")).Error);
            var withBom = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(new UTF8Encoding(false).GetBytes(Package().ToString(Formatting.None))).ToArray();
            Assert.Equal(ReportShareError.None, ReportShareFile.Parse(withBom, Now).Error);

            // Export rejects missing report_id rather than inventing a random one.
            var missingId = SampleLocalReport();
            missingId.ReportId = null;
            Assert.Equal(ReportShareError.Invalid, ReportShareFile.Export(missingId, "", "", Now).Error);
        }

        // RC-SHR-03, RC-SHR-04: re-exporting an imported report preserves SourceReportId so forwarding deduplicates.
        [Fact]
        public void Reexporting_an_imported_report_preserves_source_report_id_for_deduplication()
        {
            var store = new ReportStore(_dir);
            var original = SampleLocalReport();
            var firstPkg = ReportShareFile.Export(original, "Lead A", "First note", Now);
            Assert.Equal(ReportShareError.None, firstPkg.Error);
            var saved = store.SaveImported(ReportShareFile.Parse(firstPkg.Bytes, Now).Report);
            Assert.NotEqual(original.ReportId, saved.ReportId);

            var stored = Assert.Single(store.LoadNewest());
            var forwarded = ReportShareFile.Export(stored, "Reviewer B", "Forwarded note", Now.AddMinutes(5));
            Assert.Equal(ReportShareError.None, forwarded.Error);
            var forwardedRoot = ParseRaw(Encoding.UTF8.GetString(forwarded.Bytes));
            Assert.Equal(original.ReportId, forwardedRoot["report"].Value<string>("report_id"));

            var reimported = store.SaveImported(ReportShareFile.Parse(forwarded.Bytes, Now.AddMinutes(6)).Report);
            Assert.True(reimported.Replaced);
            Assert.Equal(saved.ReportId, reimported.ReportId);
            Assert.Equal("Forwarded note", Assert.Single(store.LoadNewest()).Share.SharedNote);
        }

        // RC-SEC-04: external URLs, images and HTML in an imported report stay plain text in MarkdownLiteParser.
        [Fact]
        public void Imported_body_treats_html_and_external_urls_as_plain_text()
        {
            var report = SampleLocalReport();
            report.Body = "See [site](https://example.com) and ![img](https://example.com/a.png) and <script>alert(1)</script> and [2 labels](dwg:#0).";
            var exported = ReportShareFile.Export(report, "Lead", "", Now);
            var imported = ReportShareFile.Parse(exported.Bytes, Now).Report;

            var parsed = MarkdownLiteParser.Parse(imported.Body, ReportParseMode.Stored, imported.Links.Count);
            var plain = parsed.ToPlainText();
            Assert.Contains("https://example.com", plain);
            Assert.Contains("<script>alert(1)</script>", plain);
            var onlyLink = Assert.Single(parsed.Links);
            Assert.Equal("2 labels", onlyLink.Label);
            Assert.Equal("dwg:#0", onlyLink.Target);
        }

        // RC-SHR-04: local reports omit "share"; imported reports store under imported\, deduplicate, refresh timestamp, prune at 200, survive retention, and are deleted by Delete.
        [Fact]
        public void Store_separates_imported_reports_replaces_duplicates_and_prunes_at_200()
        {
            var localJson = ReportJson.Serialize(SampleLocalReport());
            Assert.DoesNotContain("\"share\"", localJson, StringComparison.Ordinal);

            var store = new ReportStore(_dir);
            var first = store.SaveImported(Import(Package(note: "first")).Report);
            Assert.False(first.Replaced);
            Assert.NotNull(store.ImportedPath(first.ReportId));

            var again = store.SaveImported(Import(Package(note: "second")).Report);
            Assert.True(again.Replaced);
            Assert.Equal(first.ReportId, again.ReportId);
            Assert.Equal("second", Assert.Single(store.LoadNewest()).Share.SharedNote);

            // Retention touches reports\ only, never reports\imported\.
            var impPath = store.ImportedPath(first.ReportId);
            File.SetLastWriteTimeUtc(impPath, Now.AddYears(-5));
            ReportRetention.Cleanup(_dir, TimeSpan.FromDays(1), Now, null);
            Assert.True(File.Exists(impPath));

            // Delete ignores whitespace-padded IDs and removes valid imported reports cleanly.
            store.Delete(" " + first.ReportId + " ");
            Assert.Single(store.LoadNewest());
            store.Delete(first.ReportId);
            Assert.Empty(store.LoadNewest());
            Assert.Null(store.ImportedPath(first.ReportId));
        }

        // RC-SHR-04: re-importing an old imported report refreshes its timestamp filename so it stays in the top 500.
        [Fact]
        public void Reimporting_an_old_report_refreshes_its_filename_so_it_stays_in_top_500()
        {
            var store = new ReportStore(_dir);
            var importedDir = Path.Combine(_dir, "imported");
            Directory.CreateDirectory(importedDir);
            var oldId = Guid.NewGuid().ToString("N");
            var oldReport = Import(Package(note: "first")).Report;
            oldReport.ReportId = oldId;
            var oldPath = Path.Combine(importedDir, "20250101T000000000Z-" + oldId + ".json");
            File.WriteAllText(oldPath, ReportJson.Serialize(oldReport));

            Directory.CreateDirectory(_dir);
            for (var i = 0; i < 500; i++)
            {
                var id = Guid.NewGuid().ToString("N");
                var local = new AgentReport
                {
                    ReportId = id, TaskId = "t-" + i, Outcome = "completed", Summary = "Local " + i,
                    CreatedUtc = "2026-01-01T00:00:00.0000000Z", UpdatedUtc = "2026-01-01T00:00:00.0000000Z"
                };
                var localPath = Path.Combine(_dir, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(i)
                    .ToString("yyyyMMdd'T'HHmmssfff'Z'") + "-" + id + ".json");
                File.WriteAllText(localPath, ReportJson.Serialize(local));
            }
            Assert.DoesNotContain(store.LoadNewest(500), r => r.ReportId == oldId);

            var updated = store.SaveImported(Import(Package(note: "refreshed")).Report);
            Assert.True(updated.Replaced);
            Assert.Equal(oldId, updated.ReportId);
            Assert.False(File.Exists(oldPath));
            Assert.Equal("refreshed", store.LoadNewest(500).Single(r => r.ReportId == oldId).Share.SharedNote);
        }

        // RC-SHR-04: past 200 imported files the oldest is removed.
        [Fact]
        public void Imported_folder_keeps_the_newest_200()
        {
            var store = new ReportStore(_dir);
            var imported = Path.Combine(_dir, "imported");
            Directory.CreateDirectory(imported);
            for (var i = 0; i < 200; i++)
            {
                var report = Import(Package()).Report;
                report.ReportId = Guid.NewGuid().ToString("N");
                report.Share.SourceReportId = Guid.NewGuid().ToString("N");
                File.WriteAllText(Path.Combine(imported, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(i)
                    .ToString("yyyyMMdd'T'HHmmssfff'Z'") + "-" + report.ReportId + ".json"), ReportJson.Serialize(report));
            }
            var oldest = Directory.GetFiles(imported).OrderBy(p => Path.GetFileName(p), StringComparer.Ordinal).First();

            var saved = store.SaveImported(Import(Package()).Report);

            Assert.Equal(200, Directory.GetFiles(imported, "*.json").Length);
            Assert.False(File.Exists(oldest));
            Assert.NotNull(store.ImportedPath(saved.ReportId));
        }

        // RC-PRF-03: local saves and background imports use separate gates and remain consistent under concurrency.
        [Fact]
        public async Task Concurrent_local_saves_and_imports_remain_consistent()
        {
            var store = new ReportStore(_dir);
            var localWriter = Task.Run(() =>
            {
                for (var i = 0; i < 25; i++)
                    store.Save(new AgentReport { TaskId = "local-" + i, Outcome = "completed", Summary = "Local " + i });
            });
            var importWriter = Task.Run(() =>
            {
                for (var i = 0; i < 15; i++)
                {
                    var pkg = Package(note: "note " + i);
                    pkg["report"]["report_id"] = Guid.NewGuid().ToString("N");
                    store.SaveImported(Import(pkg).Report);
                }
            });
            var reader = Task.Run(() =>
            {
                for (var i = 0; i < 20; i++) store.LoadNewest();
            });
            await Task.WhenAll(localWriter, importWriter, reader);

            Assert.Equal(40, store.LoadNewest().Count);
        }

        // RC-SEC-05: dwg_get_report_history (ReportHistoryLookup) and ReportStore.Exists never see imported reports.
        [Fact]
        public void Agent_report_tools_do_not_find_an_imported_report()
        {
            var store = new ReportStore(_dir);
            var saved = store.SaveImported(Import(Package()).Report);

            Assert.False(store.Exists(saved.ReportId));
            Assert.Null(store.ReadById(saved.ReportId, out _));
            var lookup = new ReportHistoryLookup(store, new ChangeHistoryCapture(Path.Combine(_dir, "db")));
            Assert.Equal("report_not_found", lookup.Read(saved.ReportId, null, null, 10).Value<string>("status"));
        }

        // RC-SHR-04: ReportFolderWatcher watches reports\imported\ too.
        [Fact]
        public void Folder_watcher_detects_new_files_in_imported_subdirectory()
        {
            Directory.CreateDirectory(_dir);
            using var changed = new ManualResetEventSlim();
            using var watcher = new ReportFolderWatcher(_dir);
            watcher.Changed += (_, __) => changed.Set();

            var store = new ReportStore(_dir);
            store.SaveImported(Import(Package()).Report);

            Assert.True(changed.Wait(TimeSpan.FromSeconds(5)));
        }

        // RC-MAT-02: drawing name normalization, degenerate path fallback, imported-only name matching, and entity type guard.
        [Theory]
        [InlineData("Plan_L3.dwg", @"C:\Projects\Plan_L3.dwg", "Plan_L3")]
        [InlineData("Plan_L3.DWG", @"\\server\share\Sub\Plan_L3.dwg", "Plan_L3")]
        [InlineData("Plan_L3.dwg", @"C:\", "Plan_L3")]
        [InlineData("Plan_L3.dwg", @"\\server\", "Plan_L3")]
        [InlineData("Drawing1.dwg", null, "Drawing1")]
        public void Match_name_uses_drawing_filename_and_handles_degenerate_paths(string title, string path, string expected)
        {
            Assert.Equal(expected, ReportMatchName.ForDrawing(title, path));
        }

        [Fact]
        public void Only_an_imported_document_matches_by_name_and_entity_type_guard_rejects_mismatches()
        {
            var active = new ActiveDocumentIdentity { Token = "tok-b", Path = @"D:\Other\Plan_L3.dwg", Title = "Plan_L3.dwg", MatchName = "Plan_L3" };
            Assert.True(ReportDocumentMatch.Matches(new ReportDocument { MatchName = "plan_l3.dwg" }, active));
            Assert.False(ReportDocumentMatch.Matches(new ReportDocument { Token = "tok-a", Path = @"C:\Old\Plan_L3.dwg", MatchName = "Plan_L3" }, active));
            Assert.False(ReportDocumentMatch.Matches(new ReportDocument { MatchName = "Plan_L4" }, active));

            Assert.True(ReportEntityMatch.TypeMatches("MText", "MText"));
            Assert.True(ReportEntityMatch.TypeMatches("MText", "mtext"));
            Assert.False(ReportEntityMatch.TypeMatches("MText", "Line"));
            Assert.False(ReportEntityMatch.TypeMatches("MText", null));
            Assert.True(ReportEntityMatch.TypeMatches(null, "Line"));
        }

        // RC-UI-01: PluginSettings.SaveReportsShareFrom round-trips, clears blank, and rejects invalid values.
        [Fact]
        public void Reports_share_from_setting_roundtrips_clears_and_rejects_invalid_values()
        {
            Directory.CreateDirectory(_dir);
            var savedOverride = PluginSettings.FilePathOverride;
            PluginSettings.FilePathOverride = Path.Combine(_dir, "settings.json");
            try
            {
                Assert.Equal("", PluginSettings.LoadReportsShareFrom());
                Assert.True(PluginSettings.SaveReportsShareFrom("  Nguyen Van A  ", out var error), error);
                Assert.Equal("Nguyen Van A", PluginSettings.LoadReportsShareFrom());

                Assert.False(PluginSettings.SaveReportsShareFrom("line1\nline2", out error));
                Assert.NotNull(error);
                Assert.False(PluginSettings.SaveReportsShareFrom(new string('a', 81), out error));
                Assert.NotNull(error);
                Assert.Equal("Nguyen Van A", PluginSettings.LoadReportsShareFrom());

                Assert.True(PluginSettings.SaveReportsShareFrom("   ", out error), error);
                Assert.Equal("", PluginSettings.LoadReportsShareFrom());

                // Tampered multi-line value on disk is ignored safely on load.
                File.WriteAllText(PluginSettings.FilePathOverride, "{\"reportsShareFrom\":\"bad\\nline\"}");
                Assert.Equal("", PluginSettings.LoadReportsShareFrom());
            }
            finally { PluginSettings.FilePathOverride = savedOverride; }
        }
    }
}
