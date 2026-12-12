using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Bimwright.Dwg.Server;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Bimwright.Dwg.Tests;

/// <summary>
/// FC-TGT-06 / FC-ERR-02 / FC-ERR-03: real stdio MCP protocol tests for dwg_switch_target
/// refusals (malformed selectors, TARGET_REBIND_REQUIRED, AMBIGUOUS_TARGET) and successful switches.
/// Uses synthetic temp discovery files and FakePluginServer; never touches AutoCAD or user profiles.
/// </summary>
public class SwitchTargetProtocolTests
{
    private static readonly string[] MalformedSelectors =
    {
        "pid:notanumber",
        "pid:0",
        "foo",
        "2021",
        "id:acad-2030-5"
    };

    [Fact]
    public async Task FC_TGT_06_FC_ERR_02_FC_ERR_03_malformed_selectors_refuse_with_code_and_isError_and_preserve_bound_target()
    {
        await using var h = await Gateway.StartAsync();

        // Successful switch must not set isError=true.
        var initial = await h.CallAsync("dwg_switch_target", new JObject
        {
            ["target"] = "pid:" + h.First.Info.Pid,
            ["verify"] = true
        });
        Assert.Null(initial["error"]);
        Assert.NotEqual(true, initial["result"].Value<bool?>("isError"));
        var initialBody = Body(initial);
        Assert.True(initialBody.Value<bool>("ok"));
        Assert.Equal(h.First.Info.Pid, initialBody["result"].Value<int>("pid"));
        Assert.True(initialBody["result"].Value<bool>("selection_confirmed"));

        var before = Body(await h.CallAsync("dwg_get_current_target"))["result"];
        Assert.Equal("bound", before.Value<string>("state"));
        Assert.Equal("2024", before.Value<string>("target"));
        Assert.Equal(h.First.Info.Pid, before.Value<int>("pid"));
        Assert.True(before.Value<bool>("selection_confirmed"));
        var firstCountBefore = h.First.Requests.Count;
        var secondCountBefore = h.Second.Requests.Count;

        foreach (var selector in MalformedSelectors)
        {
            foreach (var verify in new[] { false, true })
            {
                var reply = await h.CallAsync("dwg_switch_target", new JObject
                {
                    ["target"] = selector,
                    ["verify"] = verify
                });
                Assert.Null(reply["error"]);
                Assert.True(reply["result"].Value<bool?>("isError"), $"Expected isError=true for '{selector}' (verify={verify}).");

                var body = Body(reply);
                Assert.False(body.Value<bool>("ok"));
                var error = body.Value<string>("error");
                Assert.StartsWith("INVALID_TARGET_SELECTOR: ", error, StringComparison.Ordinal);
                Assert.Contains(selector, error, StringComparison.Ordinal);
                Assert.Contains("2022-2027", error, StringComparison.Ordinal);
                Assert.Contains("pid:<PID>", error, StringComparison.Ordinal);
                Assert.Contains("id:acad-<year>-<PID>", error, StringComparison.Ordinal);
                Assert.Contains("binding was not changed", error, StringComparison.OrdinalIgnoreCase);

                var after = Body(await h.CallAsync("dwg_get_current_target"))["result"];
                Assert.True(JToken.DeepEquals(before, after), $"Binding changed after malformed selector '{selector}' (verify={verify}).");
                Assert.Equal(firstCountBefore, h.First.Requests.Count);
                Assert.Equal(secondCountBefore, h.Second.Requests.Count);
            }
        }
    }

    [Fact]
    public async Task FC_TGT_06_FC_ERR_02_FC_ERR_03_malformed_selector_when_unbound_refuses_without_contacting_host()
    {
        await using var h = await Gateway.StartAsync();
        var before = Body(await h.CallAsync("dwg_get_current_target"))["result"];
        Assert.Equal("none", before.Value<string>("state"));

        var reply = await h.CallAsync("dwg_switch_target", new JObject
        {
            ["target"] = "pid:notanumber",
            ["verify"] = false
        });
        Assert.Null(reply["error"]);
        Assert.True(reply["result"].Value<bool?>("isError"));

        var body = Body(reply);
        Assert.False(body.Value<bool>("ok"));
        Assert.Equal(
            "INVALID_TARGET_SELECTOR: Invalid target selector 'pid:notanumber'. Expected a 4-digit AutoCAD year (2022-2027), pid:<PID>, or id:acad-<year>-<PID>. The binding was not changed.",
            body.Value<string>("error"));

        var after = Body(await h.CallAsync("dwg_get_current_target"))["result"];
        Assert.True(JToken.DeepEquals(before, after));
        Assert.Empty(h.First.Requests);
        Assert.Empty(h.Second.Requests);
    }

