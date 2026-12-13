using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Bimwright.Dwg.Plugin
{
    /// <summary>Per-instance descriptors with a legacy year alias. Cleanup removes only owned tokens.</summary>
    internal sealed class TransportDiscovery
    {
        private readonly string _root, _target, _path, _alias, _token;
        private readonly int _pid = Process.GetCurrentProcess().Id;
        private readonly DateTime _processStart = Process.GetCurrentProcess().StartTime.ToUniversalTime();
        private readonly object _gate = new object();
        private bool _closed;

        internal TransportDiscovery(string target, string token)
            : this(target, token, Environment.ExpandEnvironmentVariables(@"%LOCALAPPDATA%\Bimwright"))
        {
        }

        internal TransportDiscovery(string target, string token, string root)
        {
            _target = target; _token = token;
            _root = root;
            _alias = Path.Combine(_root, "dwg-mcp", "acad-" + target + ".json");
            _path = Path.Combine(_root, "dwg-mcp", "acad-" + target + "-" + _pid + ".json");
        }

        internal const int LockTimeoutMilliseconds = 2000;

        internal void Publish(string transport, int? port, string pipeName)
        {
            lock (_gate)
            {
                if (_closed) throw new ObjectDisposedException(nameof(TransportDiscovery));
            }

            var info = new
            {
                schema_version = 3, acad_year = int.Parse(_target, CultureInfo.InvariantCulture),
                target_id = "acad-" + _target + "-" + _pid, process_start_utc = _processStart,
                transport, host = "127.0.0.1", port, pipe_name = pipeName,
                auth_token = _token, pid = _pid, process_name = Process.GetCurrentProcess().ProcessName,
                started_at_utc = DateTime.UtcNow
            };
            var json = JsonConvert.SerializeObject(info, Formatting.Indented);
            var legacyPath = _target == "2024" && transport == "tcp" ? Path.Combine(_root, "portAcad24.txt") : null;
            var legacyContent = legacyPath != null ? port + "\n" + _token + "\n" + _pid + "\n" : null;

            string tmpPath = null, tmpAlias = null, tmpLegacy = null;
            try
            {
                // Prepare temp files (create empty, restrict ACL, write bytes) BEFORE acquiring
                // the discovery mutex so concurrent readers are never stalled on ACL/disk writes.
                tmpPath = PrepareTempFile(_path, json);
                tmpAlias = PrepareTempFile(_alias, json);
                if (legacyPath != null)
                    tmpLegacy = PrepareTempFile(legacyPath, legacyContent);

                WithLock(() =>
                {
                    if (_closed) throw new ObjectDisposedException(nameof(TransportDiscovery));
                    CommitTempFile(_path, tmpPath);
                    CommitTempFile(_alias, tmpAlias);
                    if (legacyPath != null)
                        CommitTempFile(legacyPath, tmpLegacy);
                });
            }
            finally
            {
                TryDeleteTemp(tmpPath);
                TryDeleteTemp(tmpAlias);
                TryDeleteTemp(tmpLegacy);
            }
        }

        internal void Close()
        {
            WithLock(() =>
            {
                _closed = true;
                foreach (var path in new[] { _path, _alias }) try
                {
                    BoundedLogFile.RefuseLink(path);
                    var descriptor = File.Exists(path) ? JObject.Parse(File.ReadAllText(path)) : null;
                    if (descriptor?.Value<int?>("pid") == _pid && descriptor.Value<string>("auth_token") == _token)
                        File.Delete(path);
                }
                catch { }
                if (_target != "2024") return;
                try
                {
                    var legacy = Path.Combine(_root, "portAcad24.txt");
                    BoundedLogFile.RefuseLink(legacy);
                    var lines = File.Exists(legacy) ? File.ReadAllLines(legacy) : new string[0];
                    if (lines.Length >= 3 && lines[1] == _token && lines[2].Trim() == _pid.ToString(CultureInfo.InvariantCulture))
                        File.Delete(legacy);
                }
                catch { }
            });
        }

        private void WithLock(Action action)
            => RunLocked(_alias, () => { lock (_gate) action(); });

        internal static string MutexName(string path)
        {
            var canonical = Path.GetFullPath(path);
            if (Path.DirectorySeparatorChar == '\\') canonical = canonical.ToUpperInvariant();
            using (var sha = SHA256.Create())
            {
                var hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(canonical))).Replace("-", "");
                return (Path.DirectorySeparatorChar == '\\' ? @"Local\" : "") + "Bimwright.Dwg.Discovery." + hash;
            }
        }

        internal static void RunLocked(string path, Action action)
        {
            using (var mutex = new Mutex(false, MutexName(path)))
            {
                var acquired = false;
                try
                {
                    try { acquired = mutex.WaitOne(LockTimeoutMilliseconds); } catch (AbandonedMutexException) { acquired = true; }
                    if (!acquired) throw new TimeoutException("Timed out waiting for DWG discovery publication.");
                    action();
                }
                finally { if (acquired) mutex.ReleaseMutex(); }
            }
        }

        private static string PrepareTempFile(string path, string value)
        {
            BoundedLogFile.RefuseLink(path);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                // Create empty temp file and apply current-user ACL BEFORE writing the session token
                // so the secret is never persisted on disk with inherited ACLs.
                using (new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                TryRestrictAcl(temporary);
                File.WriteAllText(temporary, value, new UTF8Encoding(false));
                return temporary;
            }
            catch
            {
                TryDeleteTemp(temporary);
                throw;
            }
        }

        /// <summary>Test seam: overrides File.Replace inside CommitTempFile for the current async flow only.</summary>
        internal static readonly AsyncLocal<Action<string, string>> ReplaceFileOverride =
            new AsyncLocal<Action<string, string>>();

        private static void CommitTempFile(string path, string temporary)
        {
            BoundedLogFile.RefuseLink(path);
            var replace = ReplaceFileOverride.Value;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        if (replace != null) replace(temporary, path);
                        else File.Replace(temporary, path, null);
                    }
                    else File.Move(temporary, path);
                    break;
                }
                catch (IOException) when (attempt < 5)
                {
                    Thread.Sleep(attempt * 10);
                }
                catch (UnauthorizedAccessException) when (attempt < 5)
                {
                    Thread.Sleep(attempt * 10);
                }
            }
            TryRestrictAcl(path);
        }

        private static void TryDeleteTemp(string temporary)
        {
            if (string.IsNullOrEmpty(temporary)) return;
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
        }

        private static void TryRestrictAcl(string path)
        {
            try
            {
                if (!RestrictFileAclToCurrentUser(path, out var err))
                    Debug.WriteLine("[Bimwright.Dwg] Discovery ACL restriction skipped (win32=" + err + ")");
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[Bimwright.Dwg] Discovery ACL restriction failed: " + ex.Message);
            }
        }

        internal static bool RestrictFileAclToCurrentUser(string path, out int win32Error)
        {
            win32Error = 0;
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return true;
            if (string.IsNullOrWhiteSpace(path))
            {
                win32Error = 87; // ERROR_INVALID_PARAMETER
                return false;
            }

            if (!TryGetCurrentUserSidString(out var sidString, out win32Error))
                return false;

            // Protected DACL (no inherited ACEs) granting FILE_ALL_ACCESS solely to the current user SID.
            var sddl = "D:P(A;;FA;;;" + sidString + ")";
            IntPtr pSd = IntPtr.Zero;
            try
            {
                if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SddlRevision1, out pSd, out _))
                {
                    win32Error = Marshal.GetLastWin32Error();
                    return false;
                }
                if (!GetSecurityDescriptorDacl(pSd, out var daclPresent, out var pDacl, out _) || !daclPresent)
                {
                    win32Error = Marshal.GetLastWin32Error();
                    return false;
                }

                uint result = SetNamedSecurityInfoW(
                    path,
                    SeFileObject,
                    DaclSecurityInformation | ProtectedDaclSecurityInformation,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    pDacl,
                    IntPtr.Zero);
                win32Error = unchecked((int)result);
                return result == 0;
            }
            finally
            {
                if (pSd != IntPtr.Zero) LocalFree(pSd);
            }
        }

        internal static bool TryGetCurrentUserSidString(out string sidString, out int win32Error)
        {
            sidString = null;
            win32Error = 0;
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return false;

            IntPtr token = IntPtr.Zero;
            IntPtr buffer = IntPtr.Zero;
            IntPtr pSidStr = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out token))
                {
                    win32Error = Marshal.GetLastWin32Error();
                    return false;
                }

                GetTokenInformation(token, TokenUserClass, IntPtr.Zero, 0, out var needed);
                if (needed == 0)
                {
                    win32Error = Marshal.GetLastWin32Error();
                    return false;
                }

                buffer = Marshal.AllocHGlobal((int)needed);
                if (!GetTokenInformation(token, TokenUserClass, buffer, needed, out _))
                {
                    win32Error = Marshal.GetLastWin32Error();
                    return false;
                }

                // TOKEN_USER starts with SID_AND_ATTRIBUTES { IntPtr Sid; uint Attributes; }.
                var pSid = Marshal.ReadIntPtr(buffer);
                if (!ConvertSidToStringSidW(pSid, out pSidStr))
                {
                    win32Error = Marshal.GetLastWin32Error();
                    return false;
                }

                sidString = Marshal.PtrToStringUni(pSidStr);
                return !string.IsNullOrWhiteSpace(sidString);
            }
            finally
            {
                if (pSidStr != IntPtr.Zero) LocalFree(pSidStr);
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
                if (token != IntPtr.Zero) CloseHandle(token);
            }
        }

        internal static bool TryGetCanonicalCurrentUserFullControlAce(out string aceSddl, out int win32Error)
        {
            aceSddl = null;
            if (!TryGetCurrentUserSidString(out var sidString, out win32Error))
                return false;

            // Round-trip through Windows' SDDL parser/formatter so built-in SID aliases
            // (for example, S-1-5-21-...-500 -> "LA" on GitHub Actions runneradmin) match
            // the canonical ACE emitted by TryReadFileDaclSddl.
            var rawSddl = "D:P(A;;FA;;;" + sidString + ")";
            IntPtr pSd = IntPtr.Zero;
            IntPtr pCanonical = IntPtr.Zero;
            try
            {
                if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(rawSddl, SddlRevision1, out pSd, out _))
                {
                    win32Error = Marshal.GetLastWin32Error();
                    return false;
                }
                if (!ConvertSecurityDescriptorToStringSecurityDescriptorW(pSd, SddlRevision1, DaclSecurityInformation, out pCanonical, out _))
                {
                    win32Error = Marshal.GetLastWin32Error();
                    return false;
                }
                var canonical = Marshal.PtrToStringUni(pCanonical);
                var start = canonical?.IndexOf('(') ?? -1;
                if (start < 0)
                    return false;
                aceSddl = canonical.Substring(start);
                return true;
            }
            finally
            {
                if (pCanonical != IntPtr.Zero) LocalFree(pCanonical);
                if (pSd != IntPtr.Zero) LocalFree(pSd);
            }
        }

        internal static bool TryReadFileDaclSddl(string path, out string sddl)
        {
            sddl = null;
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || string.IsNullOrWhiteSpace(path))
                return false;

            IntPtr pSd = IntPtr.Zero;
            IntPtr pSddl = IntPtr.Zero;
            try
            {
                uint status = GetNamedSecurityInfoW(
                    path,
                    SeFileObject,
                    DaclSecurityInformation,
                    out _,
                    out _,
                    out _,
                    out _,
                    out pSd);
                if (status != 0 || pSd == IntPtr.Zero)
                    return false;
                if (!ConvertSecurityDescriptorToStringSecurityDescriptorW(pSd, SddlRevision1, DaclSecurityInformation, out pSddl, out _))
                    return false;
                sddl = Marshal.PtrToStringUni(pSddl);
                return !string.IsNullOrWhiteSpace(sddl);
            }
            finally
            {
                if (pSddl != IntPtr.Zero) LocalFree(pSddl);
                if (pSd != IntPtr.Zero) LocalFree(pSd);
            }
        }

        private const uint TokenQuery = 0x0008;
        private const int TokenUserClass = 1;
        private const uint SddlRevision1 = 1;
        private const int SeFileObject = 1;
        private const uint DaclSecurityInformation = 0x00000004u;
        private const uint ProtectedDaclSecurityInformation = 0x80000000u;

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr hMem);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation, uint tokenInformationLength, out uint returnLength);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern bool ConvertSidToStringSidW(IntPtr pSid, out IntPtr stringSid);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string stringSecurityDescriptor, uint stringSDRevision, out IntPtr securityDescriptor, out uint securityDescriptorSize);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetSecurityDescriptorDacl(IntPtr pSecurityDescriptor, out bool bDaclPresent, out IntPtr pDacl, out bool bDaclDefaulted);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint SetNamedSecurityInfoW(string pObjectName, int objectType, uint securityInfo, IntPtr psidOwner, IntPtr psidGroup, IntPtr pDacl, IntPtr pSacl);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint GetNamedSecurityInfoW(string pObjectName, int objectType, uint securityInfo, out IntPtr ppsidOwner, out IntPtr ppsidGroup, out IntPtr ppDacl, out IntPtr ppSacl, out IntPtr ppSecurityDescriptor);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern bool ConvertSecurityDescriptorToStringSecurityDescriptorW(IntPtr securityDescriptor, uint requestedStringSDRevision, uint securityInformation, out IntPtr stringSecurityDescriptor, out uint stringSecurityDescriptorLen);
    }
}
