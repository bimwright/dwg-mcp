using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using Autodesk.AutoCAD.ApplicationServices;
using Newtonsoft.Json.Linq;

namespace Bimwright.Dwg.Plugin
{
    internal static class DocumentTargetGuard
    {
        private sealed class Lifetime { internal readonly string Id = Guid.NewGuid().ToString("N"); }
        private static readonly ConditionalWeakTable<Document, Lifetime> Documents = new ConditionalWeakTable<Document, Lifetime>();
        private static readonly int Pid = Process.GetCurrentProcess().Id;
        private static readonly DateTime StartUtc = Process.GetCurrentProcess().StartTime.ToUniversalTime();

        internal static string Id(Document document)
            => document == null || document.IsDisposed ? null : Documents.GetValue(document, _ => new Lifetime()).Id;

        // Called on AutoCAD's main thread. A reopened file gets a new lifetime ID.
        internal static JObject Capture(Document document)
        {
            var live = document != null && !document.IsDisposed;
            string title = null;
            if (live)
            {
                try { title = document.Name; }
                catch (System.Exception ex) when (ex is ObjectDisposedException || ex is Autodesk.AutoCAD.Runtime.Exception)
                { live = false; }
            }

            return new JObject
            {
                ["protocol"] = 1,
                ["acad_year"] = int.Parse(PluginTarget.AutoCadYear, System.Globalization.CultureInfo.InvariantCulture),
                ["target_id"] = "acad-" + PluginTarget.AutoCadYear + "-" + Pid,
                ["pid"] = Pid, ["process_start_utc"] = StartUtc,
                ["document_id"] = live ? Id(document) : null, ["document_title"] = title
            };
        }

        internal static string SafeFileName(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            try { return Path.GetFileName(path); }
            catch (ArgumentException)
            {
                var separator = path.LastIndexOfAny(new[] { '\\', '/', ':' });
                return separator < 0 ? path : path.Substring(separator + 1);
            }
        }

        internal static void CheckInstance(JObject expected, string command)
            => TargetContract.CheckInstance(expected, Pid, StartUtc, TargetContract.IsWrite(command));

        internal static void CheckDocument(JObject expected, Document document, string command)
        {
            if (TargetContract.RequiresVerifiedDrawing(command)) TargetContract.CheckVerifiedDrawing(expected, Id(document));
            else TargetContract.CheckDocument(expected, Id(document), TargetContract.IsWrite(command));
        }
    }
}