    [Fact]
    public async Task FC_ERR_02_FC_ERR_03_other_switch_target_refusals_carry_isError_with_unchanged_text_and_successful_rebind_clears_isError()
    {
        await using var h = await Gateway.StartAsync();

        // AMBIGUOUS_TARGET refusal: isError=true, existing text/code unchanged, no host contacted.
        var ambiguous = await h.CallAsync("dwg_switch_target", new JObject
        {
            ["target"] = "2024",
            ["verify"] = false
        });
        Assert.Null(ambiguous["error"]);
        Assert.True(ambiguous["result"].Value<bool?>("isError"));
        var ambiguousBody = Body(ambiguous);
        Assert.False(ambiguousBody.Value<bool>("ok"));
        Assert.Equal(
            "AMBIGUOUS_TARGET: multiple AutoCAD instances match. Use dwg_list_available_targets and select pid:<PID> or id:<target_id>.",
            ambiguousBody.Value<string>("error"));
        Assert.Empty(h.First.Requests);
        Assert.Empty(h.Second.Requests);

        // Bind First explicitly and verify: success keeps isError not true.
        var boundFirst = await h.CallAsync("dwg_switch_target", new JObject
        {
            ["target"] = "pid:" + h.First.Info.Pid,
            ["verify"] = true
        });
        Assert.Null(boundFirst["error"]);
        Assert.NotEqual(true, boundFirst["result"].Value<bool?>("isError"));
        Assert.True(Body(boundFirst).Value<bool>("ok"));
        var beforeRebind = Body(await h.CallAsync("dwg_get_current_target"))["result"];

        // TARGET_REBIND_REQUIRED refusal: isError=true, existing text/code unchanged, binding preserved.
        var rebindRefused = await h.CallAsync("dwg_switch_target", new JObject
        {
            ["target"] = "pid:" + h.Second.Info.Pid,
            ["verify"] = true
        });
        Assert.Null(rebindRefused["error"]);
        Assert.True(rebindRefused["result"].Value<bool?>("isError"));
        var rebindBody = Body(rebindRefused);
        Assert.False(rebindBody.Value<bool>("ok"));
        var rebindError = rebindBody.Value<string>("error");
        Assert.StartsWith("TARGET_REBIND_REQUIRED: the current instance is still live and confirmed: pid:" + h.First.Info.Pid, rebindError, StringComparison.Ordinal);
        Assert.Contains("Requested candidate: pid:" + h.Second.Info.Pid, rebindError, StringComparison.Ordinal);
        Assert.Contains("dwg_switch_target(target=\"pid:" + h.Second.Info.Pid + "\", verify=true, rebind=true)", rebindError, StringComparison.Ordinal);
        Assert.True(JToken.DeepEquals(beforeRebind, Body(await h.CallAsync("dwg_get_current_target"))["result"]));
        Assert.Empty(h.Second.Requests);

        // Explicit rebind=true succeeds and keeps isError not true.
        var rebound = await h.CallAsync("dwg_switch_target", new JObject
        {
            ["target"] = "pid:" + h.Second.Info.Pid,
            ["verify"] = true,
            ["rebind"] = true
        });
        Assert.Null(rebound["error"]);
        Assert.NotEqual(true, rebound["result"].Value<bool?>("isError"));
        var reboundBody = Body(rebound);
        Assert.True(reboundBody.Value<bool>("ok"));
        Assert.Equal(h.Second.Info.Pid, reboundBody["result"].Value<int>("pid"));
        Assert.True(reboundBody["result"].Value<bool>("selection_confirmed"));
    }

