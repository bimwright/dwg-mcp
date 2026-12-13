using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Bimwright.Dwg.Server
{
    public static class AuthToken
    {
        public static readonly string[] AllVersions = { "2022", "2023", "2024", "2025", "2026", "2027" };
        internal const string InvalidTargetSelectorCode = "INVALID_TARGET_SELECTOR";
        internal const string AcceptedTargetSelectorForms = "auto, a 4-digit AutoCAD year (2022-2027), pid:<PID>, or id:acad-<year>-<PID>";

        /// <summary>Test seam: discovery root for the current async flow only.</summary>
        internal static readonly System.Threading.AsyncLocal<string> RootOverride = new System.Threading.AsyncLocal<string>();

        /// <summary>Test seam: process start-time lookup for the current async flow only.</summary>
        internal static readonly System.Threading.AsyncLocal<Func<int, DateTime>> ProcessStartLookupOverride =
            new System.Threading.AsyncLocal<Func<int, DateTime>>();

        public static string DefaultRoot
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(RootOverride.Value)) return RootOverride.Value;
                var localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
                if (string.IsNullOrWhiteSpace(localAppData))
                    localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                return Path.Combine(localAppData, "Bimwright");
            }
        }

        private readonly struct FileSnapshot
        {
            public readonly string Path;
            public readonly string Raw;
            public FileSnapshot(string path, string raw) { Path = path; Raw = raw; }
        }

        public static IReadOnlyList<DiscoveryInfo> ListAvailable(string root = null)
        {
            root = string.IsNullOrWhiteSpace(root) ? DefaultRoot : root;

            var infos = new List<DiscoveryInfo>();
            var dir = JsonDiscoveryDir(root);
            var legacyPath = LegacyDiscoveryPath(root);
            var dirExists = Directory.Exists(dir);
            FileSnapshot? legacySnapshot = null;
            var staleByYear = new Dictionary<string, List<FileSnapshot>>(StringComparer.Ordinal);
            FileSnapshot? staleLegacy = null;

            if (dirExists)
            {
                foreach (var year in AllVersions)
                {
                    var aliasPath = Path.Combine(dir, "acad-" + year + ".json");
                    var snapshots = new List<FileSnapshot>();
                    // Hold the per-year mutex ONLY for fast raw file snapshots; keep JSON
                    // parsing and Process.StartTime OS calls outside the lock so concurrent
                    // gateway startups never stall on process queries under the discovery mutex.
                    try
                    {
                        Bimwright.Dwg.Plugin.TransportDiscovery.RunLocked(aliasPath, () =>
                        {
                            var paths = Directory.GetFiles(dir, "acad-" + year + "-*.json")
                                .Concat(new[] { aliasPath });
                            foreach (var descriptor in paths)
                            {
                                if (TryReadFileText(descriptor, out var raw))
                                    snapshots.Add(new FileSnapshot(descriptor, raw));
                            }
                            if (year == "2024" && File.Exists(legacyPath) && TryReadFileText(legacyPath, out var legacyRaw))
                                legacySnapshot = new FileSnapshot(legacyPath, legacyRaw);
                        });
                    }
                    catch (IOException) { }
                    catch (TimeoutException) { }

                    foreach (var snap in snapshots)
                    {
                        if (TryParseJson(snap.Path, snap.Raw, out var info, out var transient))
                            infos.Add(info);
                        else if (!transient)
                        {
                            if (!staleByYear.TryGetValue(year, out var list))
                                staleByYear[year] = list = new List<FileSnapshot>();
                            list.Add(snap);
                        }
                    }
                }
            }
            else if (File.Exists(legacyPath))
            {
                try
                {
                    Bimwright.Dwg.Plugin.TransportDiscovery.RunLocked(Path.Combine(dir, "acad-2024.json"), () =>
                    {
                        if (File.Exists(legacyPath) && TryReadFileText(legacyPath, out var legacyRaw))
                            legacySnapshot = new FileSnapshot(legacyPath, legacyRaw);
                    });
                }
                catch (IOException) { }
                catch (TimeoutException) { }
            }

            if (legacySnapshot.HasValue)
            {
                if (TryParseLegacy(legacySnapshot.Value.Path, legacySnapshot.Value.Raw, out var legacyInfo, out var legacyTransient))
                {
                    if (!infos.Any(info => info.Target == "2024" && info.Pid == legacyInfo.Pid))
                        infos.Add(legacyInfo);
                }
                else if (!legacyTransient)
                {
                    staleLegacy = legacySnapshot;
                }
            }

            DeleteStaleSnapshots(dir, staleByYear, staleLegacy);

            return infos
                .GroupBy(info => info.TargetId)
                .Select(group => group.OrderByDescending(info => info.SchemaVersion)
                    .ThenByDescending(info => Path.GetFileNameWithoutExtension(info.DiscoveryFile) == info.TargetId).First())
                .OrderByDescending(info => Array.IndexOf(AllVersions, info.Target))
                .ThenBy(info => info.Pid)
                .ToArray();
        }

        public static DiscoveryInfo Resolve(string target = null, string root = null)
        {
            root = string.IsNullOrWhiteSpace(root) ? DefaultRoot : root;
            target = NormalizeTarget(target);

            var available = ListAvailableOrSandboxed(root, out var sandboxRefusal);
            if (sandboxRefusal != null) throw new InvalidOperationException(sandboxRefusal);
            var matches = available.Where(info => target == null || info.Target == target
                || target == "pid:" + info.Pid || target == "id:" + info.TargetId).ToArray();
            if (matches.Length > 1)
                throw new InvalidOperationException("AMBIGUOUS_TARGET: multiple AutoCAD instances match. Use dwg_list_available_targets and select pid:<PID> or id:<target_id>.");
            var selected = matches.SingleOrDefault();

            if (selected != null)
            {
                return selected;
            }

            if (!string.IsNullOrWhiteSpace(target))
            {
                throw new InvalidOperationException(
                    "No AutoCAD " + target + " discovery file found. Start AutoCAD " + target + " and load the Bimwright DWG plugin.");
            }

            throw new InvalidOperationException(
                "Plugin not responding - run MCPSTART in AutoCAD (no acad-YYYY.json or portAcad24.txt discovery file found).");
        }

        /// <summary>
        /// FC-TGT-07: inside a detected client sandbox with zero live targets, returns
        /// no targets and the sandbox report. A discovery failure caused by the sandbox
        /// (for example Access Denied) counts as zero targets. Otherwise behaves like ListAvailable.
        /// </summary>
        internal static IReadOnlyList<DiscoveryInfo> ListAvailable(string root, out JObject sandbox)
        {
            root = string.IsNullOrWhiteSpace(root) ? DefaultRoot : root;
            var available = ListAvailableOrSandboxed(root, out var refusal);
            sandbox = refusal == null ? null : ClientSandbox.Report(ClientSandbox.Detect(root), JsonDiscoveryDir(root));
            return available;
        }

        private static IReadOnlyList<DiscoveryInfo> ListAvailableOrSandboxed(string root, out string sandboxRefusal)
        {
            sandboxRefusal = null;
            IReadOnlyList<DiscoveryInfo> available;
            try { available = ListAvailable(root); }
            catch (Exception) when (ClientSandbox.Detect(root).Detected)
            {
                available = Array.Empty<DiscoveryInfo>();
            }
            if (available.Count == 0 && ClientSandbox.Detect(root).Detected) sandboxRefusal = ClientSandbox.Message;
            return available;
        }

        public static string NormalizeTarget(string target)
        {
            if (string.IsNullOrWhiteSpace(target))
            {
                return null;
            }

            target = target.Trim();
            if (string.Equals(target, "auto", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            // FC-TGT-06: the pid:/id: prefix is case-insensitive and is returned in lowercase; the value keeps
            // its exact rules (discovery compares target_id ordinally). ASCII classes keep culture casing out of it.
            var canonical = Regex.IsMatch(target, "^[Pp][Ii][Dd]:") ? "pid:" + target.Substring(4)
                : Regex.IsMatch(target, "^[Ii][Dd]:") ? "id:" + target.Substring(3)
                : target;
            if (AllVersions.Any(version => string.Equals(version, canonical, StringComparison.Ordinal))
                || Regex.IsMatch(canonical, @"^pid:[1-9][0-9]*$") && int.TryParse(canonical.Substring(4), out _)
                || Regex.IsMatch(canonical, @"^id:acad-202[2-7]-[1-9][0-9]*$"))
            {
                return canonical;
            }

            throw new ArgumentException(
                InvalidTargetSelectorCode + ": Invalid --target value '" + target + "'. Expected " + AcceptedTargetSelectorForms + ".",
                nameof(target));
        }

        public static void CleanupLegacyDiscoveryFiles(string root = null)
        {
            root = string.IsNullOrWhiteSpace(root) ? DefaultRoot : root;
            var dir = JsonDiscoveryDir(root);
            var legacy = LegacyDiscoveryPath(root);
            var staleByYear = new Dictionary<string, List<FileSnapshot>>(StringComparer.Ordinal);
            FileSnapshot? legacySnapshot = null;
            FileSnapshot? staleLegacy = null;

            if (Directory.Exists(dir))
            {
                foreach (var year in AllVersions)
                {
                    var aliasPath = Path.Combine(dir, "acad-" + year + ".json");
                    var snapshots = new List<FileSnapshot>();
                    // Publication and invalid-descriptor cleanup share ownership coordination.
                    // Snapshot file contents under lock; validate and query Process.StartTime outside.
                    try
                    {
                        Bimwright.Dwg.Plugin.TransportDiscovery.RunLocked(aliasPath, () =>
                        {
                            foreach (var descriptor in Directory.GetFiles(dir, "acad-" + year + "-*.json").Concat(new[] { aliasPath }))
                            {
                                if (TryReadFileText(descriptor, out var raw))
                                    snapshots.Add(new FileSnapshot(descriptor, raw));
                            }
                            if (year == "2024" && File.Exists(legacy) && TryReadFileText(legacy, out var legacyRaw))
                                legacySnapshot = new FileSnapshot(legacy, legacyRaw);
                        });
                    }
                    catch (IOException) { }
                    catch (TimeoutException) { }

                    foreach (var snap in snapshots)
                    {
                        if (!TryParseJson(snap.Path, snap.Raw, out _, out var transient) && !transient)
                        {
                            if (!staleByYear.TryGetValue(year, out var list))
                                staleByYear[year] = list = new List<FileSnapshot>();
                            list.Add(snap);
                        }
                    }
                }
            }
            else if (File.Exists(legacy))
            {
                try
                {
                    Bimwright.Dwg.Plugin.TransportDiscovery.RunLocked(Path.Combine(dir, "acad-2024.json"), () =>
                    {
                        if (File.Exists(legacy) && TryReadFileText(legacy, out var legacyRaw))
                            legacySnapshot = new FileSnapshot(legacy, legacyRaw);
                    });
                }
                catch (IOException) { }
                catch (TimeoutException) { }
            }

            if (legacySnapshot.HasValue && !TryParseLegacy(legacySnapshot.Value.Path, legacySnapshot.Value.Raw, out _, out var legacyTransient) && !legacyTransient)
                staleLegacy = legacySnapshot;

            DeleteStaleSnapshots(dir, staleByYear, staleLegacy);
        }

        private static bool TryReadFileText(string path, out string raw)
        {
            raw = null;
            try
            {
                if (!File.Exists(path)) return false;
                raw = File.ReadAllText(path);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static void DeleteStaleSnapshots(string dir, Dictionary<string, List<FileSnapshot>> staleByYear, FileSnapshot? staleLegacy)
        {
            foreach (var kv in staleByYear)
            {
                var year = kv.Key;
                var list = kv.Value;
                var aliasPath = Path.Combine(dir, "acad-" + year + ".json");
                var includeLegacy = year == "2024" && staleLegacy.HasValue;
                try
                {
                    Bimwright.Dwg.Plugin.TransportDiscovery.RunLocked(aliasPath, () =>
                    {
                        foreach (var snap in list)
                        {
                            if (TryReadFileText(snap.Path, out var current) && string.Equals(current, snap.Raw, StringComparison.Ordinal))
                                TryDelete(snap.Path);
                        }
                        if (includeLegacy && TryReadFileText(staleLegacy.Value.Path, out var currentLegacy)
                            && string.Equals(currentLegacy, staleLegacy.Value.Raw, StringComparison.Ordinal))
                            TryDelete(staleLegacy.Value.Path);
                    });
                }
                catch (IOException) { }
                catch (TimeoutException) { }
                if (includeLegacy) staleLegacy = null;
            }

            if (staleLegacy.HasValue)
            {
                try
                {
                    Bimwright.Dwg.Plugin.TransportDiscovery.RunLocked(Path.Combine(dir, "acad-2024.json"), () =>
                    {
                        if (TryReadFileText(staleLegacy.Value.Path, out var currentLegacy)
                            && string.Equals(currentLegacy, staleLegacy.Value.Raw, StringComparison.Ordinal))
                            TryDelete(staleLegacy.Value.Path);
                    });
                }
                catch (IOException) { }
                catch (TimeoutException) { }
            }
        }

        private static bool TryParseJson(string path, string raw, out DiscoveryInfo info, out bool transient)
        {
            info = null;
            transient = false;
            try
            {
                var parsed = JsonConvert.DeserializeObject<DiscoveryInfo>(raw);
                if (parsed == null)
                {
                    return false;
                }

                parsed.Target = parsed.Target ?? parsed.Version ?? (parsed.AcadYear > 0 ? parsed.AcadYear.ToString() : null);
                if (!AllVersions.Contains(parsed.Target)) return false;
                parsed.Version = parsed.Version ?? parsed.Target;
                parsed.AcadYear = parsed.AcadYear > 0 ? parsed.AcadYear : int.Parse(parsed.Target);
                parsed.Transport = string.IsNullOrWhiteSpace(parsed.Transport) ? "tcp" : parsed.Transport.Trim().ToLowerInvariant();
                if (!string.Equals(parsed.Transport, "tcp", StringComparison.Ordinal)
                    && !string.Equals(parsed.Transport, "pipe", StringComparison.Ordinal))
                {
                    return false;
                }

                parsed.Host = string.IsNullOrWhiteSpace(parsed.Host) ? "127.0.0.1" : parsed.Host.Trim();
                parsed.DiscoveryFile = path;
                parsed.PipeName = NormalizePipeName(parsed.PipeName);

                if (parsed.Pid <= 0)
                {
                    return false;
                }
                var actualStart = GetProcessStartUtc(parsed.Pid);
                if (parsed.SchemaVersion >= 3 && (parsed.ProcessStartUtc?.ToUniversalTime() != actualStart
                    || parsed.TargetId != "acad-" + parsed.Target + "-" + parsed.Pid)) return false;
                parsed.ProcessStartUtc = actualStart;
                parsed.TargetId = "acad-" + parsed.Target + "-" + parsed.Pid;

                var name = Path.GetFileNameWithoutExtension(path);
                if (name != "acad-" + parsed.Target && name != parsed.TargetId) return false;

                if (string.Equals(parsed.Transport, "tcp", StringComparison.OrdinalIgnoreCase) && (parsed.Port ?? 0) <= 0)
                {
                    return false;
                }

                if (string.Equals(parsed.Transport, "pipe", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(parsed.PipeName))
                {
                    return false;
                }

                if (string.IsNullOrWhiteSpace(parsed.Token))
                {
                    return false;
                }

                info = parsed;
                return true;
            }
            catch (IOException) { transient = true; return false; }
            catch (UnauthorizedAccessException) { transient = true; return false; }
            catch (System.ComponentModel.Win32Exception) { transient = true; return false; }
            catch (JsonException) { transient = true; return false; }
            catch
            {
                return false;
            }
        }

        private static bool TryParseLegacy(string path, string raw, out DiscoveryInfo info, out bool transient)
        {
            info = null;
            transient = false;
            try
            {
                if (string.IsNullOrEmpty(raw))
                {
                    return false;
                }

                var lines = raw.Replace("\r\n", "\n").Split('\n');
                if (lines.Length < 3)
                {
                    return false;
                }

                var port = int.Parse(lines[0].Trim());
                var token = lines[1].Trim();
                var pid = int.Parse(lines[2].Trim());
                if (port <= 0 || string.IsNullOrWhiteSpace(token) || pid <= 0)
                {
                    return false;
                }

                var startUtc = GetProcessStartUtc(pid);

                info = new DiscoveryInfo
                {
                    SchemaVersion = 1,
                    Target = "2024",
                    Version = "2024",
                    Transport = "tcp",
                    Host = "127.0.0.1",
                    Port = port,
                    Token = token,
                    Pid = pid,
                    AcadYear = 2024,
                    TargetId = "acad-2024-" + pid,
                    ProcessStartUtc = startUtc,
                    DiscoveryFile = path
                };
                return true;
            }
            catch (IOException) { transient = true; return false; }
            catch (UnauthorizedAccessException) { transient = true; return false; }
            catch (System.ComponentModel.Win32Exception) { transient = true; return false; }
            catch (FormatException) { transient = true; return false; }
            catch
            {
                return false;
            }
        }

        private static DateTime GetProcessStartUtc(int pid)
        {
            var custom = ProcessStartLookupOverride.Value;
            if (custom != null)
                return custom(pid);

            using (var process = Process.GetProcessById(pid))
            {
                return process.StartTime.ToUniversalTime();
            }
        }

        private static string NormalizePipeName(string pipeName)
        {
            if (string.IsNullOrWhiteSpace(pipeName))
            {
                return null;
            }

            pipeName = pipeName.Trim();
            const string prefix = @"\\.\pipe\";
            if (pipeName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return pipeName.Substring(prefix.Length);
            }

            return pipeName;
        }

        internal static string JsonDiscoveryDir(string root)
            => Path.Combine(root, "dwg-mcp");

        private static string LegacyDiscoveryPath(string root)
            => Path.Combine(root, "portAcad24.txt");

        private static void TryDelete(string path)
        {
            try { File.Delete(path); } catch { }
        }
    }
}
