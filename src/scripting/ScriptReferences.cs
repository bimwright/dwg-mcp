using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using Microsoft.CodeAnalysis;

namespace Bimwright.Dwg.Scripting
{
    public sealed class SkippedScriptReference
    {
        public string Name { get; set; } = "";
        public string Path { get; set; } = "";
        public string Reason { get; set; } = "";
    }

    /// <summary>
    /// Turns assembly paths into Roslyn references, caching validated MetadataReference and
    /// skip entries by file path + LastWriteTimeUtc + Length, and skipping files whose metadata
    /// Roslyn cannot read (rvt-mcp #38: protected add-in DLLs rejected with CS0009).
    /// </summary>
    public static class ScriptReferences
    {
        private sealed class CachedReference
        {
            public long LastWriteTicks;
            public long Length;
            public MetadataReference Reference;
            public SkippedScriptReference Skipped;
        }

        private static readonly ConcurrentDictionary<string, CachedReference> Cache =
            new ConcurrentDictionary<string, CachedReference>(StringComparer.OrdinalIgnoreCase);

        public static void ClearCache() => Cache.Clear();

        public static MetadataReference[] FromPaths(IEnumerable<string> paths, out SkippedScriptReference[] skipped)
        {
            var references = new List<MetadataReference>();
            var skips = new List<SkippedScriptReference>();
            foreach (var path in paths)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                var entry = GetOrLoad(path);
                if (entry.Reference != null)
                {
                    references.Add(entry.Reference);
                }
                else if (entry.Skipped != null)
                {
                    skips.Add(new SkippedScriptReference
                    {
                        Name = entry.Skipped.Name,
                        Path = entry.Skipped.Path,
                        Reason = entry.Skipped.Reason
                    });
                }
            }
            skipped = skips.ToArray();
            return references.ToArray();
        }

        private static CachedReference GetOrLoad(string path)
        {
            long ticks = 0;
            long length = -1;
            try
            {
                var info = new FileInfo(path);
                if (info.Exists)
                {
                    ticks = info.LastWriteTimeUtc.Ticks;
                    length = info.Length;
                    if (Cache.TryGetValue(path, out var existing)
                        && existing.LastWriteTicks == ticks
                        && existing.Length == length)
                    {
                        return existing;
                    }
                }
            }
            catch
            {
                // Fall through to Load(path) which reports the structured skip reason.
            }

            CachedReference created;
            try
            {
                created = new CachedReference
                {
                    LastWriteTicks = ticks,
                    Length = length,
                    Reference = Load(path)
                };
            }
            catch (Exception ex) when (ex is BadImageFormatException || ex is IOException || ex is UnauthorizedAccessException)
            {
                created = new CachedReference
                {
                    LastWriteTicks = ticks,
                    Length = length,
                    Skipped = new SkippedScriptReference
                    {
                        Name = Path.GetFileNameWithoutExtension(path),
                        Path = path,
                        Reason = ex.Message
                    }
                };
            }

            if (length >= 0)
            {
                Cache[path] = created;
            }
            return created;
        }

        private static MetadataReference Load(string path)
        {
            // Read bytes into memory so cached references never hold OS file locks on Windows.
            var metadata = AssemblyMetadata.CreateFromImage(File.ReadAllBytes(path));
            try
            {
                // Read what Roslyn reads eagerly when it opens a reference: the assembly identity and the
                // identities of its assembly references. Method/field signatures are read lazily and do not break compiles.
                foreach (var module in metadata.GetModules())
                {
                    var reader = module.GetMetadataReader();
                    if (reader.IsAssembly)
                    {
                        var definition = reader.GetAssemblyDefinition();
                        reader.GetString(definition.Name);
                        reader.GetBlobBytes(definition.PublicKey);
                    }
                    foreach (var handle in reader.AssemblyReferences)
                    {
                        var reference = reader.GetAssemblyReference(handle);
                        reader.GetString(reference.Name);
                        reader.GetBlobBytes(reference.PublicKeyOrToken);
                    }
                }
                return metadata.GetReference(filePath: path);
            }
            catch
            {
                metadata.Dispose();
                throw;
            }
        }
    }
}
