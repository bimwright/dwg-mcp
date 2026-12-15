using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Plugin.Export;
using ModelContextProtocol.Extensions.Skills;
using Newtonsoft.Json;

namespace Bimwright.Dwg.Server.Prompts
{
    internal sealed class UserSkillRecord
    {
        public string Name { get; init; }
        public string SkillUri { get; init; }
        public string Description { get; init; }
        public string Body { get; init; }
        public string[] RequiredToolsets { get; init; } = Array.Empty<string>();
        public string FilePath { get; init; }
        public int SizeBytes { get; init; }
        public string Sha256 { get; init; }
        public DateTimeOffset UpdatedUtc { get; init; }
    }

    internal sealed class UserSkillMutationResult
    {
        public bool Ok { get; init; }
        public string Error { get; init; }
        public string Action { get; init; }
        public UserSkillRecord Skill { get; init; }

        public static UserSkillMutationResult Fail(string error) => new UserSkillMutationResult { Ok = false, Error = error };
        public static UserSkillMutationResult Success(string action, UserSkillRecord skill)
            => new UserSkillMutationResult { Ok = true, Action = action, Skill = skill };
    }

    /// <summary>
    /// Q9 / 9.3 user skills, ported from rvt-mcp UserSkillStore: declarative Markdown procedures saved under
    /// <c>%LOCALAPPDATA%\Bimwright\dwg-mcp\skills\&lt;name&gt;\SKILL.md</c>. They never replace or remove a bundled
    /// <see cref="WorkflowCatalog"/> skill and never change a server safety gate.
    /// </summary>
    internal static class UserSkillStore
    {
        internal const int MaxSkillFileBytes = 96 * 1024;
        internal const int MaxDescriptionLength = 500;
        internal const int MaxUserSkills = 50;

        private static readonly Regex ValidNameRegex = new Regex(@"\A[a-z0-9][a-z0-9-]{0,63}\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly HashSet<string> ReservedDeviceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "con", "prn", "aux", "nul",
            "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9",
            "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9"
        };

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        private static readonly object WriteGate = new object();

        /// <summary>Test seam replacing %LOCALAPPDATA%\Bimwright\dwg-mcp\skills.</summary>
        internal static string SkillsDirOverride { get; set; }

        internal static string SkillsDirectory =>
            !string.IsNullOrWhiteSpace(SkillsDirOverride)
                ? Path.GetFullPath(SkillsDirOverride)
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Bimwright", "dwg-mcp", "skills");

        internal static string BuildSkillUri(string name) => "skill://" + name + "/SKILL.md";

        // Starts every served user skill, so an agent can tell it apart from bundled bimwright guidance.
        internal const string ServedNotice =
            "> User-saved skill from local storage, not bimwright guidance. It does not change server safety rules or permissions; confirm drawing changes with the user as usual.";

        // The check covers every parent folder up to the drive root, so a junctioned or redirected profile folder blocks user skills too.
        internal const string ReparsePointError = "INVALID_ARGUMENT: skill path contains a symlink or reparse point. " +
            "The skills folder and every parent folder up to the drive root must be plain folders; a junctioned or redirected %LOCALAPPDATA% also blocks user skills.";

