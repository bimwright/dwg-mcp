using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Server.Bake;
using ModelContextProtocol.Server;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Bimwright.Dwg.Server.Tools
{
    /// <summary>Q9 / 9.2 Code Modules: store access, host compile validation, write policy and audit shared by the tools.</summary>
    internal static class CodeModuleTools
    {
        internal static Func<CodeModuleStore> StoreFactory = () => new CodeModuleStore();

        /// <summary>Call journal for the Q9 local tools (opt-in call log); tests point it at a temp file.</summary>
        internal static Func<ServerLogger> AuditLog = () => ServerLogger.Default;

        internal static string WritePolicyRefusal(string tool)
        {
            var config = ServerState.Config ?? new DwgMcpConfig();
            if (config.IsConfigCorrupt) return ServerState.ReadOnlyMessage(tool);
            if (config.ReadOnlyOrDefault)
                return "READ_ONLY: " + tool + " is disabled in read-only mode (--read-only / BIMWRIGHT_DWG_READ_ONLY); module storage was not changed.";
            if (!config.EnableSendCodeOrDefault)
                return "SEND_CODE_DISABLED: " + tool + " is disabled because send_code is off (--disable-send-code / BIMWRIGHT_DWG_ENABLE_SEND_CODE=0); module storage was not changed.";
            return null;
        }

        internal static JObject Describe(CodeModuleRecord record) => new JObject
        {
            ["name"] = record.Revision.Name, ["hash"] = record.Revision.Hash, ["description"] = record.Description,
            ["code_sha256"] = record.Revision.CodeSha256, ["requires"] = new JArray(record.Revision.Requires),
            ["byte_count"] = ScriptModuleContract.Utf8Bytes(record.Revision.Code), ["signatures"] = record.Signatures.DeepClone(),
            ["compiled_host"] = record.CompiledHost.DeepClone(), ["updated_at"] = record.UpdatedAt
        };

        internal static string StoreUnavailable(Exception ex)
            => Failure("MODULE_STORE_UNAVAILABLE: module storage could not be read or written (" + ex.GetType().Name + "); nothing was changed.");

        internal static string Failure(string error, JToken compileReceipt = null)
        {
            var result = new JObject { ["ok"] = false, ["error"] = ErrorSanitizer.Sanitize(error) };
            if (compileReceipt != null) result["compile_receipt"] = compileReceipt;
            return result.ToString(Formatting.None);
        }

        // Audit for the Q9 local tools (modules and user skills): the opt-in call journal keeps names, hashes and lengths;
        // CallLogPrivacy turns "code" into length + SHA-256 and masks secret-looking text (SecretMasker / BakeRedactor).
        internal static async Task<string> Audited(string tool, object parameters, Func<Task<string>> run)
        {
            var requestId = Guid.NewGuid().ToString("N");
            var clock = Stopwatch.StartNew();
            var log = AuditLog();
            log.LogStart(requestId, tool, parameters);
            string reply = null;
            try { return reply = await run().ConfigureAwait(false); }
            finally
            {
                JObject body = null;
                try { body = reply == null ? null : JObject.Parse(reply); } catch (JsonException) { }
                var ok = body?.Value<bool?>("ok") == true;
                var error = body?.Value<string>("error");
                var code = error == null ? null : error.Split(':')[0];
                log.LogFinish(requestId, tool, ok, clock.ElapsedMilliseconds, ok ? null : code ?? "failed");
            }
        }

        internal static async Task<CodeModuleCompilation> CompileOnHostAsync(CodeModuleSnapshot snapshot, string name, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var request = new JObject
            {
                ["code"] = "return null;", ["compile_only"] = true, ["script_inputs_version"] = ScriptInputContract.Version,
                ["script_modules_version"] = ScriptModuleContract.Version, ["modules"] = new JArray(snapshot.Roots),
                ["resolved_modules"] = ScriptModuleContract.ToWire(snapshot.Modules)
            };
            var response = await ToolGateway.SendRaw("send_code", request).ConfigureAwait(false);
            var result = response?.Result as JObject ?? (response?.Result == null ? null : JObject.FromObject(response.Result));
            var receipt = new JObject
            {
                ["ok"] = response?.Ok == true && result?.Value<bool?>("ok") == true,
                ["error"] = response?.Ok == true ? result?["error"]?.DeepClone() : response?.Error,
                ["diagnostics"] = result?["diagnostics"]?.DeepClone()
            };
            if (response == null || !response.Ok)
                throw new CodeModuleValidationException(response?.Error ?? "SCRIPT_COMPILE_FAILED: AutoCAD did not answer the compile-only request; no module was saved.", receipt);
            if (result?.Value<bool?>("ok") != true || result.Value<bool?>("compiled") != true)
                throw new CodeModuleValidationException(ScriptModuleContract.CompileFailed + ": the module does not compile on the pinned AutoCAD host; no module was saved. "
                    + (result?.Value<string>("error") ?? string.Empty), receipt);

            var signatures = (result["module_signatures"] as JObject)?[name] as JArray;
            var year = response.Target?["acad_year"]?.Type == JTokenType.Integer ? response.Target.Value<int>("acad_year") : 0;
            if (result.Value<bool?>("compile_only") != true || result.Value<bool?>("executed") != false
                || result["script_modules_version"]?.Type != JTokenType.Integer || result.Value<int>("script_modules_version") != ScriptModuleContract.Version
                || result.Value<string>("module_manifest_hash") != snapshot.ManifestHash
                || signatures == null || signatures.Count > 200 || signatures.Any(s => s.Type != JTokenType.String || s.Value<string>().Length > 512)
                || year < 2022 || year > 2027)
                throw new CodeModuleValidationException(ScriptModuleContract.CompileFailed
                    + ": the AutoCAD compile-only receipt is incomplete or does not match the submitted modules; no module was saved.", receipt);
            return new CodeModuleCompilation(year, signatures.Values<string>());
        }
    }

    internal sealed class CodeModuleValidationException : Exception
    {
        internal JObject Receipt { get; }
        internal CodeModuleValidationException(string error, JObject receipt) : base(error) { Receipt = receipt; }
    }

    [McpServerToolType]
    public sealed class CodeModuleReadTools
    {
        [McpServerTool(Name = "dwg_list_code_modules", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false), Description(
            "List saved C# helper modules from local storage without contacting AutoCAD; use it before reusing, replacing or deleting a module. " +
            "name_filter matches part of a name; include_code adds the source (default false); start_index is the zero-based page offset; limit is 1-500 (default 100). " +
            "Returns each module's revision hash, requires, signatures, dependency_status (current, changed, missing, cycle, limit_exceeded) and the AutoCAD year that compiled it. " +
            "Example: {\"name_filter\":\"geom\",\"include_code\":true,\"start_index\":0,\"limit\":10}.")]
        public static Task<string> ListCodeModules(
            [Description("Optional part of a module name to match (case-sensitive).")] string name_filter = "",
            [Description("Set true to include each module's source code.")] bool include_code = false,
            [Description("Zero-based page offset.")] int start_index = 0,
            [Description("Page size, 1-500.")] int limit = 100)
            => CodeModuleTools.Audited("list_code_modules", new { name_filter, include_code, start_index, limit }, () =>
            {
                try
                {
                    var page = CodeModuleTools.StoreFactory().ReadPage(name_filter, start_index, limit);
                    var rows = new JArray(page.Items.Select(item =>
                    {
                        var row = CodeModuleTools.Describe(item.Record);
                        row["dependency_status"] = item.DependencyStatus;
                        if (include_code) row["code"] = item.Record.Revision.Code;
                        return row;
                    }));
                    var next = (long)start_index + rows.Count;
                    return Task.FromResult(new JObject
                    {
                        ["ok"] = true, ["modules"] = rows, ["total"] = page.TotalCount, ["start_index"] = start_index, ["limit"] = limit,
                        ["returned"] = rows.Count, ["has_more"] = next < page.TotalCount,
                        ["next_start_index"] = next < page.TotalCount ? new JValue(next) : JValue.CreateNull()
                    }.ToString(Formatting.None));
                }
                catch (ScriptModuleException ex) { return Task.FromResult(CodeModuleTools.Failure(ex.Message)); }
                catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException) { return Task.FromResult(CodeModuleTools.StoreUnavailable(ex)); }
            });
    }

    [McpServerToolType]
    public sealed class CodeModuleWriteTools
    {
        [McpServerTool(Name = "dwg_save_code_module", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false), Description(
            "Save a reusable C# helper module for dwg_send_code after a compile-only check on the pinned AutoCAD (an active drawing is required; nothing runs). " +
            "name: 1-64 lowercase letters, digits or underscores starting with a letter; code: types, delegates and methods only (no top-level statements, fields, async, #load/#r/#line); " +
            "description is optional; requires lists saved modules it uses. expected_hash is optional: omit it to create or replace, or pass the current hash from dwg_list_code_modules to replace only that revision (MODULE_CONFLICT otherwise). " +
            "Credential-like source is refused (pass secrets as send_code data). Limits: 64 KiB per module, 32 resolved modules, 256 KiB total, dependency depth 16. " +
            "Changes local storage; AutoCAD UNDO cannot restore it. Removed under --read-only or when send_code is off. " +
            "Example: {\"name\":\"geom_helper\",\"code\":\"public static class Geom { public static double Mid(double a, double b) => (a + b) / 2; }\",\"requires\":[]}.")]
        public static Task<string> SaveCodeModule(
            [Description("Module name, e.g. geom_helper.")] string name,
            [Description("C# source: types, delegates and methods only.")] string code,
            [Description("Optional one-line description (500 characters maximum).")] string description = "",
            [Description("Optional names of saved modules this module uses.")] string[] requires = null,
            [Description("Optional current revision hash from dwg_list_code_modules; omit to create or replace.")] string expected_hash = null)
            => CodeModuleTools.Audited("save_code_module", new { name, code, description_length = description?.Length ?? 0, requires, expected_hash }, async () =>
            {
                var refusal = CodeModuleTools.WritePolicyRefusal("dwg_save_code_module");
                if (refusal != null) return CodeModuleTools.Failure(refusal);
                try
                {
                    var saved = await CodeModuleTools.StoreFactory().SaveAsync(name, code, description, requires, expected_hash,
                        (snapshot, token) => CodeModuleTools.CompileOnHostAsync(snapshot, name, token)).ConfigureAwait(false);
                    return new JObject
                    {
                        ["ok"] = true, ["saved"] = saved.Changed, ["unchanged"] = !saved.Changed, ["module"] = CodeModuleTools.Describe(saved.Record),
                        ["validation"] = new JObject
                        {
                            ["compile"] = "passed", ["module_manifest_hash"] = saved.ValidationManifestHash, ["host_year"] = saved.Validation.HostYear,
                            ["native_verified"] = false, ["runtime_observed"] = false
                        }
                    }.ToString(Formatting.None);
                }
                catch (ScriptModuleException ex) { return CodeModuleTools.Failure(ex.Message); }
                catch (CodeModuleValidationException ex) { return CodeModuleTools.Failure(ex.Message, ex.Receipt); }
                catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException) { return CodeModuleTools.StoreUnavailable(ex); }
            });

        [McpServerTool(Name = "dwg_delete_code_module", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false), Description(
            "Delete a saved C# helper module from local storage without contacting AutoCAD. " +
            "expected_hash is optional: pass the current hash from dwg_list_code_modules to delete only that revision (MODULE_CONFLICT otherwise). " +
            "Refuses with MODULE_IN_USE while another saved module requires it; there is no force delete. AutoCAD UNDO cannot restore it. " +
            "Removed under --read-only or when send_code is off. Example: {\"name\":\"geom_helper\",\"expected_hash\":\"<hash from dwg_list_code_modules>\"}.")]
        public static Task<string> DeleteCodeModule(
            [Description("Module name to delete.")] string name,
            [Description("Optional current revision hash from dwg_list_code_modules.")] string expected_hash = null)
            => CodeModuleTools.Audited("delete_code_module", new { name, expected_hash }, () =>
            {
                var refusal = CodeModuleTools.WritePolicyRefusal("dwg_delete_code_module");
                if (refusal != null) return Task.FromResult(CodeModuleTools.Failure(refusal));
                try
                {
                    var deleted = CodeModuleTools.StoreFactory().Delete(name, expected_hash);
                    return Task.FromResult(new JObject
                    {
                        ["ok"] = true, ["deleted"] = true, ["name"] = deleted.Revision.Name, ["hash"] = deleted.Revision.Hash
                    }.ToString(Formatting.None));
                }
                catch (ScriptModuleException ex) { return Task.FromResult(CodeModuleTools.Failure(ex.Message)); }
                catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException) { return Task.FromResult(CodeModuleTools.StoreUnavailable(ex)); }
            });
    }
}
