using System;

namespace Bimwright.Dwg.Plugin
{
    /// <summary>
    /// Host busy (family contract FC-BUSY-01..03), shared by the gateway, plugin and tests. A command AutoCAD could not
    /// start returns HOST_BUSY, says it was not started, and never runs later. Older plugins answered ACAD_BUSY: for one
    /// release the message still names that former code, and the gateway maps an older plugin's ACAD_BUSY to HOST_BUSY.
    /// </summary>
    public static class HostBusyContract
    {
        public const string Code = "HOST_BUSY";
        public const string FormerCode = "ACAD_BUSY";

        /// <summary>"HOST_BUSY: AutoCAD is busy (reason); the command was not started and will not run later (formerly ACAD_BUSY). [detail] Retry when AutoCAD is idle."</summary>
        public static string Message(string reason, string detail = null)
            => Code + ": AutoCAD is busy (" + reason + "); the command was not started and will not run later (formerly " + FormerCode + "). "
                + (string.IsNullOrEmpty(detail) ? "" : detail + " ") + "Retry when AutoCAD is idle.";

        /// <summary>Maps an older plugin's ACAD_BUSY refusal to HOST_BUSY and keeps its text; any other error is returned unchanged.</summary>
        public static string Normalize(string error)
            => error != null && error.StartsWith(FormerCode + ":", StringComparison.Ordinal)
                ? Code + ": the command was not started (formerly " + FormerCode + "). " + error.Substring(FormerCode.Length + 1).TrimStart()
                : error;
    }
}
