using System;
using System.IO;
using System.Text.RegularExpressions;
using Bimwright.Dwg.Plugin;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Bimwright.Dwg.Server.Bake
{
    /// <summary>
    /// Redacts credentials, URLs, Windows/UNC paths, and CAD filenames before returning
    /// a GitHub issue draft from dwg_create_bake_issue_draft while keeping normal suggestion
    /// metadata and JSON structure readable.
    /// </summary>
    internal static class BakeIssueDraftRedactor
    {
        private const int MaxJsonDepth = 64;

        private const string SecretKeyPattern =
            @"(?:[\w.-]*(?:password|passwd|secret|cookie)[\w.-]*|[\w.-]*(?:token|api[_-]?key)s?|authorization|credentials?)";

        private const string PathFileName =
            @"(?:(?:[^\s\\/""'<>|?*:;,()\[\]{}.`]+ ){1,8}[^\s\\/""'<>|?*:;,()\[\]{}`]+\.[A-Za-z0-9]{1,8}(?![A-Za-z0-9_])|[^\s\\/""'<>|?*:;,()\[\]{}`]+)";

        private const string BackslashDirSeg =
            @"(?:[^:\\\r\n""'<>|?*;\[\]{}`]*[^:\\\r\n""'<>|?*;\[\]{}`\s]\\(?!\\))";

        private const string EscapedBackslashDirSeg =
            @"(?:[^:\\\r\n""'<>|?*;\[\]{}`]*[^:\\\r\n""'<>|?*;\[\]{}`\s]\\\\)";

        private const string ForwardSlashDirSeg =
            @"(?:[^:/\r\n""'<>|?*;\[\]{}`]*[^:/\r\n""'<>|?*;\[\]{}`\s]/(?!/))";

        private static readonly Regex UrlPattern = new Regex(
            @"\bhttps?://[^\s""'<>()\[\]{}`\\]+",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex EscapedJsonSecret = new Regex(
            @"(?<prefix>\\""" + SecretKeyPattern + @"\\""\s*:\s*\\"")(?:[^""\\\r\n]|\\[^""\r\n])*(?<suffix>\\"")",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex QuotedKeySecret = new Regex(
            @"(?<prefix>[""']" + SecretKeyPattern + @"[""']\s*(?::(?!:)|=(?!=))\s*)(?:(?<dquote>""(?:[^""\\\r\n]|\\.)*"")|(?<squote>'(?:[^'\\\r\n]|\\.)*')|(?<bare>[^\s,;}\]]+))",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex BearerSecret = new Regex(
            @"\bBearer\s+[A-Za-z0-9_\-~+/=]+(?:\.[A-Za-z0-9_\-~+/=]+)*",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex AssignmentQuotedSecret = new Regex(
            @"(?<prefix>\b" + SecretKeyPattern + @"\b\s*(?::(?!:)|=(?!=))\s*)(?:@?(?<dquote>""(?:[^""\\\r\n]|\\.)*"")|(?<squote>'(?:[^'\\\r\n]|\\.)*'))",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex AssignmentUnquotedSecret = new Regex(
            @"(?<prefix>\b" + SecretKeyPattern + @"\b\s*(?::(?!:)|=(?!=))\s*(?:Basic\s+)?)(?!Bearer\s|<secret>|""<secret>""|'<secret>')[^\s""',;}\])<>&]+",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex SkTokenSecret = new Regex(
            @"(?<![A-Za-z0-9_])sk-[A-Za-z0-9_\-]{6,}",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex StandalonePath = new Regex(
            @"^(?:[A-Za-z]:[\\/]|\\\\[A-Za-z0-9._-]+\\)[^\r\n]+$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex QuotedPath = new Regex(
            @"""(?:[A-Za-z]:[\\/]|\\\\(?:\\\\)?[A-Za-z0-9._-]+\\)[^""\r\n]+""|'(?:[A-Za-z]:[\\/]|\\\\(?:\\\\)?[A-Za-z0-9._-]+\\)[^'\r\n]+'|`(?:[A-Za-z]:[\\/]|\\\\(?:\\\\)?[A-Za-z0-9._-]+\\)[^`\r\n]+`",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex EscapedUncPath = new Regex(
            @"\\\\\\\\[A-Za-z0-9._-]+\\\\(?!\s)(?:" + EscapedBackslashDirSeg + @"+" + PathFileName + @"?|" + PathFileName + @")",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex EscapedWindowsPath = new Regex(
            @"(?<![A-Za-z0-9_])[A-Za-z]:\\\\(?!\s)(?:" + EscapedBackslashDirSeg + @"+" + PathFileName + @"?|" + PathFileName + @")",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex UncPath = new Regex(
            @"(?<!\\)\\\\[A-Za-z0-9._-]+\\(?!\\)(?!\s)(?:" + BackslashDirSeg + @"+" + PathFileName + @"?|" + PathFileName + @")",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex WindowsBackslashPath = new Regex(
            @"(?<![A-Za-z0-9_])[A-Za-z]:\\(?!\\)(?!\s)(?:" + BackslashDirSeg + @"+" + PathFileName + @"?|" + PathFileName + @")",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex WindowsForwardSlashPath = new Regex(
            @"(?<![A-Za-z0-9_])[A-Za-z]:/(?!/)(?!\s)(?:" + ForwardSlashDirSeg + @"+" + PathFileName + @"?|" + PathFileName + @")",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        // Require a real filename character immediately before the extension so bare file types
        // ("Expected a .dwg", '.dxf', `.dwg`) are never mistaken for filenames (BW-REDACT-001 FC-RED-03).
        private static readonly Regex StandaloneCadFilename = new Regex(
            @"^[^:\r\n""'<>|?*\\/]*[^\s(*/<\[{,;'\""`\\/:*?<>|\r\n]\.(?:dwg|dxf|dwt|dws)(?:\.bak)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly Regex QuotedCadFilename = new Regex(
            @"""[^""\r\n<>|?*:\\/]*[^\s(*/<\[{,;'\""`\\/:*?<>|\r\n]\.(?:dwg|dxf|dwt|dws)(?:\.bak)?""|'[^'\r\n<>|?*:\\/]*[^\s(*/<\[{,;'\""`\\/:*?<>|\r\n]\.(?:dwg|dxf|dwt|dws)(?:\.bak)?'|`[^`\r\n<>|?*:\\/]*[^\s(*/<\[{,;'\""`\\/:*?<>|\r\n]\.(?:dwg|dxf|dwt|dws)(?:\.bak)?`",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        internal static string RedactText(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return text;
            }

            var result = UrlPattern.Replace(text, ReplaceUrl);
            result = EscapedJsonSecret.Replace(result, "${prefix}<secret>${suffix}");
            result = QuotedKeySecret.Replace(result, ReplaceQuotedSecret);
            result = BearerSecret.Replace(result, "Bearer <secret>");
            result = AssignmentQuotedSecret.Replace(result, ReplaceQuotedSecret);
            result = AssignmentUnquotedSecret.Replace(result, "${prefix}<secret>");
            result = SkTokenSecret.Replace(result, "<secret>");
            result = QuotedPath.Replace(result, match => match.Value[0] + "<path>" + match.Value[0]);
            result = EscapedUncPath.Replace(result, ReplacePath);
            result = EscapedWindowsPath.Replace(result, ReplacePath);
            result = UncPath.Replace(result, ReplacePath);
            result = WindowsBackslashPath.Replace(result, ReplacePath);
            result = WindowsForwardSlashPath.Replace(result, ReplacePath);
            result = QuotedCadFilename.Replace(result, match => match.Value[0] + "<drawing>" + match.Value[0]);
            result = ErrorSanitizer.RedactCadFileNames(result);
            return result;
        }

        internal static string RedactPayloadJson(string payloadJson)
        {
            if (string.IsNullOrWhiteSpace(payloadJson))
            {
                return "{}";
            }

            if (TryParseJson(payloadJson, out var parsed))
            {
                return RedactToken(parsed, depth: 0).ToString(Formatting.Indented);
            }

            return RedactText(payloadJson);
        }

        private static JToken RedactToken(JToken token, int depth)
        {
            if (token == null || token.Type == JTokenType.Null)
            {
                return JValue.CreateNull();
            }

            if (depth >= MaxJsonDepth)
            {
                return new JValue(RedactText(token.ToString(Formatting.None)));
            }

            if (token is JObject obj)
            {
                var copy = new JObject();
                foreach (var property in obj.Properties())
                {
                    var keyName = RedactText(property.Name);
                    if (IsSecretKey(NormalizeKey(property.Name)))
                    {
                        copy[keyName] = property.Value.Type == JTokenType.Null
                            ? JValue.CreateNull()
                            : new JValue("<secret>");
                    }
                    else
                    {
                        copy[keyName] = RedactToken(property.Value, depth + 1);
                    }
                }
                return copy;
            }

            if (token is JArray array)
            {
                var copy = new JArray();
                foreach (var item in array)
                {
                    copy.Add(RedactToken(item, depth + 1));
                }
                return copy;
            }

            if (token.Type == JTokenType.String)
            {
                return new JValue(RedactJsonStringValue(token.Value<string>(), depth));
            }

            return token.DeepClone();
        }

        private static string RedactJsonStringValue(string value, int depth)
        {
            if (string.IsNullOrEmpty(value))
            {
                return value;
            }

            var trimmed = value.Trim();
            if (((trimmed.StartsWith("{", StringComparison.Ordinal) && trimmed.EndsWith("}", StringComparison.Ordinal))
                 || (trimmed.StartsWith("[", StringComparison.Ordinal) && trimmed.EndsWith("]", StringComparison.Ordinal)))
                && TryParseJson(trimmed, out var nested))
            {
                return RedactToken(nested, depth + 1).ToString(Formatting.None);
            }

            if (StandalonePath.IsMatch(trimmed))
            {
                return "<path>";
            }

            if (StandaloneCadFilename.IsMatch(trimmed))
            {
                return "<drawing>";
            }

            return RedactText(value);
        }

        private static bool TryParseJson(string json, out JToken token)
        {
            token = null;
            if (string.IsNullOrWhiteSpace(json))
            {
                return false;
            }

            try
            {
                using var sr = new StringReader(json);
                using var reader = new JsonTextReader(sr)
                {
                    DateParseHandling = DateParseHandling.None,
                    MaxDepth = MaxJsonDepth
                };
                var parsed = JToken.Load(reader);
                if (reader.Read())
                {
                    return false;
                }
                token = parsed;
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private static string NormalizeKey(string name)
            => (name ?? string.Empty).Replace("_", string.Empty).Replace("-", string.Empty).ToLowerInvariant();

        private static bool IsSecretKey(string key)
            => key.Contains("password", StringComparison.Ordinal)
                || key.Contains("passwd", StringComparison.Ordinal)
                || key.Contains("secret", StringComparison.Ordinal)
                || key.Contains("cookie", StringComparison.Ordinal)
                || key.EndsWith("token", StringComparison.Ordinal)
                || key.EndsWith("tokens", StringComparison.Ordinal)
                || key.EndsWith("apikey", StringComparison.Ordinal)
                || key.EndsWith("apikeys", StringComparison.Ordinal)
                || key == "authorization"
                || key == "credential"
                || key == "credentials";

        private static string ReplaceUrl(Match match)
        {
            var value = match.Value;
            var trimmed = value.TrimEnd('.', ',', ';', ':', '!', '?');
            return "<url>" + value.Substring(trimmed.Length);
        }

        private static string ReplaceQuotedSecret(Match match)
        {
            var quote = match.Groups["squote"].Success ? "'" : "\"";
            return match.Groups["prefix"].Value + quote + "<secret>" + quote;
        }

        private static string ReplacePath(Match match)
        {
            var value = match.Value;
            var trimmed = value.TrimEnd('.');
            return "<path>" + value.Substring(trimmed.Length);
        }
    }
}
