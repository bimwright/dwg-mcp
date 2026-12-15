using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Bimwright.Dwg.Plugin.Reports.Model;
using Bimwright.Dwg.Plugin.Reports.Presentation;
using Xunit;

namespace Bimwright.Dwg.Tests.Reports
{
    /// <summary>BW-REPORT-001: Share, Import and agent hand-off in the dwg-mcp Reports view model.</summary>
    public sealed class ReportsShareViewModelTests
    {
        private static AgentReport Local(string id, string token) => new AgentReport
        {
            ReportId = id, TaskId = "task-" + id, Summary = id, Outcome = "completed", CreatedUtc = "2026-12-15T09:00:00Z",
            Documents = { new ReportDocument { Ref = "d0", Token = token, Title = "Synthetic_" + token + ".dwg" } }
        };

        private static AgentReport Imported(string id, string matchName, bool withLink = true)
        {
            var report = new AgentReport
            {
                ReportId = id, TaskId = "task-" + id, Summary = id, Outcome = "completed", CreatedUtc = "2026-12-15T09:00:00Z",
                Source = new ReportSource { AcadYear = 2024 },
                Documents = { new ReportDocument { Ref = "d0", Title = matchName + ".dwg", MatchName = matchName } },
                Share = new ReportShare
                {
                    SourceProduct = "dwg-mcp", SourceReportId = "source-" + id, SharedBy = "Nguyen Van A",
                    SharedNote = "Check level 3", ImportedUtc = "2026-12-15T10:00:00.0000000Z"
                }
            };
            if (withLink)
            {
                report.Body = "Check [label](dwg:#0).";
                report.Links.Add(new ReportLink { Label = "label", Doc = "d0", Entities = { new ReportEntity { Handle = "7F5AD", Type = "MText" } } });
            }
            return report;
        }

        // RC-UI-02, RC-UI-04: import runs off the caller thread, opens the imported report and switches filter to All.
        [Fact]
        public async Task Import_runs_in_the_background_and_opens_the_imported_report_under_All()
        {
            var runtime = new FakeReportsRuntime
            {
                ActiveDocument = new ActiveDocumentIdentity { Token = "a", MatchName = "Local" },
                Reports = new[] { Local("one", "a") }
            };
            using var gate = new ManualResetEventSlim();
            using var vm = new ReportsViewModel(runtime, new FakeNavigation(), DisplayMode.Wide);
            await vm.RefreshAsync();
            runtime.Importer = path =>
            {
                gate.Wait(TimeSpan.FromSeconds(5));
                runtime.Reports = new[] { Local("one", "a"), Imported("imp", "Other") };
                return new ReportImportOutcome { ReportId = "imp" };
            };
            var callerThread = Thread.CurrentThread.ManagedThreadId;
            var import = vm.ImportAsync(new[] { @"C:\Synthetic\a.bwreport" });
            Assert.False(import.IsCompleted);
            gate.Set();
            await import.WaitAsync(TimeSpan.FromSeconds(5));
            await vm.PendingRefresh.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.NotEqual(callerThread, runtime.ImportThreadId);
            Assert.Equal("imp", vm.SelectedReport.ReportId);
            Assert.Equal(ReportFilter.All, vm.Filter);
            Assert.Equal(ReportStatusTone.Success, vm.StatusTone);
            Assert.True(vm.SelectedDetail.IsImported);
            Assert.Contains("2024", vm.SelectedDetail.CreatedOnText);
            Assert.Equal("Check level 3", vm.SelectedDetail.SharedNote);
        }

        // RC-SHR-04: re-importing a shared report with updated ImportedUtc/SharedNote/SharedBy refreshes SelectedDetail even when UpdatedUtc is unchanged.
        [Fact]
        public async Task Reimport_with_same_UpdatedUtc_refreshes_selected_detail_when_ImportedUtc_changes()
        {
            var initial = Imported("imp", "Plan_L3");
            initial.UpdatedUtc = "2026-12-15T09:05:00.0000000Z";
            var updated = Imported("imp", "Plan_L3");
            updated.UpdatedUtc = "2026-12-15T09:05:00.0000000Z";
            updated.Share.SharedBy = "Reviewer B";
            updated.Share.SharedNote = "Updated note";
            updated.Share.ImportedUtc = "2026-12-15T11:00:00.0000000Z";

            var runtime = new FakeReportsRuntime
            {
                ActiveDocument = new ActiveDocumentIdentity { Token = "a", MatchName = "Plan_L3" },
                Reports = new[] { initial }
            };
            runtime.Importer = _ =>
            {
                runtime.Reports = new[] { updated };
                return new ReportImportOutcome { ReportId = "imp", Replaced = true };
            };
            using var vm = new ReportsViewModel(runtime, new FakeNavigation(), DisplayMode.Wide);
            await vm.RefreshAsync();
            Assert.Equal("Check level 3", vm.SelectedDetail.SharedNote);

            await vm.ImportAsync(new[] { @"C:\Synthetic\reimport.bwreport" });
            await vm.PendingRefresh.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal("Reviewer B", vm.SelectedDetail.SharedBy);
            Assert.Equal("Updated note", vm.SelectedDetail.SharedNote);
        }

