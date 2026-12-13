using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
                Assert.Contains("auto", error, StringComparison.Ordinal);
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
            "INVALID_TARGET_SELECTOR: Invalid target selector 'pid:notanumber'. Expected auto, a 4-digit AutoCAD year (2022-2027), pid:<PID>, or id:acad-<year>-<PID>. The binding was not changed.",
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
        Assert.Contains("auto, a 4-digit AutoCAD year (2022-2027), pid:<PID>, or id:acad-<year>-<PID>", ex.Message, StringComparison.Ordinal);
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
                "INVALID_TARGET_SELECTOR: Invalid --target value 'pid:notanumber'. Expected auto, a 4-digit AutoCAD year (2022-2027), pid:<PID>, or id:acad-<year>-<PID>. (Parameter 'target')",
                errText,
                StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("auto", true)]
    [InlineData("auto", false)]
    [InlineData("AUTO", true)]
    [InlineData(" Auto ", true)]
    public async Task FC_TGT_06_auto_selector_with_single_instance_binds_and_honors_verify_and_case_variants(string selector, bool verify)
    {
        await using var h = await Gateway.StartAsync(twoEndpoints: false);

        var before = Body(await h.CallAsync("dwg_get_current_target"))["result"];
        Assert.Equal("none", before.Value<string>("state"));

        var reply = await h.CallAsync("dwg_switch_target", new JObject
        {
            ["target"] = selector,
            ["verify"] = verify
        });
        Assert.Null(reply["error"]);
        Assert.NotEqual(true, reply["result"].Value<bool?>("isError"));

        var body = Body(reply);
        Assert.True(body.Value<bool>("ok"));
        var result = body["result"];
        Assert.Equal("bound", result.Value<string>("state"));
        Assert.Equal("2024", result.Value<string>("target"));
        Assert.Equal(h.First.Info.TargetId, result.Value<string>("target_id"));
        Assert.Equal(h.First.Info.Pid, result.Value<int>("pid"));
        Assert.Equal(h.First.Info.ProcessStartUtc, result.Value<DateTime>("process_start_utc"));
        Assert.Equal(verify, result.Value<bool>("selection_confirmed"));
        Assert.Equal(verify ? h.First.DocumentId : null, result.Value<string>("document_id"));

        var current = Body(await h.CallAsync("dwg_get_current_target"))["result"];
        Assert.True(JToken.DeepEquals(result, current));

        if (verify)
        {
            var probe = Assert.Single(h.First.Requests);
            Assert.Equal("health", probe.Value<string>("cmd"));
        }
        else
        {
            Assert.Empty(h.First.Requests);
            // verify=false keeps reads-only semantics: writes are still refused before dispatch.
            var writeRefused = await h.CallAsync("dwg_create_line", new JObject
            {
                ["start"] = "{\"x\":0,\"y\":0,\"z\":0}",
                ["end"] = "{\"x\":1,\"y\":1,\"z\":0}"
            });
            Assert.True(writeRefused["result"].Value<bool>("isError"));
            Assert.Contains("TARGET_UNCONFIRMED", writeRefused["result"]["content"][0].Value<string>("text"), StringComparison.Ordinal);
            Assert.Empty(h.First.Requests);
        }
    }

    [Fact]
    public async Task FC_TGT_02_FC_TGT_06_auto_selector_with_multiple_instances_refuses_ambiguous_target()
    {
        await using var h = await Gateway.StartAsync(twoEndpoints: true);
        var before = Body(await h.CallAsync("dwg_get_current_target"))["result"];
        Assert.Equal("none", before.Value<string>("state"));

        foreach (var selector in new[] { "auto", "AUTO", " Auto " })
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
                Assert.Equal(
                    "AMBIGUOUS_TARGET: multiple AutoCAD instances match. Use dwg_list_available_targets and select pid:<PID> or id:<target_id>.",
                    body.Value<string>("error"));

                var after = Body(await h.CallAsync("dwg_get_current_target"))["result"];
                Assert.True(JToken.DeepEquals(before, after));
                Assert.Empty(h.First.Requests);
                Assert.Empty(h.Second.Requests);
            }
        }
    }

    [Fact]
    public async Task FC_TGT_03_FC_TGT_06_auto_selector_when_already_bound_to_same_instance_is_accepted()
    {
        await using var h = await Gateway.StartAsync(twoEndpoints: false);

        var initial = await h.CallAsync("dwg_switch_target", new JObject
        {
            ["target"] = "pid:" + h.First.Info.Pid,
            ["verify"] = true
        });
        Assert.NotEqual(true, initial["result"].Value<bool?>("isError"));
        var before = Body(await h.CallAsync("dwg_get_current_target"))["result"];

        foreach (var selector in new[] { "auto", "AUTO", " Auto " })
        {
            var reply = await h.CallAsync("dwg_switch_target", new JObject
            {
                ["target"] = selector,
                ["verify"] = true
            });
            Assert.Null(reply["error"]);
            Assert.NotEqual(true, reply["result"].Value<bool?>("isError"));

            var body = Body(reply);
            Assert.True(body.Value<bool>("ok"));
            var current = Body(await h.CallAsync("dwg_get_current_target"))["result"];
            Assert.Equal("bound", current.Value<string>("state"));
            Assert.Equal(before.Value<int>("pid"), current.Value<int>("pid"));
            Assert.Equal(before.Value<string>("target_id"), current.Value<string>("target_id"));
            Assert.Equal(before.Value<DateTime>("process_start_utc"), current.Value<DateTime>("process_start_utc"));
            Assert.Equal(before.Value<string>("document_id"), current.Value<string>("document_id"));
            Assert.True(current.Value<bool>("selection_confirmed"));
        }
    }

    [Fact]
    public async Task FC_TGT_03_FC_TGT_06_auto_selector_cannot_move_lost_binding_to_remaining_instance_even_with_rebind()
    {
        await using var h = await Gateway.StartAsync(twoEndpoints: true);

        var initial = await h.CallAsync("dwg_switch_target", new JObject
        {
            ["target"] = "pid:" + h.Second.Info.Pid,
            ["verify"] = true
        });
        Assert.NotEqual(true, initial["result"].Value<bool?>("isError"));
        Assert.True(Body(initial).Value<bool>("ok"));
        Assert.Empty(h.First.Requests);

        // Stop the bound instance so only First remains live.
        await h.StopSecondIdentityAsync();
        var before = Body(await h.CallAsync("dwg_get_current_target"))["result"];
        Assert.Equal("lost", before.Value<string>("state"));
        Assert.Equal(h.Second.Info.Pid, before.Value<int>("pid"));

        foreach (var selector in new[] { "auto", "AUTO", " Auto " })
        {
            foreach (var rebind in new[] { false, true })
            {
                var reply = await h.CallAsync("dwg_switch_target", new JObject
                {
                    ["target"] = selector,
                    ["verify"] = true,
                    ["rebind"] = rebind
                });
                Assert.Null(reply["error"]);
                Assert.True(reply["result"].Value<bool?>("isError"), $"Expected isError=true for '{selector}' (rebind={rebind}).");

                var body = Body(reply);
                Assert.False(body.Value<bool>("ok"));
                var error = body.Value<string>("error");
                Assert.StartsWith("TARGET_REBIND_REQUIRED: a year or automatic selection cannot move an existing binding. ", error, StringComparison.Ordinal);
                Assert.Contains("Historical binding identity: pid:" + h.Second.Info.Pid, error, StringComparison.Ordinal);
                Assert.Contains("Requested selector \"auto\" resolved to pid:" + h.First.Info.Pid, error, StringComparison.Ordinal);
                Assert.Contains("dwg_switch_target(target=\"pid:" + h.First.Info.Pid + "\", verify=true, rebind=true)", error, StringComparison.Ordinal);

                var after = Body(await h.CallAsync("dwg_get_current_target"))["result"];
                Assert.True(JToken.DeepEquals(before, after));
                Assert.Empty(h.First.Requests);
            }
        }
    }

    [Fact]
    public async Task FC_TGT_03_FC_TGT_06_auto_selector_cannot_move_live_confirmed_binding_even_with_rebind()
    {
        await using var h = await Gateway.StartAsync(twoEndpoints: true);

        var initial = await h.CallAsync("dwg_switch_target", new JObject
        {
            ["target"] = "pid:" + h.First.Info.Pid,
            ["verify"] = true
        });
        Assert.NotEqual(true, initial["result"].Value<bool?>("isError"));
        Assert.True(Body(initial).Value<bool>("ok"));
        var before = Body(await h.CallAsync("dwg_get_current_target"))["result"];
        Assert.Equal("bound", before.Value<string>("state"));
        Assert.Equal(h.First.Info.Pid, before.Value<int>("pid"));
        Assert.True(before.Value<bool>("selection_confirmed"));

        // Keep First alive while removing its discovery file so 'auto' resolves to Second.
        h.RemoveDiscoveryFile(h.First);

        foreach (var rebind in new[] { false, true })
        {
            var reply = await h.CallAsync("dwg_switch_target", new JObject
            {
                ["target"] = "auto",
                ["verify"] = true,
                ["rebind"] = rebind
            });
            Assert.Null(reply["error"]);
            Assert.True(reply["result"].Value<bool?>("isError"), $"Expected isError=true for 'auto' (rebind={rebind}).");

            var body = Body(reply);
            Assert.False(body.Value<bool>("ok"));
            var error = body.Value<string>("error");
            Assert.StartsWith("TARGET_REBIND_REQUIRED: a year or automatic selection cannot move an existing binding. ", error, StringComparison.Ordinal);
            Assert.Contains("Current binding: pid:" + h.First.Info.Pid, error, StringComparison.Ordinal);
            Assert.Contains("Requested selector \"auto\" resolved to pid:" + h.Second.Info.Pid, error, StringComparison.Ordinal);
            Assert.Contains("dwg_switch_target(target=\"pid:" + h.Second.Info.Pid + "\", verify=true, rebind=true)", error, StringComparison.Ordinal);

            var after = Body(await h.CallAsync("dwg_get_current_target"))["result"];
            Assert.True(JToken.DeepEquals(before, after));
            Assert.Empty(h.Second.Requests);
        }
    }

    [Theory]
    [InlineData("cli", "auto", false)]
    [InlineData("cli", "AUTO", true)]
    [InlineData("env", "auto", false)]
    [InlineData("env", " Auto ", true)]
    public async Task FC_TGT_06_startup_accepts_auto_selector_via_cli_and_env_in_writable_and_read_only_modes(
        string source, string selector, bool readOnly)
    {
        var extraArgs = new List<string>();
        var extraEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (readOnly) extraArgs.Add("--read-only");
        if (source == "cli")
        {
            extraArgs.Add("--target");
            extraArgs.Add(selector);
        }
        else
        {
            extraEnv[DwgMcpConfig.EnvTarget] = selector;
        }

        await using var h = await Gateway.StartAsync(twoEndpoints: false, extraArgs: extraArgs.ToArray(), extraEnv: extraEnv);

        var before = Body(await h.CallAsync("dwg_get_current_target"))["result"];
        Assert.Equal("none", before.Value<string>("state"));
        Assert.Equal(JTokenType.Null, before["pid"].Type);
        Assert.False(before.Value<bool>("selection_confirmed"));
        Assert.Empty(h.First.Requests);

        var read = await h.CallAsync("dwg_get_drawing_info");
        Assert.Null(read["error"]);
        Assert.NotEqual(true, read["result"].Value<bool?>("isError"));
        var readBody = Body(read);
        Assert.True(readBody.Value<bool>("ok"));
        Assert.Equal(h.First.Info.Pid, readBody["result"].Value<int>("pid"));

        var after = Body(await h.CallAsync("dwg_get_current_target"))["result"];
        Assert.Equal("bound", after.Value<string>("state"));
        Assert.Equal(h.First.Info.Pid, after.Value<int>("pid"));
        Assert.Equal(h.First.Info.TargetId, after.Value<string>("target_id"));
        Assert.False(after.Value<bool>("selection_confirmed"));
    }

    [Theory]
    [InlineData("cli", "auto", true)]
    [InlineData("env", "auto", false)]
    public async Task FC_TGT_02_FC_TGT_06_startup_auto_selector_with_multiple_instances_refuses_ambiguous_target_on_first_read(
        string source, string selector, bool readOnly)
    {
        var extraArgs = new List<string>();
        var extraEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (readOnly) extraArgs.Add("--read-only");
        if (source == "cli")
        {
            extraArgs.Add("--target");
            extraArgs.Add(selector);
        }
        else
        {
            extraEnv[DwgMcpConfig.EnvTarget] = selector;
        }

        await using var h = await Gateway.StartAsync(twoEndpoints: true, extraArgs: extraArgs.ToArray(), extraEnv: extraEnv);

        var before = Body(await h.CallAsync("dwg_get_current_target"))["result"];
        Assert.Equal("none", before.Value<string>("state"));

        var health = await h.CallAsync("dwg_health");
        Assert.Null(health["error"]);
        Assert.True(health["result"].Value<bool?>("isError"));
        var body = Body(health);
        Assert.False(body.Value<bool>("ok"));
        Assert.False(body.Value<bool>("host_connected"));
        Assert.Equal("AMBIGUOUS_TARGET", body["error"].Value<string>("code"));
        Assert.Equal(
            "AMBIGUOUS_TARGET: multiple AutoCAD instances match. Use dwg_list_available_targets and select pid:<PID> or id:<target_id>.",
            body["error"].Value<string>("message"));

        var after = Body(await h.CallAsync("dwg_get_current_target"))["result"];
        Assert.True(JToken.DeepEquals(before, after));
        Assert.Empty(h.First.Requests);
        Assert.Empty(h.Second.Requests);
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("AUTO")]
    [InlineData(" Auto ")]
    [InlineData("\tauto\r\n")]
    public void FC_TGT_06_normalize_target_maps_auto_variants_to_null(string selector)
    {
        Assert.Null(AuthToken.NormalizeTarget(selector));
    }

    [Theory]
    [InlineData("auto2")]
    [InlineData("auto:")]
    [InlineData("automatic")]
    [InlineData("a u t o")]
    public void FC_TGT_06_normalize_target_rejects_auto_near_misses_with_invalid_target_selector(string selector)
    {
        var ex = Assert.Throws<ArgumentException>(() => AuthToken.NormalizeTarget(selector));
        Assert.Equal("target", ex.ParamName);
        Assert.StartsWith("INVALID_TARGET_SELECTOR: Invalid --target value '" + selector + "'.", ex.Message, StringComparison.Ordinal);
        Assert.Contains("auto, a 4-digit AutoCAD year (2022-2027), pid:<PID>, or id:acad-<year>-<PID>", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("PID:123", "pid:123")]
    [InlineData("Pid:123", "pid:123")]
    [InlineData("pId:123", "pid:123")]
    [InlineData(" PID:123 ", "pid:123")]
    [InlineData("pid:123", "pid:123")]
    [InlineData("ID:acad-2024-123", "id:acad-2024-123")]
    [InlineData("Id:acad-2024-123", "id:acad-2024-123")]
    [InlineData("\tiD:acad-2027-5\r\n", "id:acad-2027-5")]
    [InlineData("id:acad-2024-123", "id:acad-2024-123")]
    public void FC_TGT_06_normalize_target_accepts_pid_and_id_prefix_in_any_case_and_returns_lowercase_prefix(string selector, string expected)
    {
        Assert.Equal(expected, AuthToken.NormalizeTarget(selector));
    }

    [Theory]
    [InlineData("pid :1")]
    [InlineData("PID :1")]
    [InlineData("pid: 1")]
    [InlineData("pid:")]
    [InlineData("PID:")]
    [InlineData("PID:0")]
    [InlineData("pid:-1")]
    [InlineData("PID:-1")]
    [InlineData("PID:notanumber")]
    [InlineData("PID:99999999999")]
    [InlineData("id:")]
    [InlineData("ID:")]
    [InlineData("id:ACAD-2024-123")]
    [InlineData("ID:ACAD-2024-123")]
    [InlineData("ID:acad-2030-5")]
    [InlineData("PİD:1")]
    [InlineData("pıd:1")]
    [InlineData("İD:acad-2024-1")]
    public void FC_TGT_06_FC_ERR_02_normalize_target_rejects_prefix_near_misses_in_any_case_with_invalid_target_selector(string selector)
    {
        var ex = Assert.Throws<ArgumentException>(() => AuthToken.NormalizeTarget(selector));
        Assert.Equal("target", ex.ParamName);
        Assert.StartsWith("INVALID_TARGET_SELECTOR: Invalid --target value '" + selector + "'.", ex.Message, StringComparison.Ordinal);
        Assert.Contains("auto, a 4-digit AutoCAD year (2022-2027), pid:<PID>, or id:acad-<year>-<PID>", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    public void FC_TGT_06_normalize_target_returns_null_for_null_empty_or_blank_so_startup_without_target_means_auto(string selector)
    {
        Assert.Null(AuthToken.NormalizeTarget(selector));
    }

    [Theory]
    [InlineData("PID:", "")]
    [InlineData("Pid:", "")]
    [InlineData(" PID:", " ")]
    [InlineData("ID:acad-2024-", "")]
    public async Task FC_TGT_06_upper_or_mixed_case_pid_and_id_prefix_binds_single_instance_like_lowercase(string prefix, string suffix)
    {
        await using var h = await Gateway.StartAsync(twoEndpoints: false);
        var before = Body(await h.CallAsync("dwg_get_current_target"))["result"];
        Assert.Equal("none", before.Value<string>("state"));

        var reply = await h.CallAsync("dwg_switch_target", new JObject
        {
            ["target"] = prefix + h.First.Info.Pid + suffix,
            ["verify"] = true
        });
        Assert.Null(reply["error"]);
        Assert.NotEqual(true, reply["result"].Value<bool?>("isError"));

        var body = Body(reply);
        Assert.True(body.Value<bool>("ok"));
        var result = body["result"];
        Assert.Equal("bound", result.Value<string>("state"));
        Assert.Equal("2024", result.Value<string>("target"));
        Assert.Equal(h.First.Info.TargetId, result.Value<string>("target_id"));
        Assert.Equal(h.First.Info.Pid, result.Value<int>("pid"));
        Assert.Equal(h.First.Info.ProcessStartUtc, result.Value<DateTime>("process_start_utc"));
        Assert.True(result.Value<bool>("selection_confirmed"));
        Assert.Equal(h.First.DocumentId, result.Value<string>("document_id"));

        var current = Body(await h.CallAsync("dwg_get_current_target"))["result"];
        Assert.True(JToken.DeepEquals(result, current));
        var probe = Assert.Single(h.First.Requests);
        Assert.Equal("health", probe.Value<string>("cmd"));
    }

    [Theory]
    [InlineData("cli", "PID:", true)]
    [InlineData("env", "ID:acad-2024-", false)]
    public async Task FC_TGT_06_startup_accepts_upper_case_pid_and_id_prefix_via_cli_and_env(string source, string prefix, bool readOnly)
    {
        // First is always this test process (Gateway.Initialize), so the selector is known before the gateway starts.
        using var owner = Process.GetCurrentProcess();
        var selector = prefix + owner.Id;
        var extraArgs = new List<string>();
        var extraEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (readOnly) extraArgs.Add("--read-only");
        if (source == "cli")
        {
            extraArgs.Add("--target");
            extraArgs.Add(selector);
        }
        else
        {
            extraEnv[DwgMcpConfig.EnvTarget] = selector;
        }

        await using var h = await Gateway.StartAsync(twoEndpoints: false, extraArgs: extraArgs.ToArray(), extraEnv: extraEnv);
        Assert.Equal(owner.Id, h.First.Info.Pid);

        var read = await h.CallAsync("dwg_get_drawing_info");
        Assert.Null(read["error"]);
        Assert.NotEqual(true, read["result"].Value<bool?>("isError"));
        Assert.True(Body(read).Value<bool>("ok"));

        var after = Body(await h.CallAsync("dwg_get_current_target"))["result"];
        Assert.Equal("bound", after.Value<string>("state"));
        Assert.Equal(h.First.Info.Pid, after.Value<int>("pid"));
        Assert.Equal(h.First.Info.TargetId, after.Value<string>("target_id"));
        Assert.False(after.Value<bool>("selection_confirmed"));
    }

    [Theory]
    [InlineData("PID:", "pid:")]
    [InlineData("ID:acad-2024-", "id:acad-2024-")]
    public async Task FC_TGT_03_FC_TGT_06_upper_case_pid_or_id_prefix_is_an_explicit_selector_that_moves_a_binding_only_with_rebind(
        string prefix, string canonicalPrefix)
    {
        await using var h = await Gateway.StartAsync(twoEndpoints: true);
        var initial = await h.CallAsync("dwg_switch_target", new JObject
        {
            ["target"] = "pid:" + h.First.Info.Pid,
            ["verify"] = true
        });
        Assert.NotEqual(true, initial["result"].Value<bool?>("isError"));
        var before = Body(await h.CallAsync("dwg_get_current_target"))["result"];
        var selector = prefix + h.Second.Info.Pid;

        // Without rebind the canonical explicit selector is refused like lowercase pid:/id:, not as auto/year.
        var refused = await h.CallAsync("dwg_switch_target", new JObject
        {
            ["target"] = selector,
            ["verify"] = true
        });
        Assert.Null(refused["error"]);
        Assert.True(refused["result"].Value<bool?>("isError"));
        var refusedError = Body(refused).Value<string>("error");
        Assert.StartsWith("TARGET_REBIND_REQUIRED: the current instance is still live and confirmed: pid:" + h.First.Info.Pid, refusedError, StringComparison.Ordinal);
        Assert.Contains("dwg_switch_target(target=\"" + canonicalPrefix + h.Second.Info.Pid + "\", verify=true, rebind=true)", refusedError, StringComparison.Ordinal);
        Assert.True(JToken.DeepEquals(before, Body(await h.CallAsync("dwg_get_current_target"))["result"]));
        Assert.Empty(h.Second.Requests);

        var rebound = await h.CallAsync("dwg_switch_target", new JObject
        {
            ["target"] = selector,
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

    private const string EmptySelectorRefusal =
        "INVALID_TARGET_SELECTOR: Empty target selector. Expected auto, a 4-digit AutoCAD year (2022-2027), pid:<PID>, or id:acad-<year>-<PID>. The binding was not changed.";

    private static readonly string[] BlankSelectors = { "", "   ", "\t\r\n", null };

    [Theory]
    [InlineData("", false)]
    [InlineData("", true)]
    [InlineData("   ", true)]
    [InlineData("\t\r\n", true)]
    [InlineData(null, false)]
    [InlineData(null, true)]
    public async Task FC_TGT_06_FC_ERR_02_empty_or_blank_selector_when_unbound_refuses_without_selecting_or_contacting_host(string selector, bool verify)
    {
        await using var h = await Gateway.StartAsync(twoEndpoints: false);
        var before = Body(await h.CallAsync("dwg_get_current_target"))["result"];
        Assert.Equal("none", before.Value<string>("state"));

        var reply = await h.CallAsync("dwg_switch_target", new JObject
        {
            ["target"] = TargetArgument(selector),
            ["verify"] = verify
        });
        AssertEmptySelectorRefused(reply, selector, verify, rebind: false);

        var after = Body(await h.CallAsync("dwg_get_current_target"))["result"];
        Assert.True(JToken.DeepEquals(before, after));
        Assert.Empty(h.First.Requests);
    }

    [Fact]
    public async Task FC_TGT_06_FC_ERR_02_empty_or_blank_selector_when_bound_refuses_and_keeps_confirmation_and_generation()
    {
        await using var h = await Gateway.StartAsync(twoEndpoints: false);
        var initial = await h.CallAsync("dwg_switch_target", new JObject
        {
            ["target"] = "pid:" + h.First.Info.Pid,
            ["verify"] = true
        });
        Assert.NotEqual(true, initial["result"].Value<bool?>("isError"));
        var before = Body(await h.CallAsync("dwg_get_current_target"))["result"];
        Assert.Equal("bound", before.Value<string>("state"));
        Assert.True(before.Value<bool>("selection_confirmed"));
        var requestsBefore = h.First.Requests.Count;

        foreach (var selector in BlankSelectors)
        {
            foreach (var verify in new[] { false, true })
            {
                foreach (var rebind in new[] { false, true })
                {
                    var reply = await h.CallAsync("dwg_switch_target", new JObject
                    {
                        ["target"] = TargetArgument(selector),
                        ["verify"] = verify,
                        ["rebind"] = rebind
                    });
                    AssertEmptySelectorRefused(reply, selector, verify, rebind);

                    var after = Body(await h.CallAsync("dwg_get_current_target"))["result"];
                    Assert.True(JToken.DeepEquals(before, after), $"Binding changed after blank selector '{selector}' (verify={verify}, rebind={rebind}).");
                    Assert.Equal(requestsBefore, h.First.Requests.Count);
                }
            }
        }
    }

    private static JToken TargetArgument(string selector)
        => selector == null ? JValue.CreateNull() : new JValue(selector);

    private static void AssertEmptySelectorRefused(JObject reply, string selector, bool verify, bool rebind)
    {
        Assert.Null(reply["error"]);
        Assert.True(reply["result"].Value<bool?>("isError"), $"Expected isError=true for blank selector '{selector}' (verify={verify}, rebind={rebind}).");
        var body = Body(reply);
        Assert.False(body.Value<bool>("ok"));
        Assert.Equal(EmptySelectorRefusal, body.Value<string>("error"));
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
        private string discoveryDir;
        private Process process, secondIdentity;
        private Task<string> stderr, identityOutput, identityError;
        private int id = 10;
        internal Endpoint First { get; private set; }
        internal Endpoint Second { get; private set; }

        internal static async Task<Gateway> StartAsync(
            bool twoEndpoints = true,
            string[] extraArgs = null,
            IDictionary<string, string> extraEnv = null)
        {
            var gateway = new Gateway();
            try { await gateway.Initialize(twoEndpoints, extraArgs, extraEnv); return gateway; }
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

        private async Task Initialize(bool twoEndpoints, string[] extraArgs, IDictionary<string, string> extraEnv)
        {
            using var owner = Process.GetCurrentProcess();
            First = new Endpoint(owner.Id, owner.StartTime.ToUniversalTime());

            discoveryDir = Path.Combine(root, "Bimwright", "dwg-mcp");
            Directory.CreateDirectory(discoveryDir);
            File.WriteAllText(Path.Combine(discoveryDir, First.Info.TargetId + ".json"), JsonConvert.SerializeObject(First.Info));

            if (twoEndpoints)
            {
                // An idle gateway provides a second owned live PID without starting AutoCAD.
                secondIdentity = Process.Start(CreateStartInfo(Path.Combine(root, "identity")));
                identityOutput = secondIdentity.StandardOutput.ReadToEndAsync();
                identityError = secondIdentity.StandardError.ReadToEndAsync();
                Second = new Endpoint(secondIdentity.Id, secondIdentity.StartTime.ToUniversalTime());
                File.WriteAllText(Path.Combine(discoveryDir, Second.Info.TargetId + ".json"), JsonConvert.SerializeObject(Second.Info));
            }

            var start = CreateStartInfo(root);
            if (extraArgs != null)
            {
                foreach (var arg in extraArgs) start.ArgumentList.Add(arg);
            }
            if (extraEnv != null)
            {
                foreach (var kv in extraEnv) start.Environment[kv.Key] = kv.Value;
            }
            process = Process.Start(start);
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

        internal async Task StopSecondIdentityAsync()
        {
            await StopProcess(secondIdentity);
            if (identityOutput != null) await identityOutput;
            if (identityError != null) await identityError;
            secondIdentity?.Dispose();
            secondIdentity = null;
            identityOutput = null;
            identityError = null;
        }

        internal void RemoveDiscoveryFile(Endpoint endpoint)
        {
            var path = Path.Combine(discoveryDir, endpoint.Info.TargetId + ".json");
            if (File.Exists(path)) File.Delete(path);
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
