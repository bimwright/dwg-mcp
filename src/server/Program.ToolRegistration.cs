using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Bimwright.Dwg.Server.Tools;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace Bimwright.Dwg.Server
{
    public partial class Program
    {
        // TOOL-ALWAYSLOAD (BW-MCP-UPGRADE-001 / TOOL-ALWAYSLOAD-BUDGET): only the 3 startup tools preload;
        // dwg_report_task_result and dwg_send_code stay lazy.
        internal const string AlwaysLoadMetadataKey = "anthropic/alwaysLoad";
        internal const string AntigravityAlwaysLoadMetadataKey = "antigravity/alwaysLoad";
        internal static readonly string[] AlwaysLoadToolNames =
        {
            "dwg_health",
            "dwg_list_available_targets",
            "dwg_switch_target",
        };

        internal static readonly (string[] Toolsets, Type ToolType, bool ExcludeWhenReadOnly,
            Func<IMcpServerBuilder, IMcpServerBuilder> Register)[] ToolRegistrations =
        {
            (new[] { "query" }, typeof(QueryTools), false, static mcp => mcp.WithTools<QueryTools>()),
            (new[] { "query" }, typeof(HealthTools), false, RegisterHealthToolsWithRuntimeMeta),
            (new[] { "modify" }, typeof(ModifyTools), true, static mcp => mcp.WithTools<ModifyTools>()),
            (new[] { "meta" }, typeof(MetaTools), false, RegisterMetaToolsWithReadOnlyPolicy),
            (new[] { "meta" }, typeof(BatchTools), true, static mcp => mcp.WithTools<BatchTools>()),
            (new[] { "meta" }, typeof(ReportTools), false, RegisterReportToolsWithAlwaysLoad),
            (new[] { "meta" }, typeof(ChangeHistoryTools), false, RegisterChangeHistoryTools),
            (new[] { "toolbaker" }, typeof(ToolBakerTools), false, static mcp => mcp.WithTools<ToolBakerTools>()),
            (new[] { "toolbaker" }, typeof(ToolBakerWriteTools), true, static mcp => mcp.WithTools<ToolBakerWriteTools>()),
            // meta carries code on the default surface; code remains an explicit alias.
            (new[] { "meta", "code" }, typeof(CodeTools), true, RegisterCodeToolsWithSendCodePolicy),
            // Q9 / 9.2: list reads local storage and stays under --read-only; save/delete follow send_code.
            (new[] { "meta", "code" }, typeof(CodeModuleReadTools), false, static mcp => mcp.WithTools<CodeModuleReadTools>()),
            (new[] { "meta", "code" }, typeof(CodeModuleWriteTools), true, RegisterCodeModuleWriteToolsWithSendCodePolicy),
            (new[] { "annotation" }, typeof(AnnotationTools), true, static mcp => mcp.WithTools<AnnotationTools>()),
            (new[] { "block" }, typeof(BlockTools), false, static mcp => mcp.WithTools<BlockTools>()),
            (new[] { "block" }, typeof(BlockWriteTools), true, static mcp => mcp.WithTools<BlockWriteTools>()),
            (new[] { "dimension" }, typeof(DimensionTools), true, static mcp => mcp.WithTools<DimensionTools>()),
            (new[] { "view" }, typeof(ViewTools), false, RegisterViewToolsWithReadOnlyPolicy),
            (new[] { "export" }, typeof(ExportTools), true, static mcp => mcp.WithTools<ExportTools>()),
            (new[] { "drawing" }, typeof(DrawingTools), false, static mcp => mcp.WithTools<DrawingTools>()),
            (new[] { "drawing" }, typeof(DrawingWriteTools), true, static mcp => mcp.WithTools<DrawingWriteTools>())
        };

        internal static IMcpServerBuilder RegisterMcpSurface(
            IMcpServerBuilder mcp, HashSet<string> enabled, DwgMcpConfig config, DwgTaskStore taskStore = null)
        {
            var sessionObserver = new McpSessionObserver("stdio");
            mcp = McpFeatureLogging.Register(mcp, sessionObserver);
            mcp = ResponseBudget.Register(mcp, config);
            mcp = ToolArgumentGuard.Register(mcp);
            mcp = DwgTaskSupport.Register(mcp, taskStore);
            mcp = RegisterToolsets(mcp, enabled);
            mcp.WithPrompts<Prompts.DwgPrompts>();
            mcp = DwgSkills.Register(mcp, config, sessionObserver);
            return mcp;
        }

        private static IMcpServerBuilder RegisterToolsets(IMcpServerBuilder mcp, HashSet<string> enabled)
        {
            var toolTypes = new List<Type>(ResolveToolTypesForRegistration(enabled, ServerState.IsReadOnly));
            ServerState.EnabledToolTypes = toolTypes;
            foreach (var toolType in toolTypes)
            {
                mcp = RegisterToolType(mcp, toolType);
            }

            return mcp;
        }

        private static IEnumerable<Type> ResolveToolTypesForRegistration(HashSet<string> enabled, bool readOnly)
        {
            enabled = enabled ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var toolTypes = new List<Type>();
            foreach (var registration in ToolRegistrations)
                if ((!readOnly || !registration.ExcludeWhenReadOnly)
                    && registration.Toolsets.Any(enabled.Contains))
                    toolTypes.Add(registration.ToolType);
            return toolTypes;
        }

        internal static HashSet<string> ResolveActiveToolNames(DwgMcpConfig config)
        {
            config = config ?? new DwgMcpConfig();
            var enabled = ToolsetFilter.Resolve(config);
            var readOnly = config.ReadOnlyOrDefault;
            var sendCodeEnabled = config.EnableSendCodeOrDefault && !readOnly;
            var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var toolType in ResolveToolTypesForRegistration(enabled, readOnly))
            {
                IEnumerable<MethodInfo> methods;
                if (toolType == typeof(CodeTools) || toolType == typeof(CodeModuleWriteTools))
                    methods = SendCodePolicy.ExposedMethods(toolType, sendCodeEnabled);
                else if (toolType == typeof(MetaTools) || toolType == typeof(ReportTools)
                    || toolType == typeof(ViewTools) || toolType == typeof(ChangeHistoryTools))
                    methods = ReadOnlyPolicy.ExposedMethods(toolType, readOnly);
                else
                    methods = SendCodePolicy.ExposedMethods(toolType, true);

                foreach (var method in methods)
                {
                    var name = method.GetCustomAttribute<McpServerToolAttribute>()?.Name;
                    if (!string.IsNullOrWhiteSpace(name))
                        active.Add(name);
                }
            }

            return active;
        }

        private static IMcpServerBuilder RegisterToolType(IMcpServerBuilder mcp, Type toolType)
        {
            foreach (var registration in ToolRegistrations)
                if (registration.ToolType == toolType)
                    return registration.Register(mcp);

            throw new InvalidOperationException("Unsupported MCP tool type: " + toolType.FullName);
        }

        private static IMcpServerBuilder RegisterHealthToolsWithRuntimeMeta(IMcpServerBuilder mcp)
        {
            var tool = McpServerTool.Create(typeof(HealthTools).GetMethod(nameof(HealthTools.Health)), _ => new HealthTools());
            tool.ProtocolTool.Meta = new System.Text.Json.Nodes.JsonObject
            {
                [HealthRuntimeInfo.ClientRuntimeMetadataKey] = System.Text.Json.Nodes.JsonNode.Parse(
                    HealthRuntimeInfo.ClientRuntime(GatewayRuntime.Identity).ToString()),
                [AlwaysLoadMetadataKey] = true,
                [AntigravityAlwaysLoadMetadataKey] = true
            };
            return mcp.WithTools(new[] { tool });
        }

        private static IMcpServerBuilder RegisterCodeToolsWithSendCodePolicy(IMcpServerBuilder mcp)
            => mcp.WithTools(SendCodePolicy.ExposedMethods(typeof(CodeTools),
                ServerState.Config?.EnableSendCodeOrDefault ?? true)
                .Select(method => McpServerTool.Create(method)));
        private static IMcpServerBuilder RegisterCodeModuleWriteToolsWithSendCodePolicy(IMcpServerBuilder mcp)
            => mcp.WithTools(SendCodePolicy.ExposedMethods(typeof(CodeModuleWriteTools),
                ServerState.Config?.EnableSendCodeOrDefault ?? true)
                .Select(method => McpServerTool.Create(method)));
        private static IMcpServerBuilder RegisterMetaToolsWithReadOnlyPolicy(IMcpServerBuilder mcp)
            => mcp.WithTools(ReadOnlyPolicy.ExposedMethods(typeof(MetaTools), ServerState.IsReadOnly)
                .Select(CreateToolWithAlwaysLoad));
        private static IMcpServerBuilder RegisterReportToolsWithAlwaysLoad(IMcpServerBuilder mcp)
            => mcp.WithTools(ReadOnlyPolicy.ExposedMethods(typeof(ReportTools), ServerState.IsReadOnly)
                .Select(CreateToolWithAlwaysLoad));
        private static IMcpServerBuilder RegisterViewToolsWithReadOnlyPolicy(IMcpServerBuilder mcp)
            => mcp.WithTools(ReadOnlyPolicy.ExposedMethods(typeof(ViewTools), ServerState.IsReadOnly)
                .Select(method => McpServerTool.Create(method)));

        private static IMcpServerBuilder RegisterChangeHistoryTools(IMcpServerBuilder mcp)
            => mcp.WithTools(ReadOnlyPolicy.ExposedMethods(typeof(ChangeHistoryTools), ServerState.IsReadOnly)
                .Select(method => McpServerTool.Create(method)));

        private static McpServerTool CreateToolWithAlwaysLoad(System.Reflection.MethodInfo method)
        {
            var tool = McpServerTool.Create(method);
            if (AlwaysLoadToolNames.Contains(tool.ProtocolTool.Name, StringComparer.Ordinal))
            {
                var meta = tool.ProtocolTool.Meta ??= new System.Text.Json.Nodes.JsonObject();
                meta[AlwaysLoadMetadataKey] = true;
                meta[AntigravityAlwaysLoadMetadataKey] = true;
            }
            return tool;
        }

    }
}