        // RC-UI-02: at most 20 files per import; extras and refused files count as skipped, never offering agent prompt.
        [Fact]
        public async Task Import_reads_at_most_20_files_and_refused_import_never_offers_agent_prompt()
        {
            var runtime = new FakeReportsRuntime();
            runtime.Importer = path => path.EndsWith("bad", StringComparison.Ordinal)
                ? new ReportImportOutcome { Error = ReportShareError.WrongProduct, SourceHost = "Revit" }
                : new ReportImportOutcome { ReportId = "id-" + path };
            using var vm = new ReportsViewModel(runtime, new FakeNavigation(), DisplayMode.Wide);

            var paths = Enumerable.Range(0, 22).Select(i => i < 2 ? "file" + i + ".bad" : "file" + i).ToList();
            await vm.ImportAsync(paths);
            Assert.Equal(20, runtime.ImportedPaths.Count);
            Assert.Equal(ReportStatusTone.Warning, vm.StatusTone);
            Assert.False(vm.StatusOffersAgentPrompt);

            await vm.ImportAsync(new[] { "only.bad" });
            Assert.Contains("Revit", vm.StatusText);
            Assert.Equal(ReportStatusTone.Error, vm.StatusTone);
            Assert.False(vm.StatusOffersAgentPrompt);
        }

        // RC-UI-01, RC-UI-04: export runs off caller thread, pins snapshot, remembers From only on success, differentiates errors.
        [Fact]
        public async Task Export_pins_snapshot_remembers_from_only_on_success_and_reports_specific_errors()
        {
            var first = Local("one", "a");
            var second = Local("two", "a");
            var runtime = new FakeReportsRuntime
            {
                ActiveDocument = new ActiveDocumentIdentity { Token = "a" },
                Reports = new[] { first, second }
            };
            using var vm = new ReportsViewModel(runtime, new FakeNavigation(), DisplayMode.Wide);
            await vm.RefreshAsync();
            vm.SelectedReport = vm.Reports.Single(r => r.ReportId == "two");

            using var exportGate = new ManualResetEventSlim();
            runtime.Exporter = () => exportGate.Wait(TimeSpan.FromSeconds(5));
            var exportCaller = Thread.CurrentThread.ManagedThreadId;
            var exportTask = vm.ExportAsync(first, @"C:\Synthetic\out\pinned.bwreport", "Nguyen Van A", "Check");
            Assert.False(exportTask.IsCompleted);
            exportGate.Set();
            await exportTask.WaitAsync(TimeSpan.FromSeconds(5));
            runtime.Exporter = null;
            Assert.NotEqual(exportCaller, runtime.ExportThreadId);
            Assert.Equal("one", Assert.Single(runtime.Exports).Report.ReportId);
            Assert.Equal("Nguyen Van A", vm.SharedBy);
            Assert.Equal(ReportStatusTone.Success, vm.StatusTone);

            // Secrets pasted into From are masked before persisting to settings.
            await vm.ExportAsync(first, @"C:\Synthetic\out\secret.bwreport", "Lead ghp_1234567890abcdef1234567890abcdef1234", "");
            Assert.DoesNotContain("ghp_1234567890", vm.SharedBy, StringComparison.Ordinal);
            Assert.Contains("<secret>", vm.SharedBy, StringComparison.Ordinal);

            runtime.ExportResult = ReportShareError.WriteFailed;
            await vm.ExportAsync(@"C:\Synthetic\out\fail.bwreport", "Should Not Save", "");
            Assert.Contains("<secret>", vm.SharedBy, StringComparison.Ordinal);
            Assert.Equal(ReportStatusTone.Error, vm.StatusTone);

            runtime.ExportResult = ReportShareError.TooLarge;
            await vm.ExportAsync(@"C:\Synthetic\out\big.bwreport", "", "");
            Assert.Contains("2 MB", vm.StatusText);

            runtime.ExportResult = ReportShareError.Invalid;
            await vm.ExportAsync(@"C:\Synthetic\out\bad.bwreport", "", "");
            Assert.Equal(ReportStatusTone.Error, vm.StatusTone);
        }

