using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Bimwright.Dwg.Plugin;
using Bimwright.Dwg.Server.Prompts;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Bimwright.Dwg.Server
{
#pragma warning disable MCPEXP005
    /// <summary>
    /// Bundled MCP Skills (SEP-2640) generated from <see cref="WorkflowCatalog"/>
    /// (BW-MCP-UPGRADE-001: SKILL-ROLES, SKILL-BUNDLED, SKILL-FROM-PROMPTS, SKILL-PROMPT-LOG), followed by
    /// user skills from <see cref="UserSkillStore"/> (Q9 / 9.3), read from disk on every request so a save or
    /// delete shows at once in skills/list and resources/list.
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
                options.ListSkillsHandler = (request, ct) =>
                {
                    var userSkills = new List<Skill>();
                    foreach (var record in UserSkillStore.ListAll())
                    {
                        try { userSkills.Add(UserSkillStore.BuildPackage(record, config).Skill.ProtocolSkill); }
                        catch (Exception ex)
                        {
                            DiagnosticLog.Write("Skills", "user_skill_package_skipped reason=" + ex.GetType().Name, "server");
                        }
                    }
                    return ValueTask.FromResult(new ListSkillsResult { Skills = userSkills });
                };
                options.GetSkillHandler = (request, ct) =>
                {
                    var uri = request.Params?.Uri;
                    if (UserSkillStore.TryFindBySkillUri(uri, out var record))
                        return ValueTask.FromResult(new GetSkillResult { Skill = UserSkillStore.BuildPackage(record, config).Skill.ProtocolSkill });
                    throw new McpProtocolException("Skill not found: " + uri, McpErrorCode.ResourceNotFound);
                };
                options.ListSkillsFilters.Add(next => async (request, ct) =>
                {
                    sessionObserver?.Observe(request.Server, request.JsonRpcRequest);
                    var count = -1;
                    try
                    {
                        var result = await next(request, ct);
                        if (result?.Skills is { Count: > 1 })
                        {
                            // Bundled skills first in catalog order (translate_text leads), then user skills by URI.
                            var bundledOrder = WorkflowCatalog.All.Select((w, i) => (w.SkillUri, Index: i))
                                .ToDictionary(x => x.SkillUri, x => x.Index, StringComparer.OrdinalIgnoreCase);
                            var ordered = result.Skills
                                .OrderBy(s => bundledOrder.TryGetValue(s.Uri, out var index) ? index : int.MaxValue)
                                .ThenBy(s => s.Uri, StringComparer.Ordinal)
                                .ToList();
                            result.Skills.Clear();
                            foreach (var skill in ordered) result.Skills.Add(skill);
                        }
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
                    var uri = request.Params?.Uri;
                    McpFeatureLogging.LogSkillRead(uri, request.Server?.SessionId ?? "stdio",
                        McpFeatureLogging.ResolveRawClientName(request.Server, request.JsonRpcRequest));
                    if (!WorkflowCatalog.TryFindBySkillUri(uri, out _) && UserSkillStore.TryFindBySkillUri(uri, out var record))
                        return new ReadResourceResult
                        {
                            Contents = new List<ResourceContents>
                            {
                                new TextResourceContents
                                {
                                    Uri = record.SkillUri, MimeType = "text/markdown",
                                    Text = UserSkillStore.BuildServedSkillMarkdown(record, config)
                                }
                            }
                        };
                    return await next(request, ct);
                });
                // Q9 / 9.3: user skills join the bundled SKILL.md resources on the last resources/list page.
                filters.AddListResourcesFilter(next => async (request, ct) =>
                {
                    var result = await next(request, ct);
                    if (result != null && result.NextCursor == null)
                    {
                        var listed = new HashSet<string>(result.Resources.Select(r => r.Uri), StringComparer.OrdinalIgnoreCase);
                        foreach (var record in UserSkillStore.ListAll().Where(r => !listed.Contains(r.SkillUri)))
                            result.Resources.Add(new Resource
                            {
                                Uri = record.SkillUri, Name = SkillsProtocol.SkillFileName, Description = record.Description,
                                MimeType = "text/markdown"
                            });
                    }
                    return result;
                });
            });
            return mcp;
        }
    }
#pragma warning restore MCPEXP005
}
