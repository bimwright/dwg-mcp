using System.ComponentModel;
using System.Globalization;
using System.Threading.Tasks;
using Bimwright.Dwg.Server.Prompts;
using ModelContextProtocol.Server;
using Newtonsoft.Json;

namespace Bimwright.Dwg.Server.Tools
{
    // Q9 / 9.3 user skills (ported from rvt-mcp revit_save_skill / revit_delete_skill). Write tools of the meta
    // toolset: the read-only registration filter removes them under --read-only, and a direct call refuses too.
    public partial class MetaTools
    {
        [McpServerTool(Name = "dwg_save_skill", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false), Description(
            "Save a user-defined Markdown workflow skill to local storage (%LOCALAPPDATA%\\Bimwright\\dwg-mcp\\skills\\<name>\\SKILL.md) without contacting AutoCAD. " +
            "It is served at once through MCP Skills (skills/list, resources/list) and dwg_get_workflow, after the bundled skills. Bundled skills cannot be overwritten. " +
            "Set overwrite=true to replace an existing user skill. Stored as plain text: keep credentials out. Limits: 96 KiB per skill, 50 skills. " +
            "Changes local storage; AutoCAD UNDO cannot restore it. Unavailable in --read-only. " +
            "Example: {\"name\":\"office-layers\",\"description\":\"Office layer naming checklist.\",\"content\":\"# Office layers\\n1. List layers with dwg_list_layers.\"}.")]
        public static Task<string> SaveSkill(
            [Description("Lowercase kebab-case skill name (1-64 chars, e.g. office-layers). Cannot match a bundled skill.")] string name,
            [Description("Short single-line description (500 characters maximum) shown in skills/list and dwg_get_workflow.")] string description,
            [Description("Markdown procedure body (96 KiB UTF-8 maximum). Guidance only; server safety gates still apply.")] string content,
            [Description("Optional comma-separated toolsets the skill needs (e.g. 'block,annotation').")] string required_toolsets = null,
            [Description("Set true to replace an existing user skill; default false refuses to overwrite.")] bool overwrite = false)
            => CodeModuleTools.Audited("save_skill", new
            {
                name, description, content_length = content?.Length ?? 0,
                content_sha256 = content == null ? null : Bimwright.Dwg.Plugin.ScriptModuleContract.Sha256(content), required_toolsets, overwrite
            }, () =>
        {
            var refusal = SkillWriteRefusal("dwg_save_skill");
            if (refusal != null) return Refuse(refusal);
            var result = UserSkillStore.Save(name, description, content, required_toolsets, overwrite);
            if (!result.Ok) return Refuse(result.Error);
            var saved = result.Skill;
            return Task.FromResult(JsonConvert.SerializeObject(new
            {
                ok = true,
                action = result.Action,
                name = saved.Name,
                skill_uri = saved.SkillUri,
                description = saved.Description,
                required_toolsets = saved.RequiredToolsets,
                path = saved.FilePath,
                bytes = saved.SizeBytes,
                sha256 = saved.Sha256,
                updated_utc = saved.UpdatedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
            }));
        });

        [McpServerTool(Name = "dwg_delete_skill", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false), Description(
            "Delete a user-defined workflow skill from local storage (%LOCALAPPDATA%\\Bimwright\\dwg-mcp\\skills\\<name>) without contacting AutoCAD. " +
            "Bundled skills cannot be deleted. The skill leaves MCP Skills (skills/list, resources/list) and dwg_get_workflow at once. " +
            "AutoCAD UNDO cannot restore it. Unavailable in --read-only. Example: {\"name\":\"office-layers\"}.")]
        public static Task<string> DeleteSkill(
            [Description("User skill name (e.g. office-layers) or skill URI (skill://office-layers/SKILL.md).")] string name)
            => CodeModuleTools.Audited("delete_skill", new { name }, () =>
        {
            var refusal = SkillWriteRefusal("dwg_delete_skill");
            if (refusal != null) return Refuse(refusal);
            var result = UserSkillStore.Delete(name);
            if (!result.Ok) return Refuse(result.Error);
            return Task.FromResult(JsonConvert.SerializeObject(new
            {
                ok = true,
                deleted = true,
                name = result.Skill.Name,
                skill_uri = result.Skill.SkillUri
            }));
        });

        private static string SkillWriteRefusal(string tool)
        {
            var config = ServerState.Config ?? new DwgMcpConfig();
            if (config.IsConfigCorrupt) return ServerState.ReadOnlyMessage(tool);
            return config.ReadOnlyOrDefault
                ? "READ_ONLY: " + tool + " is disabled in read-only mode (--read-only / BIMWRIGHT_DWG_READ_ONLY); skills were not changed."
                : null;
        }
    }
}
