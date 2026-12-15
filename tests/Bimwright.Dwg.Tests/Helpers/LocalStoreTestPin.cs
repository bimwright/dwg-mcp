using System;
using System.IO;
using System.Runtime.CompilerServices;
using Bimwright.Dwg.Server.Bake;
using Bimwright.Dwg.Server.Prompts;

namespace Bimwright.Dwg.Tests.Helpers;

internal static class LocalStoreTestPin
{
    internal static readonly string Root = Path.Combine(Path.GetTempPath(), "dwg-mcp-test-stores-" + Guid.NewGuid().ToString("N"));

    /// <summary>
    /// Q9: saved code modules and user skills live under %LOCALAPPDATA%\Bimwright\dwg-mcp by default. Any test that
    /// reaches them through the MCP surface (for example the FC-ERR-03 sweep) uses this per-run temp folder instead.
    /// Tests that need an empty store set their own folder and restore this one.
    /// </summary>
    [ModuleInitializer]
    internal static void PinLocalStoresToTemp()
    {
        CodeModuleStore.DirectoryOverride = Path.Combine(Root, "modules");
        UserSkillStore.SkillsDirOverride = Path.Combine(Root, "skills");
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { if (Directory.Exists(Root)) Directory.Delete(Root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        };
    }
}
