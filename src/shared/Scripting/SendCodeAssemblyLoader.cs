using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Bimwright.Dwg.Plugin.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
#if NET
using System.Runtime.Loader;
#endif

namespace Bimwright.Dwg.Plugin
{
    internal sealed class CompiledScriptArtifact
    {
        public byte[] PeBytes { get; set; }
        public byte[] PdbBytes { get; set; }
        public string EntryType { get; set; }
        public string EntryMethod { get; set; }
        public Dictionary<string, object>[] SkippedReferences { get; set; }
    }

    internal sealed class ScriptExecutionOutcome
    {
        public bool Ok { get; set; }
        public object Result { get; set; }
        public string Error { get; set; }
        public Dictionary<string, object> Location { get; set; }
    }

    /// <summary>
    /// Executes compiled send_code script assemblies without leaking assemblies across calls:
    /// - On .NET 8/10 (AutoCAD 2025-2027), loads script assemblies in a collectible
    ///   AssemblyLoadContext, detaches any return object referencing the dynamic assembly into a
    ///   bounded JToken while preserving host/COM rejection with zero property reads, and captures
    ///   runtime exception details inside the collectible frame. Outside AutoCAD, each context
    ///   unloads immediately in finally. Inside AutoCAD (where Acdbmgd's ExtensionLoader pins
    ///   every loaded assembly via AppDomain.AssemblyLoad), reuses loaded collectible assemblies
    ///   in a bounded 128-entry LRU cache (calling Unload() on eviction) so repeated identical
    ///   scripts do not multiply pinned assemblies.
    /// - On .NET Framework 4.8 (AutoCAD 2022-2024), caches loaded assemblies (bounded 128 entries)
    ///   by script+references hash so identical scripts reuse the loaded assembly.
    /// - Caches compiled PE/PDB bytes (bounded 64 entries) to skip recompilation of identical scripts.
    /// </summary>
    internal static class SendCodeAssemblyLoader
    {
        private const int MaxCachedByteEntries = 64;
        private const int MaxCachedLoadedAssemblies = 128;
        private const int MaxGraphDepth = 16;
        private const int MaxGraphNodes = 10_000;
        private const int MaxScanNodes = 4_000;

        private static readonly object ArtifactCacheGate = new object();
        private static readonly Dictionary<string, CompiledScriptArtifact> ArtifactCache =
            new Dictionary<string, CompiledScriptArtifact>(StringComparer.Ordinal);
        private static readonly LinkedList<string> ArtifactCacheOrder = new LinkedList<string>();

#if NET
        private sealed class CachedCollectibleAssembly
        {
            public CollectibleScriptLoadContext Context;
            public Assembly Assembly;
            public LinkedListNode<string> OrderNode;
        }

        private static readonly object LoadedContextGate = new object();
        private static readonly Dictionary<string, CachedCollectibleAssembly> LoadedContextCache =
            new Dictionary<string, CachedCollectibleAssembly>(StringComparer.Ordinal);
        private static readonly LinkedList<string> LoadedContextOrder = new LinkedList<string>();
        private static readonly bool DetectedAutoCadExtensionLoader =
            Type.GetType("Autodesk.AutoCAD.Runtime.ExtensionLoader, Acdbmgd", throwOnError: false) != null;

        internal static Func<bool> HostPinsLoadedAssembliesOverride { get; set; }
        internal static int? MaxCachedLoadedAssembliesOverride { get; set; }

        internal static bool HostPinsLoadedAssemblies()
            => HostPinsLoadedAssembliesOverride != null
                ? HostPinsLoadedAssembliesOverride()
                : DetectedAutoCadExtensionLoader;

        internal static int LoadedContextCacheCount
        {
            get { lock (LoadedContextGate) return LoadedContextCache.Count; }
        }
#else
        private static readonly ConcurrentDictionary<string, Assembly> Net48AssemblyCache =
            new ConcurrentDictionary<string, Assembly>(StringComparer.Ordinal);
#endif

