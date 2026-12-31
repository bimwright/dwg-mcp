using System;
using Autodesk.AutoCAD.ApplicationServices;
using Newtonsoft.Json.Linq;

namespace Bimwright.Dwg.Plugin.Handlers
{
    internal static class HealthHandler
    {
        internal static CommandResult Read(JObject identity)
            => CommandResult.Success(HealthSnapshot.Capture(identity, () =>
                DocumentInvoker.InvokeHostQuery(() =>
                {
                    // Health is valid on AutoCAD's start page; never require,
                    // create, lock, save or activate a drawing for this probe.
                    var doc = Application.DocumentManager.MdiActiveDocument;
                    if (doc != null && doc.IsDisposed) doc = null;

                    string title = null;
                    JToken isQuiescent = JValue.CreateNull();
                    if (doc != null)
                    {
                        try
                        {
                            title = DocumentTargetGuard.SafeFileName(doc.Name);
                            var editor = doc.Editor;
                            if (editor != null) isQuiescent = new JValue(editor.IsQuiescent);
                        }
                        catch (System.Exception ex) when (ex is ObjectDisposedException || ex is Autodesk.AutoCAD.Runtime.Exception)
                        {
                            doc = null;
                            title = null;
                            isQuiescent = JValue.CreateNull();
                        }
                    }

                    return new JObject
                    {
                        ["has_active_document"] = doc != null,
                        ["document_title"] = title,
                        ["target"] = DocumentTargetGuard.Capture(doc),
                        ["is_quiescent"] = isQuiescent
                    };
                })));
    }
}
