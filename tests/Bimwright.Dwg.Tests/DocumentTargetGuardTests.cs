using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Handlers;
using Bimwright.Dwg.Plugin.Reports.Acad;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests
{
    [Collection("Script handlers")]
    public class DocumentTargetGuardTests
    {
        [Fact]
        public void Reopening_same_file_has_a_different_document_lifetime()
        {
            var first = new Document { Name = "same.dwg" };
            var reopened = new Document { Name = "same.dwg" };
            Assert.Equal(DocumentTargetGuard.Id(first), DocumentTargetGuard.Id(first));
            Assert.NotEqual(DocumentTargetGuard.Id(first), DocumentTargetGuard.Id(reopened));
        }

        [Fact]
        public void Host_rejects_old_gateway_writes_and_wrong_process_identity()
        {
            DocumentTargetGuard.CheckInstance(null, "get_drawing_info");
            Assert.Contains("PAIRING_REQUIRED", Assert.Throws<InvalidOperationException>(() => DocumentTargetGuard.CheckInstance(null, "send_code")).Message);
            var expected = DocumentTargetGuard.Capture(null);
            expected["selection_confirmed"] = true;
            DocumentTargetGuard.CheckInstance(expected, "send_code");
            expected["process_start_utc"] = DateTime.UtcNow.AddDays(-10);
            Assert.Contains("TARGET_CHANGED", Assert.Throws<InvalidOperationException>(() => DocumentTargetGuard.CheckInstance(expected, "send_code")).Message);
            expected = DocumentTargetGuard.Capture(null);
            expected["pid"] = -1;
            Assert.Throws<InvalidOperationException>(() => DocumentTargetGuard.CheckInstance(expected, "get_drawing_info"));
        }

        [Fact]
        public void Document_identity_is_checked_on_UI_execution_after_queueing()
        {
            var previous = Application.DocumentManager;
            var first = new Document { Name = "first.dwg" };
            var second = new Document { Name = "second.dwg" };
            var expected = DocumentTargetGuard.Capture(first);
            // Use the production invoker's UI queue, not just a direct guard call.
            Application.DocumentManager = new DocumentCollection { MdiActiveDocument = first };
            DocumentInvoker.Initialize();
            using var started = new ManualResetEventSlim();
            try
            {
                var pending = Task.Run(() =>
                {
                    started.Set();
                    return DocumentInvoker.Invoke(doc => { doc.MutationCount++; return true; }, expectedTarget: expected, command: "send_code");
                });
                Assert.True(started.Wait(TimeSpan.FromSeconds(2)));
                Application.DocumentManager.MdiActiveDocument = second;
                // Pump AutoCAD's Idle event until the queued command completes.
                Assert.True(SpinWait.SpinUntil(() => { Application.RaiseIdle(); return pending.IsCompleted; }, TimeSpan.FromSeconds(3)));
                var error = Assert.IsType<InvalidOperationException>(Assert.Single(pending.Exception.InnerExceptions));
                Assert.Contains("DOCUMENT_CHANGED", error.Message);
                Assert.Equal(0, first.MutationCount);
                Assert.Equal(0, second.MutationCount);
            }
            finally { DocumentInvoker.Shutdown(); Application.DocumentManager = previous; }
        }

        // FC-DOC-04 / FC-DOC-05: with another drawing active, the drawing guard refuses writes with DOCUMENT_CHANGED and
        // lets reads run on the active drawing. Reads defined on the verified drawing (survey_change_impact,
        // history_drawing_key) stay refused like writes.
        [Theory]
        [InlineData("get_drawing_info", null)]
        [InlineData("query_entities", null)]
        [InlineData("list_baked_tools", null)]
        [InlineData("send_code", "DOCUMENT_CHANGED:")]
        [InlineData("create_line", "DOCUMENT_CHANGED:")]
        [InlineData("activate_document", "DOCUMENT_CHANGED:")]
        [InlineData("survey_change_impact", "DOCUMENT_CHANGED:")]
        [InlineData("history_drawing_key", "DOCUMENT_CHANGED:")]
        public void FC_DOC_04_FC_DOC_05_changed_drawing_refuses_writes_and_verified_drawing_reads_only(string command, string refusal)
        {
            var confirmed = new Document { Name = "confirmed.dwg" };
            var other = new Document { Name = "other.dwg" };
            var expected = DocumentTargetGuard.Capture(confirmed);
            expected["selection_confirmed"] = true;

            DocumentTargetGuard.CheckDocument(expected, confirmed, command);
            var error = Record.Exception(() => DocumentTargetGuard.CheckDocument(expected, other, command));

            if (refusal == null) Assert.Null(error);
            else Assert.StartsWith(refusal, Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
        }

        // FC-DOC-04 / FC-DOC-05: with no confirmed drawing, writes are refused with DOCUMENT_UNCONFIRMED; reads run.
        [Theory]
        [InlineData("get_drawing_info", null)]
        [InlineData("list_layers", null)]
        [InlineData("send_code", "DOCUMENT_UNCONFIRMED:")]
        [InlineData("survey_change_impact", "DOCUMENT_UNCONFIRMED:")]
        public void FC_DOC_04_FC_DOC_05_unconfirmed_drawing_refuses_writes_and_verified_drawing_reads_only(string command, string refusal)
        {
            var expected = DocumentTargetGuard.Capture(null);
            expected["selection_confirmed"] = true;

            var error = Record.Exception(() => DocumentTargetGuard.CheckDocument(expected, new Document { Name = "active.dwg" }, command));

            if (refusal == null) Assert.Null(error);
            else Assert.StartsWith(refusal, Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
        }

        [Fact]
        public void Capture_and_Id_handle_disposed_or_throwing_document_without_throwing()
        {
            var disposed = new Document
            {
                IsDisposed = true,
                NameFactory = () => throw new InvalidOperationException("Name must not be read when Document.IsDisposed is true.")
            };
            Assert.Null(DocumentTargetGuard.Id(disposed));
            var disposedReceipt = DocumentTargetGuard.Capture(disposed);
            Assert.Null(disposedReceipt.Value<string>("document_id"));
            Assert.Null(disposedReceipt.Value<string>("document_title"));
            Assert.Equal(Process.GetCurrentProcess().Id, disposedReceipt.Value<int>("pid"));

            var throwingDisposed = new Document { NameFactory = () => throw new ObjectDisposedException("Document") };
            var disposedExReceipt = DocumentTargetGuard.Capture(throwingDisposed);
            Assert.Null(disposedExReceipt.Value<string>("document_id"));
            Assert.Null(disposedExReceipt.Value<string>("document_title"));

            var throwingAcad = new Document { NameFactory = () => throw new Autodesk.AutoCAD.Runtime.Exception() };
            var acadExReceipt = DocumentTargetGuard.Capture(throwingAcad);
            Assert.Null(acadExReceipt.Value<string>("document_id"));
            Assert.Null(acadExReceipt.Value<string>("document_title"));
        }

        [Fact]
        public void AcadReportResolver_Describe_handles_disposed_and_invalid_name_documents_safely()
        {
            Assert.Null(AcadReportResolver.Describe(null));

            var disposedDoc = new Document
            {
                IsDisposed = true,
                IsNamedDrawing = true,
                NameFactory = () => throw new InvalidOperationException("Name must not be read when Document.IsDisposed is true."),
                DatabaseFactory = () => throw new InvalidOperationException("Database must not be read when Document.IsDisposed is true.")
            };
            Assert.Null(AcadReportResolver.Describe(disposedDoc));

            var throwingNameDoc = new Document
            {
                NameFactory = () => throw new ObjectDisposedException("Document")
            };
            Assert.Null(AcadReportResolver.Describe(throwingNameDoc));

            var disposedDbDoc = new Document
            {
                Name = @"C:\Work\Plan.dwg",
                IsNamedDrawing = true,
                Database = new Database
                {
                    IsDisposed = true,
                    FilenameFactory = () => throw new InvalidOperationException("Filename must not be read when Database.IsDisposed is true.")
                }
            };
            var describedDisposedDb = AcadReportResolver.Describe(disposedDbDoc);
            Assert.NotNull(describedDisposedDb);
            Assert.Equal("Plan.dwg", describedDisposedDb.Title);
            Assert.Null(describedDisposedDb.Path);
            Assert.Equal("Plan", describedDisposedDb.MatchName);

            var invalidNameDoc = new Document
            {
                Name = @"C:\Work\bad|name.dwg",
                IsNamedDrawing = true,
                Database = new Database
                {
                    FilenameFactory = () => throw new ArgumentException("Illegal characters in path.")
                }
            };
            var describedInvalid = AcadReportResolver.Describe(invalidNameDoc);
            Assert.NotNull(describedInvalid);
            Assert.Equal("bad|name.dwg", describedInvalid.Title);
            Assert.Null(describedInvalid.Path);
            Assert.Equal("bad|name", describedInvalid.MatchName);
        }

        [Fact]
        public void HealthHandler_Read_handles_disposed_and_invalid_name_active_documents()
        {
            var previous = Application.DocumentManager;
            var identity = new JObject { ["host_year"] = 2027, ["process_id"] = Process.GetCurrentProcess().Id };
            DocumentInvoker.Initialize();
            try
            {
                var disposed = new Document
                {
                    IsDisposed = true,
                    NameFactory = () => throw new InvalidOperationException("Name must not be read when Document.IsDisposed is true.")
                };
                Application.DocumentManager = new DocumentCollection { MdiActiveDocument = disposed };
                var disposedHealth = (JObject)HealthHandler.Read(identity).Result;
                Assert.True(disposedHealth.Value<bool>("ok"));
                Assert.False(disposedHealth.Value<bool>("has_active_document"));
                Assert.Null(disposedHealth.Value<string>("document_title"));
                Assert.Equal(JTokenType.Null, disposedHealth["is_quiescent"].Type);
                Assert.Null(disposedHealth["target"].Value<string>("document_id"));

                var throwingMidProbe = new Document
                {
                    NameFactory = () => throw new ObjectDisposedException("Document")
                };
                Application.DocumentManager = new DocumentCollection { MdiActiveDocument = throwingMidProbe };
                var midProbeHealth = (JObject)HealthHandler.Read(identity).Result;
                Assert.True(midProbeHealth.Value<bool>("ok"));
                Assert.False(midProbeHealth.Value<bool>("has_active_document"));
                Assert.Null(midProbeHealth.Value<string>("document_title"));

                var invalidName = new Document { Name = @"C:\Work\bad|name.dwg" };
                Application.DocumentManager = new DocumentCollection { MdiActiveDocument = invalidName };
                var invalidNameHealth = (JObject)HealthHandler.Read(identity).Result;
                Assert.True(invalidNameHealth.Value<bool>("ok"));
                Assert.True(invalidNameHealth.Value<bool>("has_active_document"));
                Assert.Equal("bad|name.dwg", invalidNameHealth.Value<string>("document_title"));
                Assert.True(invalidNameHealth.Value<bool>("is_quiescent"));
            }
            finally
            {
                DocumentInvoker.Shutdown();
                Application.DocumentManager = previous;
            }
        }
    }
}