        // RC-AGT-01: banner, command and status prompt show only for imported reports with links; hide when any open drawing matches.
        [Fact]
        public async Task Rebind_banner_command_and_status_prompt_follow_imported_link_and_open_drawing_rules()
        {
            var runtime = new FakeReportsRuntime
            {
                ActiveDocument = new ActiveDocumentIdentity { Token = "a", MatchName = "Plan_L4" },
                Reports = new[] { Imported("imp", "Plan_L3"), Imported("nolinks", "Plan_L3", withLink: false), Local("loc", "a") }
            };
            runtime.ImportedFiles["imp"] = @"C:\Synthetic\reports\imported\20261215T100000000Z-imp.json";
            var nav = new FakeNavigation();
            using var vm = new ReportsViewModel(runtime, nav, DisplayMode.Wide);
            vm.Filter = ReportFilter.All;
            await vm.RefreshAsync();

            // Imported with links, mismatched drawing: banner visible, command enabled, prompt carries skill + full path.
            vm.SelectedReport = vm.Reports.Single(r => r.ReportId == "imp");
            Assert.NotNull(vm.RebindBannerText);
            Assert.Contains("Plan_L3", vm.RebindBannerText);
            Assert.Contains("Plan_L4", vm.RebindBannerText);
            Assert.True(vm.CopyAgentPromptCommand.CanExecute(null));
            vm.CopyAgentPromptCommand.Execute(null);
            Assert.Contains(ReportsViewModel.RebindSkillName, runtime.Copied);
            Assert.Contains(runtime.ImportedFiles["imp"], runtime.Copied);

            // Opening matching drawing in another MDI tab hides banner.
            runtime.OtherOpenDocuments.Add(new ActiveDocumentIdentity { Token = "b", MatchName = "plan_l3" });
            runtime.RaiseActiveChanged();
            Assert.Null(vm.RebindBannerText);

            // Missing entities (all gone or partial) on imported report with links offer prompt on status line.
            nav.Navigate(new ReportNavigationRequest());
            nav.Complete(new ReportNavigationResult { Outcome = ReportNavigationOutcome.EntitiesGone });
            Assert.True(vm.StatusOffersAgentPrompt);
            nav.Navigate(new ReportNavigationRequest());
            nav.Complete(new ReportNavigationResult { Outcome = ReportNavigationOutcome.Selected, SelectedCount = 1, MissingCount = 2, LayoutName = "Model" });
            Assert.True(vm.StatusOffersAgentPrompt);

            // Unlinked d0 (e.g. startup Drawing1.dwg) must not suppress RebindBannerText when links point at d1.
            var multiDoc = Imported("multi", "Drawing1");
            multiDoc.Documents.Add(new ReportDocument { Ref = "d1", Title = "Plan_L9.dwg", MatchName = "Plan_L9" });
            multiDoc.Links[0].Doc = "d1";
            var multiDetail = new ReportDetailViewModel(multiDoc, nav, _ => false, () => DateTime.Now);
            var multiBanner = multiDetail.RebindBannerText(new ActiveDocumentIdentity { Token = "a", MatchName = "Drawing1" });
            Assert.NotNull(multiBanner);
            Assert.Contains("Plan_L9", multiBanner);
            Assert.DoesNotContain("Drawing1, but Drawing1", multiBanner);

            // Linkless imported report: no banner, disabled command, no status prompt.
            vm.SelectedReport = vm.Reports.Single(r => r.ReportId == "nolinks");
            Assert.Null(vm.RebindBannerText);
            Assert.False(vm.CopyAgentPromptCommand.CanExecute(null));
            nav.Navigate(new ReportNavigationRequest());
            nav.Complete(new ReportNavigationResult { Outcome = ReportNavigationOutcome.EntitiesGone });
            Assert.False(vm.StatusOffersAgentPrompt);

            // Local report: no banner, disabled command, no status prompt.
            vm.SelectedReport = vm.Reports.Single(r => r.ReportId == "loc");
            Assert.Null(vm.RebindBannerText);
            Assert.False(vm.CopyAgentPromptCommand.CanExecute(null));
            nav.Navigate(new ReportNavigationRequest());
            nav.Complete(new ReportNavigationResult { Outcome = ReportNavigationOutcome.EntitiesGone });
            Assert.False(vm.StatusOffersAgentPrompt);
        }

        // RC-UI-02: _revealKeepsStatus resets on failed refresh and ShowReport so stale status never sticks.
        [Fact]
        public async Task Reveal_status_flag_resets_after_failed_refresh_and_show_report()
        {
            var runtime = new FakeReportsRuntime
            {
                ActiveDocument = new ActiveDocumentIdentity { Token = "a" },
                Reports = new[] { Local("one", "a"), Local("two", "a") },
                Importer = path => new ReportImportOutcome { ReportId = "imp" }
            };
            using var vm = new ReportsViewModel(runtime, new FakeNavigation(), DisplayMode.Wide);
            await vm.RefreshAsync();
            runtime.LoadError = new IOException("disk busy");
            await vm.ImportAsync(new[] { "x.bwreport" });
            await vm.PendingRefresh.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(ReportStatusTone.Error, vm.StatusTone);

            vm.ShowReport("two");
            Assert.Equal("two", vm.SelectedReport.ReportId);
            Assert.Equal("", vm.StatusText);
        }
    }
}