        internal static void ClearCaches()
        {
            lock (ArtifactCacheGate)
            {
                ArtifactCache.Clear();
                ArtifactCacheOrder.Clear();
            }
#if NET
            List<CollectibleScriptLoadContext> toUnload = null;
            lock (LoadedContextGate)
            {
                if (LoadedContextCache.Count > 0)
                {
                    toUnload = new List<CollectibleScriptLoadContext>(LoadedContextCache.Count);
                    foreach (var entry in LoadedContextCache.Values)
                        toUnload.Add(entry.Context);
                    LoadedContextCache.Clear();
                    LoadedContextOrder.Clear();
                }
            }
            if (toUnload != null)
            {
                foreach (var ctx in toUnload)
                {
                    try { ctx.Unload(); } catch { }
                }
            }
#else
            Net48AssemblyCache.Clear();
#endif
        }

        internal static string ComputeCacheKey(string code, Type globalsType, string[] imports, Assembly[] references)
        {
            using (var sha = SHA256.Create())
            {
                var sb = new StringBuilder();
                sb.Append(code ?? string.Empty).Append('\0');
                sb.Append(globalsType?.AssemblyQualifiedName ?? string.Empty).Append('\0');
                if (imports != null)
                {
                    for (int i = 0; i < imports.Length; i++)
                        sb.Append(imports[i] ?? string.Empty).Append(';');
                }
                sb.Append('\0');
                if (references != null)
                {
                    var paths = references
                        .Where(a => a != null && !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                        .Select(a => a.Location)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
                    foreach (var p in paths)
                        sb.Append(p).Append('\n');
                }

                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                var hex = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                    hex.Append(hash[i].ToString("x2"));
                return hex.ToString();
            }
        }

        internal static bool TryGetCached(string cacheKey, out CompiledScriptArtifact artifact)
        {
            artifact = null;
            if (string.IsNullOrEmpty(cacheKey)) return false;
            lock (ArtifactCacheGate)
            {
                return ArtifactCache.TryGetValue(cacheKey, out artifact);
            }
        }

        internal static void CacheArtifact(string cacheKey, CompiledScriptArtifact artifact)
        {
            if (string.IsNullOrEmpty(cacheKey) || artifact?.PeBytes == null || artifact.PeBytes.Length == 0) return;
            lock (ArtifactCacheGate)
            {
                if (ArtifactCache.ContainsKey(cacheKey))
                {
                    ArtifactCache[cacheKey] = artifact;
                    return;
                }
                if (ArtifactCache.Count >= MaxCachedByteEntries && ArtifactCacheOrder.First != null)
                {
                    var oldest = ArtifactCacheOrder.First.Value;
                    ArtifactCacheOrder.RemoveFirst();
                    ArtifactCache.Remove(oldest);
                }
                ArtifactCache[cacheKey] = artifact;
                ArtifactCacheOrder.AddLast(cacheKey);
            }
        }

        internal static ScriptExecutionOutcome ExecuteScript(CompiledScriptArtifact artifact, string cacheKey, object globals)
        {
#if NET
            if (HostPinsLoadedAssemblies() && !string.IsNullOrEmpty(cacheKey))
                return ExecuteCachedCollectible(artifact, cacheKey, globals);
            return ExecuteCollectible(artifact, globals, out _);
#else
            Assembly assembly;
            if (!string.IsNullOrEmpty(cacheKey) && Net48AssemblyCache.TryGetValue(cacheKey, out var cached))
            {
                assembly = cached;
            }
            else
            {
                assembly = LoadNet48Assembly(artifact);
                if (!string.IsNullOrEmpty(cacheKey) && Net48AssemblyCache.Count < MaxCachedLoadedAssemblies)
                    Net48AssemblyCache.TryAdd(cacheKey, assembly);
            }

            return InvokeEntryPoint(assembly, artifact, globals, detachDynamicTypes: false);
#endif
        }

#if !NET
        private static Assembly LoadNet48Assembly(CompiledScriptArtifact artifact)
        {
            if (artifact.PdbBytes != null && artifact.PdbBytes.Length > 0)
            {
                try { return Assembly.Load(artifact.PeBytes, artifact.PdbBytes); }
                catch (BadImageFormatException) { }
            }
            return Assembly.Load(artifact.PeBytes);
        }
#endif

#if NET
        private static Assembly LoadFromArtifact(CollectibleScriptLoadContext alc, CompiledScriptArtifact artifact)
        {
            using (var pe = new MemoryStream(artifact.PeBytes, writable: false))
            using (var pdb = artifact.PdbBytes != null && artifact.PdbBytes.Length > 0
                ? new MemoryStream(artifact.PdbBytes, writable: false)
                : null)
            {
                return pdb != null ? alc.LoadFromStream(pe, pdb) : alc.LoadFromStream(pe);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ScriptExecutionOutcome ExecuteCachedCollectible(
            CompiledScriptArtifact artifact, string cacheKey, object globals)
        {
            Assembly assembly = null;
            lock (LoadedContextGate)
            {
                if (LoadedContextCache.TryGetValue(cacheKey, out var cached))
                {
                    LoadedContextOrder.Remove(cached.OrderNode);
                    LoadedContextOrder.AddLast(cached.OrderNode);
                    assembly = cached.Assembly;
                }
            }

            if (assembly == null)
            {
                var hostContext = AssemblyLoadContext.GetLoadContext(typeof(SendCodeAssemblyLoader).Assembly)
                    ?? AssemblyLoadContext.Default;
                var alc = new CollectibleScriptLoadContext(hostContext);
                try
                {
                    assembly = LoadFromArtifact(alc, artifact);
                }
                catch
                {
                    try { alc.Unload(); } catch { }
                    throw;
                }

                CollectibleScriptLoadContext evicted = null;
                CollectibleScriptLoadContext redundant = null;
                var capacity = Math.Max(1, MaxCachedLoadedAssembliesOverride ?? MaxCachedLoadedAssemblies);
                lock (LoadedContextGate)
                {
                    if (LoadedContextCache.TryGetValue(cacheKey, out var existing))
                    {
                        LoadedContextOrder.Remove(existing.OrderNode);
                        LoadedContextOrder.AddLast(existing.OrderNode);
                        assembly = existing.Assembly;
                        redundant = alc;
                    }
                    else
                    {
                        while (LoadedContextCache.Count >= capacity && LoadedContextOrder.First != null)
                        {
                            var oldestKey = LoadedContextOrder.First.Value;
                            LoadedContextOrder.RemoveFirst();
                            if (LoadedContextCache.TryGetValue(oldestKey, out var oldestEntry))
                            {
                                LoadedContextCache.Remove(oldestKey);
                                evicted = oldestEntry.Context;
                                break;
                            }
                        }

                        var node = LoadedContextOrder.AddLast(cacheKey);
                        LoadedContextCache[cacheKey] = new CachedCollectibleAssembly
                        {
                            Context = alc,
                            Assembly = assembly,
                            OrderNode = node
                        };
                    }
                }

                if (redundant != null) { try { redundant.Unload(); } catch { } }
                if (evicted != null) { try { evicted.Unload(); } catch { } }
            }

            return InvokeEntryPoint(assembly, artifact, globals, detachDynamicTypes: true);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static ScriptExecutionOutcome ExecuteCollectible(
            CompiledScriptArtifact artifact, object globals, out WeakReference contextRef)
        {
            var hostContext = AssemblyLoadContext.GetLoadContext(typeof(SendCodeAssemblyLoader).Assembly)
                ?? AssemblyLoadContext.Default;
            var alc = new CollectibleScriptLoadContext(hostContext);
            contextRef = new WeakReference(alc, trackResurrection: true);
            try
            {
                var assembly = LoadFromArtifact(alc, artifact);
                return InvokeEntryPoint(assembly, artifact, globals, detachDynamicTypes: true);
            }
            finally
            {
                alc.Unload();
            }
        }

        private sealed class CollectibleScriptLoadContext : AssemblyLoadContext
        {
            private readonly AssemblyLoadContext _hostContext;

            public CollectibleScriptLoadContext(AssemblyLoadContext hostContext)
                : base(name: "Bimwright.Dwg.SendCode", isCollectible: true)
            {
                _hostContext = hostContext;
            }

            protected override Assembly Load(AssemblyName assemblyName)
            {
                try
                {
                    return _hostContext.LoadFromAssemblyName(assemblyName);
                }
                catch
                {
                    foreach (var loaded in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        if (!loaded.IsDynamic && GetLoadContext(loaded) != this
                            && AssemblyName.ReferenceMatchesDefinition(assemblyName, loaded.GetName()))
                        {
                            return loaded;
                        }
                    }
                    return null;
                }
            }
        }
#endif

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ScriptExecutionOutcome InvokeEntryPoint(
            Assembly assembly, CompiledScriptArtifact artifact, object globals, bool detachDynamicTypes)
        {
            try
            {
                var entryType = assembly.GetType(artifact.EntryType ?? "Submission#0", throwOnError: true);
                var entryMethod = entryType.GetMethod(
                    artifact.EntryMethod ?? "<Factory>",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (entryMethod == null)
                    throw new MissingMethodException(entryType.FullName, artifact.EntryMethod ?? "<Factory>");

                var submissionArray = new object[] { globals, null };
                var returned = entryMethod.Invoke(null, new object[] { submissionArray });
                object rawResult = returned;
                if (returned is Task<object> taskObj)
                    rawResult = taskObj.GetAwaiter().GetResult();
                else if (returned is Task task)
                {
                    task.GetAwaiter().GetResult();
                    rawResult = null;
                }

                var finalResult = detachDynamicTypes ? DetachFromAssembly(rawResult, assembly) : rawResult;
                return new ScriptExecutionOutcome { Ok = true, Result = finalResult };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException tie && tie.InnerException != null
                    ? tie.InnerException.GetBaseException()
                    : ex.GetBaseException();
                if (inner is OperationCanceledException)
                    throw inner;

                Dictionary<string, object> location = null;
                // Q9 / 9.2: a frame inside a saved module names module:<name> through its #line directive.
                var frame = new StackTrace(inner, true).GetFrames()?
                    .FirstOrDefault(f => f.GetFileLineNumber() > 0
                        && (string.Equals(f.GetFileName(), "script", StringComparison.OrdinalIgnoreCase)
                            || (f.GetFileName() ?? string.Empty).StartsWith("module:", StringComparison.Ordinal)));
                if (frame != null)
                {
                    location = new Dictionary<string, object>
                    {
                        ["source"] = string.Equals(frame.GetFileName(), "script", StringComparison.OrdinalIgnoreCase) ? "script" : frame.GetFileName(),
                        ["line"] = frame.GetFileLineNumber(),
                        ["column"] = frame.GetFileColumnNumber() > 0 ? (object)frame.GetFileColumnNumber() : null
                    };
                }

                return new ScriptExecutionOutcome
                {
                    Ok = false,
                    Result = null,
                    Error = inner.GetType().Name + ": " + inner.Message,
                    Location = location
                };
            }
        }

        internal static bool IsHostType(Type objectType)
        {
            if (objectType == null) return false;
            for (var type = objectType; type != null; type = type.BaseType)
            {
                if (type.IsCOMObject || (type.Namespace?.StartsWith("Autodesk.", StringComparison.Ordinal) ?? false))
                    return true;
            }
            foreach (var iface in objectType.GetInterfaces())
            {
                if (iface.IsCOMObject || (iface.Namespace?.StartsWith("Autodesk.", StringComparison.Ordinal) ?? false))
                    return true;
            }
            return false;
        }

        internal static object DetachFromAssembly(object value, Assembly dynamicAssembly)
        {
            if (value == null || dynamicAssembly == null) return value;
            if (value is McpTaskResult task)
            {
                var detachedValue = DetachPayload(task.Value, dynamicAssembly);
                var detachedDetails = DetachPayload(task.Details, dynamicAssembly);
                if (ReferenceEquals(detachedValue, task.Value) && ReferenceEquals(detachedDetails, task.Details))
                    return task;
                return task.IsPassed
                    ? McpTaskResult.Pass(detachedValue)
                    : McpTaskResult.Fail(task.ErrorCode, task.ErrorMessage, detachedDetails);
            }

            return DetachPayload(value, dynamicAssembly);
        }

        private static object DetachPayload(object obj, Assembly dynamicAssembly)
        {
            if (obj == null) return null;
            var type = obj.GetType();
            if (IsScalarOrSafeLeaf(obj, type))
                return obj;
            // Never walk AutoCAD/COM host objects before Newtonsoft/DtoContractResolver rejects them.
            if (IsHostType(type))
                throw new JsonSerializationException("Return JSON-safe DTO values instead of AutoCAD/COM objects.");

            int scanBudget = MaxScanNodes;
            if (!ContainsDynamicAssemblyType(obj, dynamicAssembly, new HashSet<object>(ReferenceEqualityComparer.Instance), 0, ref scanBudget))
                return obj;

            int nodeCount = 0;
            return ToDetachedJToken(obj, new HashSet<object>(ReferenceEqualityComparer.Instance), 0, ref nodeCount);
        }

        private static bool IsScalarOrSafeLeaf(object obj, Type type)
        {
            return type.IsPrimitive
                || type == typeof(string)
                || type == typeof(decimal)
                || type == typeof(DateTime)
                || type == typeof(DateTimeOffset)
                || type == typeof(Guid)
                || type == typeof(TimeSpan)
                || obj is JToken;
        }

        private static bool IsSealedSafeElementType(Type elementType)
        {
            if (elementType == null) return false;
            return elementType.IsPrimitive
                || elementType == typeof(string)
                || elementType == typeof(decimal)
                || elementType == typeof(DateTime)
                || elementType == typeof(DateTimeOffset)
                || elementType == typeof(Guid)
                || elementType == typeof(TimeSpan);
        }

        private static bool ContainsDynamicAssemblyType(
            object obj,
            Assembly target,
            HashSet<object> visiting,
            int depth,
            ref int remainingBudget)
        {
            if (obj == null) return false;
            // Fail closed when scan budget or nesting depth is exceeded so collectible
            // AssemblyLoadContext types can never escape undetached.
            if (remainingBudget <= 0 || depth > MaxGraphDepth) return true;
            remainingBudget--;

            var type = obj.GetType();
            if (IsScalarOrSafeLeaf(obj, type)) return false;
            if (IsHostType(type)) return false;
            if (ReferencesAssembly(type, target)) return true;
            if (type.IsEnum) return false;

            if (type.IsArray && IsSealedSafeElementType(type.GetElementType())) return false;
            if (type.IsGenericType)
            {
                var args = type.GetGenericArguments();
                bool allSafe = args.Length > 0;
                for (int i = 0; i < args.Length; i++)
                {
                    if (!IsSealedSafeElementType(args[i])) { allSafe = false; break; }
                }
                if (allSafe && (obj is IEnumerable || obj is IDictionary))
                    return false;
            }

            var isRef = !type.IsValueType;
            if (isRef && !visiting.Add(obj)) return false;
            try
            {
                if (obj is IDictionary dict)
                {
                    foreach (DictionaryEntry entry in dict)
                    {
                        if (remainingBudget <= 0) return true;
                        if (ContainsDynamicAssemblyType(entry.Key, target, visiting, depth + 1, ref remainingBudget)) return true;
                        if (ContainsDynamicAssemblyType(entry.Value, target, visiting, depth + 1, ref remainingBudget)) return true;
                    }
                    return false;
                }

                if (obj is IEnumerable seq)
                {
                    foreach (var item in seq)
                    {
                        if (remainingBudget <= 0) return true;
                        if (ContainsDynamicAssemblyType(item, target, visiting, depth + 1, ref remainingBudget)) return true;
                    }
                    return false;
                }

                // Fail closed on non-primitive wrapper structs/classes (ITuple, KeyValuePair, etc.)
                // whose fields or properties may hold dynamic-assembly references.
                return true;
            }
            finally
            {
                if (isRef) visiting.Remove(obj);
            }
        }

        private static JToken ToDetachedJToken(object value, HashSet<object> visiting, int depth, ref int nodeCount)
        {
            if (value == null) return JValue.CreateNull();
            if (++nodeCount > MaxGraphNodes || depth > MaxGraphDepth)
                return new JValue("[truncated: object graph limit exceeded]");

            if (value is JToken jt) return jt.DeepClone();
            if (value is string s) return new JValue(s);
            if (value is bool b) return new JValue(b);
            if (value is int i) return new JValue(i);
            if (value is long l) return new JValue(l);
            if (value is double d) return new JValue(d);
            if (value is float f) return new JValue(f);
            if (value is decimal m) return new JValue(m);
            if (value is short sh) return new JValue(sh);
            if (value is byte by) return new JValue(by);
            if (value is sbyte sb) return new JValue(sb);
            if (value is ushort us) return new JValue(us);
            if (value is uint ui) return new JValue(ui);
            if (value is ulong ul) return new JValue(ul);
            if (value is char ch) return new JValue(ch.ToString());
            if (value is DateTime dt) return new JValue(dt);
            if (value is DateTimeOffset dto) return new JValue(dto);
            if (value is Guid g) return new JValue(g);
            if (value is TimeSpan ts) return new JValue(ts);

            var type = value.GetType();
            if (IsHostType(type))
                throw new JsonSerializationException("Return JSON-safe DTO values instead of AutoCAD/COM objects.");

            if (type.IsEnum)
            {
                var underlying = Enum.GetUnderlyingType(type);
                return underlying == typeof(ulong)
                    ? new JValue(Convert.ToUInt64(value))
                    : new JValue(Convert.ToInt64(value));
            }

            var isRef = !type.IsValueType;
            if (isRef && !visiting.Add(value)) return JValue.CreateNull();
            try
            {
                if (value is IDictionary dict)
                {
                    var obj = new JObject();
                    foreach (DictionaryEntry entry in dict)
                    {
                        if (nodeCount >= MaxGraphNodes)
                        {
                            obj["__truncated__"] = true;
                            break;
                        }
                        var key = entry.Key?.ToString() ?? string.Empty;
                        obj[key] = ToDetachedJToken(entry.Value, visiting, depth + 1, ref nodeCount);
                    }
                    return obj;
                }

                if (value is IEnumerable seq)
                {
                    var arr = new JArray();
                    foreach (var item in seq)
                    {
                        if (nodeCount >= MaxGraphNodes)
                        {
                            arr.Add(new JValue("[truncated: object graph limit exceeded]"));
                            break;
                        }
                        arr.Add(ToDetachedJToken(item, visiting, depth + 1, ref nodeCount));
                    }
                    return arr;
                }

                var result = new JObject();
                foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!prop.CanRead || prop.GetIndexParameters().Length != 0) continue;
                    if (nodeCount >= MaxGraphNodes)
                    {
                        result["__truncated__"] = true;
                        break;
                    }
                    object propValue;
                    try { propValue = prop.GetValue(value, null); }
                    catch { continue; }
                    result[prop.Name] = ToDetachedJToken(propValue, visiting, depth + 1, ref nodeCount);
                }
                foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (nodeCount >= MaxGraphNodes)
                    {
                        result["__truncated__"] = true;
                        break;
                    }
                    object fieldValue;
                    try { fieldValue = field.GetValue(value); }
                    catch { continue; }
                    result[field.Name] = ToDetachedJToken(fieldValue, visiting, depth + 1, ref nodeCount);
                }
                return result;
            }
            finally
            {
                if (isRef) visiting.Remove(value);
            }
        }

        private sealed class ReferenceEqualityComparer : IEqualityComparer<object>
        {
            public static readonly ReferenceEqualityComparer Instance = new ReferenceEqualityComparer();
            public new bool Equals(object x, object y) => ReferenceEquals(x, y);
            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }

        private static bool ReferencesAssembly(Type type, Assembly target)
        {
            if (type == null) return false;
            if (type.Assembly == target) return true;
            if (type.HasElementType && ReferencesAssembly(type.GetElementType(), target)) return true;
            if (type.IsGenericType)
            {
                foreach (var arg in type.GetGenericArguments())
                {
                    if (ReferencesAssembly(arg, target)) return true;
                }
            }
            return false;
        }
    }
}
