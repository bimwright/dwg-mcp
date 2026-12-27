using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Bimwright.Dwg.Plugin
{
    public static class ErrorSanitizer
    {
        private const int MaxStandaloneFileNameWhitespaceRuns = 16;
        private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

        private const string PathFileName =
            @"(?:(?:[^\s\\/""'<>|?*:;,()\[\]{}.`]+ +){1,8}[^\s\\/""'<>|?*:;,()\[\]{}`]*\.[A-Za-z0-9]{1,8}(?![A-Za-z0-9_])|[^\s\\/""'<>|?*:;,()\[\]{}`]+)";

        private const string ForwardSlashDirSeg =
            @"(?:[^:/\\\r\n""'<>|?*;\[\]{}`]*[^:/\\\r\n""'<>|?*;\[\]{}`\s]/(?!/))";

        private static readonly string[] CadExtensions =
        {
            ".dwg.bak", ".dxf.bak", ".dwt.bak", ".dws.bak",
            ".dwg", ".dxf", ".dwt", ".dws"
        };

        // A path in single quotes ends at the last closing quote of the line, so the text after it survives
        // ("Access to the path '...' is denied."). A quote inside a name (O'Brien) does not close it, and when
        // more path text follows the quote (a backslash or a file extension), the patterns below mask the rest of
        // the line.
        private static readonly Regex QuotedPath = new Regex(
            @"'(?:[A-Za-z]:\\|\\\\)[^\r\n""]*'(?=[\s.,;:)\]]|$)(?![^\r\n]*(?:\\|[^\s.]\.[A-Za-z]))",
            RegexOptions.Compiled,
            RegexTimeout);

        private static readonly Regex DoubleQuotedPath = new Regex(
            @"""(?:[A-Za-z]:(?:\\\\|\\|/)|\\\\\\\\[^\\/:*?""<>|\r\n]+\\\\|\\\\[^\\/:*?""<>|\r\n]+\\)[^""\r\n]+""",
            RegexOptions.Compiled,
            RegexTimeout);

        private static readonly Regex WindowsPath = new Regex(
            @"[A-Za-z]:\\[^\r\n""]+?(?=(?:\s+[A-Za-z_][A-Za-z0-9_]*=)|\r|\n|$)",
            RegexOptions.Compiled,
            RegexTimeout);

        private static readonly Regex WindowsForwardPath = new Regex(
            @"(?<![A-Za-z0-9_])[A-Za-z]:/(?:" + ForwardSlashDirSeg + @"+" + PathFileName + @"?|" + PathFileName + @")",
            RegexOptions.Compiled,
            RegexTimeout);

        private static readonly Regex UncPath = new Regex(
            @"\\\\[^\r\n""]+?(?=(?:\s+[A-Za-z_][A-Za-z0-9_]*=)|\r|\n|$)",
            RegexOptions.Compiled,
            RegexTimeout);

        private static readonly Regex UnixPath = new Regex(
            @"/(?:home|Users|tmp|var|etc|opt|mnt)/[^\s""'<>|\\]+",
            RegexOptions.Compiled,
            RegexTimeout);

        private static readonly HashSet<string> LeadingFileStopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "a", "an", "and", "as", "at", "by", "cannot", "command", "could", "drawing", "export",
            "exported", "failed", "file", "for", "from", "in", "is", "load", "loaded", "missing",
            "named", "not", "of", "on", "open", "opened", "opens", "opening", "or", "path",
            "please", "save", "saved", "saving", "the", "to", "use", "using", "was", "with"
        };

        private static readonly HashSet<string> LeadingCommandContextWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "can", "command", "could", "please", "the", "would", "you"
        };

        private static readonly HashSet<string> LeadingCommandVerbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "export", "exported", "load", "loaded", "open", "opened", "opens", "opening", "save", "saved", "use", "using"
        };

        public static string Sanitize(string error)
        {
            if (string.IsNullOrEmpty(error))
            {
                return error;
            }

            var withoutStack = RemoveStackFrames(error);
            var masked = SecretMasker.Mask(withoutStack);
            masked = QuotedPath.Replace(masked, "'<path>'");
            masked = DoubleQuotedPath.Replace(masked, "\"<path>\"");
            masked = WindowsPath.Replace(masked, "<path>");
            masked = UncPath.Replace(masked, "<path>");
            masked = WindowsForwardPath.Replace(masked, ReplacePathPreservingTrailingPunctuation);
            masked = UnixPath.Replace(masked, "<path>");
            masked = RedactCadFileNames(masked);
            return masked;
        }

        /// <summary>
        /// Redacts standalone/quoted CAD filenames (<c>.dwg</c>, <c>.dxf</c>, <c>.dwt</c>, <c>.dws</c>,
        /// plus <c>.bak</c>) while keeping bare file-type extensions intact (BW-REDACT-001 FC-RED-02..05).
        /// </summary>
        internal static string RedactCadFileNames(string input)
        {
            if (string.IsNullOrEmpty(input))
            {
                return input;
            }

            var result = input;
            foreach (var ext in CadExtensions)
            {
                result = RedactStandaloneCadFiles(result, ext, "<drawing>");
            }

            return result;
        }

        private static string ReplacePathPreservingTrailingPunctuation(Match match)
        {
            var value = match.Value;
            var trimmed = value.TrimEnd('.', ',', ';');
            return "<path>" + value.Substring(trimmed.Length);
        }

        private static string RedactStandaloneCadFiles(string input, string extension, string replacement)
        {
            var builder = new StringBuilder(input.Length);
            var appendFrom = 0;
            var searchFrom = 0;
            var scanFloor = 0;

            while (searchFrom < input.Length)
            {
                var dot = input.IndexOf(extension, searchFrom, StringComparison.OrdinalIgnoreCase);
                if (dot < 0)
                    break;

                var end = dot + extension.Length;
                if (!IsExtensionBoundary(input, end))
                {
                    scanFloor = Math.Max(scanFloor, FindContinuationEnd(input, end));
                    searchFrom = scanFloor;
                    continue;
                }

                if (IsExtensionWithoutName(input, dot))
                {
                    scanFloor = Math.Max(scanFloor, end);
                    searchFrom = end;
                    continue;
                }

                var start = FindStandaloneFileStart(input, dot);
                if (start < appendFrom)
                    start = appendFrom;
                if (start < scanFloor)
                    start = scanFloor;
                if (start >= end)
                {
                    searchFrom = end;
                    continue;
                }

                builder.Append(input.Substring(appendFrom, start - appendFrom));
                builder.Append(RedactStandaloneFileName(input.Substring(start, end - start), replacement));
                appendFrom = end;
                searchFrom = end;
            }

            builder.Append(input.Substring(appendFrom, input.Length - appendFrom));
            return builder.ToString();
        }

        private static int FindStandaloneFileStart(string input, int dotIndex)
        {
            var whitespaceRuns = 0;
            var inWhitespaceRun = false;

            for (var i = dotIndex - 1; i >= 0; i--)
            {
                var current = input[i];
                if (IsStandaloneFileBoundary(input, i))
                    return i + 1;

                if (char.IsWhiteSpace(current))
                {
                    if (!inWhitespaceRun)
                    {
                        whitespaceRuns++;
                        if (whitespaceRuns > MaxStandaloneFileNameWhitespaceRuns)
                            return i + 1;
                    }

                    inWhitespaceRun = true;
                    continue;
                }

                inWhitespaceRun = false;
            }

            return 0;
        }

        private static bool IsStandaloneFileBoundary(string input, int index)
        {
            var c = input[index];
            switch (c)
            {
                case '"':
                case '\'':
                case '`':
                case ',':
                case ';':
                case '=':
                case '!':
                case '<':
                case '>':
                case '|':
                case '\\':
                case '/':
                case ':':
                case '*':
                case '?':
                case '\r':
                case '\n':
                    return true;
                case '.':
                case ')':
                    return index + 1 >= input.Length || char.IsWhiteSpace(input[index + 1]);
                default:
                    return false;
            }
        }

        private static bool IsExtensionWithoutName(string input, int dotIndex)
        {
            if (dotIndex == 0)
                return true;

            var before = input[dotIndex - 1];
            return char.IsWhiteSpace(before) || "(*/<[{,;'\"`\\:".IndexOf(before) >= 0;
        }

        private static bool IsExtensionBoundary(string input, int end)
        {
            if (end >= input.Length)
                return true;

            var next = input[end];
            if (next == '.')
            {
                if (end + 1 >= input.Length)
                    return true;

                var afterPeriod = input[end + 1];
                return !(char.IsLetterOrDigit(afterPeriod) || afterPeriod == '_' || afterPeriod == '.' || afterPeriod == '-' || afterPeriod == '+');
            }

            return !IsExtensionContinuation(next);
        }

        private static int FindContinuationEnd(string input, int start)
        {
            var i = start;
            if (i < input.Length && input[i] == '.')
            {
                i++;
                while (i < input.Length && IsExtensionContinuation(input[i]))
                    i++;
                return i;
            }

            while (i < input.Length && IsExtensionContinuation(input[i]))
                i++;
            return i;
        }

        private static bool IsExtensionContinuation(char c)
            => char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '+';

        private static string RedactStandaloneFileName(string value, string replacement)
        {
            var prefix = new StringBuilder();

            while (value.Length > 0 && char.IsWhiteSpace(value[0]))
            {
                prefix.Append(value[0]);
                value = value.Substring(1);
            }

            var commandPrefixLength = FindLeadingCommandPrefixLength(value);
            if (commandPrefixLength > 0)
            {
                prefix.Append(value.Substring(0, commandPrefixLength));
                value = value.Substring(commandPrefixLength);
            }

            while (true)
            {
                var firstSpace = value.IndexOf(' ');
                if (firstSpace <= 0)
                    break;

                var firstToken = value.Substring(0, firstSpace);
                if (!LeadingFileStopWords.Contains(firstToken))
                    break;

                prefix.Append(value.Substring(0, firstSpace + 1));
                value = value.Substring(firstSpace + 1);
            }

            return prefix + replacement;
        }

        private static int FindLeadingCommandPrefixLength(string value)
        {
            var position = 0;

            while (position < value.Length)
            {
                while (position < value.Length && char.IsWhiteSpace(value[position]))
                    position++;
                if (position >= value.Length)
                    return 0;

                var tokenStart = position;
                while (position < value.Length && !char.IsWhiteSpace(value[position]))
                    position++;

                var token = value.Substring(tokenStart, position - tokenStart)
                    .Trim(',', ';', ':', '.', '!', '?', '"', '\'');
                if (LeadingCommandVerbs.Contains(token))
                {
                    while (position < value.Length && char.IsWhiteSpace(value[position]))
                        position++;
                    return position;
                }

                if (!LeadingCommandContextWords.Contains(token))
                    return 0;
            }

            return 0;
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