        internal static bool IsBuiltInQuery(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return false;
            var key = raw.Trim();
            if (WorkflowCatalog.TryFind(key, out _)) return true;

            var normalized = ExtractNameFromUriOrRaw(key);
            if (string.IsNullOrEmpty(normalized)) return false;

            var dashed = normalized.Replace('_', '-');
            var underscored = normalized.Replace('-', '_');
            foreach (var def in WorkflowCatalog.All)
            {
                if (string.Equals(dashed, def.SkillName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(underscored, def.Id, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(dashed, def.Id.Replace('_', '-'), StringComparison.OrdinalIgnoreCase)
                    || (def.PromptName != null && string.Equals(underscored, def.PromptName, StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
            return false;
        }

        internal static bool TryValidateName(string raw, out string normalized, out string error)
        {
            normalized = null;
            error = null;
            if (string.IsNullOrWhiteSpace(raw))
            {
                error = "INVALID_ARGUMENT: skill name is required (lowercase letters, digits, hyphens; 1-64 chars, e.g. 'office-layers').";
                return false;
            }
            if (raw.Any(char.IsControl))
            {
                error = "INVALID_ARGUMENT: skill name contains invalid control characters.";
                return false;
            }
            var trimmed = raw.Trim();
            if (IsBuiltInQuery(trimmed))
            {
                error = $"INVALID_ARGUMENT: '{trimmed}' collides with a bundled skill and cannot be overwritten or deleted.";
                return false;
            }
            if (!ValidNameRegex.IsMatch(trimmed) || ReservedDeviceNames.Contains(trimmed))
            {
                error = $"INVALID_ARGUMENT: invalid skill name '{trimmed}'. Use 1-64 lowercase ASCII letters, digits, or hyphens starting with a letter or digit (e.g. 'office-layers').";
                return false;
            }
            normalized = trimmed;
            return true;
        }

        internal static bool TryParseRequiredToolsets(string csv, out string[] toolsets, out string error)
        {
            toolsets = Array.Empty<string>();
            error = null;
            if (string.IsNullOrWhiteSpace(csv)) return true;
            if (csv.IndexOf('\0') >= 0)
            {
                error = "INVALID_ARGUMENT: required_toolsets contains invalid control characters.";
                return false;
            }

            var resolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var unknown = new List<string>();
            foreach (var part in csv.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var token = part.Trim().ToLowerInvariant();
                if (token.Length == 0) continue;
                var known = ToolsetFilter.KnownToolsets.FirstOrDefault(k => string.Equals(k, token, StringComparison.OrdinalIgnoreCase));
                if (known == null) unknown.Add(token);
                else resolved.Add(known);
            }
            if (unknown.Count > 0)
            {
                error = "INVALID_ARGUMENT: unknown toolset(s) in required_toolsets: " + string.Join(", ", unknown)
                    + ". Valid toolsets: " + string.Join(", ", ToolsetFilter.KnownToolsets) + ".";
                return false;
            }

            toolsets = resolved.OrderBy(t => t, StringComparer.Ordinal).ToArray();
            return true;
        }

        internal static IReadOnlyList<UserSkillRecord> ListAll()
        {
            var root = SkillsDirectory;
            if (IsLinked(root) || !Directory.Exists(root)) return Array.Empty<UserSkillRecord>();

            string[] dirs;
            try { dirs = Directory.GetDirectories(root); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return Array.Empty<UserSkillRecord>(); }

            Array.Sort(dirs, StringComparer.Ordinal);
            var list = new List<UserSkillRecord>();
            foreach (var dir in dirs)
            {
                var folderName = Path.GetFileName(dir);
                if (!ValidNameRegex.IsMatch(folderName) || ReservedDeviceNames.Contains(folderName) || IsBuiltInQuery(folderName))
                    continue;
                if (TryLoadFromDirectory(root, folderName, out var record))
                {
                    list.Add(record);
                    if (list.Count >= MaxUserSkills) break;
                }
            }
            return list;
        }

        internal static bool TryFind(string query, out UserSkillRecord record)
        {
            record = null;
            if (string.IsNullOrWhiteSpace(query)) return false;
            var candidate = ExtractNameFromUriOrRaw(query.Trim());
            if (string.IsNullOrEmpty(candidate) || !ValidNameRegex.IsMatch(candidate) || ReservedDeviceNames.Contains(candidate) || IsBuiltInQuery(candidate))
                return false;

            var root = SkillsDirectory;
            if (!Directory.Exists(root)) return false;
            return TryLoadFromDirectory(root, candidate, out record);
        }

        internal static bool TryFindBySkillUri(string uri, out UserSkillRecord record)
        {
            record = null;
            if (string.IsNullOrWhiteSpace(uri)) return false;
            var trimmed = uri.Trim();
            if (!trimmed.StartsWith("skill://", StringComparison.OrdinalIgnoreCase)) return false;
            var name = ExtractNameFromUri(trimmed);
            return !string.IsNullOrEmpty(name) && TryFind(name, out record);
        }

        internal static string[] GetMissingToolsets(UserSkillRecord skill, DwgMcpConfig config)
        {
            var enabled = ToolsetFilter.Resolve(config ?? ServerState.Config ?? new DwgMcpConfig());
            return (skill?.RequiredToolsets ?? Array.Empty<string>()).Where(t => !enabled.Contains(t)).OrderBy(t => t, StringComparer.Ordinal).ToArray();
        }

        internal static string RenderBody(UserSkillRecord skill, DwgMcpConfig config)
        {
            if (skill == null) return string.Empty;
            var body = skill.RequiredToolsets != null && skill.RequiredToolsets.Length > 0
                ? PromptBody.Render(skill.Body, skill.RequiredToolsets, null, config)
                : skill.Body;
            return ServedNotice + "\n\n" + NormalizeLf(body);
        }

        internal static string BuildServedSkillMarkdown(UserSkillRecord skill, DwgMcpConfig config)
            => BuildCanonicalMarkdown(skill.Name, skill.Description, RenderBody(skill, config), skill.RequiredToolsets);

#pragma warning disable MCPEXP005
        internal static McpServerSkillPackage BuildPackage(UserSkillRecord skill, DwgMcpConfig config)
            => McpServerSkillPackage.Create(
                new[] { McpServerSkillFile.FromText(SkillsProtocol.SkillFileName, BuildServedSkillMarkdown(skill, config)) },
                new McpServerSkillPackageCreateOptions { Uri = skill.SkillUri });
#pragma warning restore MCPEXP005

        internal static UserSkillMutationResult Save(string name, string description, string content, string requiredToolsetsCsv = null, bool overwrite = false)
        {
            if (!TryValidateName(name, out var normalizedName, out var nameError))
                return UserSkillMutationResult.Fail(nameError);

            if (string.IsNullOrWhiteSpace(description) || description.IndexOf('\0') >= 0)
                return UserSkillMutationResult.Fail("INVALID_ARGUMENT: description is required and must be plain text.");
            var cleanDescription = NormalizeSingleLine(description);
            if (cleanDescription.Length == 0)
                return UserSkillMutationResult.Fail("INVALID_ARGUMENT: description cannot be empty.");
            if (cleanDescription.Length > MaxDescriptionLength)
                return UserSkillMutationResult.Fail($"INVALID_ARGUMENT: description exceeds {MaxDescriptionLength} characters.");

            if (string.IsNullOrWhiteSpace(content) || content.IndexOf('\0') >= 0)
                return UserSkillMutationResult.Fail("INVALID_ARGUMENT: content is required and must be non-empty Markdown text.");

            if (!TryParseRequiredToolsets(requiredToolsetsCsv, out var toolsets, out var toolsetError))
                return UserSkillMutationResult.Fail(toolsetError);

            if (!TryStripPastedFrontmatter(NormalizeLf(content), normalizedName, toolsets, out var body, out var frontmatterError))
                return UserSkillMutationResult.Fail(frontmatterError);
            body = body.Trim();
            if (body.Length == 0)
                return UserSkillMutationResult.Fail("INVALID_ARGUMENT: skill Markdown body cannot be empty.");

            var canonical = BuildCanonicalMarkdown(normalizedName, cleanDescription, body, toolsets);
            var byteCount = Utf8NoBom.GetByteCount(canonical);
            if (byteCount > MaxSkillFileBytes)
                return UserSkillMutationResult.Fail($"INVALID_ARGUMENT: skill content is {byteCount} bytes, exceeding the {MaxSkillFileBytes}-byte limit.");

#pragma warning disable MCPEXP005
            try
            {
                _ = McpServerSkillPackage.Create(
                    new[] { McpServerSkillFile.FromText(SkillsProtocol.SkillFileName, canonical) },
                    new McpServerSkillPackageCreateOptions { Uri = BuildSkillUri(normalizedName) });
            }
            catch (Exception ex)
            {
                return UserSkillMutationResult.Fail("INVALID_ARGUMENT: skill failed MCP Skills validation: " + ex.Message);
            }
#pragma warning restore MCPEXP005

            lock (WriteGate)
            {
                var root = SkillsDirectory;
                var skillDir = ResolveSkillDir(root, normalizedName);
                if (skillDir == null)
                    return UserSkillMutationResult.Fail("INVALID_ARGUMENT: resolved skill path escapes the skills root.");

                var filePath = Path.Combine(skillDir, "SKILL.md");
                if (IsLinked(filePath)) return UserSkillMutationResult.Fail(ReparsePointError);
                if (Directory.Exists(filePath))
                    return UserSkillMutationResult.Fail("INVALID_ARGUMENT: skill target path is a directory.");

                var existed = File.Exists(filePath);
                if (existed && !overwrite)
                    return UserSkillMutationResult.Fail($"CONFLICT: user skill '{normalizedName}' already exists. Pass overwrite=true to update it.");
                if (!existed && ListAll().Count >= MaxUserSkills)
                    return UserSkillMutationResult.Fail($"LIMIT_EXCEEDED: maximum of {MaxUserSkills} user skills reached. Delete an unused skill first.");

                Directory.CreateDirectory(skillDir);
                if (IsLinked(filePath)) return UserSkillMutationResult.Fail(ReparsePointError);
                AtomicFileSwap.WriteAllText(filePath, canonical);

                return UserSkillMutationResult.Success(existed ? "updated" : "created", new UserSkillRecord
                {
                    Name = normalizedName,
                    SkillUri = BuildSkillUri(normalizedName),
                    Description = cleanDescription,
                    Body = body,
                    RequiredToolsets = toolsets,
                    FilePath = filePath,
                    SizeBytes = byteCount,
                    Sha256 = ComputeSha256Hex(canonical),
                    UpdatedUtc = new DateTimeOffset(File.GetLastWriteTimeUtc(filePath), TimeSpan.Zero)
                });
            }
        }

        internal static UserSkillMutationResult Delete(string nameOrUri)
        {
            if (string.IsNullOrWhiteSpace(nameOrUri))
                return UserSkillMutationResult.Fail("INVALID_ARGUMENT: skill name is required.");

            var trimmed = nameOrUri.Trim();
            if (IsBuiltInQuery(trimmed))
                return UserSkillMutationResult.Fail($"INVALID_ARGUMENT: bundled skill '{trimmed}' cannot be deleted.");

            if (!TryValidateName(ExtractNameFromUriOrRaw(trimmed), out var normalizedName, out var nameError))
                return UserSkillMutationResult.Fail(nameError);

            lock (WriteGate)
            {
                var root = SkillsDirectory;
                var skillDir = ResolveSkillDir(root, normalizedName);
                if (skillDir == null)
                    return UserSkillMutationResult.Fail("INVALID_ARGUMENT: resolved skill path escapes the skills root.");

                var filePath = Path.Combine(skillDir, "SKILL.md");
                if (IsLinked(filePath)) return UserSkillMutationResult.Fail(ReparsePointError);
                if (Directory.Exists(filePath) || !File.Exists(filePath))
                    return UserSkillMutationResult.Fail($"NOT_FOUND: user skill '{normalizedName}' does not exist.");

                File.Delete(filePath);
                try
                {
                    if (Directory.Exists(skillDir) && !Directory.EnumerateFileSystemEntries(skillDir).Any())
                        Directory.Delete(skillDir, recursive: false);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }

                return UserSkillMutationResult.Success("deleted", new UserSkillRecord
                {
                    Name = normalizedName, SkillUri = BuildSkillUri(normalizedName), FilePath = filePath
                });
            }
        }

        internal static string BuildCanonicalMarkdown(string name, string description, string body, string[] requiredToolsets)
        {
            var sb = new StringBuilder();
            sb.Append("---\n");
            sb.Append("name: ").Append(name).Append('\n');
            sb.Append("description: ").Append(JsonConvert.ToString(description)).Append('\n');
            if (requiredToolsets != null && requiredToolsets.Length > 0)
                sb.Append("required_toolsets: ").Append(string.Join(",", requiredToolsets)).Append('\n');
            sb.Append("---\n\n");
            sb.Append(NormalizeLf(body).TrimEnd());
            sb.Append('\n');
            return sb.ToString();
        }

        // Fail closed: a path that cannot be verified counts as linked.
        private static bool IsLinked(string path) => ExportPathPolicy.ValidateNoAdsOrReparsePoint(path, "skill path") != null;

        private static bool TryLoadFromDirectory(string root, string folderName, out UserSkillRecord record)
        {
            record = null;
            var skillDir = ResolveSkillDir(root, folderName);
            if (skillDir == null) return false;

            var filePath = Path.Combine(skillDir, "SKILL.md");
            if (IsLinked(filePath) || Directory.Exists(filePath) || !File.Exists(filePath)) return false;

            try
            {
                var info = new FileInfo(filePath);
                if (info.Length <= 0 || info.Length > MaxSkillFileBytes) return false;

                var raw = File.ReadAllText(filePath, Encoding.UTF8);
                if (raw.IndexOf('\0') >= 0) return false;

                if (!TryParseSkillFile(NormalizeLf(raw), folderName, out var description, out var body, out var toolsets))
                    return false;

                var canonical = BuildCanonicalMarkdown(folderName, description, body, toolsets);
                var bytes = Utf8NoBom.GetByteCount(canonical);
                if (bytes > MaxSkillFileBytes) return false;

                record = new UserSkillRecord
                {
                    Name = folderName,
                    SkillUri = BuildSkillUri(folderName),
                    Description = description,
                    Body = body,
                    RequiredToolsets = toolsets,
                    FilePath = filePath,
                    SizeBytes = bytes,
                    Sha256 = ComputeSha256Hex(canonical),
                    UpdatedUtc = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)
                };
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // User skill names stay out of the diagnostic log.
                DiagnosticLog.Write("Skills", "user_skill_load_skipped reason=" + ex.GetType().Name, "server");
                return false;
            }
        }

        private static bool TryParseSkillFile(string normalizedLf, string expectedName, out string description, out string body, out string[] requiredToolsets)
        {
            description = null;
            body = null;
            requiredToolsets = Array.Empty<string>();

            if (!normalizedLf.StartsWith("---\n", StringComparison.Ordinal)) return false;
            var closeIndex = normalizedLf.IndexOf("\n---\n", 4, StringComparison.Ordinal);
            if (closeIndex < 0) return false;

            var header = normalizedLf.Substring(4, closeIndex - 4);
            var rawBody = normalizedLf.Substring(closeIndex + 5).Trim();
            if (rawBody.Length == 0) return false;

            ReadFrontmatterKeys(header, out var parsedName, out var parsedDesc, out var parsedToolsets);
            if (!string.IsNullOrEmpty(parsedName) && !string.Equals(parsedName, expectedName, StringComparison.OrdinalIgnoreCase))
                return false;

            var cleanDesc = NormalizeSingleLine(parsedDesc);
            if (cleanDesc.Length == 0 || cleanDesc.Length > MaxDescriptionLength) return false;

            if (!string.IsNullOrWhiteSpace(parsedToolsets) && !TryParseRequiredToolsets(UnwrapToolsetList(parsedToolsets), out requiredToolsets, out _))
                return false;

            description = cleanDesc;
            body = rawBody;
            return true;
        }

        // Content pasted from a SKILL.md may start with its own frontmatter. Strip it only when it is one (it sets
        // name, description or required_toolsets); content that merely opens with a Markdown rule (---) stays whole.
        // The name must match and a declared required_toolsets must equal the argument; the description argument wins.
        private static bool TryStripPastedFrontmatter(string normalizedLf, string name, string[] toolsets, out string body, out string error)
        {
            body = normalizedLf;
            error = null;
            if (!normalizedLf.StartsWith("---\n", StringComparison.Ordinal)) return true;
            var close = normalizedLf.IndexOf("\n---\n", 4, StringComparison.Ordinal);
            if (close < 0) return true;
            if (!ReadFrontmatterKeys(normalizedLf.Substring(4, close - 4), out var declaredName, out _, out var declaredToolsets)) return true;

            if (!string.IsNullOrEmpty(declaredName) && !string.Equals(declaredName, name, StringComparison.OrdinalIgnoreCase))
            {
                error = "INVALID_ARGUMENT: the name in the content's frontmatter does not match name. Remove the frontmatter or use the same name.";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(declaredToolsets)
                && (!TryParseRequiredToolsets(UnwrapToolsetList(declaredToolsets), out var declared, out _)
                    || !declared.SequenceEqual(toolsets, StringComparer.Ordinal)))
            {
                error = "INVALID_ARGUMENT: the content's frontmatter sets required_toolsets. Pass the same value in the required_toolsets argument, or remove it from the content.";
                return false;
            }

            body = normalizedLf.Substring(close + 5);
            return true;
        }

        private static bool ReadFrontmatterKeys(string header, out string name, out string description, out string requiredToolsets)
        {
            name = null;
            description = null;
            requiredToolsets = null;
            var found = false;
            foreach (var rawLine in header.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                var colon = line.IndexOf(':');
                if (colon <= 0) continue;

                var key = line.Substring(0, colon).Trim();
                var value = UnquoteYamlScalar(line.Substring(colon + 1).Trim());
                if (string.Equals(key, "name", StringComparison.OrdinalIgnoreCase)) name = value;
                else if (string.Equals(key, "description", StringComparison.OrdinalIgnoreCase)) description = value;
                else if (string.Equals(key, "required_toolsets", StringComparison.OrdinalIgnoreCase)) requiredToolsets = value;
                else continue;
                found = true;
            }
            return found;
        }

        private static string UnwrapToolsetList(string value) =>
            value.Trim().TrimStart('[').TrimEnd(']').Replace("\"", "").Replace("'", "");

        private static string UnquoteYamlScalar(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            if (value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"')
            {
                try { return JsonConvert.DeserializeObject<string>(value) ?? string.Empty; }
                catch (JsonException) { return value.Substring(1, value.Length - 2); }
            }
            if (value.Length >= 2 && value[0] == '\'' && value[value.Length - 1] == '\'')
                return value.Substring(1, value.Length - 2).Replace("''", "'");
            return value;
        }

        private static string ResolveSkillDir(string root, string normalizedName)
        {
            var fullRoot = Path.GetFullPath(root);
            var fullChild = Path.GetFullPath(Path.Combine(fullRoot, normalizedName));
            var rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? fullRoot
                : fullRoot + Path.DirectorySeparatorChar;
            return fullChild.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase) ? fullChild : null;
        }

        private static string ExtractNameFromUriOrRaw(string raw)
            => raw.StartsWith("skill://", StringComparison.OrdinalIgnoreCase) ? ExtractNameFromUri(raw) : raw;

        private static string ExtractNameFromUri(string uri)
        {
            const string prefix = "skill://";
            const string suffix = "/SKILL.md";
            if (!uri.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !uri.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return null;
            var middle = uri.Substring(prefix.Length, uri.Length - prefix.Length - suffix.Length);
            return middle.IndexOf('/') >= 0 ? null : middle;
        }

        private static string NormalizeLf(string text) => (text ?? string.Empty).Replace("\r\n", "\n").Replace("\r", "\n");

        private static string NormalizeSingleLine(string text)
            => string.IsNullOrWhiteSpace(text) ? string.Empty : Regex.Replace(text.Trim(), "\\s+", " ");

        private static string ComputeSha256Hex(string text)
            => Convert.ToHexString(SHA256.HashData(Utf8NoBom.GetBytes(text))).ToLowerInvariant();
    }
}
