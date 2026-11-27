using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Bimwright.Dwg.Server
{
    /// <summary>
    /// Opt-in MCP Tasks (SEP-2663) support for long-running AutoCAD tools
    /// (BW-MCP-UPGRADE-001: TASK-OPT-IN, TASK-ON-OPERATION, TASK-CANCEL-HONEST, TASK-TIMING).
    /// Only the designated long-run scan, rewrite, open, export, and batch tools accept task creation
    /// when the client opts in via <c>io.modelcontextprotocol/tasks</c>; every other tool stays strictly synchronous.
    /// </summary>
    internal static class DwgTaskSupport
    {
        internal static readonly HashSet<string> TaskEnabledTools = new HashSet<string>(StringComparer.Ordinal)
        {
            "dwg_get_drawing_profile",
            "dwg_cluster_bands",
            "dwg_translate_and_rewrite",
            "dwg_collapse_and_rewrite",
            "dwg_open_drawing",
            "dwg_export_dxf",
            "dwg_batch_execute",
        };

        internal static McpTaskExecutionMode SelectExecutionMode(RequestContext<CallToolRequestParams> request)
        {
            if (request?.Params?.Name is { Length: > 0 } name && TaskEnabledTools.Contains(name))
            {
                McpFeatureLogging.LogTaskEligible(
                    name,
                    McpFeatureLogging.HasTaskOptIn(request.Server, request.JsonRpcRequest),
                    request.Server,
                    request.JsonRpcRequest);
                return McpTaskExecutionMode.Optional;
            }
            return McpTaskExecutionMode.Synchronous;
        }

        internal static IMcpServerBuilder Register(IMcpServerBuilder mcp, DwgTaskStore store = null)
            => mcp.WithTasks(store ?? new DwgTaskStore(), opts => opts.ExecutionModeSelector = SelectExecutionMode);
    }
}
