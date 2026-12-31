using System;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Handlers;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests;

public class DocumentChangeCaptureTests
{
    [Fact]
    public void Non_atomic_batch_keeps_request_indices_after_validation_rejects_a_step()
    {
        var path = Path.GetTempFileName();
        try
        {
            var document = new Document
            {
                Name = path,
                IsNamedDrawing = true,
                Database = new Database { FingerprintGuid = Guid.NewGuid().ToString() }
            };
            var handler = new BatchExecuteHandler((_, command, _) =>
                command == "invalid_command" ? CommandResult.Fail("unknown command")
                : DocumentChangeCapture.ExecuteHandler(command, () =>
                {
                    DocumentChangeCapture.Erased("1A", new JObject { ["type"] = "Line" });
                    return CommandResult.Success(null);
                }));
            var request = JObject.Parse("{commands:[{cmd:'erase_entities'},{cmd:'invalid_command'},{cmd:'erase_entities'}],continue_on_error:true}");
            var capture = new DocumentChangeCapture();
            var batch = capture.Run(document, "batch_execute", () => handler.Execute(document, request));

            Assert.False(batch.Ok);
            Assert.StartsWith("BATCH_STEP_FAILED:", batch.Error, StringComparison.Ordinal);
            Assert.Equal("captured", capture.Result.Value<string>("status"));
            Assert.Equal(new[] { 0, 2 }, capture.Result["deltas"].Select(delta => delta.Value<int>("step_index")));
        }
        finally { File.Delete(path); }
    }

    // FC-B-04 (e): default non-atomic stop after step 1 failure still captures step 0's committed write.
    [Fact]
    public void FC_B_04_e_non_atomic_default_stop_captures_earlier_write_deltas_even_with_outer_ok_false()
    {
        var path = Path.GetTempFileName();
        try
        {
            var document = new Document
            {
                Name = path,
                IsNamedDrawing = true,
                Database = new Database { FingerprintGuid = Guid.NewGuid().ToString() }
            };
            var ran = 0;
            var handler = new BatchExecuteHandler((_, command, _) =>
            {
                ran++;
                if (command == "invalid_command")
                    return DocumentChangeCapture.ExecuteHandler(command, () => CommandResult.Fail("unknown command"));
                return DocumentChangeCapture.ExecuteHandler(command, () =>
                {
                    DocumentChangeCapture.Erased("1A", new JObject { ["type"] = "Line" });
                    return CommandResult.Success(null);
                });
            });
            var request = JObject.Parse("{commands:[{cmd:'erase_entities'},{cmd:'invalid_command'},{cmd:'erase_entities'}]}");
            var capture = new DocumentChangeCapture();
            var batch = capture.Run(document, "batch_execute", () => handler.Execute(document, request));

            Assert.False(batch.Ok);
            Assert.StartsWith("BATCH_STEP_FAILED:", batch.Error, StringComparison.Ordinal);
            Assert.Equal(2, ran);
            Assert.Equal("captured", capture.Result.Value<string>("status"));
            Assert.Equal("partial", capture.Result.Value<string>("coverage"));
            Assert.Equal(new[] { 0 }, capture.Result["deltas"].Select(delta => delta.Value<int>("step_index")));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void DrawingKey_returns_null_for_null_or_disposed_document_or_database_without_throwing()
    {
        Assert.Null(DocumentChangeCapture.DrawingKey(null));

        var disposedDoc = new Document
        {
            IsDisposed = true,
            IsNamedDrawing = true,
            NameFactory = () => throw new InvalidOperationException("Name must not be read when Document.IsDisposed is true."),
            DatabaseFactory = () => throw new InvalidOperationException("Database must not be read when Document.IsDisposed is true.")
        };
        Assert.Null(DocumentChangeCapture.DrawingKey(disposedDoc));

        var nullDbDoc = new Document
        {
            IsNamedDrawing = true,
            Database = null,
            NameFactory = () => throw new InvalidOperationException("Name must not be read when Document.Database is null.")
        };
        Assert.Null(DocumentChangeCapture.DrawingKey(nullDbDoc));

        var disposedDbDoc = new Document
        {
            IsNamedDrawing = true,
            NameFactory = () => throw new InvalidOperationException("Name must not be read when Database.IsDisposed is true."),
            Database = new Database
            {
                IsDisposed = true,
                FingerprintGuidFactory = () => throw new InvalidOperationException("FingerprintGuid must not be read when Database.IsDisposed is true.")
            }
        };
        Assert.Null(DocumentChangeCapture.DrawingKey(disposedDbDoc));

        var throwingNameDoc = new Document
        {
            IsNamedDrawing = true,
            NameFactory = () => throw new ObjectDisposedException("Document"),
            Database = new Database { FingerprintGuid = Guid.NewGuid().ToString() }
        };
        Assert.Null(DocumentChangeCapture.DrawingKey(throwingNameDoc));

        var path = Path.GetTempFileName();
        try
        {
            var throwingFingerprintDoc = new Document
            {
                Name = path,
                IsNamedDrawing = true,
                Database = new Database
                {
                    FingerprintGuidFactory = () => throw new ObjectDisposedException("Database")
                }
            };
            Assert.Null(DocumentChangeCapture.DrawingKey(throwingFingerprintDoc));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Run_reports_identity_unavailable_without_throwing_when_document_is_disposed_during_execution(bool setIsDisposedFlag)
    {
        var path = Path.GetTempFileName();
        try
        {
            var disposedDuringRun = false;
            var document = new Document
            {
                IsNamedDrawing = true,
                Database = new Database { FingerprintGuid = Guid.NewGuid().ToString() },
                NameFactory = () => disposedDuringRun && !setIsDisposedFlag
                    ? throw new ObjectDisposedException("Document")
                    : path
            };
            var capture = new DocumentChangeCapture();
            var result = capture.Run(document, "batch_execute", () =>
            {
                disposedDuringRun = true;
                if (setIsDisposedFlag) document.IsDisposed = true;
                return CommandResult.Success(new { ok = true });
            });

            Assert.True(result.Ok);
            Assert.Equal("identity_unavailable", capture.Result.Value<string>("status"));
            Assert.Null(capture.Result.Value<string>("drawing_key"));
            Assert.Equal("none", capture.Result.Value<string>("coverage"));
        }
        finally { File.Delete(path); }
    }
}
