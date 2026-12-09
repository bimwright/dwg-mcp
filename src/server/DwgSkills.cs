using System.Linq;
using Bimwright.Dwg.Server.Prompts;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Server;

namespace Bimwright.Dwg.Server
{
#pragma warning disable MCPEXP005
    /// <summary>
    /// Bundled MCP Skills (SEP-2640) generated from <see cref="WorkflowCatalog"/>
    /// (BW-MCP-UPGRADE-001: SKILL-ROLES, SKILL-BUNDLED, SKILL-FROM-PROMPTS, SKILL-PROMPT-LOG).
    /// </summary>
    internal static class DwgSkills
    {
        internal static McpServerSkillPackage[] CreatePackages(DwgMcpConfig config)
            => WorkflowCatalog.All
                .Select(def => McpServerSkillPackage.Create(
                    new[]
                    {
                        McpServerSkillFile.FromText(
                            SkillsProtocol.SkillFileName,
                            WorkflowCatalog.BuildSkillMarkdown(def, config))
                    },
                    new McpServerSkillPackageCreateOptions
                    {
                        Uri = def.SkillUri
                    }))
                .ToArray();

        internal static IMcpServerBuilder Register(IMcpServerBuilder mcp, DwgMcpConfig config, McpSessionObserver sessionObserver = null)
        {
            mcp.WithSkillPackages(CreatePackages(config));
            mcp.WithSkills(options =>
            {
                options.ListSkillsFilters.Add(next => async (request, ct) =>
                {
                    sessionObserver?.Observe(request.Server, request.JsonRpcRequest);
                    var count = -1;
                    try
                    {
                        var result = await next(request, ct);
                        count = result?.Skills?.Count ?? 0;
                        return result;
                    }
                    finally
                    {
                        McpFeatureLogging.LogSkillList(count, request.Server?.SessionId ?? "stdio",
                            McpFeatureLogging.ResolveRawClientName(request.Server, request.JsonRpcRequest));
                    }
                });
                options.GetSkillFilters.Add(next => async (request, ct) =>
                {
                    sessionObserver?.Observe(request.Server, request.JsonRpcRequest);
                    McpFeatureLogging.LogSkillGet(request.Params?.Uri, request.Server?.SessionId ?? "stdio",
                        McpFeatureLogging.ResolveRawClientName(request.Server, request.JsonRpcRequest));
                    return await next(request, ct);
                });
            });
            mcp.WithRequestFilters(filters =>
            {
                filters.AddReadResourceFilter(next => async (request, ct) =>
                {
                    sessionObserver?.Observe(request.Server, request.JsonRpcRequest);
                    McpFeatureLogging.LogSkillRead(request.Params?.Uri, request.Server?.SessionId ?? "stdio",
                        McpFeatureLogging.ResolveRawClientName(request.Server, request.JsonRpcRequest));
                    return await next(request, ct);
                });
            });
            return mcp;
        }
    }
#pragma warning restore MCPEXP005
}
