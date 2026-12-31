using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Bimwright.Dwg.Server
{
    public partial class Program
    {
        public static async Task Main(string[] args)
        {
            if (args != null && args.Any(a => a == "--help" || a == "-h"))
            {
                PrintHelp();
                return;
            }

            var config = DwgMcpConfig.Load(args);
            if (config.IsConfigCorrupt)
            {
                Console.Error.WriteLine("[dwg-mcp] " + config.ConfigLoadError + " Starting in fail-closed read-only mode.");
            }
            ValidateTarget(config.Target);
            ServerState.Config = config;
            Bimwright.Dwg.Plugin.DiagnosticLog.MaintainLegacyLogs("server");
            Bimwright.Dwg.Plugin.OutputArtifactStore.MaintainInBackground();
            WarnIfUnwiredOptions(config);
            var enabled = ToolsetFilter.Resolve(config);
            _ = GatewayRuntime.Identity; // Capture loaded gateway identity before initialize/tools/list.

            var builder = Host.CreateApplicationBuilder(args);
            // MCP stdio transport owns stdout. Route logs to stderr.
            builder.Logging.ClearProviders();
            builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
            var mcp = builder.Services
                .AddMcpServer(ConfigureMcpServerOptions)
                .WithStdioServerTransport();
            mcp = RegisterMcpSurface(mcp, enabled, config);

            await builder.Build().RunAsync();
        }

        private static void ValidateTarget(string target)
        {
            if (string.IsNullOrWhiteSpace(target))
            {
                return;
            }

            AuthToken.NormalizeTarget(target);
        }

        public static string UnwiredOptionWarning(DwgMcpConfig config)
        {
            if (config != null && config.AllowLanBindOrDefault)
            {
                return "warning: --allow-lan-bind / BIMWRIGHT_DWG_ALLOW_LAN_BIND is parsed but plugin-side LAN binding is not yet implemented in v1.0; the AutoCAD plugin still listens on loopback only.";
            }

            return null;
        }

        private static void PrintHelp()
        {
            Console.WriteLine(
                "dwg-mcp - MCP stdio gateway for Autodesk AutoCAD 2022-2027.\n" +
                "\n" +
                "Usage: dwg-mcp [options]\n" +
                "\n" +
                "Options:\n" +
                "  --target <selector>    auto, AutoCAD year (2022-2027), pid:<PID> or id:acad-<year>-<PID>.\n" +
                "                         auto picks the only running instance, is refused when several match,\n" +
                "                         and never moves an existing binding. Verify with dwg_switch_target before writes.\n" +
                "  --toolsets <csv>       Toolsets to register (default: query,modify,meta,view).\n" +
                "                         'all' enables the full surface.\n" +
                "  --read-only            Strip every write/execute tool, including dwg_switch_target.\n" +
                "                         Select reads at startup with --target pid:<PID> or id:<target_id>.\n" +
                "                         On target loss, list targets and restart with the intended selector.\n" +
                "  --enable-send-code / --disable-send-code (default: enabled).\n" +
                "  --enable-call-log / --disable-call-log (default: disabled).\n" +
                "  --disable-update-check / --enable-update-check (default: enabled).\n" +
                "                         Disable GitHub release checks in the server (also set disableUpdateCheck\n" +
                "                         in dwgmcp.config.json or BIMWRIGHT_DISABLE_UPDATE_CHECK=1 to disable both).\n" +
                "  --enable-toolbaker / --disable-toolbaker\n" +
                "  --response-budget-bytes <n>       Final MCP tool-result budget (default: 1048576 text, 83886080 image).\n" +
                "  --response-warn-bytes <n>         Warning threshold (default: 65536 text, 1048576 image; capped by budget).\n" +
                "  --response-strong-warn-bytes <n>  Strong warning threshold (default: 262144 text, 8388608 image; capped).\n" +
                "                         ASCII decimal bytes; budget >= 4096 and 0 < warn <= strong <= budget.\n" +
                "                         Per tool result, excluding the JSON-RPC envelope; no automatic retry.\n" +
                "  --allow-lan-bind       Parsed but not yet implemented (loopback only).\n" +
                "  --log-level <level>    trace|debug|information|warning|error.\n" +
                "  --config <path>        JSON config file. Default:\n" +
                "                         %LOCALAPPDATA%\\Bimwright\\dwg-mcp\\dwgmcp.config.json\n" +
                "\n" +
                "Environment overrides: BIMWRIGHT_DWG_TARGET, BIMWRIGHT_DWG_TOOLSETS,\n" +
                "BIMWRIGHT_DWG_READ_ONLY, BIMWRIGHT_DWG_ENABLE_TOOLBAKER,\n" +
                "BIMWRIGHT_DWG_ENABLE_SEND_CODE, BIMWRIGHT_DWG_ENABLE_CALL_LOG,\n" +
                "BIMWRIGHT_DWG_ALLOW_LAN_BIND, BIMWRIGHT_DWG_LOG_LEVEL,\n" +
                "BIMWRIGHT_DWG_RESPONSE_BUDGET_BYTES, BIMWRIGHT_DWG_RESPONSE_WARN_BYTES,\n" +
                "BIMWRIGHT_DWG_RESPONSE_STRONG_WARN_BYTES, BIMWRIGHT_DISABLE_UPDATE_CHECK.\n" +
                "\n" +
                "  -h, --help             Show this help and exit.");
        }

        private static void WarnIfUnwiredOptions(DwgMcpConfig config)
        {
            var warning = UnwiredOptionWarning(config);
            if (!string.IsNullOrEmpty(warning))
            {
                Console.Error.WriteLine(warning);
            }
        }
    }
}
