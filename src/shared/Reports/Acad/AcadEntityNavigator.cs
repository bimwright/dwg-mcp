using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Bimwright.Dwg.Plugin.Reports.Model;
using Bimwright.Dwg.Plugin.Reports.Navigation;
using Bimwright.Dwg.Plugin.Reports.Presentation;
using Bimwright.Dwg.Plugin.View;
using Application = Autodesk.AutoCAD.ApplicationServices.Application;

namespace Bimwright.Dwg.Plugin.Reports.Acad
{
    /// <summary>
    /// A report link click in AutoCAD: activate the link's drawing, switch to the layout that owns most of its
    /// entities, center the view on them and make them the pickfirst selection. Main thread, application context only.
    /// Changes the view, the current layout and the selection; never the drawing database.
    /// </summary>
    internal static class AcadEntityNavigator
    {
        /// <summary>Null with <paramref name="activationRequested"/> set: the drawing was made active; call again on the next idle.</summary>
        internal static ReportNavigationResult Navigate(ReportNavigationRequest request, bool activationDone, out bool activationRequested)
        {
            activationRequested = false;
            var documents = Application.DocumentManager;
            var doc = Find(request?.Document);
            if (doc == null) return Result(ReportNavigationOutcome.NotMatched);
            if (!ReferenceEquals(documents.MdiActiveDocument, doc))
            {
                if (activationDone) return Result(ReportNavigationOutcome.Failed);
                documents.MdiActiveDocument = doc;
                activationRequested = true;
                return null;
            }

            using (doc.LockDocument())
            {
                var db = doc.Database;
                var byOwner = new Dictionary<ObjectId, List<ObjectId>>();
                var missing = 0;
                using (var tx = db.TransactionManager.StartOpenCloseTransaction())
                {
                    var seen = new HashSet<ObjectId>();
                    foreach (var target in request.Entities ?? (IReadOnlyList<ReportEntity>)new ReportEntity[0])
                    {
                        var id = Resolve(db, target?.Handle);
                        if (id.IsNull) { missing++; continue; }
                        if (!seen.Add(id)) continue;
                        if (!(tx.GetObject(id, OpenMode.ForRead, false) is Entity entity)) { missing++; continue; }
                        // RC-MAT-02: reject mismatched entity types when a handle exists in another drawing with the same name.
                        if (!ReportEntityMatch.TypeMatches(target?.Type, entity.GetType().Name)) { missing++; continue; }
                        if (!byOwner.TryGetValue(entity.OwnerId, out var list)) byOwner[entity.OwnerId] = list = new List<ObjectId>();
                        list.Add(id);
                    }

                    // Only model space and paper-space layouts can be shown; an entity inside a block definition cannot.
                    var space = byOwner
                        .Where(pair => tx.GetObject(pair.Key, OpenMode.ForRead, false) is BlockTableRecord record && record.IsLayout)
                        .OrderByDescending(pair => pair.Value.Count)
                        .FirstOrDefault();
                    if (space.Value == null)
                        return Result(byOwner.Count == 0 ? ReportNavigationOutcome.EntitiesGone : ReportNavigationOutcome.NoExtents, missing: missing);

                    var owner = (BlockTableRecord)tx.GetObject(space.Key, OpenMode.ForRead, false);
                    var layoutName = ((Layout)tx.GetObject(owner.LayoutId, OpenMode.ForRead, false)).LayoutName;
                    Extents3d? box = null;
                    foreach (var id in space.Value)
                    {
                        try
                        {
                            var extents = ((Entity)tx.GetObject(id, OpenMode.ForRead, false)).GeometricExtents;
                            if (box.HasValue) { var b = box.Value; b.AddExtents(extents); box = b; }
                            else box = extents;
                        }
                        catch (Autodesk.AutoCAD.Runtime.Exception) { } // Some entities (empty text, rays) have no extents.
                    }
                    tx.Commit();

                    var layouts = LayoutManager.Current;
                    if (!string.Equals(layouts.CurrentLayout, layoutName, StringComparison.OrdinalIgnoreCase)) layouts.CurrentLayout = layoutName;
                    if (box.HasValue) Zoom(doc, box.Value);
                    doc.Editor.SetImpliedSelection(space.Value.ToArray());
                    return Result(box.HasValue ? ReportNavigationOutcome.Selected : ReportNavigationOutcome.NoExtents,
                        space.Value.Count, missing, layoutName);
                }
            }
        }

