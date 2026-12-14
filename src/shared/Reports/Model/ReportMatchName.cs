using System;

namespace Bimwright.Dwg.Plugin.Reports.Model
{
    /// <summary>
    /// The drawing name an imported report is matched by (BW-REPORT-001 RC-MAT-02). Host-free.
    /// </summary>
    public static class ReportMatchName
    {
        private static readonly string[] Extensions =
            { ".rvt", ".rfa", ".rte", ".dwg", ".nwd", ".nwf", ".nwc", ".ipt", ".iam", ".idw" };

        /// <summary>Normalized drawing filename from <paramref name="path"/> when present, otherwise <paramref name="title"/>.</summary>
        public static string ForDrawing(string title, string path)
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                var name = Normalize(FileName(path));
                if (!string.IsNullOrEmpty(name)) return name;
            }
            var normalized = Normalize(title);
            return string.IsNullOrEmpty(normalized) ? null : normalized;
        }

        /// <summary>Trims the name and removes one known model-file extension.</summary>
        public static string Normalize(string name)
        {
            if (name == null) return null;
            var trimmed = name.Trim();
            foreach (var extension in Extensions)
                if (trimmed.Length > extension.Length && trimmed.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                    return trimmed.Substring(0, trimmed.Length - extension.Length).TrimEnd();
            return trimmed;
        }

        /// <summary>True when both names are present and equal after <see cref="Normalize"/>, ignoring case.</summary>
        public static bool Same(string a, string b)
        {
            var left = Normalize(a);
            var right = Normalize(b);
            return !string.IsNullOrEmpty(left) && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }

        // Reject degenerate drive/root/host-only paths ("C:\", "\\server\") so ForDrawing falls back to title.
        private static string FileName(string path)
        {
            var trimmed = path.Trim().TrimEnd('/', '\\');
            if (trimmed.Length == 0) return "";
            if (trimmed.StartsWith("\\\\", StringComparison.Ordinal))
            {
                var rest = trimmed.Substring(2);
                if (rest.IndexOfAny(new[] { '/', '\\' }) < 0) return "";
            }
            var scheme = trimmed.IndexOf("://", StringComparison.Ordinal);
            if (scheme >= 0)
            {
                var rest = trimmed.Substring(scheme + 3);
                if (rest.IndexOfAny(new[] { '/', '\\' }) < 0) return "";
            }
            var slash = trimmed.LastIndexOfAny(new[] { '/', '\\' });
            var name = slash < 0 ? trimmed : trimmed.Substring(slash + 1);
            return name.IndexOf(':') >= 0 ? "" : name;
        }
    }
}
