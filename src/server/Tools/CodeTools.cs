using System.ComponentModel;
using System;
using System.Text.Json;
using System.Threading.Tasks;
using Bimwright.Dwg.Plugin;
using ModelContextProtocol.Server;
using Newtonsoft.Json;

namespace Bimwright.Dwg.Server.Tools
{
    [McpServerToolType]
    public class CodeTools
    {
        [McpServerTool(Name = "dwg_send_code"), Description(
            "Execute a C# snippet through dwg_send_code against the AutoCAD .NET API as an escape hatch. " +
            "Enabled by default on the meta toolset; the AutoCAD MCPDISABLECODE command disables it " +
            "for the session (MCPENABLECODE re-enables only that host gate; --disable-send-code or --read-only removes the tool). " +
            "WARNING: send_code runs arbitrary code with full access to the AutoCAD process " +
            "and local filesystem. Only use with trusted agents. " +
            "This is not a sandbox. Never use it to bypass a run_lisp refusal or execute untrusted LISP. " +
            "Globals available: Document doc, Database db, Editor ed. The script runs on the " +
            "document-lock thread; end with 'return <expr>;' or a trailing expression to return a " +
            "JSON-safe DTO value in the result field; AutoCAD/COM objects, including nested objects, are rejected. " +
            "Only inline synchronous snippets are supported: async/await and #load directives are rejected before execution. " +
            "Do not move AutoCAD API calls to Task.Run or other threads. Use System.Console.WriteLine for stdout output. " +
            "Optional data is JSON (512 KiB UTF-8 maximum), exposed as data (Newtonsoft JToken); null is omitted. Keep literals, coordinates and lists in data instead of code. " +
            "compile_only=true compiles without invoking script statements; an active drawing is still required. " +
            "Results add compiled, executed, compile_only, diagnostics[{source,line,column,code,message,severity,excerpt[{line,text,marker?,truncated?}]}] and optional runtime location; excerpt shows the error line ±2 with a ^ marker under the column, at most 200 chars per line. Read result.ok for script success. " +
            "result_contract=task_v1 imports McpTaskResult: return McpTaskResult.Pass(value) when the task is done or McpTaskResult.Fail(\"CODE\", \"message\", details) when it is not; " +
            "ok is then true only for Pass without a script error, result holds the Pass value or Fail details, and _task{contract,status=passed|failed|not_reported,error?} reports the outcome. " +
            "usage_context=project|test labels real work versus testing in the gateway call log only. " +
            "Enhanced calls require a matching plugin and must be direct calls, outside batch/baked tools; unsupported plugins are refused before code is sent. " +
            "modules names saved helpers (dwg_list_code_modules); they and their requires compile with the script, also with compile_only. " +
            "Compilation stops after 30s; a running script cannot be cancelled. It holds AutoCAD's main thread until it returns, " +
            "so a slow native call (for example Hatch.EvaluateHatch on a dense pattern) can outlast the 30s wait, leave AutoCAD busy or freeze it. " +
            "A loaded DLL whose metadata cannot be read is left out of the compile and listed in skipped_references. " +
            "An active drawing is required: when none is open, use dwg_list_recent_drawings and dwg_open_drawing first; the host refuses before executing code. " +
            "doc, db and ed are supplied from that active drawing. When modifying existing entities, call dwg_survey_change_impact first and read back after. " +
            "Put database writes in one using transaction from db.TransactionManager.StartTransaction(), and Commit only after validation succeeds. " +
            "Return host warnings and handled errors in your DTO. AutoCAD UNDO can reverse drawing edits; " +
            "filesystem writes are outside it, and the gateway does not roll back earlier committed transactions after a later script error. " +
            "Default namespaces: System, System.Collections.Generic, System.Linq, Autodesk.AutoCAD.ApplicationServices, " +
            "Autodesk.AutoCAD.DatabaseServices, Autodesk.AutoCAD.EditorInput, Autodesk.AutoCAD.Geometry. " +
            "Results above 1 MiB (and large result/stdout before the 10 MiB plugin cutoff) are saved whole as UTF-8 JSON to a local output_artifact (path/bytes/SHA-256/preview) and replaced by a compact receipt with mutation_applied=null and, up to 10 MiB, a schema of key names; " +
            "inspect scope and upstream truncation. Output files are kept at least 36 hours and at most 7 days (256 MiB total and 64 files, evicting only files older than 36 hours; 128 MiB/file max). " +
            "Keep results small, read the artifact, and never repeat a drawing mutation just to recover output.")]
        public static Task<string> SendCode(
            [Description("C# code to execute")] string code,
            [Description("Optional JSON input, up to 512 KiB UTF-8. Available as data (JToken); null is treated as omitted.")] JsonElement? data = null,
            [Description("Compile and return diagnostics without executing any script statement.")] bool compile_only = false,
            [Description("legacy (default) or task_v1. task_v1 requires returning McpTaskResult.Pass/Fail.")] string result_contract = "legacy",
            [Description("project for real drawing work, test for testing dwg-mcp itself, unknown (default). Recorded in the gateway call log only.")] string usage_context = "unknown",
            [Description("Optional saved module names from dwg_list_code_modules; their dependencies are added. Omit or [] for none.")] string[] modules = null)
        {
            if (result_contract != ScriptTaskContract.Legacy && result_contract != ScriptTaskContract.TaskV1)
                return Task.FromResult(JsonConvert.SerializeObject(new McpResponse { Ok = false, Error = "SCRIPT_INPUT_INVALID: result_contract must be legacy or task_v1." }));
            if (usage_context != "project" && usage_context != "test" && usage_context != "unknown")
                return Task.FromResult(JsonConvert.SerializeObject(new McpResponse { Ok = false, Error = "SCRIPT_INPUT_INVALID: usage_context must be project, test or unknown." }));
            var taskV1 = result_contract == ScriptTaskContract.TaskV1;
            var json = data.HasValue && data.Value.ValueKind != JsonValueKind.Null && data.Value.ValueKind != JsonValueKind.Undefined
                ? data.Value.GetRawText() : null;
            // Q9 / 9.2: saved modules resolve here and travel with the script; a refused call never reads the store.
            Bake.CodeModuleSnapshot snapshot = null;
            if (modules != null && modules.Length > 0 && !ReadOnlyPolicy.IsBlocked("send_code", ServerState.Config)
                && !SendCodePolicy.IsBlocked("send_code", null, ServerState.Config))
            {
                try { snapshot = CodeModuleTools.StoreFactory().Resolve(modules); }
                catch (ScriptModuleException ex) { return Task.FromResult(JsonConvert.SerializeObject(new McpResponse { Ok = false, Error = ex.Message })); }
                catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException)
                { return Task.FromResult(CodeModuleTools.StoreUnavailable(ex)); }
            }
            if (json == null && !compile_only && !taskV1 && snapshot == null)
                return ToolGateway.LoggedCall("send_code", new { code, usage_context }, new { code });
            try { ScriptInputContract.ParseData(json); }
            catch (ArgumentException ex) { return Task.FromResult(JsonConvert.SerializeObject(new McpResponse { Ok = false, Error = ex.Message })); }
            var request = new Newtonsoft.Json.Linq.JObject {
                ["code"] = code, ["compile_only"] = compile_only, ["script_inputs_version"] = ScriptInputContract.Version
            };
            if (json != null) request["data_json"] = json;
            if (taskV1) request["result_contract"] = result_contract;
            if (snapshot != null)
            {
                request["script_modules_version"] = ScriptModuleContract.Version;
                request["modules"] = new Newtonsoft.Json.Linq.JArray(snapshot.Roots);
                request["resolved_modules"] = ScriptModuleContract.ToWire(snapshot.Modules);
            }
            return ToolGateway.LoggedCall("send_code", new { code, compile_only, data_bytes = json == null ? 0 : System.Text.Encoding.UTF8.GetByteCount(json),
                result_contract, usage_context, modules = snapshot?.Roots, module_manifest_hash = snapshot?.ManifestHash }, request);
        }

        [McpServerTool(Name = "dwg_run_lisp", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false), Description(
            "Unavailable: LISP execution is blocked in this build. Retained for compatibility; " +
            "all file/code/command inputs are refused locally without reading files or contacting AutoCAD. " +
            "There is no isolated executor or approved-script trust mechanism. " +
            "Use dwg_inspect_lisp for static analysis only; clean/caution/dangerous never authorize execution. " +
            "MCPENABLECODE does not override this restriction. " +
            "Do not bypass refusal through dwg_send_code, batch, ToolBaker, or reformatted payloads.")]
        public static Task<string> RunLisp(
            [Description("Legacy file input; execution is blocked")] string file = null,
            [Description("Legacy source input; execution is blocked")] string code = null,
            [Description("Legacy command input; execution is blocked")] string command = null)
            => Task.FromResult(JsonConvert.SerializeObject(new
            {
                ok = false,
                blocked = true,
                error_code = LispExecutionPolicy.ErrorCode,
                execution_authorized = false,
                error = LispExecutionPolicy.Refusal
            }));
    }
}
