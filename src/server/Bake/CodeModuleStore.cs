using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Bimwright.Dwg.Plugin;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Bimwright.Dwg.Server.Bake
{
    internal sealed class CodeModuleCompilation
    {
        internal int HostYear { get; }
        internal ReadOnlyCollection<string> Signatures { get; }

        internal CodeModuleCompilation(int hostYear, IEnumerable<string> signatures)
        {
            if (hostYear < 2022 || hostYear > 2027)
                throw new ScriptModuleException(ScriptModuleContract.CompileFailed, "a verified AutoCAD compile host (2022-2027) is required; no module was saved.");
            HostYear = hostYear;
            Signatures = Array.AsReadOnly((signatures ?? Enumerable.Empty<string>()).ToArray());
        }

        internal JObject Host(string manifestHash) => new JObject
        {
            ["host_year"] = HostYear, ["compile_verified"] = true, ["native_verified"] = false,
            ["runtime_observed"] = false, ["module_manifest_hash"] = manifestHash
        };
    }

    internal sealed class CodeModuleRecord
    {
        internal ScriptModule Revision { get; }
        internal string Description { get; }
        internal JArray Signatures { get; }
        internal JObject CompiledHost { get; }
        internal string UpdatedAt { get; }

        internal CodeModuleRecord(ScriptModule revision, string description, JArray signatures, JObject compiledHost, string updatedAt)
        {
            Revision = revision; Description = description; Signatures = signatures; CompiledHost = compiledHost; UpdatedAt = updatedAt;
        }
    }

    internal sealed class CodeModuleSnapshot
    {
        internal ReadOnlyCollection<string> Roots { get; }
        internal ReadOnlyCollection<ScriptModule> Modules { get; }
        internal string ManifestHash { get; }

        internal CodeModuleSnapshot(IEnumerable<string> roots, IEnumerable<ScriptModule> modules)
        {
            Roots = Array.AsReadOnly(roots.ToArray());
            Modules = Array.AsReadOnly(modules.ToArray());
            ManifestHash = ScriptModuleContract.ManifestHash(Modules);
        }
    }

    internal sealed class CodeModuleSaveResult
    {
        internal CodeModuleRecord Record { get; }
        internal bool Changed { get; }
        internal CodeModuleCompilation Validation { get; }
        internal string ValidationManifestHash { get; }

        internal CodeModuleSaveResult(CodeModuleRecord record, bool changed, CodeModuleCompilation validation, string manifestHash)
        {
            Record = record; Changed = changed; Validation = validation; ValidationManifestHash = manifestHash;
        }
    }

    internal sealed class CodeModuleListItem
    {
        internal CodeModuleRecord Record { get; }
        internal string DependencyStatus { get; }
        internal CodeModuleListItem(CodeModuleRecord record, string dependencyStatus) { Record = record; DependencyStatus = dependencyStatus; }
    }

    internal sealed class CodeModulePage
    {
        internal ReadOnlyCollection<CodeModuleListItem> Items { get; }
        internal int TotalCount { get; }
        internal CodeModulePage(IEnumerable<CodeModuleListItem> items, int totalCount) { Items = Array.AsReadOnly(items.ToArray()); TotalCount = totalCount; }
    }

    /// <summary>
    /// Q9 / 9.2 Code Modules store: one JSON document under
    /// <c>%LOCALAPPDATA%\Bimwright\dwg-mcp\modules\modules.json</c>. Same record shape, limits, identity and
    /// error codes as the rvt-mcp store (its SQLite heads); writes are a temp file swapped in with the family
    /// File.Replace retry, serialized across gateway processes by a lock file. Integrity failures are reported
    /// and never reset.
    /// </summary>
    internal sealed class CodeModuleStore
    {
        internal const int SchemaVersion = 1;
        internal const long MaxStoreBytes = 64L * 1024 * 1024;
        internal const string StoreBusy = "MODULE_STORE_BUSY";
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false, true);

        /// <summary>Test seam replacing %LOCALAPPDATA%\Bimwright\dwg-mcp\modules.</summary>
        internal static string DirectoryOverride { get; set; }

        internal static string DefaultDirectory => !string.IsNullOrWhiteSpace(DirectoryOverride)
            ? Path.GetFullPath(DirectoryOverride)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Bimwright", "dwg-mcp", "modules");

        private readonly string _directory;
        internal string FilePath => Path.Combine(_directory, "modules.json");
        private string LockPath => Path.Combine(_directory, "modules.lock");

        /// <summary>Test seam: runs between the write-phase checks and the file swap.</summary>
        internal Action<string> WriteCheckpointForTests { get; set; }

        internal CodeModuleStore(string directory = null)
        {
            _directory = Path.GetFullPath(directory ?? DefaultDirectory);
        }

        /// <summary>
        /// Saves or replaces one module after <paramref name="compile"/> confirmed that the host compiles it with its
        /// dependencies. expected_hash is optional: null keeps plain create-or-replace; a value must equal the
        /// current revision hash (MODULE_CONFLICT otherwise, nothing changes).
        /// </summary>
        internal async Task<CodeModuleSaveResult> SaveAsync(string name, string code, string description, IEnumerable<string> requires,
            string expectedHash, Func<CodeModuleSnapshot, CancellationToken, Task<CodeModuleCompilation>> compile,
            CancellationToken cancellation = default)
        {
            var candidate = new ScriptModule(name, code, requires);
            expectedHash = CheckHash(expectedHash);
            description = description ?? string.Empty;
            if (description.IndexOf('\0') >= 0 || description.Length > 500)
                throw new ScriptModuleException(ScriptModuleContract.InputInvalid, "description must be plain text of at most 500 characters.");
            if (!SourcePersistencePolicy.IsStorable(candidate.Code) || !SourcePersistencePolicy.IsStorable(description))
                throw new ScriptModuleException(ScriptModuleContract.SourceNotStorable,
                    "persisted source contains credential-like values; supply them at runtime (data) instead. Nothing was saved.");
            if (compile == null) throw new ArgumentNullException(nameof(compile));
            cancellation.ThrowIfCancellationRequested();

            var before = Read();
            CheckExpected(Find(before, name), expectedHash);
            var snapshot = Resolve(before, new[] { name }, candidate);

            // No lock is held while the host compiles.
            var validation = await compile(snapshot, cancellation).ConfigureAwait(false);
            if (validation == null)
                throw new ScriptModuleException(ScriptModuleContract.CompileFailed, "module compile validation did not pass; no module was saved.");
            cancellation.ThrowIfCancellationRequested();

            return WriteLocked(records =>
            {
                var current = Find(records, name);
                CheckExpected(current, expectedHash);
                foreach (var dependency in snapshot.Modules.Where(m => m.Name != name))
                    if (Find(records, dependency.Name)?.Revision.Hash != dependency.Hash)
                        throw new ScriptModuleException(ScriptModuleContract.Conflict, "a module dependency changed during compile validation; nothing was saved.");
                if (current != null && current.Revision.Hash == candidate.Hash && current.Description == description)
                    return (false, new CodeModuleSaveResult(current, false, validation, snapshot.ManifestHash));
                var record = new CodeModuleRecord(candidate, description, new JArray(validation.Signatures),
                    validation.Host(snapshot.ManifestHash), DateTimeOffset.UtcNow.ToString("o"));
                records.RemoveAll(r => r.Revision.Name == name);
                records.Add(record);
                return (true, new CodeModuleSaveResult(record, true, validation, snapshot.ManifestHash));
            });
        }

        /// <summary>Resolves roots and their dependencies (dependency order) for send_code.</summary>
        internal CodeModuleSnapshot Resolve(IEnumerable<string> roots)
        {
            var names = (roots ?? Enumerable.Empty<string>()).ToArray();
            foreach (var name in names) ScriptModuleContract.ValidateName(name);
            if (names.Distinct(StringComparer.Ordinal).Count() != names.Length)
                throw new ScriptModuleException(ScriptModuleContract.InputInvalid, "duplicate module roots.");
            if (names.Length > ScriptModuleContract.ModuleCount)
                throw new ScriptModuleException(ScriptModuleContract.LimitExceeded, "too many module roots (32 maximum).");
            return Resolve(Read(), names);
        }

        internal CodeModulePage ReadPage(string nameFilter, int startIndex, int limit)
        {
            if (startIndex < 0 || limit < 1 || limit > 500)
                throw new ScriptModuleException(ScriptModuleContract.InputInvalid, "start_index must be >= 0 and limit 1-500.");
            var records = Read();
            var matching = records.Where(r => r.Revision.Name.IndexOf(nameFilter ?? string.Empty, StringComparison.Ordinal) >= 0).ToArray();
            var items = new List<CodeModuleListItem>();
            foreach (var record in matching.Skip(startIndex).Take(limit))
            {
                var status = "current";
                try
                {
                    var snapshot = Resolve(records, new[] { record.Revision.Name });
                    if (record.CompiledHost.Value<string>("module_manifest_hash") != snapshot.ManifestHash) status = "changed";
                }
                catch (ScriptModuleException ex) when (ex.ErrorCode == ScriptModuleContract.NotFound
                    || ex.ErrorCode == ScriptModuleContract.Cycle || ex.ErrorCode == ScriptModuleContract.LimitExceeded)
                {
                    status = ex.ErrorCode == ScriptModuleContract.NotFound ? "missing"
                        : ex.ErrorCode == ScriptModuleContract.Cycle ? "cycle" : "limit_exceeded";
                }
                items.Add(new CodeModuleListItem(record, status));
            }
            return new CodeModulePage(items, matching.Length);
        }

        /// <summary>
        /// Deletes one module. expected_hash is optional (null deletes the current head); MODULE_IN_USE when another
        /// module requires it. There is no force delete.
        /// </summary>
        internal CodeModuleRecord Delete(string name, string expectedHash)
        {
            ScriptModuleContract.ValidateName(name);
            expectedHash = CheckHash(expectedHash);
            return WriteLocked(records =>
            {
                var current = Find(records, name)
                    ?? throw new ScriptModuleException(ScriptModuleContract.NotFound, "module '" + name + "' does not exist; nothing was deleted.");
                if (expectedHash != null) CheckExpected(current, expectedHash);
                var dependent = records.FirstOrDefault(r => r.Revision.Name != name && r.Revision.Requires.Contains(name, StringComparer.Ordinal));
                if (dependent != null)
                    throw new ScriptModuleException(ScriptModuleContract.InUse, "module '" + dependent.Revision.Name + "' requires '" + name + "'; nothing was deleted.");
                records.Remove(current);
                return (true, current);
            });
        }

        private static CodeModuleRecord Find(List<CodeModuleRecord> records, string name)
            => records.FirstOrDefault(r => string.Equals(r.Revision.Name, name, StringComparison.Ordinal));

        private static CodeModuleSnapshot Resolve(List<CodeModuleRecord> records, string[] roots, ScriptModule candidate = null)
        {
            var heights = new Dictionary<string, int>(StringComparer.Ordinal);
            var active = new HashSet<string>(StringComparer.Ordinal);
            var order = new List<ScriptModule>();
            long bytes = 0;
            void Visit(string name, int depth)
            {
                if (depth > ScriptModuleContract.DependencyDepth)
                    throw new ScriptModuleException(ScriptModuleContract.LimitExceeded, "module dependency graph is too deep (16 maximum).");
                if (active.Contains(name)) throw new ScriptModuleException(ScriptModuleContract.Cycle, "module dependency cycle through '" + name + "'.");
                if (heights.TryGetValue(name, out var height))
                {
                    if (depth + height - 1 > ScriptModuleContract.DependencyDepth)
                        throw new ScriptModuleException(ScriptModuleContract.LimitExceeded, "module dependency graph is too deep (16 maximum).");
                    return;
                }
                var revision = candidate?.Name == name ? candidate : Find(records, name)?.Revision;
                if (revision == null) throw new ScriptModuleException(ScriptModuleContract.NotFound, "module '" + name + "' does not exist.");
                bytes += ScriptModuleContract.Utf8Bytes(revision.Code);
                if (order.Count + 1 > ScriptModuleContract.ModuleCount || bytes > ScriptModuleContract.ResolvedModuleBytes)
                    throw new ScriptModuleException(ScriptModuleContract.LimitExceeded, "resolved modules exceed 32 modules or 256 KiB UTF-8.");
                active.Add(name);
                foreach (var dependency in revision.Requires) Visit(dependency, depth + 1);
                active.Remove(name);
                heights[name] = 1 + revision.Requires.Select(d => heights[d]).DefaultIfEmpty(0).Max();
                order.Add(revision);
            }
            foreach (var root in roots) Visit(root, 1);
            return new CodeModuleSnapshot(roots, order);
        }

        private static void CheckExpected(CodeModuleRecord current, string expectedHash)
        {
            if (expectedHash != null && current?.Revision.Hash != expectedHash)
                throw new ScriptModuleException(ScriptModuleContract.Conflict,
                    "the module head does not match expected_hash; nothing was changed. List the module, review it and retry with its current hash.");
        }

        private static string CheckHash(string hash)
        {
            if (hash == null) return null;
            var lower = hash.ToLowerInvariant();
            if (!ScriptModuleContract.IsValidHash(lower))
                throw new ScriptModuleException(ScriptModuleContract.InputInvalid, "expected_hash must be a 64-character hex revision hash.");
            return lower;
        }

        private List<CodeModuleRecord> Read()
        {
            RefuseLinkedPath();
            if (!File.Exists(FilePath)) return new List<CodeModuleRecord>();
            string text;
            try
            {
                using (var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (stream.Length > MaxStoreBytes) throw Corrupt();
                    using (var reader = new StreamReader(stream, Utf8NoBom)) text = reader.ReadToEnd();
                }
            }
            catch (DecoderFallbackException) { throw Corrupt(); }
            return Parse(text);
        }

        private static List<CodeModuleRecord> Parse(string text)
        {
            try
            {
                // Strings stay strings: date-like text (updated_at, module source) must round-trip byte for byte.
                JObject root;
                using (var reader = new JsonTextReader(new StringReader(text)) { DateParseHandling = DateParseHandling.None })
                {
                    root = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                    if (reader.Read()) throw Corrupt();
                }
                if (root["schema_version"]?.Type != JTokenType.Integer || root.Value<int>("schema_version") != SchemaVersion
                    || !(root["modules"] is JArray modules)) throw Corrupt();
                var records = new List<CodeModuleRecord>();
                foreach (var item in modules)
                {
                    if (!(item is JObject entry) || !(entry["requires"] is JArray requires) || requires.Any(r => r.Type != JTokenType.String)
                        || !(entry["signatures"] is JArray signatures) || signatures.Any(s => s.Type != JTokenType.String)
                        || !(entry["compiled_host"] is JObject host) || host["compile_verified"]?.Type != JTokenType.Boolean
                        || !host.Value<bool>("compile_verified")) throw Corrupt();
                    string Text(string key) => entry[key]?.Type == JTokenType.String ? entry.Value<string>(key) : throw Corrupt();
                    var revision = new ScriptModule(Text("name"), Text("code"), requires.Values<string>());
                    if (revision.Code != Text("code") || revision.CodeSha256 != Text("code_sha256") || revision.Hash != Text("revision_hash")
                        || records.Any(r => r.Revision.Name == revision.Name)) throw Corrupt();
                    records.Add(new CodeModuleRecord(revision, Text("description"), signatures, host, Text("updated_at")));
                }
                return records;
            }
            catch (JsonException) { throw Corrupt(); }
            catch (ScriptModuleException ex) when (ex.ErrorCode != ScriptModuleContract.StoreCorrupt) { throw Corrupt(); }
        }

        private static string Serialize(IEnumerable<CodeModuleRecord> records)
            => new JObject
            {
                ["schema_version"] = SchemaVersion,
                ["modules"] = new JArray(records.OrderBy(r => r.Revision.Name, StringComparer.Ordinal).Select(r => new JObject
                {
                    ["name"] = r.Revision.Name, ["revision_hash"] = r.Revision.Hash, ["code_sha256"] = r.Revision.CodeSha256,
                    ["requires"] = new JArray(r.Revision.Requires), ["code"] = r.Revision.Code, ["description"] = r.Description,
                    ["signatures"] = r.Signatures.DeepClone(), ["compiled_host"] = r.CompiledHost.DeepClone(), ["updated_at"] = r.UpdatedAt
                }))
            }.ToString(Formatting.Indented);

        private T WriteLocked<T>(Func<List<CodeModuleRecord>, (bool Changed, T Result)> mutate)
        {
            RefuseLinkedPath();
            Directory.CreateDirectory(_directory);
            RefuseLinkedPath();
            using (AcquireLock())
            {
                var records = Read();
                var (changed, result) = mutate(records);
                if (!changed) return result;
                WriteCheckpointForTests?.Invoke("before_swap");
                AtomicFileSwap.WriteAllText(FilePath, Serialize(records));
                return result;
            }
        }

        private FileStream AcquireLock()
        {
            for (var attempt = 1; ; attempt++)
            {
                try { return new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException) when (attempt < 50) { Thread.Sleep(20); }
                catch (IOException)
                {
                    throw new ScriptModuleException(StoreBusy, "module storage is in use by another gateway process; nothing was changed. Retry shortly.");
                }
            }
        }

        private void RefuseLinkedPath()
        {
            if (Plugin.Export.ExportPathPolicy.ValidateNoAdsOrReparsePoint(FilePath, "module storage") != null)
                throw new ScriptModuleException(ScriptModuleContract.StoreCorrupt,
                    "module storage path contains a symlink, junction or reparse point; it was not read or changed.");
        }

        private static ScriptModuleException Corrupt()
            => new ScriptModuleException(ScriptModuleContract.StoreCorrupt, "module storage failed integrity validation; it was not reset.");
    }
}
