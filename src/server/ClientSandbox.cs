using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace Bimwright.Dwg.Server
{
    internal sealed class ClientSandboxResult
    {
        internal static readonly ClientSandboxResult None = new ClientSandboxResult(false, null, Array.Empty<string>());

        internal ClientSandboxResult(bool detected, string kind, IReadOnlyList<string> evidence)
        {
            Detected = detected;
            Kind = kind;
            Evidence = evidence;
        }

        internal bool Detected { get; }
        internal string Kind { get; }
        internal IReadOnlyList<string> Evidence { get; }
    }

    /// <summary>
    /// FC-TGT-07: detects that the MCP client launched this gateway inside a Windows sandbox:
    /// AppContainer (hides discovery and network) or Low integrity (&lt; Medium RID 0x2000, where
    /// discovery and 2022–2024 TCP still work but Windows blocks 2025–2027 Named Pipes).
    /// The gateway only explains this; it never tries to leave the sandbox.
    /// Host-free: no AutoCAD reference.
    /// </summary>
    internal static class ClientSandbox
    {
        internal const string Code = "CLIENT_SANDBOXED";
        internal const string KindAppContainer = "appcontainer";
        internal const string KindLowIntegrity = "low_integrity";
        internal const string EvidenceToken = "token_is_appcontainer";
        internal const string EvidencePath = "local_app_data_under_packages_ac";
        internal const string EvidenceLowIntegrity = "token_integrity_low";
        internal const uint MediumIntegrityRid = 0x2000;

        internal const string Message =
            "CLIENT_SANDBOXED: dwg-mcp is running inside your MCP client's sandbox (a Windows AppContainer), so it cannot see or reach AutoCAD on this computer. " +
            "The command was not sent. The sandbox is how your client protects your computer by limiting what agent tools can access; AutoCAD and dwg-mcp are working normally. " +
            "To use dwg-mcp, a person must choose to let this one MCP server run outside the sandbox in the client's settings: prefer a per-server sandbox exception; " +
            "otherwise use a client permission mode that runs local MCP servers unsandboxed. Do not loosen file or folder permissions to work around it. " +
            "Agents: report this to the user and do not try to bypass the sandbox.";

        internal const string LowIntegrityMessage =
            "CLIENT_SANDBOXED: dwg-mcp is running inside your MCP client's sandbox (a Windows low-integrity process), so Windows blocked it from connecting to AutoCAD's Named Pipe. " +
            "The command was not sent. The sandbox is how your client protects your computer by limiting what agent tools can access; AutoCAD and dwg-mcp are working normally. " +
            "To use dwg-mcp, a person must choose to let this one MCP server run outside the sandbox in the client's settings: prefer a per-server sandbox exception; " +
            "otherwise use a client permission mode that runs local MCP servers unsandboxed. Do not loosen pipe, file, or folder permissions to work around it. " +
            "Agents: report this to the user and do not try to bypass the sandbox.";

        internal static readonly ClientSandboxResult LowIntegrityResult =
            new ClientSandboxResult(true, KindLowIntegrity, new[] { EvidenceLowIntegrity });

        // \Packages\<one segment>\AC followed by a separator or the end of the path.
        private static readonly Regex PackagesAc = new Regex(@"[\\/]Packages[\\/]+[^\\/]+[\\/]+AC(?:[\\/]|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Lazy<bool?> TokenProbe = new Lazy<bool?>(ProbeTokenIsAppContainer, LazyThreadSafetyMode.ExecutionAndPublication);
        private static readonly Lazy<uint?> IntegrityRidProbe = new Lazy<uint?>(ProbeTokenIntegrityLevel, LazyThreadSafetyMode.ExecutionAndPublication);
        private static readonly Lazy<string> OsLocalAppData = new Lazy<string>(() =>
        {
            try { return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); }
            catch { return null; }
        }, LazyThreadSafetyMode.ExecutionAndPublication);

        /// <summary>Test seam: when set, replaces OS AppContainer detection for the current async flow only.</summary>
        internal static readonly AsyncLocal<ClientSandboxResult> Override = new AsyncLocal<ClientSandboxResult>();

        /// <summary>Test seam: when set, replaces OS integrity RID detection for the current async flow only.</summary>
        internal static readonly AsyncLocal<uint?> IntegrityRidOverride = new AsyncLocal<uint?>();

        internal static ClientSandboxResult Classify(bool? tokenIsAppContainer, string resolvedLocalAppData, string discoveryRoot = null)
        {
            var evidence = new List<string>();
            if (tokenIsAppContainer == true) evidence.Add(EvidenceToken);
            if (IsUnderPackagesAc(resolvedLocalAppData) || IsUnderPackagesAc(discoveryRoot)) evidence.Add(EvidencePath);
            return evidence.Count == 0 ? ClientSandboxResult.None : new ClientSandboxResult(true, KindAppContainer, evidence);
        }

        internal static bool IsLowIntegrity(uint? integrityRid)
            => integrityRid.HasValue && integrityRid.Value < MediumIntegrityRid;

        internal static ClientSandboxResult ClassifyPipeAccessDenied(ClientSandboxResult appContainer, uint? integrityRid)
        {
            if (appContainer != null && appContainer.Detected) return appContainer;
            return IsLowIntegrity(integrityRid) ? LowIntegrityResult : ClientSandboxResult.None;
        }

        internal static bool IsUnderPackagesAc(string path)
            => !string.IsNullOrWhiteSpace(path) && PackagesAc.IsMatch(path);

        /// <summary>Current process AppContainer state; the token probe runs once per process.</summary>
        internal static ClientSandboxResult Detect(string discoveryRoot)
            => Override.Value ?? Classify(TokenProbe.Value, OsLocalAppData.Value, discoveryRoot);

        /// <summary>Whether a Named Pipe UnauthorizedAccessException is explained by the client sandbox.</summary>
        internal static ClientSandboxResult ForPipeAccessDenied(string discoveryRoot)
            => ClassifyPipeAccessDenied(Detect(discoveryRoot), IntegrityRidOverride.Value ?? IntegrityRidProbe.Value);

        internal static string MessageFor(ClientSandboxResult result)
            => result != null && string.Equals(result.Kind, KindAppContainer, StringComparison.Ordinal)
                ? Message
                : LowIntegrityMessage;

        internal static JObject Report(ClientSandboxResult result, string dataDir) => new JObject
        {
            ["detected"] = result.Detected,
            ["kind"] = result.Kind,
            ["evidence"] = new JArray(result.Evidence),
            ["data_dir"] = dataDir
        };

        internal static bool? ProbeTokenIsAppContainer()
        {
            if (!OperatingSystem.IsWindows()) return null;
            var token = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out token)) return null;
                if (!GetTokenInformation(token, TokenIsAppContainer, out var value, sizeof(int), out _)) return null;
                return value != 0;
            }
            catch { return null; }
            finally { if (token != IntPtr.Zero) CloseHandle(token); }
        }

        internal static uint? ProbeTokenIntegrityLevel()
        {
            if (!OperatingSystem.IsWindows()) return null;
            var token = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out token)) return null;
                GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out var length);
                if (length <= 0) return null;
                var buffer = Marshal.AllocHGlobal(length);
                try
                {
                    if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, length, out _)) return null;
                    var sid = Marshal.ReadIntPtr(buffer);
                    if (sid == IntPtr.Zero) return null;
                    var countPtr = GetSidSubAuthorityCount(sid);
                    if (countPtr == IntPtr.Zero) return null;
                    var count = Marshal.ReadByte(countPtr);
                    if (count == 0) return null;
                    var ridPtr = GetSidSubAuthority(sid, (uint)(count - 1));
                    if (ridPtr == IntPtr.Zero) return null;
                    return unchecked((uint)Marshal.ReadInt32(ridPtr));
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            catch { return null; }
            finally { if (token != IntPtr.Zero) CloseHandle(token); }
        }

        private const uint TokenQuery = 0x0008;
        private const int TokenIntegrityLevel = 25;
        private const int TokenIsAppContainer = 29;

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, out int tokenInformation,
            int tokenInformationLength, out int returnLength);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation,
            int tokenInformationLength, out int returnLength);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint subAuthority);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
