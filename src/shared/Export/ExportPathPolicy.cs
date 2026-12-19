using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Bimwright.Dwg.Plugin.Export
{
    /// <summary>
    /// Centralized, host-free filesystem path policy for export, save, capture, and caller-supplied
    /// file-path handlers. Enforces drive-rooted local paths (rejecting literal UNC, extended/device,
    /// wildcard, and ADS paths), blocks symlink/junction traversal (including dangling links),
    /// resolves canonical paths via GetFinalPathNameByHandleW (expanding subst drives and Windows 8.3
    /// short names) before checking protected Bimwright/AutoCAD/Windows/MCP-client directories, and
    /// enforces expected file extensions.
    /// </summary>
    public static class ExportPathPolicy
    {
        private const uint FileAttributeReparsePoint = 0x00000400;
        private const uint IoReparseTagMountPoint = 0xA0000003;
        private const uint IoReparseTagSymlink = 0xA000000C;
        private const uint IoReparseTagCloud = 0x9000001A;
        private const uint IoReparseTagCloudSubtypeMask = 0x0000F000;
        private const int ErrorFileNotFound = 2;
        private const int ErrorPathNotFound = 3;

        private const uint FileShareRead = 0x00000001;
        private const uint FileShareWrite = 0x00000002;
        private const uint FileShareDelete = 0x00000004;
        private const uint OpenExisting = 3;
        private const uint FileFlagBackupSemantics = 0x02000000;
        private const uint VolumeNameDos = 0x0;

        private static readonly char[] DisallowedPathChars = { '*', '?', '"', '<', '>', '|' };
        private static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".bmp" };

        /// <summary>Test seam: drive type lookup for the current async flow only.</summary>
        internal static readonly AsyncLocal<Func<string, DriveType?>> DriveTypeOverride = new AsyncLocal<Func<string, DriveType?>>();

        /// <summary>Test seam: canonical path resolver for the current async flow only.</summary>
        internal static readonly AsyncLocal<Func<string, string>> CanonicalResolverOverride = new AsyncLocal<Func<string, string>>();

        public static string ValidateAndNormalize(
            string outputPath,
            string expectedExtension,
            bool overwriteExisting,
            bool allowRepoOutput,
            out string error)
            => ValidateAndNormalize(outputPath, expectedExtension, overwriteExisting, allowRepoOutput, out error, allowedExactPaths: null);

        public static string ValidateAndNormalize(
            string outputPath,
            string expectedExtension,
            bool overwriteExisting,
            bool allowRepoOutput,
            out string error,
            IReadOnlyList<string> allowedExactPaths)
        {
            error = null;

            if (string.IsNullOrWhiteSpace(outputPath))
            {
                error = "output path is required";
                return null;
            }

            var baseError = ValidateBasePath(outputPath, "output path", isFile: true, out var canonical);
            if (baseError != null)
            {
                error = baseError;
                return null;
            }

            var ext = Path.GetExtension(canonical);
            if (expectedExtension != null && expectedExtension.Equals(".image", StringComparison.OrdinalIgnoreCase))
            {
                if (!ext.Equals(".png", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase))
                {
                    error = "extension must be .png, .jpg, .jpeg, or .bmp";
                    return null;
                }
            }
            else if (!string.IsNullOrEmpty(expectedExtension))
            {
                if (!ext.Equals(expectedExtension, StringComparison.OrdinalIgnoreCase))
                {
                    error = $"extension must be {expectedExtension}";
                    return null;
                }
            }

            var blockedError = ValidateNotInBlockedRoots(canonical, "output path", DefaultBlockedWriteRoots(), allowedExactPaths);
            if (blockedError != null)
            {
                error = blockedError;
                return null;
            }

            if (Directory.Exists(canonical))
            {
                error = "output path points to an existing directory, not a file";
                return null;
            }

            if (File.Exists(canonical) && !overwriteExisting)
            {
                error = "file already exists and overwrite_existing is false";
                return null;
            }

            var dir = Path.GetDirectoryName(canonical);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            {
                error = "target directory does not exist";
                return null;
            }

            if (!allowRepoOutput)
            {
                var repoRoot = FindRepositoryRoot();
                if (!string.IsNullOrEmpty(repoRoot))
                {
                    var fullRoot = ResolveCanonicalPathBestEffort(Path.GetFullPath(repoRoot));
                    if (PathAllowlist.IsUnderRoot(canonical, fullRoot))
                    {
                        error = "writing to repository root is rejected; set allow_repo_output to true to override";
                        return null;
                    }
                }
            }

            return canonical;
        }

        /// <summary>
        /// Validates a caller-supplied destination file path for writing.
        /// Returns null when allowed, or a concise error message when rejected.
        /// </summary>
        public static string ValidateWriteFilePath(
            string path,
            string parameterName,
            IReadOnlyList<string> allowedExtensions,
            bool requireParentExists = true,
            IReadOnlyList<string> allowedExactPaths = null)
            => ValidateWriteFilePath(path, parameterName, allowedExtensions, requireParentExists, DefaultBlockedWriteRoots(), allowedExactPaths);

        internal static string ValidateWriteFilePath(
            string path,
            string parameterName,
            IReadOnlyList<string> allowedExtensions,
            bool requireParentExists,
            IReadOnlyList<string> blockedRoots,
            IReadOnlyList<string> allowedExactPaths = null)
        {
            var baseError = ValidateBasePath(path, parameterName, isFile: true, out var canonical);
            if (baseError != null)
                return baseError;

            var extError = ValidateExtension(canonical, parameterName, allowedExtensions);
            if (extError != null)
                return extError;

            var blockedError = ValidateNotInBlockedRoots(canonical, parameterName, blockedRoots, allowedExactPaths);
            if (blockedError != null)
                return blockedError;

            var parentDir = Path.GetDirectoryName(canonical);
            if (string.IsNullOrEmpty(parentDir))
                return $"{parameterName} must include a parent directory.";

            if (requireParentExists && !Directory.Exists(parentDir))
                return $"{parameterName} parent directory does not exist.";

            if (Directory.Exists(canonical))
                return $"{parameterName} points to an existing directory, not a file.";

            return null;
        }

        /// <summary>
        /// Validates a caller-supplied file path for reading (e.g. LISP inspection, inline view capture).
        /// Rejects UNC/device/wildcard/ADS paths and symlink/junction traversal, and enforces expected
        /// file extensions.
        /// </summary>
        public static string ValidateReadFilePath(
            string path,
            string parameterName,
            IReadOnlyList<string> allowedExtensions,
            bool requireExists = false)
            => ValidateReadFilePath(path, parameterName, allowedExtensions, requireExists, out _);

        internal static string ValidateReadFilePath(
            string path,
            string parameterName,
            IReadOnlyList<string> allowedExtensions,
            bool requireExists,
            out string canonical)
        {
            var baseError = ValidateBasePath(path, parameterName, isFile: true, out canonical);
            if (baseError != null)
                return baseError;

            var extError = ValidateExtension(canonical, parameterName, allowedExtensions);
            if (extError != null)
                return extError;

            if (requireExists && !File.Exists(canonical))
                return $"{parameterName} file does not exist.";

            return null;
        }

        /// <summary>
        /// Checks wildcard/invalid chars, ADS syntax, and symlink/junction traversal for callers
        /// that enforce their own drive/root validation (e.g. attach_image).
        /// </summary>
        public static string ValidateNoAdsOrReparsePoint(string path, string parameterName)
        {
            var name = string.IsNullOrWhiteSpace(parameterName) ? "path" : parameterName;
            if (string.IsNullOrWhiteSpace(path))
                return $"{name} is required.";
            if (path.IndexOf('\0') >= 0 || ContainsDisallowedPathChars(path))
                return $"{name} contains invalid path characters.";
            if (path.Length > 2 && path.IndexOf(':', 2) >= 0)
                return $"{name} cannot contain alternate data stream syntax (':').";
            string canonical;
            try { canonical = Path.GetFullPath(path); }
            catch { return $"{name} is not a valid file system path."; }
            return CheckReparsePoints(canonical, name);
        }

        internal static IReadOnlyList<string> AllowedImageExtensions => ImageExtensions;

        /// <summary>
        /// Returns true only for Windows Cloud Files placeholder tags (IO_REPARSE_TAG_CLOUD..CLOUD_F:
        /// 0x9000001A..0x9000F01A), excluding other 0x9000xxxx tags such as WCI or ProjFS.
        /// </summary>
        internal static bool IsCloudPlaceholderReparseTag(uint tag)
            => (tag & ~IoReparseTagCloudSubtypeMask) == IoReparseTagCloud;

        /// <summary>
        /// Returns canonicalized sensitive directories that export/write tools must never write into.
        /// </summary>
        public static IReadOnlyList<string> DefaultBlockedWriteRoots()
        {
            var roots = new List<string>();
            var localAppData = SafeFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var appData = SafeFolderPath(Environment.SpecialFolder.ApplicationData);
            var commonAppData = SafeFolderPath(Environment.SpecialFolder.CommonApplicationData);
            var userProfile = SafeFolderPath(Environment.SpecialFolder.UserProfile);

            if (!string.IsNullOrEmpty(localAppData))
            {
                AddRoot(roots, Path.Combine(localAppData, "Bimwright"));
                AddRoot(roots, Path.Combine(localAppData, "Claude-Data"));
            }

            if (!string.IsNullOrEmpty(appData))
            {
                AddRoot(roots, Path.Combine(appData, "Autodesk", "ApplicationPlugins"));
                AddRoot(roots, Path.Combine(appData, "Claude"));
            }

            if (!string.IsNullOrEmpty(commonAppData))
            {
                AddRoot(roots, Path.Combine(commonAppData, "Autodesk", "ApplicationPlugins"));
            }

            if (!string.IsNullOrEmpty(userProfile))
            {
                AddRoot(roots, Path.Combine(userProfile, ".claude"));
                AddRoot(roots, Path.Combine(userProfile, ".cursor"));
                AddRoot(roots, Path.Combine(userProfile, ".codex"));
                AddRoot(roots, Path.Combine(userProfile, ".gemini"));
                AddRoot(roots, Path.Combine(userProfile, ".ssh"));
            }

            AddRoot(roots, SafeFolderPath(Environment.SpecialFolder.Startup));
            AddRoot(roots, SafeFolderPath(Environment.SpecialFolder.CommonStartup));
            AddRoot(roots, SafeFolderPath(Environment.SpecialFolder.Windows));
            AddRoot(roots, SafeFolderPath(Environment.SpecialFolder.ProgramFiles));
            AddRoot(roots, SafeFolderPath(Environment.SpecialFolder.ProgramFilesX86));

            return roots;
        }

        private static string ValidateBasePath(string path, string parameterName, bool isFile, out string canonical)
        {
            canonical = null;
            var name = string.IsNullOrWhiteSpace(parameterName) ? "path" : parameterName;

            if (string.IsNullOrWhiteSpace(path))
                return $"{name} is required.";

            if (path.IndexOf('\0') >= 0)
                return $"{name} contains invalid path characters.";

            if (char.IsWhiteSpace(path[0]) || char.IsWhiteSpace(path[path.Length - 1]))
                return $"{name} must not have leading or trailing whitespace.";

            if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
                return $"{name} must be on a local drive; network (UNC) and device paths are not allowed.";

            if (ContainsDisallowedPathChars(path))
                return $"{name} contains invalid path characters.";

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                if (path.Length < 3 || !char.IsLetter(path[0]) || path[1] != ':' || (path[2] != '\\' && path[2] != '/'))
                    return $"{name} must be a fully qualified absolute path.";

                if (path.Length > 2 && path.IndexOf(':', 2) >= 0)
                    return $"{name} cannot contain alternate data stream syntax (':').";
            }
            else
            {
                if (path[0] != '/')
                    return $"{name} must be a fully qualified absolute path.";
            }

            if (isFile && (path.EndsWith(".", StringComparison.Ordinal)
                || path.EndsWith("\\", StringComparison.Ordinal)
                || path.EndsWith("/", StringComparison.Ordinal)))
            {
                return $"{name} must name a valid file (cannot end with a dot or path separator).";
            }

            try
            {
                canonical = Path.GetFullPath(path);
            }
            catch (Exception)
            {
                return $"{name} is not a valid file system path.";
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                && (canonical.Length < 3 || !char.IsLetter(canonical[0]) || canonical[1] != ':' || canonical[2] != '\\'))
            {
                return $"{name} must resolve to an absolute local drive path.";
            }

            if (isFile)
            {
                var fileName = Path.GetFileName(canonical);
                if (string.IsNullOrWhiteSpace(fileName) || fileName == "." || fileName == "..")
                    return $"{name} must include a valid file name.";
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var driveError = ValidateLocalDrive(canonical, name);
                if (driveError != null)
                    return driveError;
            }

            var reparseError = CheckReparsePoints(canonical, name);
            if (reparseError != null)
                return reparseError;

            canonical = ResolveCanonicalPathBestEffort(canonical);
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                // Re-check after canonical resolution so mapped network drives or redirectors
                // that expand to UNC (\\server\share) or DriveType.Network are rejected.
                var resolvedError = ValidateLocalDrive(canonical, name);
                if (resolvedError != null)
                    return resolvedError;
            }
            return null;
        }

        internal static string ValidateLocalDrive(string candidate, string name)
        {
            if (string.IsNullOrWhiteSpace(candidate)
                || candidate.StartsWith(@"\\", StringComparison.Ordinal)
                || candidate.StartsWith("//", StringComparison.Ordinal))
            {
                return $"{name} must be on a local drive; network (UNC) and device paths are not allowed.";
            }

            if (candidate.Length < 3 || !char.IsLetter(candidate[0]) || candidate[1] != ':' || candidate[2] != '\\')
                return $"{name} must resolve to an absolute local drive path.";

            var driveRoot = candidate.Substring(0, 3);
            DriveType? driveType = null;
            try
            {
                var lookup = DriveTypeOverride.Value;
                driveType = lookup != null ? lookup(driveRoot) : new DriveInfo(driveRoot).DriveType;
            }
            catch { }

            if (driveType == DriveType.Network)
                return $"{name} must be on a local drive; mapped network drives are not allowed.";

            return null;
        }

        private static bool ContainsDisallowedPathChars(string path)
        {
            for (int i = 0; i < path.Length; i++)
            {
                var ch = path[i];
                if (ch < 0x20)
                    return true;
                for (int j = 0; j < DisallowedPathChars.Length; j++)
                {
                    if (ch == DisallowedPathChars[j])
                        return true;
                }
            }
            return false;
        }

        private static string ValidateExtension(string canonical, string parameterName, IReadOnlyList<string> allowedExtensions)
        {
            if (allowedExtensions == null || allowedExtensions.Count == 0)
                return null;

            var name = string.IsNullOrWhiteSpace(parameterName) ? "path" : parameterName;
            var ext = Path.GetExtension(canonical) ?? string.Empty;
            if (string.IsNullOrEmpty(ext))
                return $"{name} must include a valid file extension ({FormatExtensionsForMessage(allowedExtensions)}).";

            for (int i = 0; i < allowedExtensions.Count; i++)
            {
                if (string.Equals(ext, allowedExtensions[i], StringComparison.OrdinalIgnoreCase))
                    return null;
            }

            return $"{name} must have {FormatExtensionsForMessage(allowedExtensions)} extension.";
        }

        private static string FormatExtensionsForMessage(IReadOnlyList<string> allowedExtensions)
        {
            var labels = new string[allowedExtensions.Count];
            for (int i = 0; i < allowedExtensions.Count; i++)
                labels[i] = (allowedExtensions[i] ?? string.Empty).TrimStart('.');
            return string.Join(" or ", labels);
        }

        private static string ValidateNotInBlockedRoots(
            string canonical,
            string parameterName,
            IReadOnlyList<string> blockedRoots,
            IReadOnlyList<string> allowedExactPaths)
        {
            if (blockedRoots == null || blockedRoots.Count == 0)
                return null;

            var name = string.IsNullOrWhiteSpace(parameterName) ? "path" : parameterName;
            var normalizedTarget = TrimTrailingSeparators(canonical);

            if (allowedExactPaths != null)
            {
                for (int i = 0; i < allowedExactPaths.Count; i++)
                {
                    var allowed = allowedExactPaths[i];
                    if (string.IsNullOrWhiteSpace(allowed))
                        continue;
                    try
                    {
                        var normalizedAllowed = TrimTrailingSeparators(ResolveCanonicalPathBestEffort(Path.GetFullPath(allowed)));
                        if (string.Equals(normalizedTarget, normalizedAllowed, StringComparison.OrdinalIgnoreCase))
                            return null;
                    }
                    catch { }
                }
            }

            for (int i = 0; i < blockedRoots.Count; i++)
            {
                var root = blockedRoots[i];
                if (string.IsNullOrWhiteSpace(root))
                    continue;

                string normalizedRoot;
                try
                {
                    normalizedRoot = TrimTrailingSeparators(ResolveCanonicalPathBestEffort(Path.GetFullPath(root)));
                }
                catch
                {
                    continue;
                }

                if (string.Equals(normalizedTarget, normalizedRoot, StringComparison.OrdinalIgnoreCase)
                    || PathAllowlist.IsUnderRoot(canonical, normalizedRoot))
                {
                    return $"{name} cannot write inside a protected system, AutoCAD add-in, Startup, MCP client, or Bimwright configuration directory.";
                }
            }

            return null;
        }

        private static string TrimTrailingSeparators(string fullPath)
        {
            var root = Path.GetPathRoot(fullPath) ?? string.Empty;
            var trimmed = fullPath.TrimEnd('\\', '/');
            if (trimmed.Length < root.Length)
                return root;
            return trimmed;
        }

        private static string CheckReparsePoints(string canonical, string name)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return null;

            var driveRoot = TrimTrailingSeparators(Path.GetPathRoot(canonical) ?? string.Empty);
            var current = TrimTrailingSeparators(canonical);

            while (!string.IsNullOrEmpty(current)
                && !string.Equals(current, driveRoot, StringComparison.OrdinalIgnoreCase)
                && current.Length > driveRoot.Length)
            {
                var handle = FindFirstFileW(current, out var data);
                if (handle == InvalidHandleValue)
                {
                    var err = Marshal.GetLastWin32Error();
                    if (err != ErrorFileNotFound && err != ErrorPathNotFound)
                        return $"{name} could not be verified because access to a parent directory was denied or failed.";
                }
                else
                {
                    FindClose(handle);
                    if ((data.dwFileAttributes & FileAttributeReparsePoint) != 0)
                    {
                        var tag = data.dwReserved0;
                        if (tag == IoReparseTagSymlink || tag == IoReparseTagMountPoint)
                            return $"{name} cannot target or traverse a symbolic link or directory junction.";

                        if (!IsCloudPlaceholderReparseTag(tag))
                            return $"{name} cannot target or traverse an unsupported reparse point.";
                    }
                }

                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                    break;
                current = TrimTrailingSeparators(parent);
            }

            return null;
        }

        internal static string ResolveCanonicalPathBestEffort(string fullPath)
        {
            var customResolver = CanonicalResolverOverride.Value;
            if (customResolver != null)
                return customResolver(fullPath);

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || string.IsNullOrWhiteSpace(fullPath))
                return fullPath;

            var driveRoot = TrimTrailingSeparators(Path.GetPathRoot(fullPath) ?? string.Empty);
            var current = TrimTrailingSeparators(fullPath);
            var tail = new Stack<string>();

            while (!string.IsNullOrEmpty(current))
            {
                var resolved = TryGetFinalPathName(current) ?? TryGetLongPathName(current);
                if (resolved != null)
                {
                    var result = resolved;
                    while (tail.Count > 0)
                        result = Path.Combine(result, tail.Pop());
                    return result;
                }

                if (string.Equals(current, driveRoot, StringComparison.OrdinalIgnoreCase) || current.Length <= driveRoot.Length)
                    break;

                tail.Push(Path.GetFileName(current));
                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                    break;
                current = TrimTrailingSeparators(parent);
            }

            return fullPath;
        }

        private static string TryGetFinalPathName(string existingPath)
        {
            var openPath = existingPath.Length == 2 && existingPath[1] == ':' ? existingPath + "\\" : existingPath;
            var handle = CreateFileW(
                openPath,
                0,
                FileShareRead | FileShareWrite | FileShareDelete,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics,
                IntPtr.Zero);

            if (handle == InvalidHandleValue)
                return null;

            try
            {
                var sb = new StringBuilder(Math.Max(260, openPath.Length + 64));
                var len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, VolumeNameDos);
                if (len == 0)
                    return null;

                if (len >= sb.Capacity)
                {
                    sb.EnsureCapacity((int)len + 1);
                    len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, VolumeNameDos);
                    if (len == 0 || len >= sb.Capacity)
                        return null;
                }

                return NormalizeFinalPathPrefix(sb.ToString());
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        internal static string NormalizeFinalPathPrefix(string finalPath)
        {
            if (string.IsNullOrEmpty(finalPath))
                return finalPath;

            if (finalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            {
                var uncRest = finalPath.Substring(8);
                var firstSlash = uncRest.IndexOf('\\');
                if (firstSlash > 0)
                {
                    var host = uncRest.Substring(0, firstSlash);
                    var afterHost = uncRest.Substring(firstSlash + 1);
                    if ((string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase))
                        && afterHost.Length >= 2
                        && char.IsLetter(afterHost[0])
                        && afterHost[1] == '$'
                        && (afterHost.Length == 2 || afterHost[2] == '\\'))
                    {
                        var drive = char.ToUpperInvariant(afterHost[0]);
                        var remainder = afterHost.Length > 2 ? afterHost.Substring(2) : "\\";
                        return drive + ":" + remainder;
                    }
                }
                return @"\\" + uncRest;
            }

            if (finalPath.StartsWith(@"\\?\", StringComparison.Ordinal))
                return finalPath.Substring(4);

            return finalPath;
        }

        private static string TryGetLongPathName(string existingPath)
        {
            var sb = new StringBuilder(Math.Max(260, existingPath.Length + 64));
            var len = GetLongPathNameW(existingPath, sb, (uint)sb.Capacity);
            if (len == 0)
                return null;

            if (len >= sb.Capacity)
            {
                sb.EnsureCapacity((int)len + 1);
                len = GetLongPathNameW(existingPath, sb, (uint)sb.Capacity);
                if (len == 0 || len >= sb.Capacity)
                    return null;
            }

            return sb.ToString();
        }

        private static string FindRepositoryRoot()
        {
            var dirs = new[]
            {
                AppDomain.CurrentDomain.BaseDirectory,
                GetExecutingAssemblyDirectory()
            };

            foreach (var baseDir in dirs)
            {
                if (string.IsNullOrEmpty(baseDir)) continue;

                var current = baseDir;
                while (!string.IsNullOrEmpty(current))
                {
                    var gitPath = Path.Combine(current, ".git");
                    if (Directory.Exists(gitPath) ||
                        File.Exists(gitPath) ||
                        File.Exists(Path.Combine(current, "Bimwright.Dwg.sln")) ||
                        File.Exists(Path.Combine(current, "src", "Bimwright.Dwg.sln")))
                    {
                        return current;
                    }
                    var parent = Path.GetDirectoryName(current);
                    if (parent == current) break;
                    current = parent;
                }
            }

            return null;
        }

        private static string GetExecutingAssemblyDirectory()
        {
            // Single-file server publish leaves Assembly.Location empty (covered by BaseDirectory above),
            // while AutoCAD plugin DLLs loaded into acad.exe still need their own directory here.
#pragma warning disable IL3000
            var location = Assembly.GetExecutingAssembly().Location;
#pragma warning restore IL3000
            return string.IsNullOrEmpty(location) ? null : Path.GetDirectoryName(location);
        }

        private static string SafeFolderPath(Environment.SpecialFolder folder)
        {
            try
            {
                var p = Environment.GetFolderPath(folder);
                return string.IsNullOrWhiteSpace(p) ? null : p;
            }
            catch
            {
                return null;
            }
        }

        private static void AddRoot(List<string> roots, string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            try
            {
                var full = ResolveCanonicalPathBestEffort(Path.GetFullPath(path));
                for (int i = 0; i < roots.Count; i++)
                {
                    if (string.Equals(roots[i], full, StringComparison.OrdinalIgnoreCase))
                        return;
                }
                roots.Add(full);
            }
            catch { }
        }

        private static readonly IntPtr InvalidHandleValue = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WIN32_FIND_DATAW
        {
            public uint dwFileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
            public uint dwReserved0;
            public uint dwReserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string cFileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
            public string cAlternateFileName;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstFileW(string lpFileName, out WIN32_FIND_DATAW lpFindFileData);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindClose(IntPtr hFindFile);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(
            IntPtr hFile,
            StringBuilder lpszFilePath,
            uint cchFilePath,
            uint dwFlags);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetLongPathNameW(string lpszShortPath, StringBuilder lpszLongPath, uint cchBuffer);
    }
}