    [Theory]
    [InlineData("pid:notanumber")]
    [InlineData("pid:0")]
    [InlineData("foo")]
    [InlineData("2021")]
    [InlineData("id:acad-2030-5")]
    public void FC_TGT_06_FC_ERR_02_normalize_target_and_startup_validation_carry_code_prefix(string selector)
    {
        var ex = Assert.Throws<ArgumentException>(() => AuthToken.NormalizeTarget(selector));
        Assert.Equal("target", ex.ParamName);
        Assert.StartsWith("INVALID_TARGET_SELECTOR: Invalid --target value '" + selector + "'.", ex.Message, StringComparison.Ordinal);
        Assert.Contains("4-digit AutoCAD year (2022-2027), pid:<PID>, or id:acad-<year>-<PID>", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FC_TGT_06_startup_cli_rejects_malformed_target_with_invalid_target_selector_code()
    {
        var root = Path.Combine(Path.GetTempPath(), "dwg-startup-target-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var start = Gateway.CreateStartInfo(root);
            start.ArgumentList.Add("--target");
            start.ArgumentList.Add("pid:notanumber");
            using var process = Process.Start(start);
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            var errText = await stderr;
            await stdout;

            Assert.NotEqual(0, process.ExitCode);
            Assert.Contains(
                "INVALID_TARGET_SELECTOR: Invalid --target value 'pid:notanumber'. Expected a 4-digit AutoCAD year (2022-2027), pid:<PID>, or id:acad-<year>-<PID>. (Parameter 'target')",
                errText,
                StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static JObject Body(JObject reply)
        => JObject.Parse(reply["result"]["content"].First(block => block.Value<string>("type") == "text").Value<string>("text"));

    private sealed class Endpoint : IDisposable
    {
        private readonly FakePluginServer server;
        internal ConcurrentQueue<JObject> Requests { get; } = new();
        internal DiscoveryInfo Info { get; }
        internal string DocumentId { get; }

        internal Endpoint(int pid, DateTime processStart)
        {
            DocumentId = "switch-doc-" + pid;
            server = new FakePluginServer(line =>
            {
                var request = JObject.Parse(line);
                Requests.Enqueue(request);
                var result = request.Value<string>("cmd") == "health" ? new JObject
                {
                    ["ok"] = true,
                    ["target"] = new JObject
                    {
                        ["protocol"] = 1,
                        ["pid"] = pid,
                        ["process_start_utc"] = processStart,
                        ["document_id"] = DocumentId,
                        ["document_title"] = "fixture-" + pid + ".dwg"
                    }
                } : new JObject { ["ok"] = true, ["pid"] = pid, ["document_id"] = DocumentId };
                return new JObject { ["id"] = request["id"], ["ok"] = true, ["result"] = result }.ToString(Formatting.None);
            });
            Info = new DiscoveryInfo
            {
                SchemaVersion = 3,
                AcadYear = 2024,
                Target = "2024",
                Pid = pid,
                TargetId = "acad-2024-" + pid,
                ProcessStartUtc = processStart,
                Port = server.Port,
                Token = "switch-fixture-" + pid
            };
        }

        public void Dispose() => server.Dispose();
    }

    private sealed class Gateway : IAsyncDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "dwg-switch-protocol-" + Guid.NewGuid().ToString("N"));
        private Process process, secondIdentity;
        private Task<string> stderr, identityOutput, identityError;
        private int id = 10;
        internal Endpoint First { get; private set; }
        internal Endpoint Second { get; private set; }

        internal static async Task<Gateway> StartAsync()
        {
            var gateway = new Gateway();
            try { await gateway.Initialize(); return gateway; }
            catch { await gateway.DisposeAsync(); throw; }
        }

        internal static ProcessStartInfo CreateStartInfo(string profile)
        {
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8
            };
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
            foreach (var argument in new[] { "--config", Path.Combine(profile, "absent.json"), "--disable-call-log" })
                start.ArgumentList.Add(argument);
            foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("BIMWRIGHT_DWG_", StringComparison.OrdinalIgnoreCase)).ToArray())
                start.Environment.Remove(key);
            start.Environment["LOCALAPPDATA"] = profile;
            return start;
        }

        private async Task Initialize()
        {
            using var owner = Process.GetCurrentProcess();
            First = new Endpoint(owner.Id, owner.StartTime.ToUniversalTime());

            // An idle gateway provides a second owned live PID without starting AutoCAD.
            secondIdentity = Process.Start(CreateStartInfo(Path.Combine(root, "identity")));
            identityOutput = secondIdentity.StandardOutput.ReadToEndAsync();
            identityError = secondIdentity.StandardError.ReadToEndAsync();
            Second = new Endpoint(secondIdentity.Id, secondIdentity.StartTime.ToUniversalTime());

            var profile = Path.Combine(root, "Bimwright", "dwg-mcp");
            Directory.CreateDirectory(profile);
            foreach (var endpoint in new[] { First, Second })
                File.WriteAllText(Path.Combine(profile, endpoint.Info.TargetId + ".json"), JsonConvert.SerializeObject(endpoint.Info));

            process = Process.Start(CreateStartInfo(root));
            stderr = process.StandardError.ReadToEndAsync();
            await Request("initialize", new JObject
            {
                ["protocolVersion"] = "2025-11-25",
                ["capabilities"] = new JObject(),
                ["clientInfo"] = new JObject { ["name"] = "dwg-switch-protocol-tests", ["version"] = "1" }
            });
            await process.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
            await process.StandardInput.FlushAsync();
        }

        internal Task<JObject> CallAsync(string tool, JObject arguments = null)
            => Request("tools/call", new JObject { ["name"] = tool, ["arguments"] = arguments ?? new JObject() });

        private async Task<JObject> Request(string method, JObject parameters)
        {
            var requestId = id++;
            await process.StandardInput.WriteLineAsync(new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = requestId,
                ["method"] = method,
                ["params"] = parameters
            }.ToString(Formatting.None));
            await process.StandardInput.FlushAsync();
            while (true)
            {
                var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
                Assert.NotNull(line);
                var reply = JObject.Parse(line);
                if (reply.Value<int?>("id") == requestId) return reply;
            }
        }

        private static async Task StopProcess(Process owned)
        {
            if (owned == null || owned.HasExited) return;
            owned.StandardInput.Close();
            try { await owned.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { owned.Kill(entireProcessTree: true); await owned.WaitForExitAsync(); }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await StopProcess(process);
                await StopProcess(secondIdentity);
                if (stderr != null) await stderr;
                if (identityOutput != null) await identityOutput;
                if (identityError != null) await identityError;
            }
            finally
            {
                process?.Dispose();
                secondIdentity?.Dispose();
                First?.Dispose();
                Second?.Dispose();
                var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (!Path.GetFullPath(root).StartsWith(temp, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Unsafe test cleanup path.");
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        }
    }
}
