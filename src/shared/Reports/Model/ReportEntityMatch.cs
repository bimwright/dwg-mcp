using System;

namespace Bimwright.Dwg.Plugin.Reports.Model
{
    /// <summary>
    /// Host-free handle validation (RC-SEC-03) and entity-type verification (RC-MAT-02) for AutoCAD report links.
    /// </summary>
    public static class ReportEntityMatch
    {
        public const int MaxHandleLength = 16;

        /// <summary>AutoCAD handles are 1 to 16 ASCII hexadecimal digits and non-zero (RC-SEC-03).</summary>
        public static bool IsValidHandle(string handle)
        {
            if (string.IsNullOrEmpty(handle) || handle.Length > MaxHandleLength) return false;
            var nonZero = false;
            for (var i = 0; i < handle.Length; i++)
            {
                var c = handle[i];
                var hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!hex) return false;
                if (c != '0') nonZero = true;
            }
            return nonZero;
        }

        /// <summary>
        /// Compares the runtime entity type name recorded on the link against the live entity's CLR type name (RC-MAT-02).
        /// A missing stored type stays permissive for legacy/synthetic reports; a mismatch rejects navigation.
        /// Layer is intentionally not checked because reviewers/staff may move entities across layers while fixing issues.
        /// </summary>
        public static bool TypeMatches(string expectedType, string actualType)
        {
            if (string.IsNullOrWhiteSpace(expectedType)) return true;
            if (string.IsNullOrWhiteSpace(actualType)) return false;
            return string.Equals(expectedType.Trim(), actualType.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }
}
