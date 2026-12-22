using System;
using System.IO;
using System.Linq;
using System.Threading;
using Bimwright.Dwg.Plugin;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Bimwright.Dwg.Plugin.Scripting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace Bimwright.Dwg.Plugin.Handlers
{
    public class SendCodeHandler : IAcadCommand
    {
        private const int ExecutionTimeoutMilliseconds = 30000;
        private static readonly string[] Imports = {
            "System", "System.Collections.Generic", "System.Linq",
            "Autodesk.AutoCAD.ApplicationServices", "Autodesk.AutoCAD.DatabaseServices",
            "Autodesk.AutoCAD.EditorInput", "Autodesk.AutoCAD.Geometry"
        };
#if ACAD2025_OR_GREATER
        private static readonly Lazy<IsolatedScriptRuntime> Runtime = new Lazy<IsolatedScriptRuntime>(() =>
            new IsolatedScriptRuntime(Path.GetDirectoryName(typeof(SendCodeHandler).Assembly.Location)));
#endif

        public string Name => "send_code";
        public string Description => "Execute C# code against the AutoCAD API.";
        public CommandSchema Schema => CommandSchemas.SendCode;

        public class Globals
        {
            public Document doc;
            public Database db;
            public Editor ed;
        }

        public class GlobalsWithData : Globals
        {
            public JToken data;
        }

        public CommandResult Execute(Document doc, JToken parameters)
        {
            var code = (string)parameters?["code"];
            if (string.IsNullOrWhiteSpace(code)) return CommandResult.Fail("code parameter is required");
            JToken data;
            bool compileOnly;
            bool taskV1;
            System.Collections.Generic.IReadOnlyList<ScriptModule> modules;
            try
            {
                ScriptInputContract.Validate(parameters);
                // Q9 / 9.2: saved modules arrive resolved; every revision hash and the order are verified first.
                modules = ScriptModuleContract.ParseWire(parameters);
                data = ScriptInputContract.ParseData(parameters?["data_json"]?.Value<string>());
                compileOnly = parameters?.Value<bool?>("compile_only") ?? false;
                taskV1 = ScriptTaskContract.IsTaskV1(parameters);
            }
            catch (ArgumentException ex) { return CommandResult.Fail(ex.Message); }

#if NETFRAMEWORK
            PrivateDependencyResolver.Register(Path.GetDirectoryName(typeof(SendCodeHandler).Assembly.Location));
#endif
            string validationError;
            var moduleNames = modules?.Select(m => m.Name).ToArray();
            var moduleCodes = modules?.Select(m => m.Code).ToArray();
            try
            {
#if ACAD2025_OR_GREATER
                validationError = Runtime.Value.Validate(code);
                if (validationError == null && modules != null) validationError = Runtime.Value.ValidateModules(moduleNames, moduleCodes);
#else
                validationError = Bimwright.Dwg.Scripting.ScriptEngine.Validate(code);
                if (validationError == null && modules != null) validationError = Bimwright.Dwg.Scripting.ScriptEngine.ValidateModules(moduleNames, moduleCodes);
#endif
            }
            // The first Roslyn call also loads the compiler: report the whole chain (issue #37).
            catch (Exception ex) { return CommandResult.Fail(ErrorSanitizer.Sanitize(ScriptExceptionText.Describe(ex))); }
            if (validationError != null) return CommandResult.Fail(validationError);

            Globals globals = data == null ? new Globals() : new GlobalsWithData { data = data };
            globals.doc = doc; globals.db = doc.Database; globals.ed = doc.Editor;
            var imports = data == null ? Imports : Imports.Concat(new[] { "Newtonsoft.Json.Linq" }).ToArray();
            if (taskV1) imports = imports.Concat(new[] { ScriptTaskContract.Import }).ToArray();
            var originalOut = Console.Out;
            var captured = new StringWriter();
            Console.SetOut(captured);
            System.Collections.Generic.Dictionary<string, object> payload = null;
            try
            {
                var refs = AppDomain.CurrentDomain.GetAssemblies()
                    .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location)).ToArray();
                var manifestHash = modules == null ? null : ScriptModuleContract.ManifestHash(modules);
                var cacheKey = SendCodeAssemblyLoader.ComputeCacheKey(
                    modules == null ? code : code + "\n\0modules:" + manifestHash, globals.GetType(), imports, refs);
                CompiledScriptArtifact artifact = null;
                if (!compileOnly)
                {
                    SendCodeAssemblyLoader.TryGetCached(cacheKey, out artifact);
                }

                if (artifact == null)
                {
                    System.Collections.Generic.Dictionary<string, object> compiled;
                    using (var cts = new CancellationTokenSource(ExecutionTimeoutMilliseconds))
                    {
#if ACAD2025_OR_GREATER
                        compiled = modules == null
                            ? Runtime.Value.Compile(code, globals.GetType(), refs, imports, cts.Token)
                            : Runtime.Value.CompileModules(code, moduleNames, moduleCodes, globals.GetType(), refs, imports, cts.Token);
#else
                        compiled = modules == null
                            ? Bimwright.Dwg.Scripting.ScriptEngine.Compile(code, globals.GetType(), refs, imports, cts.Token)
                            : Bimwright.Dwg.Scripting.ScriptEngine.CompileModules(code, moduleNames, moduleCodes, globals.GetType(), refs, imports, cts.Token);
#endif
                    }

                    var compileOk = compiled.TryGetValue("ok", out var okObj) && okObj is bool b && b;
                    payload = new System.Collections.Generic.Dictionary<string, object>
                    {
                        ["ok"] = compileOk,
                        ["result"] = null,
                        ["error"] = compiled.TryGetValue("error", out var errObj) ? errObj : null,
                        ["compiled"] = compileOk,
                        ["compile_only"] = compileOnly,
                        ["executed"] = false,
                        ["diagnostics"] = compiled.TryGetValue("diagnostics", out var diagObj) ? diagObj : Array.Empty<System.Collections.Generic.Dictionary<string, object>>(),
                        ["location"] = null
                    };
                    if (compiled.TryGetValue("skipped_references", out var compiledSkipped) && compiledSkipped != null)
                        payload["skipped_references"] = compiledSkipped;
                    if (compiled.TryGetValue("module_signatures", out var moduleSignatures) && moduleSignatures != null)
                        payload["module_signatures"] = moduleSignatures;

                    if (compileOk)
                    {
                        artifact = new CompiledScriptArtifact
                        {
                            PeBytes = (byte[])compiled["pe_bytes"],
                            PdbBytes = compiled.TryGetValue("pdb_bytes", out var pdbObj) ? (byte[])pdbObj : null,
                            EntryType = compiled.TryGetValue("entry_type", out var typeObj) ? (string)typeObj : "Submission#0",
                            EntryMethod = compiled.TryGetValue("entry_method", out var methodObj) ? (string)methodObj : "<Factory>",
                            SkippedReferences = compiled.TryGetValue("skipped_references", out var skipObj)
                                ? skipObj as System.Collections.Generic.Dictionary<string, object>[]
                                : null
                        };
                        SendCodeAssemblyLoader.CacheArtifact(cacheKey, artifact);
                    }
                }
                else
                {
                    payload = new System.Collections.Generic.Dictionary<string, object>
                    {
                        ["ok"] = true,
                        ["result"] = null,
                        ["error"] = null,
                        ["compiled"] = true,
                        ["compile_only"] = false,
                        ["executed"] = false,
                        ["diagnostics"] = Array.Empty<System.Collections.Generic.Dictionary<string, object>>(),
                        ["location"] = null
                    };
                    if (artifact.SkippedReferences != null && artifact.SkippedReferences.Length != 0)
                        payload["skipped_references"] = artifact.SkippedReferences;
                }

                if (modules != null)
                {
                    payload["script_modules_version"] = ScriptModuleContract.Version;
                    payload["module_manifest_hash"] = manifestHash;
                }

                if (artifact != null && !compileOnly)
                {
                    payload["executed"] = true;
                    var outcome = SendCodeAssemblyLoader.ExecuteScript(artifact, cacheKey, globals);
                    payload["ok"] = outcome.Ok;
                    payload["result"] = outcome.Result;
                    payload["error"] = outcome.Error;
                    payload["location"] = outcome.Location;
                }

                ScriptTaskContract.Apply(payload, taskV1, ErrorSanitizer.Sanitize);
                payload["result"] = SerializeResult(payload["result"]);
                if (payload["error"] is string error) payload["error"] = ErrorSanitizer.Sanitize(error);
                if (payload["diagnostics"] is System.Collections.Generic.Dictionary<string, object>[] diagnostics)
                    foreach (var diagnostic in diagnostics)
                        diagnostic["message"] = ErrorSanitizer.Sanitize((string)diagnostic["message"]);
                if (payload.TryGetValue("skipped_references", out var skippedValue) && skippedValue is System.Collections.Generic.Dictionary<string, object>[] skipped)
                    foreach (var skip in skipped)
                        skip["reason"] = ErrorSanitizer.Sanitize((string)skip["reason"]);
            }
            // Only compilation has a time limit. An OperationCanceledException from a running
            // script is a script error: its changes may already be in the drawing.
            catch (OperationCanceledException) when (!(payload != null && payload.TryGetValue("executed", out var ran) && ran is bool started && started))
            { return CommandResult.Fail("compilation cancelled after 30s; the script did not run"); }
            catch (Exception ex)
            {
                payload = payload ?? new System.Collections.Generic.Dictionary<string, object>();
                payload["ok"] = false;
                payload["result"] = null;
                payload["error"] = ErrorSanitizer.Sanitize(ScriptExceptionText.Describe(ex));
                if (taskV1) payload["_task"] = new System.Collections.Generic.Dictionary<string, object> { ["contract"] = ScriptTaskContract.TaskV1, ["status"] = "not_reported" };
            }
            finally { Console.SetOut(originalOut); }
            payload["stdout"] = captured.ToString();
            payload["script_inputs_version"] = ScriptInputContract.Version;
            return CommandResult.Success(payload);
        }

        private static object SerializeResult(object value)
        {
            if (value == null)
                return null;
            if (value is JToken token)
                return token;
            return JToken.FromObject(value, JsonSerializer.Create(new JsonSerializerSettings
            {
                ContractResolver = new DtoContractResolver()
            }));
        }

        private sealed class DtoContractResolver : DefaultContractResolver
        {
            protected override JsonContract CreateContract(Type objectType)
            {
                // Resolve each runtime type before Newtonsoft walks its properties,
                // including host objects nested in DTOs, collections or derived types.
                for (var type = objectType; type != null; type = type.BaseType)
                {
                    if (IsHostType(type))
                        throw new JsonSerializationException("Return JSON-safe DTO values instead of AutoCAD/COM objects.");
                }
                if (objectType.GetInterfaces().Any(IsHostType))
                    throw new JsonSerializationException("Return JSON-safe DTO values instead of AutoCAD/COM objects.");
                return base.CreateContract(objectType);
            }

            private static bool IsHostType(Type type)
                => type.IsCOMObject || (type.Namespace?.StartsWith("Autodesk.", StringComparison.Ordinal) ?? false);
        }
    }
}
