namespace Bimwright.Dwg.Server
{
    // INSTR-MAX-2KB: every composition must stay at or below 2048 UTF-8 bytes (tested).
    // INSTR-ORDER: product keywords, session start (target -> health -> report), tool index, feedback link, safety last.
    // Detail that belongs to one tool lives in that tool's description, not here (INSTR-MOVE-TO-TOOL).
    internal static class ServerInstructions
    {
        internal const string Product =
            "dwg-mcp - Autodesk AutoCAD 2022-2027 MCP gateway for DWG: layers, blocks, dimensions, "
            + "DBText/MText, SHX/Unicode, Vietnamese translation, text rewriting, view capture, DXF export. "
            + "Active drawing entities use hex handles.";

        internal const string Session =
            "Use only registered tools. If available, list with dwg_list_available_targets. "
            + "Verify drawing before writes: dwg_switch_target(target='pid:<PID>'). If switching is unavailable, start reads with --target pid:<PID>. "
            + "Then, if available, call dwg_health(check_updates=true) once. "
            + "Subagents never switch or rebind the parent's target. "
            + "Never retry a timed-out write without checking it; ACAD_BUSY/QUEUE_FULL mean not started: retry when idle. "
            + "Verify output_artifact SHA-256 before reading; never replay a write to recover output. "
            // INSTR-SURVEY-HINT
            + "Before modifying existing entities call dwg_survey_change_impact; afterwards read the result back. "
            + "Include meta in writable mode if verification or survey is missing.";

        internal const string Reporting =
            "If AutoCAD work changed a drawing or found entities to check, call dwg_report_task_result once "
            + "before your final answer (not chat-only).";

        internal const string ToolIndex =
            "Tools (dwg_; more via --toolsets all):\n"
            + "- read: get_drawing_profile, query_entities, get_entity_properties, list_layers\n"
            + "- edit: create_line, create_text, insert_block, move_entities, erase_entities, update_texts\n"
            + "- text: get_selected_texts -> translate_and_rewrite\n"
            + "- view: capture_view_image -> inspect_view_region\n"
            + "- drawings: list_open_documents, open_drawing, save_drawing, export_dxf\n"
            + "- workflows: get_workflow; batch_execute, send_code, run_baked_tool";

        // FB-GW-01 (BW-FB-001): one neutral, descriptive pointer to the human feedback page; never an instruction to send data.
        internal const string Feedback = "Problems or feedback: https://bimwright.dev/feedback";

        // INSTR-SAFETY-BLOCK / FC-SRV-06 / BW-PERM-001 R-C: always the last block.
        internal const string SafetyAndPermissions =
            "Safety & permissions: prefer read tools and dry_run previews. "
            + "Before erasing or overwriting anything not created in this session, name exact handles or paths, "
            + "get user confirmation, then pass those literal values. "
            + "dwg_run_lisp execution is always blocked. "
            + "If LISP, a permission check or auto mode refuses a call, do not repeat it via dwg_send_code, batch or a baked tool; tell the user. "
            + "dwg_send_code is full-trust C#, not a sandbox. Work in the user's project folder; give full paths.";

        internal const string Text = Product + "\n\n" + Session + "\n\n" + ToolIndex + "\n\n" + Feedback + "\n\n" + SafetyAndPermissions;

        internal const string TextWithReporting =
            Product + "\n\n" + Session + "\n\n" + Reporting + "\n\n" + ToolIndex + "\n\n" + Feedback + "\n\n" + SafetyAndPermissions;

        /// <summary>The only startup-dependent part is Reporting, present when dwg_report_task_result is registered.</summary>
        internal static string Compose(bool reporting) => reporting ? TextWithReporting : Text;
    }
}
