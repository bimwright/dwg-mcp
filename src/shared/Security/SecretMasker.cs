using System;
using System.Text.RegularExpressions;

namespace Bimwright.Dwg.Plugin
{
    public static class SecretMasker
    {
        private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

        // Complete multiline (or escaped-\n) PEM private key blocks
        private static readonly Regex PemBlock = new Regex(
            @"-----BEGIN (?:[A-Z0-9]+ )?PRIVATE KEY(?: BLOCK)?-----[\s\S]*?-----END (?:[A-Z0-9]+ )?PRIVATE KEY(?: BLOCK)?-----",
            RegexOptions.Compiled | RegexOptions.CultureInvariant,
            RegexTimeout);

        // Truncated / unclosed PEM private key blocks (header + optional armor headers/base64 lines)
        private static readonly Regex TruncatedPemBlock = new Regex(
            @"-----BEGIN (?:[A-Z0-9]+ )?PRIVATE KEY(?: BLOCK)?-----(?:(?:\\r\\n|\\n|\r?\n)(?:(?:Proc-Type|DEK-Info):[^\r\n\\""']+|[A-Za-z0-9+/=]{4,}(?=$|\r|\n|\\r|\\n|""|')))*",
            RegexOptions.Compiled | RegexOptions.CultureInvariant,
            RegexTimeout);

        // JSON string fields for session tokens and secrets (keep key, mask value)
        private static readonly Regex JsonSecretField = new Regex(
            @"(""(?:auth[_-]?token|token|access[_-]?token|refresh[_-]?token|secret|client[_-]?secret|api[_-]?key|password)""\s*:\s*"")(?:\\.|[^""\\\r\n])+("")",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            RegexTimeout);

        // Escaped JSON string fields (e.g. JSON logged inside a JSON string)
        private static readonly Regex EscapedJsonSecretField = new Regex(
            @"(\\""(?:auth[_-]?token|token|access[_-]?token|refresh[_-]?token|secret|client[_-]?secret|api[_-]?key|password)\\""\s*:\s*\\"")(?:\\[^""\r\n]|[^""\\\r\n])+(\\"")",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            RegexTimeout);

        // Unquoted key=value / key: value pairs (e.g. log lines or URL queries).
        // The separator must touch the key, so spaced C# assignments (`var password = GetPassword();`) stay intact.
        private static readonly Regex KeyValueSecret = new Regex(
            @"(\b(?:auth[_-]?token|access[_-]?token|refresh[_-]?token|client[_-]?secret|api[_-]?key|password|secret|token)\b(?::(?!:)[ \t]*|=(?!=)))['""]?[^'""\s,&;()\[\]{}<>\\]+['""]?",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            RegexTimeout);

        private static readonly Regex BearerSecret = new Regex(
            @"(?i)\bBearer\s+[A-Za-z0-9._\-=]+",
            RegexOptions.Compiled,
            RegexTimeout);

        private static readonly Regex AuthorizationHeader = new Regex(
            @"(?i)\bauthorization\s*:\s*\S+",
            RegexOptions.Compiled,
            RegexTimeout);

        private static readonly Regex PrefixedTokenSecret = new Regex(
            @"(?:\bsk-[A-Za-z0-9_\-]{10,}|\b(?:AKIA|ASIA)[0-9A-Z]{16}\b|\b(?:gh[pousr]_[A-Za-z0-9_]{20,}|github_pat_[A-Za-z0-9_]{20,})\b)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant,
            RegexTimeout);

        public static string Mask(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return text;
            }

            if (text.IndexOf("-----BEGIN ", StringComparison.Ordinal) >= 0)
            {
                text = PemBlock.Replace(text, "<secret>");
                if (text.IndexOf("-----BEGIN ", StringComparison.Ordinal) >= 0)
                    text = TruncatedPemBlock.Replace(text, "<secret>");
            }

            text = BearerSecret.Replace(text, "Bearer <secret>");
            text = AuthorizationHeader.Replace(text, "authorization: <secret>");
            text = PrefixedTokenSecret.Replace(text, "<secret>");
            text = JsonSecretField.Replace(text, "$1<secret>$2");
            text = EscapedJsonSecretField.Replace(text, "$1<secret>$2");
            return KeyValueSecret.Replace(text, "$1<secret>");
        }
    }
}
