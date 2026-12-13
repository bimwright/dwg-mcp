using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Handlers;
using Bimwright.Dwg.Server;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests;

public sealed class ChangeHistoryCaptureTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dwg-history-test-" + Guid.NewGuid().ToString("N"));
    private static readonly string Key = new('a', 64);

    [Fact]
    public void BatchAbortDoesNotStoreDeltaAndCommitStoresExactlyOneCallAcrossRetry()
    {
        var history = new ChangeHistoryCapture(_root);
        var aborted = Reply("no_committed_changes", new JArray());
        history.Complete("batch_execute", Guid.NewGuid().ToString("N"), true, aborted);
        Assert.Equal("no_committed_changes", aborted.History.Value<string>("status"));
        Assert.False(Directory.Exists(_root));

        var callId = Guid.NewGuid().ToString("N");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var committed = Reply("captured", new JArray(new JObject
            {
                ["handle"] = "AB", ["step_index"] = 0, ["operation"] = "create",
                ["after"] = new JObject { ["type"] = "Line" }
            }));
            history.Complete("batch_execute", callId, true, committed);
            Assert.Equal("stored", committed.History.Value<string>("status"));
            Assert.Null(committed.ChangeCapture);
        }

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_root, Key + ".db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT call_id, handle, step_index FROM entity_deltas";
        using var rows = query.ExecuteReader();
        Assert.True(rows.Read());
        Assert.Equal(callId, rows.GetString(0));
        Assert.Equal("AB", rows.GetString(1));
        Assert.Equal(0, rows.GetInt32(2));
        Assert.False(rows.Read());
    }

    [Fact]
    public void DisabledCaptureAndStorageFailurePreserveCadOutcome()
    {
        var history = new ChangeHistoryCapture(_root);
        var reply = Reply("captured", new JArray());
        history.Complete("create_line", Guid.NewGuid().ToString("N"), false, reply);
        Assert.Equal("disabled", reply.History.Value<string>("status"));
        Assert.True(reply.Ok);
        Assert.False(Directory.Exists(_root));

        Directory.CreateDirectory(_root);
        var file = Path.Combine(_root, "file");
        File.WriteAllText(file, "test");
        var blocked = new ChangeHistoryCapture(file);
        var committed = Reply("captured", new JArray(new JObject { ["handle"] = "AB", ["operation"] = "create" }));
        blocked.Complete("create_line", Guid.NewGuid().ToString("N"), true, committed);
        Assert.Equal("storage_failed", committed.History.Value<string>("status"));
        Assert.True(committed.Ok);
    }

    // FC-B-04 (e): a non-atomic batch that failed part-way (outer ok:false) still stores deltas committed by earlier steps,
    // while an atomic rolled-back batch (outer ok:false, rolled_back:true) stores nothing.
    [Fact]
    public void FC_B_04_e_failed_non_atomic_batch_stores_step_0_deltas_while_atomic_rollback_does_not()
    {
        var history = new ChangeHistoryCapture(_root);

        var rolledBack = new McpResponse
        {
            Ok = false,
            Error = "BATCH_ROLLED_BACK: step 1 ('create_circle') failed; transaction rolled back; 1 step did not run.",
            Result = new JObject { ["transactional"] = true, ["rolled_back"] = true, ["partial_failure"] = true, ["results"] = new JArray() },
            Target = new JObject { ["document_id"] = "doc", ["pid"] = 100 },
            ChangeCapture = new JObject
            {
                ["version"] = 1, ["status"] = "captured", ["drawing_key"] = Key, ["coverage"] = "partial",
                ["observed"] = 1, ["deltas"] = new JArray(new JObject { ["handle"] = "AB", ["step_index"] = 0, ["operation"] = "create" })
            }
        };
        history.Complete("batch_execute", Guid.NewGuid().ToString("N"), true, rolledBack);
        Assert.Equal("outcome_unknown", rolledBack.History.Value<string>("status"));
        Assert.False(Directory.Exists(_root));

        var callId = Guid.NewGuid().ToString("N");
        var partial = new McpResponse
        {
            Ok = false,
            Error = "BATCH_STEP_FAILED: step 1 ('bad') failed; 1 step did not run.",
            Result = new JObject
            {
                ["transactional"] = false,
                ["partial_failure"] = true,
                ["results"] = new JArray(
                    new JObject { ["index"] = 0, ["cmd"] = "create_line", ["ok"] = true, ["outcome"] = "succeeded" },
                    new JObject { ["index"] = 1, ["cmd"] = "bad", ["ok"] = false, ["outcome"] = "failed" },
                    new JObject { ["index"] = 2, ["cmd"] = "create_circle", ["ok"] = false, ["outcome"] = "skipped" })
            },
            Target = new JObject { ["document_id"] = "doc", ["pid"] = 100 },
            ChangeCapture = new JObject
            {
                ["version"] = 1, ["status"] = "captured", ["drawing_key"] = Key, ["coverage"] = "partial",
                ["coverage_reason"] = "handler_outcome_unknown",
                ["observed"] = 1,
                ["deltas"] = new JArray(new JObject
                {
                    ["handle"] = "CD", ["step_index"] = 0, ["operation"] = "create",
                    ["after"] = new JObject { ["type"] = "Line" }
                })
            }
        };
        history.Complete("batch_execute", callId, true, partial);
        Assert.Equal("stored", partial.History.Value<string>("status"));
        Assert.Equal(1, partial.History.Value<int>("stored"));
        Assert.Equal("partial", partial.History.Value<string>("coverage"));

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_root, Key + ".db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT call_id, handle, step_index FROM entity_deltas";
        using var rows = query.ExecuteReader();
        Assert.True(rows.Read());
        Assert.Equal(callId, rows.GetString(0));
        Assert.Equal("CD", rows.GetString(1));
        Assert.Equal(0, rows.GetInt32(2));
        Assert.False(rows.Read());
    }

    // FC-B-04 (e) / D12 decision A2: a non-atomic batch that stops at a per-entity failed step still captures and stores
    // the delta of the item that step applied, because the command itself returned success.
    [Fact]
    public void FC_B_04_e_non_atomic_batch_with_a_per_entity_failed_step_stores_the_applied_item_delta()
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
            var handler = new BatchExecuteHandler((_, command, _) => DocumentChangeCapture.ExecuteHandler(command, () =>
            {
                DocumentChangeCapture.Erased("1A", new JObject { ["type"] = "Line" });
                return CommandResult.Success(JObject.Parse(
                    "{\"results\":[{\"handle\":\"1A\",\"ok\":true},{\"handle\":\"FF\",\"ok\":false,\"error\":\"handle not found\"}]}"));
            }));
            var request = JObject.Parse("{commands:[{cmd:'erase_entities'},{cmd:'erase_entities'}]}");
            var capture = new DocumentChangeCapture();
            var batch = capture.Run(document, "batch_execute", () => handler.Execute(document, request));

            Assert.False(batch.Ok);
            Assert.Equal("BATCH_STEP_FAILED: step 0 ('erase_entities') failed; 1 step did not run.", batch.Error);
            Assert.Equal("captured", capture.Result.Value<string>("status"));
            Assert.Equal(new[] { 0 }, capture.Result["deltas"].Select(delta => delta.Value<int>("step_index")));

            var callId = Guid.NewGuid().ToString("N");
            var response = new McpResponse
            {
                Ok = batch.Ok,
                Error = batch.Error,
                Result = JObject.FromObject(batch.Result),
                Target = new JObject { ["document_id"] = "doc", ["pid"] = 100 },
                ChangeCapture = capture.Result
            };
            new ChangeHistoryCapture(_root).Complete("batch_execute", callId, true, response);
            Assert.Equal("stored", response.History.Value<string>("status"));
            Assert.Equal(1, response.History.Value<int>("stored"));

            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(_root, capture.Result.Value<string>("drawing_key") + ".db"),
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            db.Open();
            using var query = db.CreateCommand();
            query.CommandText = "SELECT call_id, handle, step_index, operation FROM entity_deltas";
            using var rows = query.ExecuteReader();
            Assert.True(rows.Read());
            Assert.Equal(callId, rows.GetString(0));
            Assert.Equal("1A", rows.GetString(1));
            Assert.Equal(0, rows.GetInt32(2));
            Assert.Equal("erase", rows.GetString(3));
            Assert.False(rows.Read());
        }
        finally { File.Delete(path); }
    }

    // FC-BUSY-04: a write sent to AutoCAD whose reply did not arrive in time may still run, so it stays outcome_unknown.
    // DWG has no TIMEOUT code; the gateway's read timeout is this case.
    [Fact]
    public async Task FC_BUSY_04_a_write_that_timed_out_after_it_was_sent_stays_outcome_unknown()
    {
        using var release = new ManualResetEventSlim();
        var received = 0;
        using var plugin = new FakePluginServer(_ =>
        {
            Interlocked.Increment(ref received);
            release.Wait(TimeSpan.FromSeconds(10));
            return "{}";
        });
        var callId = Guid.NewGuid().ToString("N");
        McpResponse response;
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, plugin.Port);
            var request = JsonConvert.SerializeObject(new McpRequest
            {
                Id = callId, Cmd = "create_line", Params = new JObject(), Auth = "test", ChangeCaptureVersion = ChangeCaptureContract.Version
            });
            response = await PluginClient.SendStreamAsync(tcp.GetStream(), callId, request, TimeSpan.FromMilliseconds(300), "create_line");
        }
        finally { release.Set(); }

        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref received) == 1, TimeSpan.FromSeconds(5)));
        Assert.False(response.Ok);
        Assert.StartsWith("plugin read timeout;", response.Error, StringComparison.Ordinal);
        new ChangeHistoryCapture(_root).Complete("create_line", callId, true, response);
        Assert.Equal(callId, response.History.Value<string>("call_id"));
        Assert.Equal("outcome_unknown", response.History.Value<string>("status"));
        Assert.Equal("none", response.History.Value<string>("coverage"));
        Assert.False(Directory.Exists(_root));
    }

    // FC-BUSY-04: a not-started refusal gets no receipt with history off either, so it never reads as a call to report.
    [Fact]
    public void FC_BUSY_04_a_host_busy_refusal_gets_no_receipt_when_history_is_off()
    {
        var busy = new McpResponse { Ok = false, Error = MainThreadExecutor.BusyMessage, Target = new JObject { ["document_id"] = "doc", ["pid"] = 100 } };
        new ChangeHistoryCapture(_root).Complete("create_line", Guid.NewGuid().ToString("N"), false, busy);
        Assert.Null(busy.History);
        Assert.False(Directory.Exists(_root));
    }

    // FC-BUSY-04: a change-capture envelope means the plugin entered the command, so even a busy code in that reply is
    // not read as "not started" and the call stays outcome_unknown.
    [Theory]
    [InlineData("outcome_unknown")]
    [InlineData("captured")]
    public void FC_BUSY_04_a_busy_reply_that_carries_a_change_capture_stays_outcome_unknown(string captureStatus)
    {
        var busy = Reply(captureStatus, new JArray(new JObject { ["handle"] = "AB", ["operation"] = "create" }));
        busy.Ok = false;
        busy.Error = MainThreadExecutor.BusyMessage;
        new ChangeHistoryCapture(_root).Complete("create_line", Guid.NewGuid().ToString("N"), true, busy);
        Assert.Equal("outcome_unknown", busy.History.Value<string>("status"));
        Assert.Equal(Key, busy.History.Value<string>("drawing_key"));
        Assert.False(Directory.Exists(_root));
    }

    private static McpResponse Reply(string status, JArray deltas) => new()
    {
        Ok = true,
        Target = new JObject { ["document_id"] = "doc", ["pid"] = 100 },
        ChangeCapture = new JObject
        {
            ["version"] = 1, ["status"] = status, ["drawing_key"] = Key, ["coverage"] = "full",
            ["observed"] = deltas.Count, ["deltas"] = deltas
        }
    };

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
