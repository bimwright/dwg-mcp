using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using Bimwright.Dwg.Plugin.Handlers;

namespace Bimwright.Dwg.Plugin
{
    public partial class CommandDispatcher
    {
        public CommandDispatcher(string authToken, Func<bool> isAccepting = null)
            : this(
                authToken,
                isAccepting,
                CreateHostCommands(),
                setAgent: name => App.ToastNotifier?.SetAgent(name),
                notifyCompleted: NotifyHostCompleted,
                readHealth: CreateHealthReader())
        {
            _commands.Add("apply_bake", new ApplyBakeSuggestionHandler((cmd, parameters) => ValidateCommand(cmd, parameters, out _, _currentRuntime)));
            _commands.Add("batch_execute", new BatchExecuteHandler(ExecuteBatchSubcommand));
            _commands.Add("run_baked_tool", new RunBakedToolHandler(ExecuteCommand));
        }

        private static Func<CommandResult> CreateHealthReader()
        {
            var healthIdentity = RuntimeIdentity.Capture(typeof(CommandDispatcher).Assembly, "plugin",
                int.Parse(PluginTarget.AutoCadYear, System.Globalization.CultureInfo.InvariantCulture));
            return () => HealthHandler.Read(healthIdentity);
        }

        private static Dictionary<string, IAcadCommand> CreateHostCommands()
        {
            return new Dictionary<string, IAcadCommand>
            {
                { "get_drawing_info",        new GetDrawingInfoHandler() },
                { "history_drawing_key",     new HistoryDrawingKeyHandler() },
                { "survey_change_impact",    new SurveyChangeImpactHandler() },
                { "get_drawing_profile",     new DrawingProfileHandler() },
                { "get_entity_properties",   new GetEntityPropertiesHandler() },
                { "get_selected_texts",      new GetSelectedTextsHandler() },
                { "list_layers",             new ListLayersHandler() },
                { "query_entities",          new QueryEntitiesHandler() },
                { "cluster_bands",           new ClusterBandsHandler() },
                { "count_entities",          new CountEntitiesHandler() },
                { "select_by_layer",         new SelectByLayerHandler() },
                { "select_by_type",          new SelectByTypeHandler() },
                { "create_layer",            new CreateLayerHandler() },
                { "create_line",             new CreateLineHandler() },
                { "create_circle",           new CreateCircleHandler() },
                { "attach_image",            new AttachImageHandler() },
                { "report_task_result",      new Bimwright.Dwg.Plugin.Reports.Acad.ReportTaskResultHandler() },
                { "create_point",            new CreatePointHandler() },
                { "create_polyline",         new CreatePolylineHandler() },
                { "create_rectangle",        new CreateRectangleHandler() },
                { "create_arc",              new CreateArcHandler() },
                { "create_ellipse",          new CreateEllipseHandler() },
                { "create_text",             new CreateTextHandler() },
                { "create_mtext",            new CreateMTextHandler() },
                { "create_leader",           new CreateLeaderHandler() },
                { "create_table",            new CreateTableHandler() },
                { "list_blocks",             new ListBlocksHandler() },
                { "get_block_attributes",    new GetBlockAttributesHandler() },
                { "insert_block",            new InsertBlockHandler() },
                { "set_block_attributes",    new SetBlockAttributesHandler() },
                { "explode_block",           new ExplodeBlockHandler() },
                { "create_linear_dimension", new CreateLinearDimensionHandler() },
                { "create_aligned_dimension", new CreateAlignedDimensionHandler() },
                { "create_radial_dimension", new CreateRadialDimensionHandler() },
                { "create_diameter_dimension", new CreateDiameterDimensionHandler() },
                { "change_layer",            new ChangeLayerHandler() },
                { "change_color",            new ChangeColorHandler() },
                { "move_entities",           new MoveEntitiesHandler() },
                { "rotate_entities",         new RotateEntitiesHandler() },
                { "scale_entities",          new ScaleEntitiesHandler() },
                { "copy_entities",           new CopyEntitiesHandler() },
                { "erase_entities",          new EraseEntitiesHandler() },
                { "offset_entities",         new OffsetEntitiesHandler() },
                { "update_texts",            new UpdateTextsHandler() },
                { "send_code",               new SendCodeHandler() },
                { "run_lisp",                new RunLispHandler() },
                { "apply_unicode_style",     new ApplyUnicodeStyleHandler() },
                { "collapse_and_rewrite",    new CollapseAndRewriteHandler() },
                { "translate_and_rewrite",   new TranslateAndRewriteHandler() },
                { "list_baked_tools",        new ListBakedToolsHandler() },
                { "zoom_extents",            new ZoomExtentsHandler() },
                { "zoom_window",             new ZoomWindowHandler() },
                { "zoom_to_entity",          new ZoomToEntityHandler() },
                { "capture_view_image",      new CaptureViewImageHandler() },
                { "inspect_view_region",     new InspectViewRegionHandler() },
                { "restore_view",            new RestoreViewHandler() },
                { "export_dxf",              new ExportDxfHandler() },
                { "get_variables",           new GetVariablesHandler() },
                { "set_system_variable",     new SetSystemVariableHandler() },
                { "list_recent_drawings",    new ListRecentDrawingsHandler() },
                { "open_drawing",            new OpenDrawingHandler() },
                { "list_open_documents",     new ListOpenDocumentsHandler() },
                { "activate_document",       new ActivateDocumentHandler() },
                { "save_drawing",            new SaveDrawingHandler() },
                { "purge_drawing",           new PurgeDrawingHandler() },
            };
        }

        /// <summary>
        /// Fire-and-forget completion toast. Uses the privacy-filtered result
        /// (same policy as the wire response) - never raw result data.
        /// </summary>
        private static void NotifyHostCompleted(string cmd, string resultJson,
            bool success, string error, string description, long durationMs, JToken parameters)
        {
            var notifier = App.ToastNotifier;
            if (notifier == null)
                return;
            try
            {
                notifier.OnCompleted(
                    cmd,
                    resultJson,
                    success,
                    success ? null : McpResponsePrivacy.SanitizeError(error),
                    description,
                    durationMs,
                    parameters);
            }
            catch (Exception ex)
            {
                PluginLog.Debug("McpToastNotifier.OnCompleted failed: " + ex.Message);
            }
        }
    }
}
