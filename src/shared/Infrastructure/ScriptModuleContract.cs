using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace Bimwright.Dwg.Plugin
{
    /// <summary>A coded module contract failure; the message starts with the code (CODE: text).</summary>
    public sealed class ScriptModuleException : ArgumentException
    {
        public string ErrorCode { get; }
        public ScriptModuleException(string code, string message) : base(code + ": " + message) { ErrorCode = code; }
    }

    /// <summary>One saved helper module revision. Identity matches rvt-mcp (identity_version 1).</summary>
    public sealed class ScriptModule
    {
        public string Name { get; }
        public string Code { get; }
        public string CodeSha256 { get; }
        public string Hash { get; }
        public ReadOnlyCollection<string> Requires { get; }

        public ScriptModule(string name, string code, IEnumerable<string> requires = null)
        {
            ScriptModuleContract.ValidateName(name);
            if (string.IsNullOrWhiteSpace(code))
                throw new ScriptModuleException(ScriptModuleContract.InputInvalid, "module source is required.");
            Name = name;
            Code = ScriptModuleContract.NormalizeSource(code);
            if (ScriptModuleContract.Utf8Bytes(Code) > ScriptModuleContract.ModuleBytes)
                throw new ScriptModuleException(ScriptModuleContract.LimitExceeded, "module source exceeds 64 KiB UTF-8.");
            Requires = ScriptModuleContract.ValidateDependencies(name, requires);
            CodeSha256 = ScriptModuleContract.Sha256(Code);
            Hash = ScriptModuleContract.RevisionHash(Name, CodeSha256, Requires);
        }
    }

    /// <summary>
    /// Q9 / 9.2 Code Modules wire contract, shared by the gateway and the plugin. The gateway resolves
    /// saved modules and sends them with the script; the plugin verifies every revision hash, the
    /// dependency order and the limits before it compiles script and modules together.
    /// </summary>
    public static class ScriptModuleContract
    {
        public const int Version = 1;
        public const int IdentityVersion = 1;
        public const int ModuleBytes = 64 * 1024;
        public const int ModuleCount = 32;
        public const int ResolvedModuleBytes = 256 * 1024;
        public const int DependencyDepth = 16;

        public const string InputInvalid = "SCRIPT_INPUT_INVALID";
        public const string CompileFailed = "SCRIPT_COMPILE_FAILED";
        public const string SourceNotStorable = "SCRIPT_SOURCE_NOT_STORABLE";
        public const string Unsupported = "SCRIPT_MODULES_UNSUPPORTED";
        public const string NotFound = "MODULE_NOT_FOUND";
        public const string Cycle = "MODULE_CYCLE";
        public const string LimitExceeded = "MODULE_LIMIT_EXCEEDED";
        public const string Conflict = "MODULE_CONFLICT";
        public const string InUse = "MODULE_IN_USE";
        public const string StoreCorrupt = "MODULE_STORE_CORRUPT";

        public const string ScriptSource = "script";
        public const string ModuleSourcePrefix = "module:";

        private static readonly Regex NamePattern = new Regex("\\A[a-z][a-z0-9_]{0,63}\\z", RegexOptions.CultureInvariant);
        private static readonly Regex ReservedName = new Regex("\\A(con|prn|aux|nul|com[1-9]|lpt[1-9])\\z", RegexOptions.CultureInvariant);
        private static readonly Regex HashPattern = new Regex("\\A[a-f0-9]{64}\\z", RegexOptions.CultureInvariant);
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

        /// <summary>True when the request carries any module key (roots, resolved sources or the version marker).</summary>
        public static bool HasModules(JToken parameters)
            => parameters is JObject obj && (obj.Property("modules") != null || obj.Property("resolved_modules") != null
                || obj.Property("script_modules_version") != null);

        public static bool IsValidName(string name)
            => name != null && NamePattern.IsMatch(name) && !ReservedName.IsMatch(name);

        public static void ValidateName(string name)
        {
            if (!IsValidName(name))
                throw new ScriptModuleException(InputInvalid, "invalid module name. Use 1-64 lowercase ASCII letters, digits or underscores, starting with a letter (e.g. math_helper).");
        }

        public static bool IsValidHash(string hash) => hash != null && HashPattern.IsMatch(hash);

        public static ReadOnlyCollection<string> ValidateDependencies(string name, IEnumerable<string> requires)
        {
            var dependencies = (requires ?? Enumerable.Empty<string>()).ToArray();
            foreach (var dependency in dependencies) ValidateName(dependency);
            if (dependencies.Distinct(StringComparer.Ordinal).Count() != dependencies.Length)
                throw new ScriptModuleException(InputInvalid, "duplicate module dependencies are not allowed.");
            if (dependencies.Contains(name, StringComparer.Ordinal))
                throw new ScriptModuleException(Cycle, "a module cannot depend on itself.");
            if (dependencies.Length > ModuleCount)
                throw new ScriptModuleException(LimitExceeded, "too many direct dependencies (32 maximum).");
            return Array.AsReadOnly(dependencies);
        }

        public static string NormalizeSource(string source)
            => (source ?? string.Empty).Replace("\r\n", "\n").Replace("\r", "\n");

        public static int Utf8Bytes(string value) => Utf8.GetByteCount(value ?? string.Empty);

        public static string Sha256(string value)
        {
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(Utf8.GetBytes(value ?? string.Empty));
                var hex = new StringBuilder(hash.Length * 2);
                foreach (var b in hash) hex.Append(b.ToString("x2"));
                return hex.ToString();
            }
        }

        // Canonical JSON (ordinal key order, compact) as rvt-mcp ScriptIdentity; names and hashes need no escaping.
        public static string RevisionHash(string name, string codeSha256, IEnumerable<string> requires)
            => Sha256("{\"code_sha256\":\"" + codeSha256 + "\",\"identity_version\":" + IdentityVersion
                + ",\"name\":\"" + name + "\",\"requires\":" + NameArray(requires) + "}");

        public static string ManifestHash(IEnumerable<ScriptModule> modules)
            => Sha256("[" + string.Join(",", (modules ?? Enumerable.Empty<ScriptModule>()).Select(m =>
                "{\"hash\":\"" + m.Hash + "\",\"name\":\"" + m.Name + "\",\"requires\":" + NameArray(m.Requires) + "}")) + "]");

        private static string NameArray(IEnumerable<string> names)
            => "[" + string.Join(",", (names ?? Enumerable.Empty<string>()).Select(n => "\"" + n + "\"")) + "]";

        public static JArray ToWire(IEnumerable<ScriptModule> modules)
            => new JArray((modules ?? Enumerable.Empty<ScriptModule>()).Select(m => new JObject
            {
                ["name"] = m.Name, ["code"] = m.Code, ["hash"] = m.Hash, ["requires"] = new JArray(m.Requires)
            }));

        /// <summary>
        /// Plugin side: null when the request carries no module key; otherwise the verified modules in
        /// dependency order (each module after everything it requires). Any mismatch refuses the request.
        /// </summary>
        public static IReadOnlyList<ScriptModule> ParseWire(JToken parameters)
        {
            if (!HasModules(parameters)) return null;
            if (parameters["script_modules_version"]?.Type != JTokenType.Integer || parameters.Value<int>("script_modules_version") != Version)
                throw new ScriptModuleException(Unsupported, "module requests require script_modules_version=1.");
            if (!(parameters["modules"] is JArray roots) || roots.Count == 0 || roots.Count > ModuleCount
                || roots.Any(r => r.Type != JTokenType.String || !IsValidName(r.Value<string>())))
                throw new ScriptModuleException(InputInvalid, "modules must list 1-32 valid module names.");
            var rootNames = roots.Values<string>().ToArray();
            if (rootNames.Distinct(StringComparer.Ordinal).Count() != rootNames.Length)
                throw new ScriptModuleException(InputInvalid, "duplicate module roots.");
            if (!(parameters["resolved_modules"] is JArray resolved) || resolved.Count == 0 || resolved.Count > ModuleCount)
                throw new ScriptModuleException(LimitExceeded, "resolved_modules must hold 1-32 modules.");

            var ordered = new List<ScriptModule>();
            var heights = new Dictionary<string, int>(StringComparer.Ordinal);
            long bytes = 0;
            foreach (var item in resolved)
            {
                if (!(item is JObject entry) || entry["name"]?.Type != JTokenType.String || entry["code"]?.Type != JTokenType.String
                    || entry["hash"]?.Type != JTokenType.String || !(entry["requires"] is JArray requires)
                    || requires.Any(r => r.Type != JTokenType.String))
                    throw new ScriptModuleException(InputInvalid, "each resolved module needs name, code, hash and requires.");
                var module = new ScriptModule(entry.Value<string>("name"), entry.Value<string>("code"), requires.Values<string>());
                if (!string.Equals(module.Hash, entry.Value<string>("hash"), StringComparison.Ordinal))
                    throw new ScriptModuleException(InputInvalid, "module '" + module.Name + "' does not match its revision hash.");
                if (heights.ContainsKey(module.Name))
                    throw new ScriptModuleException(InputInvalid, "module '" + module.Name + "' is listed twice.");
                var height = 1;
                foreach (var dependency in module.Requires)
                {
                    if (!heights.TryGetValue(dependency, out var dependencyHeight))
                        throw new ScriptModuleException(InputInvalid, "module '" + module.Name + "' is listed before its dependency '" + dependency + "'.");
                    height = Math.Max(height, dependencyHeight + 1);
                }
                if (height > DependencyDepth)
                    throw new ScriptModuleException(LimitExceeded, "module dependency graph is too deep (16 maximum).");
                bytes += Utf8Bytes(module.Code);
                if (bytes > ResolvedModuleBytes)
                    throw new ScriptModuleException(LimitExceeded, "resolved modules exceed 256 KiB UTF-8.");
                heights.Add(module.Name, height);
                ordered.Add(module);
            }

            // The resolved set is exactly the closure of the roots: nothing missing, nothing extra.
            var byName = ordered.ToDictionary(m => m.Name, StringComparer.Ordinal);
            var reachable = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>(rootNames);
            while (pending.Count > 0)
            {
                var name = pending.Pop();
                if (!byName.TryGetValue(name, out var module))
                    throw new ScriptModuleException(NotFound, "module '" + name + "' was not resolved.");
                if (reachable.Add(name))
                    foreach (var dependency in module.Requires) pending.Push(dependency);
            }
            if (reachable.Count != ordered.Count)
                throw new ScriptModuleException(InputInvalid, "resolved_modules holds modules the roots do not require.");
            return ordered.AsReadOnly();
        }
    }
}
