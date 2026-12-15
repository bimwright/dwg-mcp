using System.Text.RegularExpressions;

namespace Bimwright.Dwg.Plugin
{
    public static class SecretMasker
    {
        private static readonly Regex KeyValueSecret = new Regex(
            @"(?i)\b(auth[_-]?token|api[_-]?key|password|secret|token)\b\s*[:=]\s*['""]?[^'""\s,;}]+",
            RegexOptions.Compiled);

        private static readonly Regex BearerSecret = new Regex(
            @"(?i)\bBearer\s+[A-Za-z0-9._\-]+",
            RegexOptions.Compiled);

        private static readonly Regex PrefixedTokenSecret = new Regex(
            @"(?:\bsk-[A-Za-z0-9_\-]{10,}|\b(?:AKIA|ASIA)[0-9A-Z]{16}\b|\b(?:gh[pousr]_[A-Za-z0-9_]{20,}|github_pat_[A-Za-z0-9_]{20,})\b|-----BEGIN (?:[A-Z0-9]+ )?PRIVATE KEY-----)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static string Mask(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return text;
            }

            text = KeyValueSecret.Replace(text, match =>
            {
                var key = match.Groups[1].Value;
                return key + "=<secret>";
            });
            text = PrefixedTokenSecret.Replace(text, "<secret>");
            return BearerSecret.Replace(text, "Bearer <secret>");
        }
    }
}
