using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Bimwright.Dwg.Plugin
{
    public static class ErrorSanitizer
    {
        // A path in single quotes ends at the last closing quote of the line, so the text after it survives
        // ("Access to the path '...' is denied."). A quote inside a name (O'Brien) does not close it, and when
        // more path text follows the quote (a backslash or a file extension), the patterns below mask the rest of
        // the line.
        private static readonly Regex QuotedPath = new Regex(
            @"'(?:[A-Za-z]:\\|\\\\)[^\r\n""]*'(?=[\s.,;:)\]]|$)(?![^\r\n]*(?:\\|[^\s.]\.[A-Za-z]))",
            RegexOptions.Compiled);

        private static readonly Regex WindowsPath = new Regex(
            @"[A-Za-z]:\\[^\r\n""]+?(?=(?:\s+[A-Za-z_][A-Za-z0-9_]*=)|\r|\n|$)",
            RegexOptions.Compiled);

        private static readonly Regex UncPath = new Regex(
            @"\\\\[^\r\n""]+?(?=(?:\s+[A-Za-z_][A-Za-z0-9_]*=)|\r|\n|$)",
            RegexOptions.Compiled);

        public static string Sanitize(string error)
        {
            if (string.IsNullOrEmpty(error))
            {
                return error;
            }

            var withoutStack = RemoveStackFrames(error);
            var masked = SecretMasker.Mask(withoutStack);
            masked = QuotedPath.Replace(masked, "'<path>'");
            masked = WindowsPath.Replace(masked, "<path>");
            masked = UncPath.Replace(masked, "<path>");
            return masked;
        }

        private static string RemoveStackFrames(string text)
        {
            var kept = new List<string>();
            var lines = text.Replace("\r\n", "\n").Split('\n');
            foreach (var line in lines)
            {
                if (line.TrimStart().StartsWith("at ", StringComparison.Ordinal))
                {
                    continue;
                }
                kept.Add(line);
            }
            return string.Join("\n", kept);
        }
    }
}
