using System;
using System.IO;
using System.Text;
using System.Threading;

namespace Bimwright.Dwg.Server
{
    /// <summary>
    /// The family's atomic file write: write a temporary file beside the target, then swap it in with
    /// File.Replace (File.Move for a new file), retrying a short-lived sharing or access conflict up to five
    /// times. The temporary file never survives; readers see the old or the new file, never a partial one.
    /// </summary>
    internal static class AtomicFileSwap
    {
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        internal static void WriteAllText(string path, string text)
        {
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, text, Utf8NoBom);
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        if (File.Exists(path)) File.Replace(temporary, path, null);
                        else File.Move(temporary, path);
                        break;
                    }
                    catch (IOException) when (attempt < 5) { Thread.Sleep(attempt * 10); }
                    catch (UnauthorizedAccessException) when (attempt < 5) { Thread.Sleep(attempt * 10); }
                }
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
}