        /// <summary>
        /// The open drawing a link belongs to: the same open document, else the active drawing if it matches
        /// (preventing a wrong-tab switch when two open tabs share a filename), else any matching open drawing
        /// (same saved file for local reports, or normalized filename for imported reports per RC-MAT-02).
        /// </summary>
        internal static Document Find(ReportDocument target)
        {
            if (target == null) return null;
            var open = AcadReportResolver.Find(target.Token);
            if (open != null) return open;
            var active = Application.DocumentManager.MdiActiveDocument;
            if (active != null && ReportDocumentMatch.Matches(target, AcadReportsRuntime.Identify(active))) return active;
            foreach (Document document in Application.DocumentManager)
                if (!ReferenceEquals(document, active) && ReportDocumentMatch.Matches(target, AcadReportsRuntime.Identify(document))) return document;
            return null;
        }

        private static ObjectId Resolve(Database db, string handle)
        {
            if (string.IsNullOrEmpty(handle) || !long.TryParse(handle, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
                return ObjectId.Null;
            return db.TryGetObjectId(new Handle(value), out var id) && !id.IsNull && id.IsValid && !id.IsErased ? id : ObjectId.Null;
        }

        /// <summary>
        /// Center the view on the entities. Keep (default) keeps the user's zoom and zooms out only when they do not
        /// fit; Fit zooms to them plus a margin. Read after the layout switch, so the view is the destination layout's.
        /// </summary>
        private static void Zoom(Document doc, Extents3d box)
        {
            var mode = PluginSettings.LoadReportLinkZoom();
            var center = new Point3d((box.MinPoint.X + box.MaxPoint.X) / 2, (box.MinPoint.Y + box.MaxPoint.Y) / 2, (box.MinPoint.Z + box.MaxPoint.Z) / 2);
            double viewWidth = 0, viewHeight = 0, boxWidth, boxHeight;
            if (mode == ReportLinkZoomMode.Fit)
            {
                // Unchanged since 2.2.0: the WCS size of the entities.
                boxWidth = box.MaxPoint.X - box.MinPoint.X;
                boxHeight = box.MaxPoint.Y - box.MinPoint.Y;
            }
            else
            {
                using (var view = doc.Editor.GetCurrentView())
                {
                    viewWidth = view.Width;
                    viewHeight = view.Height;
                    // Measure in the view's own display axes, so a twisted view or rotated UCS still fits them on screen.
                    var (xAxis, yAxis) = ViewZoomService.DisplayAxes(view);
                    boxWidth = Span(box, xAxis);
                    boxHeight = Span(box, yAxis);
                }
            }
            var (width, height) = ReportLinkZoom.Plan(mode, viewWidth, viewHeight, boxWidth, boxHeight);
            ViewZoomService.SetViewCentered(doc, center, width, height);
        }

        /// <summary>Length of the box's eight corners projected on one display axis.</summary>
        private static double Span(Extents3d box, Vector3d axis)
        {
            double min = double.MaxValue, max = double.MinValue;
            foreach (var x in new[] { box.MinPoint.X, box.MaxPoint.X })
                foreach (var y in new[] { box.MinPoint.Y, box.MaxPoint.Y })
                    foreach (var z in new[] { box.MinPoint.Z, box.MaxPoint.Z })
                    {
                        var d = new Vector3d(x, y, z).DotProduct(axis);
                        min = Math.Min(min, d);
                        max = Math.Max(max, d);
                    }
            return max - min;
        }

        private static ReportNavigationResult Result(ReportNavigationOutcome outcome, int selected = 0, int missing = 0, string layout = null)
            => new ReportNavigationResult { Outcome = outcome, SelectedCount = selected, MissingCount = missing, LayoutName = layout };
    }
}
